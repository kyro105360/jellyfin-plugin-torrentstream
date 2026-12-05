# Imported Version Priority

This Jellyfin plugin makes a configured path the primary member of a linked movie or episode version group. By default, `/data/media` wins over `/data/downloads`.

- The priority list is editable in the Jellyfin plugin settings, one path prefix per line.
- When enabled, the plugin groups matching movies by TMDb ID and episodes by provider ID or episode numbering when their files are found under different configured priority roots. This is configurable and can be turned off if you only want it to reorder groups already created by Jellyfin or another plugin.
- Only existing files are candidates for grouping or primary selection; stale library paths are ignored.
- Movies and TV episodes can be enabled separately.
- Newly added movies and episodes trigger a reconciliation after a short settling delay. A configurable periodic scan is the fallback.
- A download-only item is left as-is. Existing alternate versions remain available; the plugin changes which version is primary.
- The plugin updates Jellyfin's version relationships and linked playlist/collection references. It does not change files, rename media, or stop torrents.
- When auto-grouping is enabled, it only merges matching items that span at least two configured path priorities. Movies match by TMDb ID; episodes match by a provider ID or season/episode numbering.

## GitHub releases

The source is published in [`kyro105360/jellyfin-plugin-torrentstream`](https://github.com/kyro105360/jellyfin-plugin-torrentstream/tree/main/imported-version-priority). A push to `main` builds a release ZIP and updates the root Jellyfin plugin manifest. Use that repository's manifest or release for installs and updates.

## Local build

Run `./build.sh` from this directory. It uses the .NET 10 SDK container and writes the publish output to `build/`. Production installs should use the ZIP produced by the GitHub Actions release workflow.
