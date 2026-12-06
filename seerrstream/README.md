# SeerrStream

Standalone Jellyfin 12.4 plugin for Moonbase's Jellyfin Seerr proxy. Install and update it from the SeerrStream catalog manifest. The playback availability feature uses the updated TorrentStream readiness service; removal synchronization is configured separately on this plugin's Jellyfin settings page.

## Moonfin playback availability

Only authenticated successful JSON movie and TV detail GET responses from Moonbase's `SeerrProxy.ProxyGet` action are considered. For a processing title without a Jellyfin ID, SeerrStream looks for exactly one visible matching Jellyfin movie or series for the authenticated Jellyfin user. It supplies the item GUID in the response only; it does not write to Jellyfin or Seerr databases. For an in-progress movie or episode, the updated TorrentStream service must also confirm verified contiguous startup pieces (64 MiB default); MP4/MOV/M4V also need the final 4 MiB. The readiness check performs no media reads or probes. TV uses the episode Moonfin should start, based on episode order, watch history and Jellyfin Next Up.

For an existing Seerr Jellyfin ID, SeerrStream now checks that it still identifies a visible matching Jellyfin item with a physical file. If the ID points to an item that was removed or whose media is gone, the plugin clears that ID in the current response. For an `AVAILABLE` movie or a fully missing series marked `PARTIALLY_AVAILABLE`, it reports `DELETED` in that response so Moonfin can offer a new request instead of following the dead ID. This is response-only; the Seerr record is corrected by its normal availability sync. IDs hidden from the current user's library are left unchanged.

For a mixed Movies library, an upstream Seerr ID is held only if it identifies the same visible movie and TorrentStream confirms that exact file is incomplete and still unready. The affected track is shown as Processing in the Moonfin detail response so it keeps polling. Completed and unverified matches retain Seerr's original IDs and status. Processing responses that may gain an ID use private no-store caching. Metadata repair uses Jellyfin's native provider settings. Missing/ambiguous matches and lookup errors leave the response unchanged. AutoScan must already have indexed a file before SeerrStream can find it. Readiness is a conservative heuristic: verified bytes do not guarantee valid container metadata, immediate startup, resume/seek availability or uninterrupted playback.

## Synchronize removed media

This feature addresses stale Seerr availability after a Jellyfin item is removed while Radarr or Sonarr still believes its file exists. It uses Jellyfin's plugin event API only; it does not modify Jellyfin source code, Moonfin, qBittorrent or the *arr applications.

1. SeerrStream subscribes to Jellyfin's `ILibraryManager.ItemRemoved` event for movies, episodes, seasons and series.
2. It derives the movie TMDb ID or the series TMDb/TVDb IDs from the removed item or its series parent. A 20-second default debounce groups episode and season removals for the same show.
3. Before acting, it stores pending IDs in a write-through JSONL journal under Jellyfin's plugin configuration directory. A restart replays the journal; completed work is removed with an atomic file replacement.
4. It requests a targeted `RescanMovie` or `RescanSeries` command from Radarr/Sonarr and waits for completion. Missing *arr entries are treated as already clear.
5. It waits for any current Seerr availability sync, starts Seerr's `availability-sync` job, and waits for it to finish. A failed step keeps the journal entry and retries with backoff. Repeating an Arr disk rescan or Seerr sync is safe.

Configure the service URLs and API keys on the SeerrStream plugin settings page. Defaults use the Docker service names `radarr:7878`, `sonarr:8989` and `jellyseerr:5055`; change them if Jellyfin cannot resolve those names. API keys are sent only in the `X-Api-Key` header and are never logged. If required settings are missing, removal events remain journaled until configuration is complete. This is event-driven; it does not poll the library or run a custom reconciliation scan.

The ARR rescans and Seerr sync use their supported APIs. SeerrStream does not write either service's database directly. The plugin asks Seerr to run its normal availability sync, which updates Seerr's records using Jellyfin, Radarr and Sonarr as configured. Seerr's own scheduled sync remains the fallback if Jellyfin or the plugin is offline during a removal event.

The response filter is designed for Moonbase's `FileContentResult`-based proxy controller. If a Moonbase version returns a different result shape, the filter leaves it unchanged.
