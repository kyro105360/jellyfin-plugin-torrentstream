# Jellyfin TorrentStream

Experimental piece-aware streaming of in-progress qBittorrent files with Jellyfin 12.4. The plugin integrates the streaming bridge and media-source interception into the Jellyfin process. No separate streamer container or FFmpeg wrapper is required.

## Moonfin early playback

This flow uses three server plugins: TorrentStream handles playback, SeerrStream connects Moonbase to Jellyfin readiness, and AutoScan indexes new downloads. You also need Jellyfin 12.4-compatible plugin builds, qBittorrent reachable from Jellyfin, shared download paths (or path mapping), Moonbase, Moonfin, and Jellyseerr. AutoScan can be replaced by another scanner, but Jellyfin must index the file first.

See the Installation and Configuration steps below. The [portable stack template](https://github.com/kyro105360/arr-stack-template) installs and configures these plugins. SeerrStream's optional removal sync also needs Sonarr, Radarr, and Jellyseerr API credentials.

Early Play waits for 64 MiB of contiguous verified pieces by default; MP4, MOV, and M4V files also need their final 4 MiB. Playback still depends on the file and client, so it may take time or fail for unsupported media. These plugins are experimental.

## Installation

1. Back up your Jellyfin configuration and keep any old playback workaround until the new setup works.
2. Add the [TorrentStream manifest](https://raw.githubusercontent.com/kyro105360/jellyfin-plugin-torrentstream/main/manifest.json) in Jellyfin Dashboard → Plugins → Repositories. For Moonfin early Play, also add the [AutoScan](https://raw.githubusercontent.com/kyro105360/jellyfin-plugin-torrentstream/main/autoscan/manifest.json) and [SeerrStream](https://raw.githubusercontent.com/kyro105360/jellyfin-plugin-torrentstream/main/seerrstream/manifest.json) manifests.
3. Install TorrentStream and, if using Moonfin early Play, AutoScan and SeerrStream. Restart Jellyfin.

## Configuration

1. In TorrentStream's settings, enable streaming and enter the qBittorrent Web UI address and login. You can use a username and password, or a qBittorrent 5.2+ API key.
2. Set the allowed download folders to the paths Jellyfin sees. If qBittorrent and Jellyfin see different paths, set both path-prefix fields.
3. Leave **Automatically enable sequential downloading** on (the default). In qBittorrent, also turn on **Prioritize first and last piece of torrent** and turn off the `.!qB` incomplete-file extension. TorrentStream does not change those two qBittorrent settings. If you turn off automatic sequential downloading, enable sequential mode in qBittorrent yourself.
4. For Moonfin early Play, enable AutoScan and set the same Jellyfin download folders, unless another scanner already indexes them. SeerrStream's service URLs and API keys are only needed for its optional removal-sync feature.
5. Save the settings and restart Jellyfin.

| Setting | Default | Notes |
| --- | --- | --- |
| Enable torrent streaming | Off | Turn on after entering the qBittorrent settings. |
| Automatically enable sequential downloading | On | Applies sequential mode to active torrents. |
| qBittorrent Web UI URL | Empty | Must be reachable from Jellyfin. |
| Username / password | Empty | Used if no API key is set. |
| API key | Empty | Optional qBittorrent 5.2+ key; takes precedence over username/password. |
| Allowed download directories | Empty | Jellyfin-side folders, separated by semicolons (e.g. `/downloads/movies; /downloads/tv`). Use download-only folders. |
| qBittorrent / Jellyfin path prefixes | Empty | Set both only when the same files have different paths in the two containers. |
| Pre-cache active downloads | On | Checks download status ahead of playback; see below. |
| Prefer HLS for incomplete torrents | On | Tries HLS for supported files; see below. |
| Internal loopback port | 8766 | No external port needs to be opened. |
| Missing-piece wait | 120 seconds | How long playback waits for a missing piece. |
| API timeout | 10 seconds | How long to wait for qBittorrent to respond. |

If qBittorrent reports `/downloads/movies/film.mkv` and Jellyfin sees `/mnt/media/incoming/movies/film.mkv`, set the qBittorrent prefix to `/downloads`, the Jellyfin prefix to `/mnt/media/incoming`, and the allowed directory to `/mnt/media/incoming/movies`.

Settings take effect after restarting Jellyfin. Credentials and API keys are stored in Jellyfin's plugin configuration XML; protect the configuration directory and backups. The listener uses a private loopback address. Never expose or reverse-proxy its port.

## Validate playback

1. Make sure the incomplete file appears in Jellyfin with its title and basic media details.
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

When enabled (the default), TorrentStream checks active downloads so playback can start sooner. It keeps temporary download-status information in memory, not video. See Configuration for the sequential-download setting.

## Prefer HLS for incomplete torrents

On by default, this asks Jellyfin to try HLS for supported in-progress files. It can send the video without re-encoding, but audio, subtitles, or unsupported formats may still need conversion or may not play. Turn it off to use Jellyfin's usual playback choice.
