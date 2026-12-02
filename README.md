# Jellyfin TorrentStream — 12.4 experimental source preview

This is a C# port of the Python bridge and wrapper, with an opt-in media-source manager decorator and a private loopback HTTP Range server in the Jellyfin process. It is **not a compiled or tested release**. The current authoring environment has no .NET SDK or Docker. Build and validate on a disposable/test Jellyfin installation before replacing production components.

## Build on your Docker host

From this folder: `bash build.sh`. This uses the .NET 10 SDK image and Jellyfin NuGet packages pinned to 12.4.0. A NuGet restore/build failure is a blocker, not a reason to install random DLLs. The host must have Docker and internet access to pull the image and restore packages.

## Test installation

1. Back up your Jellyfin configuration. Keep your existing streamer and wrapper available for rollback. Pin the Jellyfin image to `jellyfin/jellyfin:12.4` while testing.
2. From your Compose directory create `jellyfin-config/plugins/TorrentStream` and copy **only** `Jellyfin.Plugin.TorrentStream.dll` from the build directory to it. Do not copy Jellyfin dependency DLLs. Stop Jellyfin before replacing a DLL.
3. Under Jellyfin's environment retain `QBITTORRENT_USERNAME` and `QBITTORRENT_PASSWORD`; set `QBITTORRENT_URL=http://gluetun:8081` and `TORRENTSTREAM_ENABLED=1`. Optional: `TORRENTSTREAM_PORT=8766`, `TORRENTSTREAM_WAIT=120`.
4. Remove `JELLYFIN_FFMPEG=/opt/ffmpeg-wrapper/ffmpeg` and the wrapper bind mount for the test. Check the Jellyfin dashboard's FFmpeg executable path if it was manually persisted in settings; restore the bundled `/usr/lib/jellyfin-ffmpeg/ffmpeg`. Do not change GPU devices. Recreate Jellyfin (`docker compose up -d --force-recreate jellyfin`). The old streamer can remain running while testing; it is not used by the native plugin.
5. Check logs for `TorrentStream listening on loopback port 8766`. No port publication is needed. A separate random per-process token and loopback listener prevent ordinary external access. Do not proxy this port. Credentials are read from environment variables, not plugin UI.
6. With an authorized sequential MKV download in `/data/downloads/movies` or `/data/downloads/tv`, ensure it is already visible in a test Jellyfin library and has usable stream metadata. Play at a lower quality to ensure transcoding. Look for `TorrentStream redirected incomplete torrent`, `waiting`, and `resumed`. Confirm FFmpeg actually uses the loopback HTTP URL. Pause the torrent, let the reader reach a missing piece, resume within the timeout and verify playback continues. Test seeking to downloaded data, ordinary completed media and NVIDIA transcoding. Verify the original path is used when a torrent is fully verified.
7. Only remove the old torrent-streamer container after the test succeeds.

## Rollback

Stop Jellyfin, remove the plugin folder, restore the old wrapper mount/environment and FFmpeg setting, and recreate Jellyfin. Removing `TORRENTSTREAM_ENABLED` also prevents the decorator and bridge from registering on next start.

## Design and limits

- Uses Jellyfin 12.4's plugin service registration to decorate IMediaSourceManager, not a priority hack on IMediaSourceProvider. It preserves media source IDs and changes Path/EncoderPath and protocol for incomplete files. It forwards other manager methods. This is version-sensitive and might conflict with other plugins.
- The loopback listener supports GET, HEAD, single-byte ranges, bounded concurrent requests, cancellation on host shutdown, timeouts, and normal final EOF. It checks qBittorrent piece states before reads. Unaligned multifile ranges conservatively wait for an extra possible piece. Missing or ambiguous torrent matches in the two download folders fail closed. Symlinked paths are refused. It assumes torrent files are not being concurrently modified by other writers, moved, or rechecked; those cases are not guaranteed safe.
- qBittorrent sequential and first/last piece settings remain manual. No .!qB support. No automatic library discovery or import transition. No settings page yet. No guarantee of FFprobe/metadata scanning, seek behavior, client timeouts, or every playback path; some paths may bypass the decorated manager. Do not treat this as a fully reliable replacement until tested. A missing piece can delay FFmpeg probing or HLS startup. Direct Play must not bypass the bridge; verify with actual logs.
- No integration or compilation tests were possible here. The included source is a prototype, not a binary release. Jellyfin 12.4 internals: https://github.com/jellyfin/jellyfin/blob/v12.4/Emby.Server.Implementations/Library/MediaSourceManager.cs and https://github.com/jellyfin/jellyfin/blob/v12.4/Emby.Server.Implementations/ApplicationHost.cs .
