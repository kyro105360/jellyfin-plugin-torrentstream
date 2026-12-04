# AutoScan (playback-aware)

A separate Jellyfin 12.4 plugin, replacing the external Python polling container. It does not depend on TorrentStream or qBittorrent and does not change media source handling, FFmpeg or playback sessions. It uses native library and task services; no Jellyfin URL or API key is needed.

## Install
Add the AutoScan repository manifest (separate from TorrentStream):
`https://raw.githubusercontent.com/kyro105360/jellyfin-plugin-torrentstream/main/autoscan/manifest.json`

Install AutoScan (playback-aware), restart Jellyfin, then configure it in Dashboard → Plugins. It is disabled by default. Save and restart Jellyfin to apply changes. Stop the old Python autoscan container before enabling the plugin to avoid duplicate refreshes.

## Settings
- Enabled: off by default.
- Download directories: semicolon-separated absolute paths as seen by Jellyfin. Configure dedicated download libraries; a library with any unconfigured location is skipped to prevent refreshing unrelated media.
- Polling interval: 60 seconds (1–3600).
- Check for missing subtitles after indexing video: off by default. When enabled, indexing a new movie or episode under a configured directory queues Jellyfin’s Download Missing Subtitles task. Both AutoScan and Jellyfin library scans can trigger it. The worker waits for a running full-library scan to finish. The task uses each library's configured providers and languages. Subtitle-only changes and file growth do not start it.
- Extensions: video and subtitle extensions from the original Python script, editable as a semicolon-separated list.

## Behavior
Library refreshes and the missing-subtitle task can start during playback. The worker lets an existing refresh or subtitle task finish before running the same work again.

Path snapshots record only media/subtitle filenames, never size, timestamps or torrent progress. Nonempty initial folders trigger a scan. Additions/removals/renames are acknowledged only after a successful native refresh. Missing or unreadable folders do not replace a successful snapshot. The worker processes libraries serially and avoids a library already reporting refresh progress. Snapshots are in memory and reset on restart, as with the original Python script. Directory symlinks are not traversed. If a new file appears in a configured location that Jellyfin has yet to register, AutoScan refreshes Jellyfin’s top-level folder registrations before scanning the affected library.

For strongest isolation, disable Jellyfin real-time monitoring for dedicated download libraries and remove the old scanner. Manual refreshes, scheduled full-library scans and other external scanners are independent of AutoScan; configure those separately if needed. Refreshes use Jellyfin’s native library scanner and can consume disk and CPU during playback.

## Validation
Test with a new media file, a growing file, a rename and a removal. While playing or paused, add a file and confirm AutoScan starts a refresh. Check both ordinary media and TorrentStream playback. Automated regression tests cover path snapshots. Verify integration in Jellyfin with a new download.
