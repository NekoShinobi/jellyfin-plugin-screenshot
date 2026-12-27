namespace Jellyfin.Plugin.Screenshot.Configuration;

/// <summary>
/// The configured rendering limits, clamped to the ranges the configuration page allows so a
/// hand-edited or missing setting can never disable a limit.
/// </summary>
internal sealed record CaptureLimits(
    int Screenshots,
    int ScreenshotsPerUser,
    TimeSpan ScreenshotWait,
    int ClipRenders,
    int ClipsPerUser,
    long ClipStorageBytes,
    TimeSpan PreviewLifetime,
    TimeSpan ClipLifetime)
{
    internal static CaptureLimits Current => From(Plugin.Instance?.Configuration);

    internal static CaptureLimits From(PluginConfiguration? config)
    {
        config ??= new PluginConfiguration();
        var screenshots = Math.Clamp(config.MaxConcurrentScreenshots, 1, 16);
        return new CaptureLimits(
            screenshots,
            Math.Clamp(config.MaxConcurrentScreenshotsPerUser, 1, screenshots),
            TimeSpan.FromSeconds(Math.Clamp(config.ScreenshotQueueSeconds, 0, 40)),
            Math.Clamp(config.MaxConcurrentClipRenders, 1, 16),
            Math.Clamp(config.MaxStoredClipsPerUser, 1, 20),
            Math.Clamp(config.ClipStorageBudgetMegabytes, 512, 100 * 1024) * 1024L * 1024L,
            TimeSpan.FromMinutes(Math.Clamp(config.PreviewLifetimeMinutes, 1, 120)),
            TimeSpan.FromMinutes(Math.Clamp(config.ClipLifetimeMinutes, 1, 1440)));
    }
}
