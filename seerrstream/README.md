# SeerrStream (experimental)

Standalone Jellyfin 12.4 plugin for Moonfin Web using Moonbase's Jellyfin Seerr proxy. Install from the SeerrStream manifest and restart Jellyfin. No configuration or additional credentials. Disable/uninstall and restart to revert.

Only authenticated successful JSON movie-detail GET responses from Moonbase's SeerrProxy ProxyGet action are considered. If the title is processing and neither Seerr library ID is populated, look for exactly one visible existing local Jellyfin movie with the same TMDB ID, using the authenticated Jellyfin user. Supply its item GUID to Moonfin in memory. No database writes, request/status changes, library scans, qBittorrent requests or playback routing changes. Missing/ambiguous matches and lookup failures leave the original response unchanged. Completed titles with existing IDs are unchanged. Does not support TV yet or fix Roku's client-side restriction. AutoScan must already have indexed the file and TorrentStream must be able to play it. Presence is not a guarantee that the necessary torrent pieces are ready.

Live verification: open a processing movie from the Movies library first; confirm it plays. Inspect the authenticated /Moonfin/Seerr/Api/movie/{tmdbId} response in the web browser network tab; the status should remain 3 and the library ID should be populated. Reopen the title from Seerr/Discover and check Play/Resume. Test a missing movie and a user without library access. Test completed movies and non-detail endpoints for regressions.

The response filter is designed against Moonbase's FileContentResult-based controller. If the installed Moonbase version returns a different result shape, the filter deliberately does nothing. 
