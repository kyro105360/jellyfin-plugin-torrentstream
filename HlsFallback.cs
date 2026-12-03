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
    internal static bool TryConvert(MediaSourceInfo source, TranscodingProfile[] profiles) =>
        TryConvert(source, profiles, out _);

    internal static bool TryConvert(MediaSourceInfo source, TranscodingProfile[] profiles, out string reason)
    {
        reason = "converted";
        var url = source.TranscodingUrl;
        if (!source.SupportsTranscoding) return Reject("transcoding-disabled", out reason);
        if (string.IsNullOrWhiteSpace(url)) return Reject("missing-transcoding-url", out reason);
        if (!string.IsNullOrWhiteSpace(source.LiveStreamId)) return Reject("live-source", out reason);
        var question = url.IndexOf('?');
        if (question <= 0) return Reject("missing-url-query", out reason);
        if (url.Contains('#')) return Reject("url-fragment", out reason);
        var path = url[..question];
        var pieces = path.Split('/');
        if (pieces.Length != 4 || pieces[0] != ""
            || !pieces[1].Equals("videos", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(pieces[2], out _)
            || !(pieces[3].Equals("stream", StringComparison.OrdinalIgnoreCase)
                || pieces[3].StartsWith("stream.", StringComparison.OrdinalIgnoreCase)))
            return Reject("unexpected-progressive-route", out reason);
        var query = QueryHelpers.ParseQuery(url[question..]);
        if (query.Any(p => p.Value.Count != 1)) return Reject("duplicate-query-value", out reason);
        string? Get(string key) => query.TryGetValue(key, out var value) ? value.ToString() : null;
        if (string.IsNullOrWhiteSpace(source.Id)) return Reject("missing-source-id", out reason);
        if (!string.Equals(Get("MediaSourceId"), source.Id, StringComparison.OrdinalIgnoreCase))
            return Reject("source-id-mismatch", out reason);
        if (string.Equals(Get("Static"), "true", StringComparison.OrdinalIgnoreCase))
            return Reject("static-stream", out reason);
        if (!string.IsNullOrWhiteSpace(Get("Params"))) return Reject("packed-params", out reason);
        if (!string.IsNullOrWhiteSpace(Get("LiveStreamId"))) return Reject("live-stream-query", out reason);
        // Embedded subtitles have different container rules. Leave them alone.
        // External/burn-in subtitles and all native codec limits are retained.
        if (string.Equals(Get("SubtitleMethod"), "Embed", StringComparison.OrdinalIgnoreCase))
            return Reject("embedded-subtitles", out reason);
        var video = Split(Get("VideoCodec"));
        var audio = Split(Get("AudioCodec"));
        if (video.Length == 0) return Reject("missing-video-codec", out reason);
        if (!video.Contains(source.VideoStream?.Codec ?? "", StringComparer.OrdinalIgnoreCase))
            return Reject("source-video-codec-not-negotiated", out reason);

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
        if (profile is null) return Reject("no-matching-hls-codec-profile", out reason);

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

    private static bool Reject(string value, out string reason)
    {
        reason = value;
        return false;
    }

    // Diagnostic data is limited to known codec/container labels and fixed
    // route categories. No raw URLs, query keys/values, IDs, names or tokens.
    private static readonly HashSet<string> KnownCodecs = new(
        "h264,hevc,h265,av1,vp8,vp9,mpeg2video,mpeg4,vc1,theora,mjpeg,copy,aac,ac3,eac3,mp3,mp2,opus,vorbis,flac,alac,dts,truehd,pcm_s16le,pcm_s24le,pcm_s32le,pcm_f32le,wma,wmav2,wmapro,mp1,ac4".Split(','),
        StringComparer.OrdinalIgnoreCase);

    internal static string SafeCodecs(string? value)
    {
        var codecs = Split(value);
        if (codecs.Length == 0) return "none";
        return string.Join(",", codecs.Take(24).Select(c =>
            KnownCodecs.Contains(c) ? c.ToLowerInvariant() : "other"))
            + (codecs.Length > 24 ? ",more" : "");
    }

    internal static string DescribeProfiles(IEnumerable<TranscodingProfile> profiles)
    {
        var candidates = profiles.Where(p => p is not null && p.Protocol == MediaStreamProtocol.hls
            && p.Type == DlnaProfileType.Video && p.Context == EncodingContext.Streaming).ToArray();
        return candidates.Length == 0 ? "none" : string.Join(" | ", candidates.Take(12).Select(p =>
            (string.Equals(p.Container, "mp4", StringComparison.OrdinalIgnoreCase) ? "mp4"
                : string.Equals(p.Container, "ts", StringComparison.OrdinalIgnoreCase) ? "ts" : "other")
            + ":v=" + SafeCodecs(p.VideoCodec) + ":a=" + SafeCodecs(p.AudioCodec)))
            + (candidates.Length > 12 ? " | more" : "");
    }

    internal static string Describe(MediaSourceInfo source)
    {
        var url = source.TranscodingUrl;
        var route = "missing";
        var video = "none";
        var audio = "none";
        var duplicateValues = false;
        var queryPresent = false;
        if (!string.IsNullOrWhiteSpace(url))
        {
            var q = url.IndexOf('?');
            var path = q < 0 ? url : url[..q];
            var shape = path.StartsWith('/') ? "relative" : "non-relative";
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var leaf = segments.LastOrDefault() ?? "";
            var kind = leaf.Equals("stream", StringComparison.OrdinalIgnoreCase) ? "stream"
                : leaf.Equals("stream.mkv", StringComparison.OrdinalIgnoreCase) ? "stream.mkv"
                : leaf.Equals("stream.mp4", StringComparison.OrdinalIgnoreCase) ? "stream.mp4"
                : leaf.Equals("stream.ts", StringComparison.OrdinalIgnoreCase) ? "stream.ts"
                : leaf.StartsWith("stream.", StringComparison.OrdinalIgnoreCase) ? "stream.other"
                : leaf.Equals("master.m3u8", StringComparison.OrdinalIgnoreCase) ? "master.m3u8" : "other";
            route = shape + "/" + (segments.Length > 0 && segments[0].Equals("videos", StringComparison.OrdinalIgnoreCase)
                ? "videos" : "other") + "/" + (segments.Length > 1 && Guid.TryParse(segments[1], out _) ? "guid" : "other")
                + "/" + kind + ";segments=" + segments.Length.ToString(CultureInfo.InvariantCulture);
            if (q >= 0)
            {
                queryPresent = true;
                var query = QueryHelpers.ParseQuery(url[q..]);
                duplicateValues = query.Any(p => p.Value.Count != 1);
                video = SafeCodecs(query.TryGetValue("VideoCodec", out var v) ? v.ToString() : null);
                audio = SafeCodecs(query.TryGetValue("AudioCodec", out var a) ? a.ToString() : null);
            }
        }
        return $"route={route}; query={queryPresent}; duplicateValues={duplicateValues}; sourceVideo={SafeCodecs(source.VideoStream?.Codec)}; video={video}; audio={audio}";
    }

    private static string[] Split(string? value) => (value ?? "")
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}
