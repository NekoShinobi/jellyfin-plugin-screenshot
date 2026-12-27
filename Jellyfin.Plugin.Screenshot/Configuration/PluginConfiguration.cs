using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Screenshot.Configuration;

/// <summary>
/// Plugin configuration: limits that keep screenshot and clip rendering from overloading the server.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets how many screenshot FFmpeg runs may happen at once across the server.</summary>
    public int MaxConcurrentScreenshots { get; set; } = 2;

    /// <summary>Gets or sets how many screenshot FFmpeg runs one user may have at once.</summary>
    public int MaxConcurrentScreenshotsPerUser { get; set; } = 1;

    /// <summary>Gets or sets how long, in seconds, a screenshot request waits for a free slot before it is refused.</summary>
    public int ScreenshotQueueSeconds { get; set; } = 10;

    /// <summary>Gets or sets how many clips and previews may render at once across the server.</summary>
    public int MaxConcurrentClipRenders { get; set; } = 2;

    /// <summary>Gets or sets how many finished clips and previews each user may keep.</summary>
    public int MaxStoredClipsPerUser { get; set; } = 3;

    /// <summary>Gets or sets the disk space, in megabytes, that all stored clips may use together.</summary>
    public int ClipStorageBudgetMegabytes { get; set; } = 2048;

    /// <summary>Gets or sets how long, in minutes, a preview is kept after it is rendered.</summary>
    public int PreviewLifetimeMinutes { get; set; } = 10;

    /// <summary>Gets or sets how long, in minutes, a downloadable clip is kept after it is rendered.</summary>
    public int ClipLifetimeMinutes { get; set; } = 30;
}
