# Jellyfin Screenshot Capture Plugin

Adds a camera button to the Jellyfin video player OSD. On click, choose whether to include the currently selected subtitle track. The server extracts the exact frame via FFmpeg and downloads it as a JPEG. HDR (PQ/HLG) video is tone-mapped to SDR, and styled subtitles use the fonts attached to the video file.

## Video clipping

Click the scissors button to preview and trim a clip within **one minute before or
after the current playback position**. Drag the timeline handles or enter a starting
point and duration, then download an MP4 with optional subtitles. The preview fits
inside a 16:9 box; exports keep the video's original aspect ratio.

See the [clipping guide](docs/clipping.md) for controls, supported media, and preview details.

## Translations

The player buttons, screenshot menu, and clip editor follow Jellyfin's display language
and fall back to English. Included: English, Deutsch, Español, Français, Italiano,
Português (Brasil), 日本語, and 简体中文.

To add a language, copy `Jellyfin.Plugin.Screenshot/js/locales/en.json` to
`<code>.json` (for example `nl.json` or `pt-PT.json`) and translate the values. Keep
`{placeholders}` unchanged; the tests check that every key and placeholder matches English.
Messages returned by the server are not translated yet.

## Requirements

- Jellyfin 10.11.x or 12.x (install the matching build below)
- Jellyfin FFmpeg configured in Jellyfin (H.264/libx264, AAC, libvpx/libopus for WebM previews, libass, and zscale/tonemap for HDR)
- [jellyfin-plugin-file-transformation](https://github.com/jellyfin/jellyfin-plugin-file-transformation) (optional, for script injection without touching `index.html`)

## Desktop Client

Should work with [jellyfin-desktop](https://github.com/jellyfin/jellyfin-desktop) w/ latest version.

Creates a screenshot button that will save the screenshot in the same folder as the executable - <img width="483" height="121" alt="image" src="https://github.com/user-attachments/assets/2acf3f03-83bb-4d46-bae0-402aa386b0f1" />

## Installation

### Plugin repository

Add the following URL under **Dashboard > Plugins > Repositories**:

```text
https://raw.githubusercontent.com/NekoShinobi/jellyfin-plugin-screenshot/main/manifest.json
```

### Manual installation

1. Download the release zip
2. Choose the archive for your server: plugin **2.x** for Jellyfin **10.11.x**, or plugin **3.x** for Jellyfin **12.x**. Extract it into its own folder under your Jellyfin `plugins/` directory, replacing any older Screenshot Capture installation.
3. Restart Jellyfin

## Configuration

Every screenshot and clip runs FFmpeg on the server. **Dashboard > Plugins > Screenshot Capture** sets how much of the server that may use. Changes apply to new requests as soon as they are saved.

| Setting | Default | What it limits |
| --- | --- | --- |
| Simultaneous screenshots | 2 | Screenshot FFmpeg runs at once across the server |
| Simultaneous screenshots per user | 1 | The same, per user (at most the server-wide value) |
| Wait for a free slot | 10 s | How long an extra screenshot waits before the user gets “busy, try again” (HTTP 429). 0 refuses at once. |
| Simultaneous clip renders | 2 | Previews and clips rendering at once across the server. Each user renders one at a time. |
| Clips kept per user | 3 | Finished previews and clips per user. A new clip replaces that user’s oldest download. |
| Disk space for clips | 2 GB | All stored clips together. When a render needs room, the oldest clip of whoever keeps the most is removed first. |
| Keep previews for | 10 min | How long a preview stays available |
| Keep downloadable clips for | 30 min | How long a finished clip stays available to download |

Each FFmpeg run is limited to 2 threads, so the defaults use at most about 8 CPU threads. Subtitle extraction for a screenshot is Jellyfin’s own work and does not take a screenshot slot.

## Compatibility and building

Both server versions use the same capture code and embedded player script. Separate
assemblies are required because Jellyfin 10.11 uses .NET 9 and Jellyfin 12 uses .NET 10.

| Server | Plugin series | Framework | Minimum server ABI |
| --- | --- | --- | --- |
| Jellyfin 10.11.x | 2.x | net9.0 | 10.11.0.0 |
| Jellyfin 12.x | 3.x | net10.0 | 12.0.0.0 |

Use the .NET 10 SDK to build both targets (the .NET 9 SDK can build only the 10.11 target):

```bash
# Jellyfin 10.11 (default)
dotnet build -c Release

# Jellyfin 12
dotnet build -c Release -p:JellyfinVersion=12.0.0
```

The packaged DLL and `meta.json` are written to:

- `Jellyfin.Plugin.Screenshot/bin/Release/net9.0/Screenshot Capture_2.2.11.0/`
- `Jellyfin.Plugin.Screenshot/bin/Release/net10.0/Screenshot Capture_3.2.11.0/`

Intermediate files are isolated by server version, so switching between builds does
not require cleaning. `build.yaml` describes the default 10.11 package;
`build-12.yaml` describes the 12 package, which must be built with
`-p:JellyfinVersion=12.0.0`.

Pushes and pull requests build downloadable archives for **both** server versions.
Every commit pushed to `main` publishes both archives in one GitHub release and adds
two entries to `manifest.json`, using each archive's actual version and target ABI.
The fourth version component is the workflow run number. Jellyfin 12 uses a higher
plugin version series so upgrading the server also selects the .NET 10 plugin build.
Existing 1.0.x manifest entries remain available for older installations.
The workflow can also be run manually with custom release notes.

## Disclaimer

> **This plugin was vibecoded.** It was built with AI assistance and has not been audited for production use. Use at your own risk.

## License

[MIT](LICENSE)

## Validation

Run the .NET tests for either target (install both .NET runtimes):

```bash
dotnet test tests/Jellyfin.Plugin.Screenshot.Tests -c Release -p:JellyfinVersion=10.11.0
dotnet test tests/Jellyfin.Plugin.Screenshot.Tests -c Release -p:JellyfinVersion=12.0.0
```

Set `SCREENSHOT_FFMPEG` and `SCREENSHOT_FFPROBE` to executable paths to include the
real-media tests for duration, aspect ratio, audio, subtitle timing (including files
whose timestamps don't start at zero), HDR tone mapping, embedded subtitle fonts,
cancellation, permissions, ownership, and file cleanup.
Without these variables those tests are skipped.

`tests/browser-check.py` uses Playwright and an isolated HTTP fixture with the actual
injected plugin scripts. Set `CLIP_FIXTURE_VIDEO` to a 120-second H.264/AAC MP4 and
`CLIP_FIXTURE_WEBM` pointing to an equivalent VP8/Opus WebM (defaults to the MP4 fixture path with a `.webm` extension), and optionally `CLIP_BROWSER_OUTPUT` for screenshots and results. It verifies preview
playback, filmstrip generation, trim bounds, keyboard/pointer controls, fixed anchors,
selected tracks, browser/native downloads, retry/cancellation, and mobile media bounds.
This fixture does not replace testing against a deployed Jellyfin server.

### Authentication compatibility

Session lookup and clip creation/cleanup use the signed-in client’s token in the standard `Authorization: MediaBrowser` header. Screenshots, clip previews and clip downloads in a browser are fetched with that header and handed to the page as `blob:` URLs, so the token never appears in a request URL, download history or a copyable link. Only the Desktop client's native downloader, which cannot send a header, receives a URL with Jellyfin’s supported `ApiKey` query parameter. Both Jellyfin 10.11 and 12 work with legacy authorization disabled; no server authentication setting needs to change.

### Preview troubleshooting

The editor shows elapsed time while the server renders the preview, then switches to “Loading preview video” once the MP4 is ready. A media load that stalls for 30 seconds offers a retry. Render requests have a client deadline of 610 seconds, allowing the server’s 10-minute limit to return its error; closing the editor cancels preparation. Temporary-file cleanup requests are limited to 5 seconds.

If preparation stalls, check whether `POST /Screenshot/clips` is still pending or whether the subsequent `GET /Screenshot/clips/<id>` fails. Jellyfin server logs now record the clip ID, render start, completion time, and output size. Remove API keys before sharing request details.

Preview controls stay visible during playback, including when the underlying player hides its idle cursor. Editor clicks and keys stay within the modal, and the play/pause button retains its hit target during time updates. Absolute `StartTicks`/`EndTicks` are validated against the frozen `AnchorTicks` window; earlier clients using `BeforeTicks`/`AfterTicks` remain supported.

### Screenshot save notifications

With the updated Jellyfin Desktop download bridge, the toast shows **Screenshot saved to:** followed by the actual full path after the download completes. This includes folder or filename changes in the save dialog. Cancellation and failed downloads have separate messages. Long paths wrap and remain visible for ten seconds. Notifications use isolated styling and a fixed expiry that does not pause on hover or focus. Click the notification body, use its dismiss button, or press Escape while focused to close it. Selecting a path for copying or using a download link does not dismiss it. Replacement and page exit clean up the old notification and its timer; clicks stay out of player controls.

Standard browsers do not expose the local download destination or completion to page scripts. After preparing the image, the plugin attempts the browser download and shows the requested filename with a **Download screenshot** link for two minutes. If the automatic download does not start, click that link to save the same image without rendering again. The link stays inside the fullscreen player when applicable, and its click is isolated from player shortcuts. Browser feedback says the image is ready rather than claiming it has been saved; use the browser's download history for the actual destination. Older Desktop clients that only expose `startDownload` also keep working, but cannot report the full path. Installing the plugin alone does not add the required Desktop capability.

The accompanying Desktop change exposes `jmpNative.startDownloadWithResult(url, requestId)` and emits `jellyfin-download-result` with `requestId`, `status` (`complete`, `cancelled`, or `failed`), and `fullPath` on completion. The plugin ignores unrelated/duplicate events. Desktop limits pending requests and delivers results only to the initiating page.

Preview format is selected with `HTMLMediaElement.canPlayType`, using `PreviewFormat: "mp4"` or `"webm"` in preview requests. Older clients default to MP4. Unsupported clients receive a codec-specific error; network failures no longer claim the preview expired. WebM support is covered by real FFmpeg output tests and browser playback with simulated CEF codec availability; the packaged Jellium application has not been run in this workspace.

### Capture authorization

Screenshots and clips require an authenticated Jellyfin user with playback and content-download permission, visibility of the requested item under Jellyfin library/parental rules, and an enabled account. Knowing an item ID does not grant access. Userless API keys cannot capture media.

An explicitly selected media source must belong to the item. Alternate versions are independently resolved and checked for access to their library; their paths must match the registered version. Permissions are checked again after rendering. Saved clip requests check ownership and current access to both the requested item and selected version on every GET. Capture responses are not cacheable, and rendering exceptions are logged on the server rather than exposing FFmpeg output to the caller.

Security update: releases before 2.2.8.0 / 3.2.8.0 authenticated screenshot requests without enforcing item-level permissions. Update the server plugin to close that bypass. This focused authorization review is not a full penetration test. Rendering load is bounded by the limits under [Configuration](#configuration).
