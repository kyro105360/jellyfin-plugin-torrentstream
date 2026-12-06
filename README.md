# Jellyfin TorrentStream

Experimental piece-aware streaming of in-progress qBittorrent files with Jellyfin 12.4. The plugin integrates the streaming bridge and media-source interception into the Jellyfin process. No separate streamer container or FFmpeg wrapper is required.

## Moonfin playback during a download

This request-to-play flow uses three server plugins:

- **TorrentStream** streams verified pieces of an incomplete qBittorrent file through a loopback-only Jellyfin bridge.
- **SeerrStream** enriches Moonbase's Seerr proxy response for Moonfin when the matching Jellyfin item and startup data are ready.
- **AutoScan** indexes new files in download paths. It can be replaced by another scanner, but Jellyfin must index the file before SeerrStream can match it.

You need Jellyfin 12.4-compatible plugin builds, qBittorrent reachable from Jellyfin, shared download paths (or configured path-prefix mapping), Moonbase, Moonfin, and Jellyseerr. In qBittorrent, use sequential downloading, prioritize the first and last pieces, and disable the `.!qB` incomplete-file extension. SeerrStream's optional removal sync also needs Sonarr, Radarr, and Jellyseerr API credentials.

Install the [TorrentStream](https://raw.githubusercontent.com/kyro105360/jellyfin-plugin-torrentstream/main/manifest.json), [AutoScan](https://raw.githubusercontent.com/kyro105360/jellyfin-plugin-torrentstream/main/autoscan/manifest.json), and [SeerrStream](https://raw.githubusercontent.com/kyro105360/jellyfin-plugin-torrentstream/main/seerrstream/manifest.json) manifests. See the [AutoScan](https://github.com/kyro105360/jellyfin-plugin-torrentstream/tree/main/autoscan) and [SeerrStream](https://github.com/kyro105360/jellyfin-plugin-torrentstream/tree/main/seerrstream) setup notes. The [portable stack template](https://github.com/kyro105360/arr-stack-template) installs and configures them and starts qBittorrent behind Gluetun when PIA credentials are set.

Early Play is intentionally delayed until AutoScan indexes the file and TorrentStream confirms startup data: 64 MiB of contiguous verified pieces by default, plus the final 4 MiB for MP4-family files. Playback still depends on the media, Jellyfin's stream negotiation, and the client. These plugins are experimental; this is not a guarantee of instant or uninterrupted playback.

## Installation

1. Back up your Jellyfin configuration and keep any previous playback workaround available.
2. Add the repository manifest URL in Jellyfin Dashboard → Plugins → Repositories:
   `https://raw.githubusercontent.com/kyro105360/jellyfin-plugin-torrentstream/main/manifest.json`
3. Install TorrentStream (experimental) from the catalog and restart Jellyfin.
4. Open Dashboard → Plugins → My Plugins → TorrentStream (experimental) and configure the settings below. Enable streaming, save and restart Jellyfin again.
5. If using an old FFmpeg wrapper, restore Jellyfin's bundled FFmpeg path and remove the wrapper mount and environment override before testing.

## Configuration

All installation-specific settings are saved through the plugin's dashboard page. No TorrentStream environment variables are required. Existing users of the initial environment-based preview must enter their settings in the UI; old environment variables are no longer read.

| Setting | Default | Notes |
| --- | --- | --- |
| Enable torrent streaming | Off | Opt in after configuring the plugin. |
| qBittorrent Web UI URL | Empty | HTTP(S) address reachable by the Jellyfin server. |
| Username / password | Empty | Used when no API key is set; blank only if authentication is not required. |
| API key | Empty | Optional qBittorrent 5.2+ bearer key. Takes precedence over username/password; no cookie login or automatic fallback. |
| Allowed download directories | Empty | Separate absolute Jellyfin-side directories with semicolons (e.g. `/downloads/movies; /downloads/tv`). Legacy newline-separated settings are also supported. Use narrow download-specific roots. |
| qBittorrent / Jellyfin path prefixes | Empty | Optional single mapping for shared files mounted at different absolute paths. Both must be set together. Both paths must use the Jellyfin host OS's path syntax. |
| Internal loopback port | 8766 | No external port publication. |
| Missing-piece wait | 120 seconds | Range 5–600 seconds. |
| API timeout | 10 seconds | Range 2–120 seconds. |

For example, if qBittorrent reports `/downloads/movies/film.mkv` and Jellyfin sees `/mnt/media/incoming/movies/film.mkv`, set the qBittorrent prefix to `/downloads`, the Jellyfin prefix to `/mnt/media/incoming`, and the allowed directory to `/mnt/media/incoming/movies`.

Settings take effect after restarting Jellyfin. Credentials and API keys are stored in Jellyfin's plugin configuration XML, not in the source code; protect the configuration directory and backups. Use HTTPS for connections across untrusted networks. The listener binds only to loopback and uses a random per-process token. Never expose or reverse-proxy it.

## Validate playback

1. Enable sequential downloading and first/last-piece priority in qBittorrent; disable the incomplete-file extension. Use a video you are authorized to download.
2. Make the incomplete file visible in a test Jellyfin library with usable stream metadata.
3. Check for `TorrentStream listening on loopback port` in server logs. If disabled, misconfigured or the media-source registration is incompatible, playback interception may not be active; inspect logs before testing.
4. Start playback at a lower quality to force transcoding. Verify the FFmpeg input is a loopback HTTP URL (do not share its token). Look for `TorrentStream redirected incomplete torrent`, `waiting` and `resumed`.
5. Pause the download, let the reader reach a missing piece, resume within the configured timeout, and verify playback continues. Test normal completed media, seeking and GPU transcoding.
6. Remove the old streamer only after the replacement works.

## Build

Run `bash build.sh` on a Docker host, or use GitHub Actions. The project targets .NET 10 and Jellyfin 12.4.0 dependencies. GitHub Actions builds and publishes versioned release ZIPs and updates the manifest.

## Seeking and cancellation

The private Kestrel listener supports independent HTTP byte ranges with per-request cancellation. When FFmpeg closes a connection, pending qBittorrent API calls, missing-piece waits and file writes are cancelled, releasing the request slot. A new range request is independent of previous requests and other viewers, including viewers of the same torrent. The bridge does not change torrent priorities. If a missing piece times out before data is sent, the bridge returns HTTP 504; after data has been sent it aborts the response. The next request may retry. Jellyfin/FFmpeg clients must still issue a new request or restart playback when necessary; seamless recovery is not guaranteed if a client keeps the old connection open or stops issuing requests.

Test a seek into an unavailable region, then seek back into verified data; repeat with a second viewer. Confirm normal playback, cancellation, resumption and timeout recovery. Do not publish the random loopback URL token.

## qBittorrent authentication troubleshooting

For qBittorrent 5.2 or later, generate/copy an API key in Web UI settings and paste it into TorrentStream's optional API key field. Save and restart Jellyfin. This uses the Authorization Bearer header on each API request, avoiding the session-cookie login flow. Clear the key to use username/password instead. API keys grant broad access; keep them private and use HTTPS across untrusted networks.

A 403 from the login endpoint can indicate an IP ban after failed credentials or Web UI security validation. Verify the URL, saved credentials and qBittorrent logs; allow the configured ban to expire if necessary. Keep host-header and CSRF protection enabled and configure the expected hostname if needed. The plugin does not impose a login retry cooldown; qBittorrent's own authentication limits still apply. Do not attempt incomplete playback while the API is unavailable.

## Rollback

Disable TorrentStream in its settings and restart Jellyfin, or uninstall the plugin and restart. Restore the old wrapper/streamer if needed.

## Design and limitations

- Uses a version-sensitive IMediaSourceManager decorator. It may conflict with other plugins or fail to intercept some playback paths. The settings UI is not proof of playback interception.
- Loopback HTTP supports GET, HEAD, single ranges, piece-state checks, bounded concurrency and normal final EOF. Unaligned multi-file ranges conservatively wait for potentially overlapping pieces. Unmatched files retain ordinary playback. If torrent status cannot be verified (including authentication or API failures), media-source resolution falls back to the original Jellyfin source and logs a warning. This keeps ordinary playback available but does not provide safe piece-aware playback for unverified incomplete files. Known incomplete torrents still use the piece-aware bridge, which refuses ambiguous or symlinked media.
- Assumes torrent files are not simultaneously modified by other writers, moved, or rechecked. No .!qB support, automatic library discovery/import transition, automatic sequential downloading or guarantee of metadata probing or all clients' timeouts.
- Builds and actual server playback must be validated. This is experimental software, not a production reliability guarantee.

## Background cache warming

When TorrentStream is enabled, `Pre-cache active downloads` defaults to on. It warms the qBittorrent metadata and verified piece maps for active torrents with selected files in the configured download roots, serially, with a configurable delay between sweeps (2 seconds default). `Automatically enable sequential downloading` defaults to on and is applied only to those torrents when their sequential flag is false; turn it off to leave download ordering entirely to qBittorrent. The worker does not pause, resume, reprioritize, or download media itself. It never writes a video cache or invokes FFmpeg. The in-memory piece maps are bounded to 128 entries, at most 262144 one-byte states per entry (32 MiB total retained piece-map capacity), and refreshed on use after 2 seconds (500 ms while awaiting missing pieces; individual reads can reuse a snapshot for another 500 ms). Inventory/path changes, rechecking, removal and completion invalidate related entries; failures never deliberately reuse stale maps. This is a short-lived verification snapshot, not a guarantee against a torrent or file being modified between refreshes. Files metadata refreshes at most every 10 seconds, piece size every 10 minutes, with state-change invalidation. The first internal file read is capped at 64 KiB; HTTP ranges and missing-piece wait behavior are preserved. SeerrStream continues to use the existing readiness service, now with a 2-second result cache. The new settings take effect after restarting Jellyfin. Disable background warming to return to demand-only caching.

## Prefer HLS for incomplete torrents

Enabled by default, configurable in the TorrentStream dashboard. Applies only to authenticated POST PlaybackInfo requests with a posted device profile and where every requested media source has actually been redirected through the verified-piece bridge. If the client advertises HLS profiles for the original video codecs, restrict this request's video streaming choices to those advertised HLS profiles (MP4 or TS); Jellyfin negotiates actual codecs, audio, subtitles, bitrate and user permissions as usual. No new capability is invented. Requests for completed media, mixed-version requests without a selected incomplete version, missing profiles or unsuitable HLS capabilities remain unchanged. No new FFmpeg processes, client modifications or change to the bridge. Inspect `TorrentStream HLS negotiation: preferred=True; output=hls` and the actual FFmpeg command for HLS output. A client can still select another route, and codec constraints may prevent stream copy or playback; disable this setting to restore previous negotiation. Live seeking performance is unverified.

If native negotiation still returns a progressive transcode URL, a guarded fallback converts only eligible redirected incomplete video sources to Jellyfin's HLS endpoint when the negotiated codec lists are supported by the client's advertised HLS profile. Original stream-selection, authentication and codec parameters are preserved. Embedded-subtitle, static, live and incompatible requests remain unchanged. Look for `output=hls; converted=1` in the negotiation log. Actual playback remains dependent on client/container compatibility.

For troubleshooting, `docker logs --since 15m jellyfin 2>&1 | grep -i 'TorrentStream HLS'` now includes `HLS diagnostic: reason=...` when negotiation stays progressive. It reports a fixed rejection reason, sanitized route shape, source/negotiated codec labels, and advertised/eligible HLS profiles. Unknown codec labels are masked; full URLs, IDs, query parameters, and credentials are never logged by this diagnostic. No playback policy changes.
