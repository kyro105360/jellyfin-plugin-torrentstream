using System.Globalization;
using Jellyfin.Data.Enums;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.WebUtilities;

namespace Jellyfin.Plugin.TorrentStream;

// Convert only a native, authenticated Jellyfin video-transcode URL for an
// already verified torrent source. Do not replace source, authorization, codec
// choices, stream selection, bitrate limits or user permissions.
internal static class HlsFallback
{
    internal static bool TryConvert(MediaSourceInfo source, TranscodingProfile[] profiles)
    {
        var url = source.TranscodingUrl;
        if (!source.SupportsTranscoding || string.IsNullOrWhiteSpace(url)
            || !string.IsNullOrWhiteSpace(source.LiveStreamId)) return false;
        var question = url.IndexOf('?');
        if (question <= 0 || url.Contains('#')) return false;
        var path = url[..question];
        var pieces = path.Split('/');
        if (pieces.Length != 4 || pieces[0] != ""
            || !pieces[1].Equals("videos", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(pieces[2], out _)
            || !(pieces[3].Equals("stream", StringComparison.OrdinalIgnoreCase)
                || pieces[3].StartsWith("stream.", StringComparison.OrdinalIgnoreCase))) return false;
        var query = QueryHelpers.ParseQuery(url[question..]);
        if (query.Any(p => p.Value.Count != 1)) return false;
        string? Get(string key) => query.TryGetValue(key, out var value) ? value.ToString() : null;
        if (!string.Equals(Get("MediaSourceId"), source.Id, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(source.Id)
            || string.Equals(Get("Static"), "true", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(Get("Params"))
            || !string.IsNullOrWhiteSpace(Get("LiveStreamId"))) return false;
        // Embedded subtitles have different container rules. Leave them alone.
        // External/burn-in subtitles and all native codec limits are retained.
        if (string.Equals(Get("SubtitleMethod"), "Embed", StringComparison.OrdinalIgnoreCase)) return false;
        var video = Split(Get("VideoCodec"));
        var audio = Split(Get("AudioCodec"));
        if (video.Length == 0 || !video.Contains(source.VideoStream?.Codec ?? "", StringComparer.OrdinalIgnoreCase))
            return false;

        var compatible = profiles.Where(p => p.Protocol == MediaStreamProtocol.hls
            && video.All(c => Split(p.VideoCodec).Contains(c, StringComparer.OrdinalIgnoreCase))
            && audio.All(c => Split(p.AudioCodec).Contains(c, StringComparer.OrdinalIgnoreCase))
            && (p.Container.Equals("mp4", StringComparison.OrdinalIgnoreCase)
                || p.Container.Equals("ts", StringComparison.OrdinalIgnoreCase)));
        // Fragmented MP4 is preferred for HEVC, including HDR/Dolby Vision.
        // Only choose a container explicitly advertised by the client.
        if (video.Contains("hevc", StringComparer.OrdinalIgnoreCase))
            compatible = compatible.OrderByDescending(p => p.Container.Equals("mp4", StringComparison.OrdinalIgnoreCase));
        var profile = compatible.FirstOrDefault();
        if (profile is null) return false;

        query.Remove("Container");
        query.Remove("SegmentContainer");
        query.Remove("SegmentLength");
        query.Remove("MinSegments");
        // The HLS endpoint uses its own segment timing; leave the native
        // StartTimeTicks and all codec/authorization parameters untouched.
        query["SegmentContainer"] = profile.Container;
        if (profile.SegmentLength > 0)
            query["SegmentLength"] = profile.SegmentLength.ToString(CultureInfo.InvariantCulture);
        if (profile.MinSegments > 0)
            query["MinSegments"] = profile.MinSegments.ToString(CultureInfo.InvariantCulture);
        // Apply the HLS profile's audio channel limit, but never loosen a
        // limit already negotiated by Jellyfin.
        if (int.TryParse(profile.MaxAudioChannels, out var profileChannels) && profileChannels > 0)
        {
            if (int.TryParse(Get("TranscodingMaxAudioChannels"), out var nativeChannels) && nativeChannels > 0)
                profileChannels = Math.Min(profileChannels, nativeChannels);
            query["TranscodingMaxAudioChannels"] = profileChannels.ToString(CultureInfo.InvariantCulture);
        }
        if (profile.EnableSubtitlesInManifest)
            query["EnableSubtitlesInManifest"] = "true";
        var converted = QueryHelpers.AddQueryString($"/{pieces[1]}/{pieces[2]}/master.m3u8", query);
        source.TranscodingUrl = converted;
        source.TranscodingContainer = profile.Container;
        source.TranscodingSubProtocol = MediaStreamProtocol.hls;
        source.SupportsDirectPlay = false;
        source.SupportsDirectStream = false;
        return true;
    }

    private static string[] Split(string? value) => (value ?? "")
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}
