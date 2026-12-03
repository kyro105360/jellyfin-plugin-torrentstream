using Jellyfin.Data.Enums;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TorrentStream;

// Capture only the POSTed request-local profile. Never change a registered
// device profile, a global server setting, or a client capability declaration.
internal sealed class HlsRequest
{
    internal static readonly object Key = new();
    private readonly DeviceProfile _profile;
    private readonly string? _selectedId;
    private readonly TranscodingProfile[] _original;
    private readonly HashSet<string> _eligibleIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MediaSourceInfo> _remuxPlanning = [];
    private TranscodingProfile[] _hls = [];
    internal bool Applied { get; private set; }
    internal bool Considered { get; private set; }
    internal string PreferenceReason { get; private set; } = "not-considered";
    internal string AdvertisedProfiles => HlsFallback.DescribeProfiles(_original ?? []);
    internal string EligibleProfiles => HlsFallback.DescribeProfiles(_hls);

    internal HlsRequest(DeviceProfile profile, string? selectedId)
    {
        _profile = profile;
        _selectedId = selectedId;
        _original = profile.TranscodingProfiles;
    }

    internal bool Prefer(IReadOnlyList<MediaSourceInfo> sources, IReadOnlyList<MediaSourceInfo> redirected,
        IReadOnlyList<MediaSourceInfo>? remuxable = null)
    {
        if (Considered) return Applied;
        var selected = sources.Where(s => string.IsNullOrWhiteSpace(_selectedId)
            || string.Equals(s.Id, _selectedId, StringComparison.OrdinalIgnoreCase)).ToArray();
        // A request may contain alternate versions. Never alter negotiation
        // for a completed/non-torrent version just to favor another version.
        if (selected.Length == 0 || selected.Any(s => !redirected.Contains(s))) return false;
        Considered = true;
        var codecs = selected.Select(s => s.VideoStream?.Codec).ToArray();
        if (codecs.Any(string.IsNullOrWhiteSpace)) { PreferenceReason = "missing-source-video-codec"; return false; }
        if (_original is null || _original.Length == 0) { PreferenceReason = "no-transcoding-profiles"; return false; }

        static bool VideoStreaming(TranscodingProfile p) =>
            p.Type == DlnaProfileType.Video && p.Context == EncodingContext.Streaming;
        static bool Advertises(TranscodingProfile p, string? codec) =>
            !string.IsNullOrWhiteSpace(codec) && (p.VideoCodec ?? "")
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Contains(codec, StringComparer.OrdinalIgnoreCase);

        var hls = _original.Where(p => p is not null && VideoStreaming(p)
            && p.Protocol == MediaStreamProtocol.hls
            && (string.Equals(p.Container, "ts", StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.Container, "mp4", StringComparison.OrdinalIgnoreCase))
            && !string.IsNullOrWhiteSpace(p.AudioCodec)
            && codecs.All(codec => Advertises(p, codec))).ToArray();
        if (hls.Length == 0) { PreferenceReason = "no-hls-profile-for-source-codec"; return false; }

        // Jellyfin ranks profiles by codec compatibility, not just list order.
        // Restrict video streaming to advertised HLS profiles containing the
        // existing video codecs, leaving all other profile fields unchanged.
        // Jellyfin still enforces codec constraints, bitrate and user permissions.
        _profile.TranscodingProfiles = _original
            .Where(p => p is not null && (!VideoStreaming(p) || hls.Contains(p))).ToArray();
        _hls = hls;
        foreach (var source in selected)
        {
            if (string.IsNullOrWhiteSpace(source.Id)) continue;
            _eligibleIds.Add(source.Id);
            if (remuxable?.Contains(source) != true) continue;

            // Jellyfin 12.4 uses this flag to choose a transcode profile when
            // video encoding is disabled, even though native direct stream is
            // disabled in PlaybackInfo. Restore only the original remux ability
            // for this negotiation. The HLS endpoint still enforces video copy.
            _remuxPlanning.Add(source);
            source.SupportsDirectStream = true;
        }
        Applied = true;
        PreferenceReason = "applied";
        return true;
    }

    internal bool ConvertProgressive(MediaSourceInfo source) => ConvertProgressive(source, out _);

    internal bool ConvertProgressive(MediaSourceInfo source, out string reason)
    {
        if (!Applied) { reason = PreferenceReason; return false; }
        if (string.IsNullOrWhiteSpace(source.Id) || !_eligibleIds.Contains(source.Id))
        { reason = "source-not-eligible"; return false; }
        if (source.Protocol != MediaProtocol.Http) { reason = "source-not-http"; return false; }
        return HlsFallback.TryConvert(source, _hls, out reason);
    }

