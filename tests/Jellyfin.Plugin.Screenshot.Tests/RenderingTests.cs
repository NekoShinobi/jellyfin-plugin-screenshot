using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;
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

/// <summary>HDR tone mapping and embedded subtitle fonts.</summary>
public sealed class RenderingTests
{
    private const string Ass = """
        [Script Info]
        ScriptType: v4.00+
        PlayResX: 640
        PlayResY: 360

        [V4+ Styles]
        Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
        Style: Default,DejaVu Sans,64,&H00FFFFFF,&H00FFFFFF,&H00000000,&H00000000,-1,0,0,0,100,100,0,0,1,2,0,5,10,10,10,1

        [Events]
        Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
        Dialogue: 0,0:00:00.00,0:00:05.00,Default,,0,0,0,,EMBEDDED
        """;

    [Theory]
    [InlineData("smpte2084", true)]
    [InlineData("arib-std-b67", true)]
    [InlineData("SMPTE2084", true)]
    [InlineData("bt709", false)]
    [InlineData(null, false)]
    public void HdrIsDetectedFromTheTransferCharacteristics(string? transfer, bool expected)
        => Assert.Equal(expected, ClipEncoder.IsHdr(new MediaStream { Type = MediaStreamType.Video, ColorTransfer = transfer }));

    [Fact]
    public void SubtitleFilterOnlyAddsFontsDirWhenFontsExist()
    {
        Assert.Equal("subtitles=f='/a.ass'", ClipEncoder.SubtitleFilter("/a.ass", null));
        Assert.Equal("subtitles=f='/a.ass':fontsdir='/fonts'", ClipEncoder.SubtitleFilter("/a.ass", "/fonts"));
    }

