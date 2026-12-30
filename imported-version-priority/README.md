# Imported Version Priority

This Jellyfin plugin makes a configured path the primary member of a linked movie or episode version group. By default, `/data/media` wins over `/data/downloads`.

- The priority list is editable in the Jellyfin plugin settings, one path prefix per line.
- When enabled, the plugin groups matching movies by TMDb ID and episodes by provider ID or episode numbering when their files are found under different configured priority roots. This is configurable and can be turned off if you only want it to reorder groups already created by Jellyfin or another plugin.
- Only existing files are candidates for grouping or primary selection; stale library paths are ignored.
- Movies and TV episodes can be enabled separately.
- Newly added movies and episodes trigger a reconciliation after a short settling delay. A configurable periodic scan is the fallback.
- A download-only item is left as-is. Existing alternate versions remain available; the plugin changes which version is primary.
- Jellyfin 12.4 may put a previously played alternate first when resuming. The enabled-by-default resume option journals a one-time migration per linked version group, moving the latest resume/watched state to the configured primary and clearing alternate resume markers. A later explicit play of an alternate can create a new resume point there.
- qBittorrent removal monitoring is enabled by default and polls its incremental Sync API every 5 seconds. Jellyfin uses the existing `QBITTORRENT_URL`, `QBITTORRENT_USERNAME`, and `QBITTORRENT_PASSWORD` environment variables; it does not store another copy of the credentials.
- When qBittorrent removes a torrent, the plugin checks the cached content path. If the media files remain, it preserves the Jellyfin item and its version relationships. If a download path is missing and the configured storage is accessible, the plugin removes stale Jellyfin rows for videos, extras, seasons, and series containers; it repairs surviving version links before removing video rows. `DeleteFileLocation` and external-provider deletion are disabled.
- Active qBittorrent content paths are not treated as stale. A missing path is confirmed only when its configured download root and a containing directory are accessible. If storage cannot be confirmed, the operation remains pending and is retried.
- The plugin updates Jellyfin's version relationships and linked playlist/collection references. It does not change media files, rename media, or stop torrents.
- When auto-grouping is enabled, it only merges matching items that span at least two configured path priorities. Movies match by TMDb ID; episodes match by a provider ID or season/episode numbering.

## Removal events and recovery

The plugin keeps its lifecycle journal in `ImportedVersionPriority.state.json` under Jellyfin's plugin configuration directory. Each qBittorrent response cursor is committed atomically with its tracked torrent paths and any newly queued removal events. Each multi-item Jellyfin repair is journaled before Jellyfin is changed. After a crash or API exception, the worker retries the same repair and verifies the resulting version group before clearing the journal entry. If qBittorrent omits the torrent list from a full sync response, the plugin confirms the snapshot with the torrent-list endpoint before advancing the cursor. qBittorrent's Sync API returns a delta, including hashes of removed torrents; a full update is used to rebuild the tracked-path snapshot after a new or lost qBittorrent session.

Jellyfin does not provide one transaction that spans several media-item relationship updates, nor can one transaction cover qBittorrent and Jellyfin. The plugin therefore uses atomic local journal writes, serialized idempotent repairs, and verification. If the journal is corrupt or has an unsupported schema, the worker stops before mutating Jellyfin rather than resetting its cursor. Keep the plugin configuration directory on persistent storage and include it in backups.

The Merge Versions plugin should remain installed if you use its manual controls, but exclude the Jellyfin library locations `/data/downloads/movies` and `/data/downloads/tv` in its settings. That plugin excludes whole library locations rather than arbitrary parent prefixes. The Imported Version Priority plugin owns automatic cross-path grouping and lifecycle repair; letting a second plugin independently group files under the download locations would reintroduce competing ownership of those relationships. Continue using Merge Versions for manual operations outside those excluded locations.

## GitHub releases

The source is published in [`kyro105360/jellyfin-plugin-torrentstream`](https://github.com/kyro105360/jellyfin-plugin-torrentstream/tree/main/imported-version-priority). A push to `main` builds a release ZIP and updates the root Jellyfin plugin manifest. Use that repository's manifest or release for installs and updates.

## Local build

Run `./build.sh` from this directory. It uses the .NET 10 SDK container and writes the publish output to `build/`. Production installs should use the ZIP produced by the GitHub Actions release workflow.
