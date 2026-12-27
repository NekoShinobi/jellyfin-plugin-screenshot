using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Screenshot.Controllers;
using Jellyfin.Plugin.Screenshot.Model;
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

/// <summary>Files whose timestamps don't start at zero, such as .ts recordings.</summary>
public sealed class StartTimeTests : IDisposable
{
    private const long Second = TimeSpan.TicksPerSecond;

    // A white box from 5 s to 7 s, drawn without fonts so the test doesn't depend on them.
    private const string Ass = """
        [Script Info]
        ScriptType: v4.00+
        PlayResX: 320
        PlayResY: 240

        [V4+ Styles]
        Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
        Style: Default,Arial,20,&H00FFFFFF,&H00FFFFFF,&H00FFFFFF,&H00000000,0,0,0,0,100,100,0,0,1,0,0,7,0,0,0,1

        [Events]
        Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
        Dialogue: 0,0:00:05.00,0:00:07.00,Default,,0,0,0,,{\pos(60,90)\p1}m 0 0 l 200 0 200 60 0 60{\p0}
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "start-time-test-" + Guid.NewGuid());

    public StartTimeTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void BothCommandsCountTimestampsFromTheStartOfTheFile()
    {
        var clip = ClipEncoder.Build("ffmpeg", "in.ts", "out.mp4", new ClipRange(4 * Second, 8 * Second), 0, 1, false, null, "sub.sup", false, bitmapSubtitleStart: "5");
        var args = clip.ArgumentList.ToList();
        Assert.Equal(args.IndexOf("-copyts") + 1, args.IndexOf("-start_at_zero"));
        Assert.Equal(["-itsoffset", "5", "-i", "sub.sup"], args.Skip(args.IndexOf("sub.sup") - 3).Take(4));
        Assert.Equal(["-i", "sub.sup"], ClipEncoder.SubtitleInput("sub.sup", null));
    }

    [Fact]
    public async Task AFailedProbeLeavesTheSubtitleTimesAlone()
    {
        Assert.Null(await ClipEncoder.ProbeStartAsync(null, "sub.sup", NullLogger.Instance, CancellationToken.None));
        Assert.Null(await ClipEncoder.ProbeStartAsync(Path.Combine(_root, "missing-ffprobe"), "sub.sup", NullLogger.Instance, CancellationToken.None));
    }

    [FfmpegFact]
    public async Task ClipsKeepTheirLengthAndSubtitlesWhenTimestampsStartLate()
    {
        var (ffmpeg, ffprobe) = Tools();
        var (ass, sup) = await Subtitles();
        foreach (var source in await Sources(ffmpeg))
        {
            foreach (var bitmap in new[] { false, true })
            {
                var label = $"{Path.GetFileName(source)}, {(bitmap ? "bitmap" : "text")} subtitles";
                var output = Path.Combine(_root, Guid.NewGuid() + ".mp4");
                var start = bitmap ? await ClipEncoder.ProbeStartAsync(ffprobe, sup, NullLogger.Instance, CancellationToken.None) : null;
                await ClipEncoder.RunAsync(ClipEncoder.Build(ffmpeg, source, output, new ClipRange(4 * Second, 8 * Second), 0, 1, false,
                    bitmap ? null : ass, bitmap ? sup : null, false, bitmapSubtitleStart: start), CancellationToken.None);

                var probe = JsonDocument.Parse(await Run(ffprobe, "-v", "error", "-show_streams", "-show_format", "-of", "json", output)).RootElement;
                var duration = double.Parse(probe.GetProperty("format").GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);
                Assert.True(duration is > 3.9 and < 4.15, $"{label}: clip lasts {duration} s");
                Assert.Contains(probe.GetProperty("streams").EnumerateArray(), s => s.GetProperty("codec_type").GetString() == "audio");

                // The subtitle is on screen from 5 s to 7 s of the source, so 1 s to 3 s of the clip.
                var luma = await Luma(ffmpeg, output);
                Assert.True(luma[12] < 16.5, $"{label}: subtitle shown early, luma at 0.5 s = {luma[12]}");
                Assert.True(luma[50] > 20, $"{label}: subtitle missing, luma at 2 s = {luma[50]}");
                Assert.True(luma[87] < 16.5, $"{label}: subtitle shown late, luma at 3.5 s = {luma[87]}");
            }
        }
    }

    [FfmpegFact]
    public async Task ScreenshotsShowTheSubtitleOnScreenWhenTimestampsStartLate()
    {
        var (ffmpeg, ffprobe) = Tools();
        var (ass, sup) = await Subtitles();
        foreach (var source in await Sources(ffmpeg))
        {
            var controller = Controller(ffmpeg, ffprobe, source, ass, sup, out var itemId);
            foreach (var (subtitle, kind) in new int?[] { null, 2, 3 }.Select(i => (i, i switch { 2 => "text", 3 => "bitmap", _ => "no" })))
            {
                var label = $"{Path.GetFileName(source)}, {kind} subtitles";
                async Task<double> Capture(double seconds)
                {
                    var result = Assert.IsType<FileContentResult>(
                        await controller.CaptureScreenshot(itemId, (long)(seconds * Second), "source", subtitle, CancellationToken.None));
                    var jpeg = Path.Combine(_root, Guid.NewGuid() + ".jpg");
                    await File.WriteAllBytesAsync(jpeg, result.FileContents);
                    return (await Luma(ffmpeg, jpeg)).Single();
                }

                var during = await Capture(6);
                var after = await Capture(8);
                if (subtitle is null) Assert.True(during < 17, $"{label}: luma at 6 s = {during}");
                else Assert.True(during > 20, $"{label}: subtitle missing, luma at 6 s = {during}");
                Assert.True(after < 17, $"{label}: subtitle shown late, luma at 8 s = {after}");
            }
        }
    }

    private ScreenshotController Controller(string ffmpeg, string ffprobe, string path, string ass, string sup, out Guid itemId)
    {
        var user = new User("owner", "auth", "reset");
        user.Permissions.Add(new Permission(PermissionKind.EnableMediaPlayback, true));
        user.Permissions.Add(new Permission(PermissionKind.EnableContentDownloading, true));
        var item = new Mock<Video> { CallBase = true };
        item.Object.Id = itemId = Guid.NewGuid(); item.Object.Name = "Recording"; item.Object.Path = path;
        item.Setup(v => v.IsVisibleStandalone(user)).Returns(true);
        item.Setup(v => v.IsAuthorizedToDownload(user)).Returns(true);
        var source = new MediaSourceInfo
        {
            Id = "source",
            Path = path,
            MediaStreams = new[]
            {
                new MediaStream { Type = MediaStreamType.Video, Index = 0 },
                new MediaStream { Type = MediaStreamType.Audio, Index = 1 },
                new MediaStream { Type = MediaStreamType.Subtitle, Index = 2, Codec = "ass" },
                new MediaStream { Type = MediaStreamType.Subtitle, Index = 3, Codec = "hdmv_pgs_subtitle" }
            },
            MediaAttachments = Array.Empty<MediaAttachment>()
        };
        var library = new Mock<ILibraryManager>(); library.Setup(l => l.GetItemById<Video>(item.Object.Id)).Returns(item.Object);
        var users = new Mock<IUserManager>(); users.Setup(u => u.GetUserById(user.Id)).Returns(user);
        var sources = new Mock<IMediaSourceManager>(); sources.Setup(m => m.GetStaticMediaSources(item.Object, false, user)).Returns(new[] { source });
        var encoder = new Mock<IMediaEncoder>();
        encoder.SetupGet(e => e.EncoderPath).Returns(ffmpeg);
        encoder.SetupGet(e => e.ProbePath).Returns(ffprobe);
        encoder.Setup(e => e.EscapeSubtitleFilterPath(It.IsAny<string>())).Returns<string>(p => p.Replace(":", "\\:", StringComparison.Ordinal));
        // Jellyfin extracts embedded subtitles with times counted from the start of the file.
        var subtitles = new Mock<ISubtitleEncoder>();
        subtitles.Setup(s => s.GetSubtitles(item.Object, source.Id, 2, "ass", 0, 0, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => File.OpenRead(ass));
        subtitles.Setup(s => s.GetSubtitleFilePath(It.Is<MediaStream>(m => m.Index == 3), source, It.IsAny<CancellationToken>()))
            .ReturnsAsync(sup);
        var fonts = new SubtitleFonts(Mock.Of<IAttachmentExtractor>(), Mock.Of<IPathManager>(), encoder.Object, NullLogger<SubtitleFonts>.Instance);
        return new ScreenshotController(library.Object, users.Object, sources.Object, encoder.Object, subtitles.Object, fonts, new ScreenshotLimiter(), NullLogger<ScreenshotController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("Jellyfin-UserId", user.Id.ToString()) }, "test")) } }
        };
    }

    private static (string Ffmpeg, string Ffprobe) Tools()
        => (Environment.GetEnvironmentVariable("SCREENSHOT_FFMPEG")!, Environment.GetEnvironmentVariable("SCREENSHOT_FFPROBE")!);

    // A normal file, the same with timestamps starting at 1,000 s, and a .ts recording that
    // starts at 1,000 s plus the muxer's own delay.
    private async Task<string[]> Sources(string ffmpeg)
    {
        string[] Encode(string output, params string[] extra) =>
        [
            "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=black:size=320x240:rate=25:duration=12",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=12", "-c:v", "libx264", "-preset", "ultrafast", "-g", "25",
            "-threads", "2", "-c:a", "aac", .. extra, "-y", output
        ];
        var normal = Path.Combine(_root, "normal.mkv");
        var late = Path.Combine(_root, "late start.mkv");
        var recording = Path.Combine(_root, "recording.ts");
        await Run(ffmpeg, Encode(normal));
        await Run(ffmpeg, Encode(late, "-output_ts_offset", "1000"));
        await Run(ffmpeg, Encode(recording, "-output_ts_offset", "1000"));
        return [normal, late, recording];
    }

    // The same event as text and as a PGS bitmap, timed from the start of the file.
    private async Task<(string Ass, string Sup)> Subtitles()
    {
        var ass = Path.Combine(_root, "subtitle.ass");
        var sup = Path.Combine(_root, "subtitle.sup");
        await File.WriteAllTextAsync(ass, Ass);
        await File.WriteAllBytesAsync(sup, Pgs(5, 7));
        return (ass, sup);
    }

    // A minimal PGS stream: an opaque white 200x60 box at (60, 90) on a 320x240 canvas.
    // A .sup file's start time is its first event, which is what -start_at_zero would remove.
    private static byte[] Pgs(double start, double end)
    {
        const int Width = 200, Height = 60, X = 60, Y = 90;
        var output = new MemoryStream();
        void Segment(double seconds, byte type, params byte[][] parts)
        {
            var body = parts.SelectMany(p => p).ToArray();
            var header = new byte[13];
            header[0] = (byte)'P'; header[1] = (byte)'G';
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(2), (uint)Math.Round(seconds * 90000));
            header[10] = type;
            BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(11), (ushort)body.Length);
            output.Write(header);
            output.Write(body);
        }
        static byte[] U16(int value) => [(byte)(value >> 8), (byte)value];
        byte[] window = [1, 0, .. U16(X), .. U16(Y), .. U16(Width), .. U16(Height)];
        // One run of palette entry 1 per line, then end of line.
        var line = new byte[] { 0, (byte)(0xC0 | (Width >> 8)), (byte)Width, 1, 0, 0 };
        var rle = Enumerable.Repeat(line, Height).SelectMany(l => l).ToArray();
        var length = rle.Length + 4;

        Segment(start, 0x16, U16(320), U16(240), [0x10], U16(0), [0x80, 0, 0, 1], U16(0), [0, 0], U16(X), U16(Y));
        Segment(start, 0x17, window);
        Segment(start, 0x14, [0, 0, 1, 235, 128, 128, 255]);
        Segment(start, 0x15, U16(0), [0, 0xC0, (byte)(length >> 16), (byte)(length >> 8), (byte)length], U16(Width), U16(Height), rle);
        Segment(start, 0x80);
        Segment(end, 0x16, U16(320), U16(240), [0x10], U16(1), [0, 0, 0, 0]);
        Segment(end, 0x17, window);
        Segment(end, 0x80);
        return output.ToArray();
    }

    // Average luma of every frame.
    private static async Task<double[]> Luma(string ffmpeg, string path)
    {
        var stats = await Run(ffmpeg, "-hide_banner", "-loglevel", "error", "-i", path, "-vf", "signalstats,metadata=mode=print:key=lavfi.signalstats.YAVG:file=-", "-f", "null", "-");
        return Regex.Matches(stats, @"lavfi.signalstats.YAVG=([0-9.]+)").Select(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
    }

    private static async Task<string> Run(string program, params string[] args)
    {
        var info = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await stderr);
        return await stdout;
    }
}
