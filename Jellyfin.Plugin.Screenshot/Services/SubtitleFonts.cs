using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Screenshot.Services;

/// <summary>
/// Makes fonts attached to a video available to libass when text subtitles are burned in.
/// Uses the same attachment cache as Jellyfin's transcoder, so fonts extracted by either
/// one are reused by the other.
/// </summary>
public class SubtitleFonts
{
    /// <summary>
    /// Upper bound for extracting attachments. Dumping attachments only reads the container
    /// header, so this is only reached by a stuck process; the capture then goes ahead with
    /// libass's default fonts rather than failing.
    /// </summary>
    private static readonly TimeSpan ExtractionTimeout = TimeSpan.FromSeconds(60);

    private readonly IAttachmentExtractor _attachmentExtractor;
    private readonly IPathManager _pathManager;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILogger<SubtitleFonts> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SubtitleFonts"/> class.
    /// </summary>
    public SubtitleFonts(
        IAttachmentExtractor attachmentExtractor,
        IPathManager pathManager,
        IMediaEncoder mediaEncoder,
        ILogger<SubtitleFonts> logger)
    {
        _attachmentExtractor = attachmentExtractor;
        _pathManager = pathManager;
        _mediaEncoder = mediaEncoder;
        _logger = logger;
    }

    /// <summary>
    /// Extracts the media source's attachments, when it has any, and returns the font folder
    /// escaped for the <c>subtitles</c> filter's <c>fontsdir</c> option. Returns null when
    /// there is nothing to pass, including when extraction fails: subtitles then render with
    /// default fonts, as they did before fonts were supported.
    /// </summary>
    internal async Task<string?> PrepareAsync(MediaSourceInfo source, MediaStream subtitle, CancellationToken cancellationToken)
    {
        if (!subtitle.IsTextSubtitleStream || !HasFonts(source)) return null;

        // Nullable from Jellyfin 12, when the media source ID is not a GUID.
        string? folder = _pathManager.GetAttachmentFolderPath(source.Id);
        if (string.IsNullOrEmpty(folder)) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ExtractionTimeout);
        try
        {
            await _attachmentExtractor.ExtractAllAttachments(source.Path, source, timeout.Token).ConfigureAwait(false);

            // Matroska subtitle files can carry their own fonts, as Jellyfin's transcoder allows for.
            if (subtitle.IsExternal && string.Equals(Path.GetExtension(subtitle.Path), ".mks", StringComparison.OrdinalIgnoreCase))
            {
                await _attachmentExtractor.ExtractAllAttachments(subtitle.Path, source, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Jellyfin 10.11 reports a cancelled extraction as a failure rather than a cancellation.
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogWarning(ex, "Could not extract fonts attached to media source {MediaSourceId}; subtitles will use default fonts", source.Id);
        }

        return Directory.Exists(folder) && Directory.EnumerateFiles(folder).Any()
            ? _mediaEncoder.EscapeSubtitleFilterPath(folder)
            : null;
    }

    // Jellyfin skips mjpeg attachments (cover art) when extracting; nothing else to do without fonts.
    private static bool HasFonts(MediaSourceInfo source)
        => source.MediaAttachments?.Any(a => !string.Equals(a.Codec, "mjpeg", StringComparison.OrdinalIgnoreCase)) == true;
}
