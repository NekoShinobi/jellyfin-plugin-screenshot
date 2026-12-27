using Jellyfin.Plugin.Screenshot.Configuration;
using Jellyfin.Plugin.Screenshot.Model;
using Jellyfin.Plugin.Screenshot.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Screenshot.Tests;

/// <summary>Screenshot slots and clip render/storage limits.</summary>
public sealed class LimitTests : IDisposable
{
    private const long Second = TimeSpan.TicksPerSecond;
    private const int ClipSize = 4 * 1024 * 1024;
    private static readonly CaptureLimits Defaults = CaptureLimits.From(null);
    private readonly string _root = Directory.CreateTempSubdirectory("screenshot-limits-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void SettingsAreClampedSoNoLimitCanBeDisabled()
    {
        var limits = CaptureLimits.From(new PluginConfiguration
        {
            MaxConcurrentScreenshots = 0,
            MaxConcurrentScreenshotsPerUser = 50,
            ScreenshotQueueSeconds = -1,
            MaxConcurrentClipRenders = 1000,
            MaxStoredClipsPerUser = 0,
            ClipStorageBudgetMegabytes = 0,
            PreviewLifetimeMinutes = 0,
            ClipLifetimeMinutes = 100000
        });
        Assert.Equal(1, limits.Screenshots);
        Assert.Equal(1, limits.ScreenshotsPerUser);
        Assert.Equal(TimeSpan.Zero, limits.ScreenshotWait);
        Assert.Equal(16, limits.ClipRenders);
        Assert.Equal(1, limits.ClipsPerUser);
        Assert.Equal(512L * 1024 * 1024, limits.ClipStorageBytes);
        Assert.Equal(TimeSpan.FromMinutes(1), limits.PreviewLifetime);
        Assert.Equal(TimeSpan.FromDays(1), limits.ClipLifetime);

        Assert.Equal(new CaptureLimits(2, 1, TimeSpan.FromSeconds(10), 2, 3, 2048L * 1024 * 1024, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)), Defaults);
    }

    [Fact]
    public async Task ExtraScreenshotWaitsForAFreeSlot()
    {
        var limiter = new ScreenshotLimiter { Limits = () => Defaults with { Screenshots = 1, ScreenshotWait = TimeSpan.FromSeconds(10) } };
        var first = await limiter.TryAcquireAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.NotNull(first);

        var second = limiter.TryAcquireAsync(Guid.NewGuid(), CancellationToken.None);
        await Task.Delay(200);
        Assert.False(second.IsCompleted);

        first!.Dispose();
        using var lease = await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(lease);
        Assert.Equal(1, limiter.Running);
    }

    [Fact]
    public async Task ScreenshotGivesUpWhenNoSlotFreesInTime()
    {
        var limiter = new ScreenshotLimiter { Limits = () => Defaults with { Screenshots = 1, ScreenshotWait = TimeSpan.FromMilliseconds(300) } };
        using var held = await limiter.TryAcquireAsync(Guid.NewGuid(), CancellationToken.None);

        var timer = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(await limiter.TryAcquireAsync(Guid.NewGuid(), CancellationToken.None));
        Assert.InRange(timer.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(5));
        Assert.Equal(1, limiter.Running);
    }

    [Fact]
    public async Task OneUserCannotTakeEveryScreenshotSlot()
    {
        var limiter = new ScreenshotLimiter { Limits = () => Defaults with { ScreenshotWait = TimeSpan.Zero } };
        var user = Guid.NewGuid();
        using var mine = await limiter.TryAcquireAsync(user, CancellationToken.None);
        Assert.NotNull(mine);
        Assert.Null(await limiter.TryAcquireAsync(user, CancellationToken.None));
        using var other = await limiter.TryAcquireAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.NotNull(other);
    }

