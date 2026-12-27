using System.Diagnostics;
using System.Security.Claims;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Screenshot.Controllers;
using Jellyfin.Plugin.Screenshot.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Screenshot.Tests;

/// <summary>
/// The FFmpeg time limit and screenshot slots cover the FFmpeg run only. These use a shell
/// script in place of FFmpeg.
/// </summary>
public sealed class TimeoutTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);
    private readonly string _root = Directory.CreateTempSubdirectory("screenshot-timeout-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [UnixFact]
    public async Task SlowSubtitlePreparationDoesNotUseUpFfmpegTime()
    {
        // Takes a moment, like a real seek, then writes a placeholder image to the output
        // path, which FFmpeg receives last. Exiting at once would hide an expired limit.
        var ffmpeg = Script("ffmpeg-ok", "sleep 0.3\nfor last; do :; done\nprintf jpeg > \"$last\"");
        var subtitle = Path.Combine(_root, "subtitle.sup");
        await File.WriteAllTextAsync(subtitle, "sup");
        var (controller, item, source) = Setup(ffmpeg, async () =>
        {
            await Task.Delay(Limit * 2);
            return subtitle;
        });

        var result = await controller.CaptureScreenshot(item.Id, 0, source.Id, 1, CancellationToken.None);

        var file = Assert.IsType<FileContentResult>(result);
        Assert.Equal("jpeg"u8.ToArray(), file.FileContents);
    }

    [UnixFact]
    public async Task StuckFfmpegIsStoppedAtTheLimit()
    {
        var ffmpeg = Script("ffmpeg-stuck", "exec sleep 30");
        var (controller, item, source) = Setup(ffmpeg, () => Task.FromResult(string.Empty));

        var timer = Stopwatch.StartNew();
        var result = await controller.CaptureScreenshot(item.Id, 0, source.Id, null, CancellationToken.None);

        Assert.Equal(504, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.InRange(timer.Elapsed, Limit, TimeSpan.FromSeconds(15));
    }

    [UnixFact]
    public async Task ScreenshotIsRefusedWithAClearErrorWhenEverySlotIsBusy()
    {
        var limiter = new ScreenshotLimiter { Limits = () => Jellyfin.Plugin.Screenshot.Configuration.CaptureLimits.From(null) with { Screenshots = 1, ScreenshotWait = TimeSpan.Zero } };
        using var held = await limiter.TryAcquireAsync(Guid.NewGuid(), CancellationToken.None);
        var ffmpeg = Script("ffmpeg-unused", "exit 1");
        var (controller, item, source) = Setup(ffmpeg, () => Task.FromResult(string.Empty), limiter);

        var result = Assert.IsType<ObjectResult>(await controller.CaptureScreenshot(item.Id, 0, source.Id, null, CancellationToken.None));

        Assert.Equal(429, result.StatusCode);
        Assert.Contains("busy", (string)result.Value!, StringComparison.Ordinal);
        Assert.Equal("5", controller.Response.Headers.RetryAfter.ToString());
    }

    [UnixFact]
    public async Task FailedTimedOutAndCancelledScreenshotsFreeTheirSlot()
    {
        var limiter = new ScreenshotLimiter();
        var failing = Setup(Script("ffmpeg-fail", "exit 1"), () => Task.FromResult(string.Empty), limiter);
        Assert.Equal(500, Assert.IsType<ObjectResult>(await failing.Controller.CaptureScreenshot(failing.Item.Id, 0, failing.Source.Id, null, CancellationToken.None)).StatusCode);
        Assert.Equal(0, limiter.Running);

        var stuck = Setup(Script("ffmpeg-stuck", "exec sleep 30"), () => Task.FromResult(string.Empty), limiter);
        Assert.Equal(504, Assert.IsType<ObjectResult>(await stuck.Controller.CaptureScreenshot(stuck.Item.Id, 0, stuck.Source.Id, null, CancellationToken.None)).StatusCode);
        Assert.Equal(0, limiter.Running);

        using var disconnect = new CancellationTokenSource(300);
        var cancelled = Assert.IsType<StatusCodeResult>(await stuck.Controller.CaptureScreenshot(stuck.Item.Id, 0, stuck.Source.Id, null, disconnect.Token));
        Assert.Equal(499, cancelled.StatusCode);
        Assert.Equal(0, limiter.Running);
    }

    private string Script(string name, string body)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private (ScreenshotController Controller, Video Item, MediaSourceInfo Source) Setup(string ffmpeg, Func<Task<string>> subtitlePath, ScreenshotLimiter? limiter = null)
    {
        var media = Path.Combine(_root, "video.mkv");
        File.WriteAllText(media, "video");
        var user = new User("viewer", "auth", "reset");
        user.Permissions.Add(new Permission(PermissionKind.EnableMediaPlayback, true));
        user.Permissions.Add(new Permission(PermissionKind.EnableContentDownloading, true));
        var item = new Mock<Video> { CallBase = true };
        item.Object.Id = Guid.NewGuid(); item.Object.Name = "Video"; item.Object.Path = media;
        item.Setup(v => v.IsVisibleStandalone(user)).Returns(true);
        item.Setup(v => v.IsAuthorizedToDownload(user)).Returns(true);
        var source = new MediaSourceInfo
        {
            Id = "source",
            Path = media,
            MediaStreams = new[]
            {
                new MediaStream { Type = MediaStreamType.Video, Index = 0 },
                new MediaStream { Type = MediaStreamType.Subtitle, Index = 1, Codec = "PGSSUB" }
            }
        };
        var library = new Mock<ILibraryManager>(); library.Setup(l => l.GetItemById<Video>(item.Object.Id)).Returns(item.Object);
        var users = new Mock<IUserManager>(); users.Setup(u => u.GetUserById(user.Id)).Returns(user);
        var sources = new Mock<IMediaSourceManager>(); sources.Setup(m => m.GetStaticMediaSources(item.Object, false, user)).Returns(new[] { source });
        var encoder = new Mock<IMediaEncoder>(); encoder.SetupGet(e => e.EncoderPath).Returns(ffmpeg);
        var subtitles = new Mock<ISubtitleEncoder>();
        subtitles.Setup(s => s.GetSubtitleFilePath(It.IsAny<MediaStream>(), source, It.IsAny<CancellationToken>()))
            .Returns(subtitlePath);
        var fonts = new SubtitleFonts(Mock.Of<IAttachmentExtractor>(), Mock.Of<IPathManager>(), encoder.Object, NullLogger<SubtitleFonts>.Instance);
        var controller = new ScreenshotController(library.Object, users.Object, sources.Object, encoder.Object, subtitles.Object, fonts, limiter ?? new ScreenshotLimiter(), NullLogger<ScreenshotController>.Instance)
        {
            FfmpegTimeout = Limit,
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("Jellyfin-UserId", user.Id.ToString()) }, "test"))
                }
            }
        };
        return (controller, item.Object, source);
    }
}

internal sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows()) Skip = "Uses a shell script in place of FFmpeg.";
    }
}
