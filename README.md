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
4. For Moonfin early Play, connect Moonbase to Jellyseerr and enable AutoScan for these folders (unless another scanner already indexes them). SeerrStream's service URLs and API keys are only needed for its optional removal-sync feature.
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

## Test playback

1. Make sure the incomplete video appears in Jellyfin.
2. Wait for Moonfin to show Play, then start playback. The button may take longer to appear while the first pieces download.
3. Playback may pause when it reaches pieces qBittorrent has not downloaded yet; wait for them and try again.
4. Test a completed video too. If playback still fails, check Jellyfin's logs. Keep any old workaround until the new setup works.

## Background cache warming

When enabled (the default), TorrentStream checks active downloads so playback can start sooner. It keeps temporary download-status information in memory, not video. See Configuration for the sequential-download setting.

## Prefer HLS for incomplete torrents

On by default, this asks Jellyfin to try HLS for supported in-progress files. It can send the video without re-encoding, but audio, subtitles, or unsupported formats may still need conversion or may not play. Turn it off to use Jellyfin's usual playback choice.
