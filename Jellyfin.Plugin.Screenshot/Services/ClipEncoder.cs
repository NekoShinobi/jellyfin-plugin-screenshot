using System.Diagnostics;
using System.Globalization;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Jellyfin.Plugin.Screenshot.Model;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Screenshot.Services;

internal static class ClipEncoder
{
    // Produce browser-compatible SDR from PQ/HLG sources.
    internal const string HdrToSdr = "zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv";

    // Only transfers zscale can linearise; anything else (e.g. Dolby Vision profile 5) is left alone.
    internal static bool IsHdr(MediaStream video)
        => string.Equals(video.ColorTransfer, "smpte2084", StringComparison.OrdinalIgnoreCase)
           || string.Equals(video.ColorTransfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase);

    // Both paths must already be escaped with IMediaEncoder.EscapeSubtitleFilterPath.
    internal static string SubtitleFilter(string escapedSubtitle, string? escapedFontsDir)
        => escapedFontsDir is null
            ? $"subtitles=f='{escapedSubtitle}'"
            : $"subtitles=f='{escapedSubtitle}':fontsdir='{escapedFontsDir}'";

    // Both commands use -copyts so libass sees source times, and -start_at_zero so those
    // times count from the start of the file, which is how Jellyfin extracts subtitles.
    // Without it a file whose timestamps start late (common for .ts recordings) produces
    // short or empty clips and frames without subtitles.
    internal static readonly string[] SourceTimestamps = ["-copyts", "-start_at_zero"];