    [Fact]
    public async Task FontsAreOnlyExtractedForTextSubtitlesOnSourcesWithAttachments()
    {
        var extractor = new Mock<IAttachmentExtractor>(MockBehavior.Strict);
        var fonts = Fonts(extractor.Object, Path.GetTempPath());
        var text = new MediaStream { Type = MediaStreamType.Subtitle, Codec = "ass", Index = 1 };
        var bitmap = new MediaStream { Type = MediaStreamType.Subtitle, Codec = "hdmv_pgs_subtitle", Index = 1 };

        Assert.Null(await fonts.PrepareAsync(new MediaSourceInfo { Id = "a", Path = "/v.mkv" }, text, CancellationToken.None));
        Assert.Null(await fonts.PrepareAsync(Source("/v.mkv", "mjpeg"), text, CancellationToken.None));
        Assert.Null(await fonts.PrepareAsync(Source("/v.mkv", "ttf"), bitmap, CancellationToken.None));
        extractor.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExtractedFontsAreReturnedAndFailuresFallBackToDefaultFonts()
    {
        var folder = Path.Combine(Path.GetTempPath(), "fonts-" + Guid.NewGuid());
        var text = new MediaStream { Type = MediaStreamType.Subtitle, Codec = "ass", Index = 1 };
        var source = Source("/v.mkv", "ttf");
        try
        {
            var extractor = new Mock<IAttachmentExtractor>();
            extractor.Setup(e => e.ExtractAllAttachments("/v.mkv", source, It.IsAny<CancellationToken>()))
                .Returns(() => { Directory.CreateDirectory(folder); File.WriteAllText(Path.Combine(folder, "font.ttf"), "x"); return Task.CompletedTask; });
            Assert.Equal(Escape(folder), await Fonts(extractor.Object, folder).PrepareAsync(source, text, CancellationToken.None));

            // A failed extraction must not fail the capture, but a disconnect still cancels it.
            Directory.Delete(folder, true);
            var failing = new Mock<IAttachmentExtractor>();
            failing.Setup(e => e.ExtractAllAttachments(It.IsAny<string>(), It.IsAny<MediaSourceInfo>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("ffmpeg attachment extraction failed"));
            Assert.Null(await Fonts(failing.Object, folder).PrepareAsync(source, text, CancellationToken.None));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Fonts(failing.Object, folder).PrepareAsync(source, text, cancelled.Token));

            // Matroska subtitle files are searched for fonts too.
            var mks = new MediaStream { Type = MediaStreamType.Subtitle, Codec = "ass", Index = 2, IsExternal = true, Path = "/v.en.mks" };
            await Fonts(extractor.Object, folder).PrepareAsync(source, mks, CancellationToken.None);
            extractor.Verify(e => e.ExtractAllAttachments("/v.en.mks", source, It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [FfmpegFact]
    public async Task SubtitleFilterLoadsFontsFromFontsDir()
    {
        var ffmpeg = Environment.GetEnvironmentVariable("SCREENSHOT_FFMPEG")!;
        var font = SystemFont();
        if (font is null) return;
        var root = Path.Combine(Path.GetTempPath(), "fonts dir's test " + Guid.NewGuid());
        var fontsDir = Path.Combine(root, "attachments: font's");
        Directory.CreateDirectory(fontsDir);
        try
        {
            File.Copy(font, Path.Combine(fontsDir, "attached.ttf"));
            var ass = Path.Combine(root, "subtitle.ass");
            await File.WriteAllTextAsync(ass, Ass);
            var filter = ClipEncoder.SubtitleFilter(Escape(ass), Escape(fontsDir));
            var log = await Run(ffmpeg, "-hide_banner", "-loglevel", "info", "-f", "lavfi", "-i", "color=black:size=640x360:duration=1", "-vf", filter, "-frames:v", "1", "-f", "null", "-");
            // libass reports fonts loaded from fontsdir by name only, and system fonts by path;
            // a font it loaded itself takes precedence over a system font of the same family.
            var selected = Regex.Match(log, @"fontselect: \(DejaVu Sans, 700, 0\) -> ([^,]+),");
            Assert.True(selected.Success, log);
            Assert.False(selected.Groups[1].Value.StartsWith('/'), $"Expected the attached font, got {selected.Groups[1].Value}");
        }
        finally { Directory.Delete(root, true); }
    }

    [FfmpegFact]
    public async Task ScreenshotsToneMapHdrAndBurnInSubtitlesWithAttachedFonts()
    {
        var ffmpeg = Environment.GetEnvironmentVariable("SCREENSHOT_FFMPEG")!;
        var root = Path.Combine(Path.GetTempPath(), "screenshot-render-" + Guid.NewGuid());
        var fontsDir = Path.Combine(root, "attachments");
        Directory.CreateDirectory(root);
        try
        {
            // The same colour bars as SDR and as a correctly converted 10-bit PQ/BT.2020 file.
            var sdr = Path.Combine(root, "sdr.mkv");
            var hdr = Path.Combine(root, "hdr.mkv");
            await Run(ffmpeg, "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=25:duration=3", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-y", sdr);
            await Run(ffmpeg, "-hide_banner", "-loglevel", "error", "-i", sdr, "-vf",
                "setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709:range=tv,zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt2020:t=smpte2084:m=bt2020nc:r=tv:npl=100,format=yuv420p10le",
                "-c:v", "libx264", "-preset", "ultrafast", "-color_primaries", "bt2020", "-color_trc", "smpte2084", "-colorspace", "bt2020nc", "-y", hdr);

            var user = new User("owner", "auth", "reset");
            user.Permissions.Add(new Permission(PermissionKind.EnableMediaPlayback, true));
            user.Permissions.Add(new Permission(PermissionKind.EnableContentDownloading, true));
            var item = new Mock<Video> { CallBase = true };
            item.Object.Id = Guid.NewGuid(); item.Object.Name = "HDR"; item.Object.Path = hdr;
            item.Setup(v => v.IsVisibleStandalone(user)).Returns(true);
            item.Setup(v => v.IsAuthorizedToDownload(user)).Returns(true);
            var video = new MediaStream { Type = MediaStreamType.Video, Index = 0, ColorTransfer = "smpte2084" };
            var source = new MediaSourceInfo
            {
                Id = "source",
                Path = hdr,
                MediaStreams = new[] { video, new MediaStream { Type = MediaStreamType.Subtitle, Index = 1, Codec = "ass" } },
                MediaAttachments = new[] { new MediaAttachment { Index = 2, Codec = "ttf", FileName = "attached.ttf" } }
            };
            var library = new Mock<ILibraryManager>(); library.Setup(l => l.GetItemById<Video>(item.Object.Id)).Returns(item.Object);
            var users = new Mock<IUserManager>(); users.Setup(u => u.GetUserById(user.Id)).Returns(user);
            var sources = new Mock<IMediaSourceManager>(); sources.Setup(m => m.GetStaticMediaSources(item.Object, false, user)).Returns(new[] { source });
            var encoder = new Mock<IMediaEncoder>();
            encoder.SetupGet(e => e.EncoderPath).Returns(ffmpeg);
            encoder.Setup(e => e.EscapeSubtitleFilterPath(It.IsAny<string>())).Returns<string>(Escape);
            var subtitles = new Mock<ISubtitleEncoder>();
            subtitles.Setup(s => s.GetSubtitles(item.Object, source.Id, 1, "ass", 0, 0, true, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Ass)));
            var extractor = new Mock<IAttachmentExtractor>();
            var font = SystemFont();
            extractor.Setup(e => e.ExtractAllAttachments(hdr, source, It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    Directory.CreateDirectory(fontsDir);
                    if (font is not null) File.Copy(font, Path.Combine(fontsDir, "attached.ttf"), true);
                    return Task.CompletedTask;
                });
            var controller = new ScreenshotController(library.Object, users.Object, sources.Object, encoder.Object, subtitles.Object,
                Fonts(extractor.Object, fontsDir, encoder.Object), new ScreenshotLimiter(), NullLogger<ScreenshotController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("Jellyfin-UserId", user.Id.ToString()) }, "test")) } }
            };

            async Task<double> Saturation(int? subtitle)
            {
                var result = Assert.IsType<FileContentResult>(await controller.CaptureScreenshot(item.Object.Id, Second, source.Id, subtitle, CancellationToken.None));
                var jpeg = Path.Combine(root, Guid.NewGuid() + ".jpg");
                await File.WriteAllBytesAsync(jpeg, result.FileContents);
                return await Stat(ffmpeg, jpeg, "SATAVG");
            }

            var original = await Stat(ffmpeg, await Frame(ffmpeg, sdr, root), "SATAVG");
            var untouched = await Stat(ffmpeg, await Frame(ffmpeg, hdr, root), "SATAVG");
            var toneMapped = await Saturation(null);
            var captioned = await Saturation(1);

            // PQ values shown as SDR come out grey; tone mapping restores most of the colour.
            Assert.True(untouched < original / 3, $"untouched={untouched} original={original}");
            Assert.True(toneMapped > untouched * 2, $"toneMapped={toneMapped} untouched={untouched}");
            Assert.InRange(captioned, toneMapped * 0.8, toneMapped * 1.1);
            extractor.Verify(e => e.ExtractAllAttachments(hdr, source, It.IsAny<CancellationToken>()), Times.Once);
        }
        finally { Directory.Delete(root, true); }
    }