    internal void HideRemuxPlanning(MediaSourceInfo source)
    {
        // Jellyfin clones the media source before negotiation.
        if (source.Protocol == MediaProtocol.Http && _remuxPlanning.Any(s =>
            string.Equals(s.Id, source.Id, StringComparison.OrdinalIgnoreCase)))
        {
            source.SupportsDirectStream = false;
        }
    }

    internal void Restore()
    {
        foreach (var source in _remuxPlanning) source.SupportsDirectStream = false;
        _remuxPlanning.Clear();
        _profile.TranscodingProfiles = _original;
    }
}

internal sealed class HlsRequestFilter(ILogger<HlsRequestFilter> log) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (context.ActionDescriptor is not ControllerActionDescriptor action
            || action.ControllerName != "MediaInfo" || action.ActionName != "GetPostedPlaybackInfo"
            || !HttpMethods.IsPost(http.Request.Method)
            || http.User.Identity?.IsAuthenticated != true
            || !context.ActionArguments.TryGetValue("playbackInfoDto", out var dto)
            || dto is null || dto.GetType().FullName != "Jellyfin.Api.Models.MediaInfoDtos.PlaybackInfoDto")
        {
            await next();
            return;
        }

        // Use framework action arguments and the shared Jellyfin.Model types
        // rather than taking a runtime dependency on Jellyfin.Api.dll.
        HlsRequest? request = null;
        try
        {
            var type = dto.GetType();
            var profile = type.GetProperty("DeviceProfile")?.GetValue(dto) as DeviceProfile;
            var id = context.ActionArguments.TryGetValue("mediaSourceId", out var sourceId)
                ? sourceId as string : null;
            id ??= type.GetProperty("MediaSourceId")?.GetValue(dto) as string;
            var live = context.ActionArguments.TryGetValue("liveStreamId", out var liveId)
                ? liveId as string : null;
            live ??= type.GetProperty("LiveStreamId")?.GetValue(dto) as string;
            if (profile is not null && string.IsNullOrWhiteSpace(live))
            {
                request = new HlsRequest(profile, id);
                http.Items[HlsRequest.Key] = request;
            }
        }
        catch (Exception ex)
        {
            log.LogDebug("TorrentStream HLS profile unavailable ({ErrorType})", ex.GetType().Name);
        }

        try
        {
            var executed = await next();
            if (request?.Considered == true)
            {
                // Report safe route categories and codec names, never raw URLs or access tokens.
                if (executed.Result is ObjectResult { Value: PlaybackInfoResponse info })
                {
                    foreach (var source in info.MediaSources) request.HideRemuxPlanning(source);
                    var converted = 0;
                    if (executed.Exception is null)
                    {
                        foreach (var source in info.MediaSources)
                        {
                            try
                            {
                                var alreadyHls = !string.IsNullOrWhiteSpace(source.TranscodingUrl)
                                    && source.TranscodingUrl.Split('?')[0].EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
                                var reason = request.PreferenceReason;
                                if (request.Applied && request.ConvertProgressive(source, out reason))
                                {
                                    converted++;
                                    continue;
                                }
                                if (!alreadyHls)
                                {
                                    // Re-evaluating a skipped conversion is unnecessary; the out reason
                                    // records the exact guard that prevented the first attempt.
                                    log.LogInformation("TorrentStream HLS diagnostic: reason={Reason}; {Details}; advertisedHls={Advertised}; eligibleHls={Eligible}",
                                        request.Applied ? reason : request.PreferenceReason,
                                        HlsFallback.Describe(source), request.AdvertisedProfiles, request.EligibleProfiles);
                                }
                            }
                            catch (Exception ex)
                            {
                                log.LogInformation("TorrentStream HLS diagnostic: reason=exception; type={ErrorType}", ex.GetType().Name);
                            }
                        }
                    }
                    var protocols = info.MediaSources.Select(s =>
                        string.IsNullOrWhiteSpace(s.TranscodingUrl) ? "none"
                        : s.TranscodingUrl.Split('?')[0].EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                            ? "hls" : "progressive");
                    log.LogInformation("TorrentStream HLS negotiation: preferred={Preferred}; output={Output}; converted={Converted}",
                        request.Applied, string.Join(",", protocols), converted);
                }
                else
                    log.LogInformation("TorrentStream HLS negotiation: preferred={Preferred}; output not available", request.Applied);
            }
        }
        finally
        {
            request?.Restore();
            http.Items.Remove(HlsRequest.Key);
        }
    }
}