    // -start_at_zero rebases every input on its own start time, and a subtitle file starts
    // at its first event, which would pull every subtitle forward to the start of the video.
    // -itsoffset puts the events back where they were. startTime comes from ProbeStartAsync.
    internal static string[] SubtitleInput(string path, string? startTime)
        => startTime is null ? ["-i", path] : ["-itsoffset", startTime, "-i", path];

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    // Returns the start time FFmpeg will rebase the file on, or null when there is none.
    // A failed probe only risks mistimed bitmap subtitles, so it is logged rather than
    // failing the capture; only the caller's own cancellation is passed on.
    internal static async Task<string?> ProbeStartAsync(string? ffprobe, string path, ILogger logger, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(ffprobe))
        {
            logger.LogWarning("FFprobe is not configured; bitmap subtitles in files that don't start at zero may be mistimed");
            return null;
        }
        var info = new ProcessStartInfo(ffprobe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { "-v", "error", "-show_entries", "format=start_time", "-of", "default=noprint_wrappers=1:nokey=1", path })
            info.ArgumentList.Add(arg);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        using var process = new Process { StartInfo = info };
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            logger.LogWarning(ex, "Could not start FFprobe for {Path}; bitmap subtitles may be mistimed", path);
            return null;
        }
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = DrainAsync(process.StandardError);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogWarning("FFprobe timed out reading {Path}; bitmap subtitles may be mistimed", path);
            return null;
        }
        var output = (await stdout.ConfigureAwait(false)).Trim();
        var error = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            logger.LogWarning("FFprobe exited with code {Code} reading {Path}; bitmap subtitles may be mistimed: {Error}", process.ExitCode, path, error);
            return null;
        }
        // "N/A" when the file has no timestamps.
        return decimal.TryParse(output, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds != 0
            ? seconds.ToString("0.######", CultureInfo.InvariantCulture)
            : null;
    }

    // Jellyfin stream indices include external files; FFmpeg input indices do not.
    internal static int InputIndex(MediaSourceInfo source, MediaStream stream)
    {
        var index = 0;
        foreach (var candidate in source.MediaStreams)
        {
            if (candidate == stream) return index;
            if (string.Equals(candidate.Path, stream.Path, StringComparison.Ordinal)) index++;
        }
        throw new ArgumentException("The selected stream is unavailable.");
    }

    // Reuse the small, tone-mapped/subtitled preview; pad short inputs to eight tiles.
    internal static ProcessStartInfo BuildFilmstrip(string encoder, string input, string output, long durationTicks)
    {
        var duration = ((decimal)durationTicks / TimeSpan.TicksPerSecond).ToString("0.#######", CultureInfo.InvariantCulture);
        var info = new ProcessStartInfo(encoder)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        string[] args = ["-hide_banner", "-nostdin", "-loglevel", "error", "-threads", "2", "-filter_threads", "2",
            "-i", input, "-an", "-vf",
            $"setpts=PTS-STARTPTS,tpad=stop_mode=clone:stop_duration={duration},fps=8/{duration},scale=w='max(160,90*dar)':h='max(90,160/dar)',setsar=1,crop=160:90,tile=8x1:nb_frames=8",
            "-frames:v", "1", "-c:v", "mjpeg", "-threads", "2", "-q:v", "3", "-update", "1", "-y", output];
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    internal static ProcessStartInfo Build(
        string encoder, string input, string output, ClipRange range,
        int videoIndex, int? audioIndex, bool preview,
        string? escapedTextSubtitle, string? bitmapSubtitle, bool hdr, bool webmPreview = false, string? escapedFontsDir = null,
        string? bitmapSubtitleStart = null)
    {
        var webm = preview && webmPreview;
        var info = new ProcessStartInfo(encoder)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        void Add(params string[] args) { foreach (var arg in args) info.ArgumentList.Add(arg); }
        string Seconds(long ticks) => ((decimal)ticks / TimeSpan.TicksPerSecond).ToString("0.#######", CultureInfo.InvariantCulture);
        Add("-hide_banner", "-nostdin", "-loglevel", "error", "-threads", "2", "-filter_threads", "2", "-filter_complex_threads", "2");
        Add(SourceTimestamps);
        Add("-ss", Seconds(range.StartTicks), "-i", input);
        if (bitmapSubtitle is not null) Add(SubtitleInput(bitmapSubtitle, bitmapSubtitleStart));

        var filters = new List<string>();
        if (preview)
        {
            // Drop excess frames and shrink before expensive HDR/subtitle processing.
            // Unknown input frame rates fall back to 24; low-frame-rate sources stay low.
            filters.Add("fps=fps='if(gt(source_fps,0),min(source_fps,24),24)'");
            filters.Add("scale=w='min(960,iw)':h='min(540,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2");
        }
        if (hdr) filters.Add(HdrToSdr);
        if (escapedTextSubtitle is not null) filters.Add(SubtitleFilter(escapedTextSubtitle, escapedFontsDir));
        // Preserve source timestamps for subtitle rendering, then rebase both A/V streams
        // by the same offset so audio delay remains intact.
        filters.Add($"setpts=PTS-{Seconds(range.StartTicks)}/TB");
        if (!preview) filters.Add("scale=trunc(iw/2)*2:trunc(ih/2)*2");
        var video = $"0:{videoIndex}";
        if (bitmapSubtitle is not null)
        {
            Add("-filter_complex", $"[{video}][1:s:0]overlay=eof_action=pass:repeatlast=0,{string.Join(',', filters)}[clip]", "-map", "[clip]");
        }
        else Add("-map", video, "-vf", string.Join(',', filters));
        if (audioIndex.HasValue)
        {
            Add("-map", $"0:{audioIndex.Value}", "-af", $"asetpts=PTS-{Seconds(range.StartTicks)}/TB",
                "-c:a", webm ? "libopus" : "aac", "-b:a", webm ? "96k" : "192k", "-ac", "2");
        }
        else Add("-an");
        if (preview) Add("-g", "24");
        Add("-t", Seconds(range.DurationTicks), "-threads", "2");
        if (webm)
        {
            // CEF builds without H.264/AAC can decode VP8/Opus in HTML video.
            Add("-c:v", "libvpx", "-deadline", "realtime", "-cpu-used", "8", "-lag-in-frames", "0",
                "-b:v", "1500k", "-crf", "10", "-maxrate", "2M", "-bufsize", "4M");
        }
        else
        {
            Add("-c:v", "libx264", "-preset", preview ? "ultrafast" : "veryfast",
                "-crf", preview ? "27" : "20", "-maxrate", preview ? "2M" : "20M", "-bufsize", preview ? "4M" : "40M",
                "-movflags", "+faststart");
        }
        Add("-pix_fmt", "yuv420p", "-sn", "-map_metadata", "-1", "-map_chapters", "-1", "-y", output);
        return info;
    }

    /// <summary>
    /// Upper bound on the size of a clip or preview from <see cref="Build"/>: the peak video and
    /// audio bit rates for the whole duration, one rate-control buffer of overshoot, and room for
    /// the filmstrip and container. Keep in step with the encoder settings above.
    /// </summary>
    internal static long MaxBytes(bool preview, bool webmPreview, long durationTicks)
    {
        var webm = preview && webmPreview;
        long videoBits = preview ? 2_000_000 : 20_000_000;
        long bufferBits = preview ? 4_000_000 : 40_000_000;
        long audioBits = webm ? 96_000 : 192_000;
        var seconds = (double)durationTicks / TimeSpan.TicksPerSecond;
        return (long)((videoBits + audioBits) / 8 * seconds) + bufferBits / 8 + 512 * 1024;
    }

    internal static async Task RunAsync(ProcessStartInfo info, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = info };
        cancellationToken.ThrowIfCancellationRequested();
        process.Start();
        // Drain stderr while encoding; retain only a bounded tail for diagnostics.
        var stderr = DrainAsync(process.StandardError);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
            throw;
        }
        var error = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0) throw new InvalidOperationException($"FFmpeg exited with code {process.ExitCode}: {error}");
    }

    private static async Task<string> DrainAsync(StreamReader reader)
    {
        var tail = string.Empty;
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            tail += new string(buffer, 0, count);
            if (tail.Length > 8192) tail = tail[^8192..];
        }
        return tail;
    }
}
