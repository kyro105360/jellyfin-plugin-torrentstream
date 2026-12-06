# Jellyfin TorrentStream

Experimental piece-aware streaming of in-progress qBittorrent files with Jellyfin 12.4. The plugin integrates the streaming bridge and media-source interception into the Jellyfin process. No separate streamer container or FFmpeg wrapper is required.

## Moonfin early playback

This flow uses three server plugins: TorrentStream handles playback, SeerrStream connects Moonbase to Jellyfin's readiness check, and AutoScan indexes new downloads. You also need Jellyfin 12.4-compatible plugin builds, qBittorrent reachable from Jellyfin, shared download paths (or path mapping), Moonbase connected to Jellyseerr, and the Moonfin client. AutoScan can be replaced by another scanner, but Jellyfin must index the file before SeerrStream can match it.

Early Play waits for 64 MiB of contiguous verified pieces by default; MP4, MOV, and M4V files also need their final 4 MiB. Playback may take time or fail with unsupported media or clients. These plugins are experimental.

## Installation

1. Back up your Jellyfin configuration and keep any old playback workaround until the new setup works.
2. In **Jellyfin Dashboard → Plugins → Repositories → Add**, add the [TorrentStream](https://raw.githubusercontent.com/kyro105360/jellyfin-plugin-torrentstream/main/manifest.json) repository. For Moonfin early Play, also add [AutoScan](https://raw.githubusercontent.com/kyro105360/jellyfin-plugin-torrentstream/main/autoscan/manifest.json), [SeerrStream](https://raw.githubusercontent.com/kyro105360/jellyfin-plugin-torrentstream/main/seerrstream/manifest.json), and the [official Moonbase](https://raw.githubusercontent.com/Moonfin-Client/Plugin/refs/heads/master/manifest.json) repository.
3. In **Jellyfin Dashboard → Plugins → Catalog**, install TorrentStream and, for Moonfin, AutoScan, SeerrStream, and Moonbase. Restart Jellyfin.

## Configuration

### Set up qBittorrent options in Sonarr and Radarr

1. In Sonarr, open **Settings → Download Clients**. Edit the qBittorrent entry, or choose **Add Download Client → qBittorrent** if it is missing. Enter the qBittorrent Web UI address, port, username, and password. Turn on **Sequential Download** and **First and Last Piece Priority**, then save.
2. In Radarr, repeat the same steps under **Settings → Download Clients**. These options make each app add new torrents in the right order. The [portable stack template](https://github.com/kyro105360/arr-stack-template) sets both options in both apps automatically when qBittorrent is enabled.

### Turn off qBittorrent's incomplete-file suffix

In the qBittorrent Web UI, click **Settings (gear) → Downloads** and turn off **Append .!qB extension to incomplete files**.

### Configure TorrentStream in Jellyfin

Open **Jellyfin Dashboard → Plugins → My Plugins → TorrentStream (experimental) → Configure**:

1. Turn on torrent streaming.
2. Enter qBittorrent's Web UI address and login. For qBittorrent 5.2 or later, create/copy an API key in **qBittorrent Web UI → Settings (gear) → Web UI**; otherwise use the Web UI username and password. The address must be reachable from Jellyfin. In the portable stack template, use `http://gluetun:8081`.
3. In **Allowed download directories**, enter the folders as Jellyfin sees them (the template uses `/data/downloads/movies` and `/data/downloads/tv`). If qBittorrent and Jellyfin see different paths, fill in both path-prefix fields.
4. Leave **Automatically enable sequential downloading** on as a backup for active torrents. It does not replace enabling both qBittorrent options in Sonarr and Radarr.
5. After completing the Moonbase and AutoScan settings below, save and restart Jellyfin.

### Configure Moonfin early Play

1. In **Jellyfin Dashboard → Plugins → My Plugins → AutoScan (playback-aware) → Configure**, turn on **Enabled** and enter the same Jellyfin-side download folders. If you use another scanner, make sure it indexes these files.
2. In **Jellyfin Dashboard → Plugins → My Plugins → Moonbase → Configure → Integrations**, enter your Jellyseerr URL and enable Seerr. No API key is required for this connection.
3. In the Moonfin client, open **Settings → Integrations → Seerr** and sign in once.
4. In **Jellyfin Dashboard → Plugins → My Plugins → SeerrStream → Configure**, removal sync is on by default. To keep it on, enter the Sonarr, Radarr, and Jellyseerr URLs and API keys. Find the Sonarr/Radarr keys in **Settings → General → Security** in each app and Jellyseerr's key in **Settings → General**. To skip removal syncing, turn off **Enable Deletion Sync** on this page; it does not affect early playback.

All TorrentStream fields are on the plugin's Configure page:

| Setting | Default | Notes |
| --- | --- | --- |
| Enable torrent streaming | Off | Turn on after entering the qBittorrent settings. |
| Automatically enable sequential downloading | On | Extra safeguard for active torrents; still set it in Sonarr and Radarr as above. |
| qBittorrent Web UI URL | Empty | Must be reachable from Jellyfin. |
| Username / password | Empty | Used if no API key is set. |
| API key | Empty | Optional qBittorrent 5.2+ key; takes precedence over username/password. |
| Allowed download directories | Empty | Jellyfin-side folders separated by semicolons (e.g. `/downloads/movies; /downloads/tv`). Use download-only folders. |
| qBittorrent / Jellyfin path prefixes | Empty | Set both only when the same files have different paths in the two containers. |
| Pre-cache active downloads | On | Checks download status ahead of playback; see below. |
| Prefer HLS for incomplete torrents | On | Tries HLS for supported files; see below. |
| Internal loopback port | 8766 | No external port needs to be opened. |
| Missing-piece wait | 120 seconds | How long playback waits for a missing piece. |
| API timeout | 10 seconds | How long to wait for qBittorrent to respond. |

For example, if qBittorrent reports `/downloads/movies/film.mkv` and Jellyfin sees `/mnt/media/incoming/movies/film.mkv`, set the qBittorrent prefix to `/downloads`, the Jellyfin prefix to `/mnt/media/incoming`, and the allowed directory to `/mnt/media/incoming/movies`.

Credentials and API keys are stored in Jellyfin's plugin configuration XML; protect the configuration directory and backups. The listener uses a private loopback address. Never expose or reverse-proxy its port.

## Test playback

1. Make sure the incomplete video appears in Jellyfin.
2. Wait for Moonfin to show Play, then start playback. The button may take longer to appear while the first pieces download.
3. Playback may pause when it reaches pieces qBittorrent has not downloaded yet; wait for them and try again.
4. Test a completed video too. If playback still fails, check Jellyfin's logs. Keep any old workaround until the new setup works.

## Background cache warming

When enabled (the default), TorrentStream checks active downloads so playback can start sooner. It keeps temporary download-status information in memory, not video. See Configuration for the sequential-download setting.

## Prefer HLS for incomplete torrents

On by default, this asks Jellyfin to try HLS for supported in-progress files. It can send the video without re-encoding, but audio, subtitles, or unsupported formats may still need conversion or may not play. Turn it off to use Jellyfin's usual playback choice.
