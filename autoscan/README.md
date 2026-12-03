# AutoScan (playback-aware)

A separate Jellyfin 12.4 plugin, replacing the external Python polling container. It does not depend on TorrentStream or qBittorrent and does not change media source handling, FFmpeg or playback sessions. It uses native library and session services; no Jellyfin URL or API key is needed.

## Install
Add the AutoScan repository manifest (separate from TorrentStream):
`https://raw.githubusercontent.com/kyro105360/jellyfin-plugin-torrentstream/main/autoscan/manifest.json`

Install AutoScan (playback-aware), restart Jellyfin, then configure it in Dashboard → Plugins. It is disabled by default. Save and restart Jellyfin to apply changes. Stop the old Python autoscan container before enabling the plugin to avoid duplicate refreshes.

## Settings
- Enabled: off by default.
- Download directories: semicolon-separated absolute paths as seen by Jellyfin. Configure dedicated download libraries; a library with any unconfigured location is skipped to prevent refreshing unrelated media.
- Polling interval: 60 seconds (1–3600).
- Idle grace: 30 seconds (0–3600), measured since playback was last observed by polling. Paused sessions count as active.
- Check for missing subtitles after indexing video: off by default. When enabled, a successful scan that indexes a new movie or episode starts Jellyfin's existing Download Missing Subtitles task once while playback is idle. The task uses each library's configured providers and languages. Subtitle-only changes and file growth do not start it.
- Extensions: video and subtitle extensions from the original Python script, editable as a semicolon-separated list.

## Behavior
The worker polls session state before enumerating paths and again immediately before initiating each native library refresh. Active playback defers new scans. Once a scan starts, it finishes normally, even if playback begins; there is no playback-triggered cancellation. Only server shutdown cancels the worker. Scan initiation and playback start cannot be made atomic through these public interfaces, and independent Jellyfin tasks can still scan while playing.

Path snapshots record only media/subtitle filenames, never size, timestamps or torrent progress. Nonempty initial folders trigger a scan. Additions/removals/renames are acknowledged only after a successful native refresh. Missing or unreadable folders do not replace a successful snapshot. The worker processes libraries serially and avoids a library already reporting refresh progress. Snapshots are in memory and reset on restart, as with the original Python script. Directory symlinks are not traversed.

For strongest isolation, disable Jellyfin real-time monitoring for dedicated download libraries and remove the old scanner. Manual refreshes, scheduled full-library scans and other external scanners are independent of AutoScan; configure those separately if needed. This plugin cannot guarantee uninterrupted playback if a scan was already underway when playback begins.

## Validation
Test with a new media file, a growing file, a rename and a removal. While playing or paused, add a file and confirm AutoScan does not start a refresh until playback is idle. Test that a running refresh completes if playback starts. Check both ordinary media and TorrentStream playback. Automated regression tests cover path snapshots and idle gating; actual Jellyfin integration requires live testing.