    [Fact]
    public async Task CancelledScreenshotWaitDoesNotKeepASlot()
    {
        var limiter = new ScreenshotLimiter { Limits = () => Defaults with { Screenshots = 1, ScreenshotWait = TimeSpan.FromSeconds(10) } };
        var held = await limiter.TryAcquireAsync(Guid.NewGuid(), CancellationToken.None);
        using var cancel = new CancellationTokenSource(200);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => limiter.TryAcquireAsync(Guid.NewGuid(), cancel.Token));
        held!.Dispose();
        held.Dispose();
        Assert.Equal(0, limiter.Running);
        using var next = await limiter.TryAcquireAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.NotNull(next);
    }

    [UnixFact]
    public async Task ThreeUsersAtTheirClipLimitDoNotBlockAFourth()
    {
        using var clips = Service(Write(), Defaults);
        var stored = new List<StoredClip>();
        for (var user = 0; user < 3; user++)
        {
            var userId = Guid.NewGuid();
            for (var clip = 0; clip < Defaults.ClipsPerUser; clip++) stored.Add(await Create(clips, userId));
        }

        var fourth = await Create(clips, Guid.NewGuid());

        Assert.NotNull(clips.Find(fourth.Id, fourth.UserId));
        Assert.All(stored, clip => Assert.NotNull(clips.Find(clip.Id, clip.UserId)));
    }

    [UnixFact]
    public async Task UserAtTheirLimitReplacesTheirOldestDownload()
    {
        using var clips = Service(Write(), Defaults with { ClipsPerUser = 2 });
        var user = Guid.NewGuid();
        var first = await Create(clips, user);
        var second = await Create(clips, user);
        var third = await Create(clips, user);

        Assert.Null(clips.Find(first.Id, user));
        Assert.NotNull(clips.Find(second.Id, user));
        Assert.NotNull(clips.Find(third.Id, user));
        Assert.False(File.Exists(first.Path));
    }

    [UnixFact]
    public async Task FullDiskBudgetRemovesTheOldestClipOfWhoeverKeepsTheMost()
    {
        var reserve = ClipEncoder.MaxBytes(false, false, 2 * Second);
        // Room for the new render plus two stored clips, so one of three must go.
        using var clips = Service(Write(), Defaults with { ClipStorageBytes = reserve + 2L * ClipSize + 1024 });
        var heavy = Guid.NewGuid();
        var light = Guid.NewGuid();
        var heavyFirst = await Create(clips, heavy);
        var lightOnly = await Create(clips, light);
        var heavySecond = await Create(clips, heavy);
        Assert.Equal(ClipSize, heavySecond.Bytes);

        var newcomer = await Create(clips, Guid.NewGuid());

        Assert.Null(clips.Find(heavyFirst.Id, heavy));
        Assert.NotNull(clips.Find(heavySecond.Id, heavy));
        Assert.NotNull(clips.Find(lightOnly.Id, light));
        Assert.NotNull(clips.Find(newcomer.Id, newcomer.UserId));
    }

    [UnixFact]
    public async Task ExtraClipRenderIsRefusedUntilTheRunningOneFinishes()
    {
        using var clips = Service(Write("sleep 1\n"), Defaults with { ClipRenders = 1 });
        var running = Create(clips, Guid.NewGuid());
        await WaitFor(() => clips.ActiveRenders == 1);

        await Assert.ThrowsAsync<ClipBusyException>(() => Create(clips, Guid.NewGuid()));
        await running;
        Assert.Equal(0, clips.ActiveRenders);
        await Create(clips, Guid.NewGuid());
    }

    [UnixFact]
    public async Task FailedAndCancelledClipRendersFreeTheirSlot()
    {
        var ffmpeg = Write();
        var encoderPath = Script("ffmpeg-fail", "exit 1");
        var encoder = new Mock<IMediaEncoder>();
        encoder.SetupGet(e => e.EncoderPath).Returns(() => encoderPath);
        using var clips = Service(encoder.Object, Defaults with { ClipRenders = 1 });
        var user = Guid.NewGuid();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Create(clips, user));
        Assert.Equal(0, clips.ActiveRenders);

        encoderPath = Script("ffmpeg-stuck", "exec sleep 30");
        using var cancel = new CancellationTokenSource(300);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create(clips, user, cancel.Token));
        Assert.Equal(0, clips.ActiveRenders);

        encoderPath = ffmpeg;
        await Create(clips, user);
    }

    [UnixFact]
    public async Task PreviewsAndDownloadsUseTheirOwnLifetimes()
    {
        using var clips = Service(Write(), Defaults with { PreviewLifetime = TimeSpan.FromMinutes(5), ClipLifetime = TimeSpan.FromMinutes(45) });
        var before = DateTime.UtcNow;
        var preview = await Create(clips, Guid.NewGuid(), preview: true);
        var download = await Create(clips, Guid.NewGuid());

        Assert.InRange(preview.Expires - before, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5.5));
        Assert.InRange(download.Expires - before, TimeSpan.FromMinutes(45), TimeSpan.FromMinutes(45.5));
        Assert.Equal(2L * ClipSize, preview.Bytes);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }

    // Writes a fixed-size file to the output path, which FFmpeg receives last.
    private string Write(string before = "")
        => Script("ffmpeg-" + Guid.NewGuid().ToString("N"), before + $"for last; do :; done\nhead -c {ClipSize} /dev/zero > \"$last\"");

    private string Script(string name, string body)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private ClipService Service(string ffmpeg, CaptureLimits limits)
    {
        var encoder = new Mock<IMediaEncoder>();
        encoder.SetupGet(e => e.EncoderPath).Returns(ffmpeg);
        return Service(encoder.Object, limits);
    }

    private ClipService Service(IMediaEncoder encoder, CaptureLimits limits)
    {
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.CachePath).Returns(_root);
        var fonts = new SubtitleFonts(Mock.Of<IAttachmentExtractor>(), Mock.Of<IPathManager>(), encoder, NullLogger<SubtitleFonts>.Instance);
        return new ClipService(paths.Object, encoder, Mock.Of<ISubtitleEncoder>(), fonts, NullLogger<ClipService>.Instance) { Limits = () => limits };
    }

    private Task<StoredClip> Create(ClipService clips, Guid userId, CancellationToken token = default, bool preview = false)
    {
        var media = Path.Combine(_root, "video.mkv");
        if (!File.Exists(media)) File.WriteAllText(media, "video");
        var item = new Mock<Video> { CallBase = true };
        item.Object.Id = Guid.NewGuid();
        item.Object.Name = "Video";
        item.Object.Path = media;
        var source = new MediaSourceInfo { Id = "source", Path = media, MediaStreams = new[] { new MediaStream { Type = MediaStreamType.Video, Index = 0 } } };
        var request = new ClipRequest { ItemId = item.Object.Id, Preview = preview };
        return clips.CreateAsync(userId, item.Object, source, request, new ClipRange(0, 2 * Second), token);
    }
}