    private const long Second = TimeSpan.TicksPerSecond;

    private static SubtitleFonts Fonts(IAttachmentExtractor extractor, string folder, IMediaEncoder? encoder = null)
    {
        var paths = new Mock<IPathManager>();
        paths.Setup(p => p.GetAttachmentFolderPath(It.IsAny<string>())).Returns(folder);
        if (encoder is null)
        {
            var escaping = new Mock<IMediaEncoder>();
            escaping.Setup(e => e.EscapeSubtitleFilterPath(It.IsAny<string>())).Returns<string>(Escape);
            encoder = escaping.Object;
        }

        return new SubtitleFonts(extractor, paths.Object, encoder, NullLogger<SubtitleFonts>.Instance);
    }

    private static MediaSourceInfo Source(string path, string attachmentCodec) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Path = path,
        MediaAttachments = new[] { new MediaAttachment { Index = 3, Codec = attachmentCodec, FileName = "attachment" } }
    };

    // Same escaping as Jellyfin's MediaEncoder.EscapeSubtitleFilterPath.
    private static string Escape(string path)
        => path.Replace('\\', '/').Replace(":", "\\:", StringComparison.Ordinal).Replace("'", @"'\\\''", StringComparison.Ordinal);

    private static string? SystemFont()
        => Directory.Exists("/usr/share/fonts")
            ? Directory.EnumerateFiles("/usr/share/fonts", "DejaVuSans-Bold.ttf", SearchOption.AllDirectories).FirstOrDefault()
            : null;

    private static async Task<string> Frame(string ffmpeg, string input, string root)
    {
        var jpeg = Path.Combine(root, Guid.NewGuid() + ".jpg");
        await Run(ffmpeg, "-hide_banner", "-loglevel", "error", "-ss", "1", "-i", input, "-frames:v", "1", "-q:v", "2", "-update", "1", "-y", jpeg);
        return jpeg;
    }

    private static async Task<double> Stat(string ffmpeg, string image, string key)
    {
        var output = await Run(ffmpeg, "-hide_banner", "-loglevel", "error", "-i", image, "-vf", $"signalstats,metadata=mode=print:key=lavfi.signalstats.{key}:file=-", "-f", "null", "-");
        return double.Parse(Regex.Match(output, $@"lavfi.signalstats.{key}=([0-9.]+)").Groups[1].Value, CultureInfo.InvariantCulture);
    }

    // Returns stdout and stderr together; libass reports font selection on stderr.
    private static async Task<string> Run(string program, params string[] args)
    {
        var info = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await stderr);
        return await stdout + await stderr;
    }
}
