using System.Security.Claims;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.TorrentStream;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;

static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
static MediaSourceInfo Source(string id, string codec) => new()
{
    Id = id, MediaStreams = [new MediaStream { Type = MediaStreamType.Video, Codec = codec }]
};
static TranscodingProfile Profile(MediaStreamProtocol protocol, string container, string codecs,
    DlnaProfileType type = DlnaProfileType.Video) => new()
{
    Type = type, Context = EncodingContext.Streaming, Protocol = protocol,
    Container = container, VideoCodec = codecs, AudioCodec = "aac", SegmentLength = 6
};
var incomplete = Source("incomplete", "hevc");
incomplete.Protocol = MediaProtocol.Http;
incomplete.SupportsTranscoding = true;
var complete = Source("complete", "h264");
var progressive = Profile(MediaStreamProtocol.http, "mkv", "hevc,h264");
var hls = Profile(MediaStreamProtocol.hls, "mp4", "hevc,h264");
var other = Profile(MediaStreamProtocol.hls, "ts", "h264");
var audio = Profile(MediaStreamProtocol.http, "mp3", "", DlnaProfileType.Audio);
TranscodingProfile[] original = [progressive, hls, other, audio];
var profile = new DeviceProfile { TranscodingProfiles = original };
var preference = new HlsRequest(profile, null);
Check(preference.Prefer([incomplete], [incomplete]), "Expected HLS for incomplete HEVC");
Check(profile.TranscodingProfiles.SequenceEqual(new[] { hls, audio }), "Removed compatible/non-video profile or retained progressive profile");
Check(hls.SegmentLength == 6 && hls.VideoCodec == "hevc,h264", "Altered capability or segment length");
preference.Restore();
Check(ReferenceEquals(profile.TranscodingProfiles, original), "Profile was not restored");
Check(!new HlsRequest(profile, null).Prefer([complete], []), "Completed file modified");
Check(!new HlsRequest(profile, null).Prefer([incomplete, complete], [incomplete]), "Mixed versions modified");
Check(!new HlsRequest(profile, "complete").Prefer([incomplete, complete], [incomplete]), "Selected completed version modified");
var selected = new HlsRequest(profile, "incomplete");
Check(selected.Prefer([incomplete, complete], [incomplete]), "Selected incomplete version ignored");
selected.Restore();
Check(!new HlsRequest(profile, "unknown").Prefer([incomplete], [incomplete]), "Unknown version modified");
Check(!new HlsRequest(profile, null).Prefer([Source("x", "av1")], []), "Unknown codec modified");
var av1 = Source("av1", "av1");
Check(!new HlsRequest(profile, null).Prefer([av1], [av1]), "Invented client HLS codec");
var unknown = new MediaSourceInfo { Id = "unknown" };
Check(!new HlsRequest(profile, null).Prefer([unknown], [unknown]), "Missing codec modified");
var unsupported = new DeviceProfile { TranscodingProfiles = [progressive, other] };
Check(!new HlsRequest(unsupported, null).Prefer([incomplete], [incomplete]), "Forced incompatible HLS");
var noHls = new DeviceProfile { TranscodingProfiles = [progressive] };
Check(!new HlsRequest(noHls, null).Prefer([incomplete], [incomplete]), "Invented HLS profile");

// The final negotiated response may still be progressive even after profile preference.
var itemId = Guid.NewGuid().ToString("N");
var progressiveUrl = $"/videos/{itemId}/stream.mkv?MediaSourceId=incomplete&VideoCodec=hevc&AudioCodec=aac&AudioStreamIndex=3&ApiKey=test%2Btoken&AllowVideoStreamCopy=true&MaxWidth=3840&StartTimeTicks=10000";
incomplete.TranscodingUrl = progressiveUrl;
var fallbackRequest = new HlsRequest(profile, null);
Check(fallbackRequest.Prefer([incomplete], [incomplete]), "Could not establish fallback eligibility");
Check(fallbackRequest.ConvertProgressive(incomplete), "Progressive response not converted");
Check(incomplete.TranscodingUrl!.StartsWith($"/videos/{itemId}/master.m3u8?", StringComparison.Ordinal), "Wrong HLS route");
var convertedQuery = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(incomplete.TranscodingUrl.Split('?')[1]);
Check(convertedQuery["SegmentContainer"] == "mp4" && convertedQuery["SegmentLength"] == "6", "Wrong HLS settings");
Check(convertedQuery["ApiKey"] == "test+token" && convertedQuery["AudioStreamIndex"] == "3" && convertedQuery["MaxWidth"] == "3840" && convertedQuery["StartTimeTicks"] == "10000", "Native stream settings changed");
Check(incomplete.TranscodingSubProtocol == MediaStreamProtocol.hls && incomplete.TranscodingContainer == "mp4", "Incorrect HLS metadata");
Check(!fallbackRequest.ConvertProgressive(incomplete), "Already-HLS route changed");
complete.TranscodingUrl = progressiveUrl;
Check(!fallbackRequest.ConvertProgressive(complete), "Unselected completed source changed");
incomplete.TranscodingUrl = progressiveUrl.Replace("AudioCodec=aac","AudioCodec=flac");
Check(!fallbackRequest.ConvertProgressive(incomplete, out var mismatchReason) && mismatchReason == "no-matching-hls-codec-profile", "Unsupported audio codec changed or incorrect rejection reason");
var diagnostic = HlsFallback.Describe(incomplete);
Check(diagnostic.Contains("sourceVideo=hevc; video=hevc; audio=flac") && diagnostic.Contains("relative/videos/guid/stream.mkv"), "Missing safe codec or route diagnostics");
Check(!diagnostic.Contains("test%2Btoken") && !diagnostic.Contains("test+token") && !diagnostic.Contains(itemId) && !diagnostic.Contains("ApiKey"), "Diagnostic leaked URL data");
Check(HlsFallback.DescribeProfiles([hls, other]) == "mp4:v=hevc,h264:a=aac | ts:v=h264:a=aac", "Missing advertised profile diagnostics");
Check(HlsFallback.SafeCodecs("hevc,secret-token") == "hevc,other", "Unrecognized codec not redacted");
incomplete.TranscodingUrl = progressiveUrl + "&SubtitleMethod=Embed";
Check(!fallbackRequest.ConvertProgressive(incomplete, out var subtitleReason) && subtitleReason == "embedded-subtitles", "Embedded subtitle route changed or incorrect reason");
incomplete.TranscodingUrl = progressiveUrl + "&Static=true";
Check(!fallbackRequest.ConvertProgressive(incomplete, out var staticReason) && staticReason == "static-stream", "Static route changed or incorrect reason");
incomplete.TranscodingUrl = progressiveUrl.Replace("MediaSourceId=incomplete","MediaSourceId=other");
Check(!fallbackRequest.ConvertProgressive(incomplete, out var sourceReason) && sourceReason == "source-id-mismatch", "Wrong media source changed or incorrect reason");
incomplete.TranscodingUrl = progressiveUrl + "&VideoCodec=hevc";
Check(!fallbackRequest.ConvertProgressive(incomplete, out var duplicateReason) && duplicateReason == "duplicate-query-value", "Duplicate query accepted or incorrect reason");
incomplete.TranscodingUrl = progressiveUrl.Replace("/videos/", "/base/videos/");
Check(!fallbackRequest.ConvertProgressive(incomplete, out var routeReason) && routeReason == "unexpected-progressive-route", "Unexpected route accepted or incorrect reason");
incomplete.TranscodingUrl = null;
fallbackRequest.Restore();

async Task FilterTest(string method, bool authenticated, string controller, bool expect)
{
    var http = new DefaultHttpContext();
    http.Request.Method = method;
    http.User = new ClaimsPrincipal(new ClaimsIdentity(authenticated ? "test" : null));
    var action = new ControllerActionDescriptor { ControllerName = controller, ActionName = "GetPostedPlaybackInfo" };
    var ctx = new ActionContext(http, new RouteData(), action, new ModelStateDictionary());
    var filters = new List<IFilterMetadata>();
    var args = new Dictionary<string, object?> { ["playbackInfoDto"] = new Jellyfin.Api.Models.MediaInfoDtos.PlaybackInfoDto { DeviceProfile = profile } };
    var executing = new ActionExecutingContext(ctx, filters, args, new object());
    var count = 0;
    await new HlsRequestFilter(NullLogger<HlsRequestFilter>.Instance).OnActionExecutionAsync(executing, () =>
    {
        count++;
        Check(http.Items.ContainsKey(HlsRequest.Key) == expect, "Incorrect request scope");
        if (expect)
        {
            var request = (HlsRequest)http.Items[HlsRequest.Key]!;
            Check(request.Prefer([incomplete], [incomplete]), "Request scope failed");
            Check(profile.TranscodingProfiles.SequenceEqual(new[] { hls, audio }), "Profile not changed before native negotiation");
        }
        return Task.FromResult(new ActionExecutedContext(ctx, filters, new object())
        {
            Result = new ObjectResult(new PlaybackInfoResponse { MediaSources = [incomplete] })
        });
    });
    Check(count == 1 && !http.Items.ContainsKey(HlsRequest.Key), "Request scope leaked");
    Check(ReferenceEquals(profile.TranscodingProfiles, original), "Profile not restored after action");
}
await FilterTest("POST", true, "MediaInfo", true);
await FilterTest("GET", true, "MediaInfo", false);
await FilterTest("POST", false, "MediaInfo", false);
await FilterTest("POST", true, "Other", false);

// Jellyfin 12.4 clones the redirected source, then requires either remux or
// video transcoding capability to choose the HLS profile. Only the existing
// remux capability should be available during this action.
async Task RemuxPlanningTest(bool previouslyAllowed)
{
    var source = Source("remux", "hevc");
    source.Protocol = MediaProtocol.Http;
    source.SupportsTranscoding = false;
    source.SupportsDirectPlay = false;
    source.SupportsDirectStream = false;
    var resultSource = Source(source.Id, "hevc");
    resultSource.Protocol = MediaProtocol.Http;
    var http = new DefaultHttpContext();
    http.Request.Method = "POST";
    http.User = new ClaimsPrincipal(new ClaimsIdentity("test"));
    var action = new ControllerActionDescriptor { ControllerName = "MediaInfo", ActionName = "GetPostedPlaybackInfo" };
    var ctx = new ActionContext(http, new RouteData(), action, new ModelStateDictionary());
    var filters = new List<IFilterMetadata>();
    var args = new Dictionary<string, object?> { ["playbackInfoDto"] = new Jellyfin.Api.Models.MediaInfoDtos.PlaybackInfoDto { DeviceProfile = profile } };
    var executing = new ActionExecutingContext(ctx, filters, args, new object());
    await new HlsRequestFilter(NullLogger<HlsRequestFilter>.Instance).OnActionExecutionAsync(executing, () =>
    {
        var request = (HlsRequest)http.Items[HlsRequest.Key]!;
        Check(request.Prefer([source], [source], previouslyAllowed ? [source] : []), "Expected HLS preference");
        Check(!source.SupportsTranscoding && !source.SupportsDirectPlay, "Broadened video permissions");
        Check(source.SupportsDirectStream == previouslyAllowed, "Remux planning did not reflect the original capability");
        resultSource.SupportsDirectStream = source.SupportsDirectStream;
        return Task.FromResult(new ActionExecutedContext(ctx, filters, new object())
        {
            Result = new ObjectResult(new PlaybackInfoResponse { MediaSources = [resultSource] })
        });
    });
    Check(!source.SupportsDirectStream && !resultSource.SupportsDirectStream, "Remux planning leaked outside negotiation");
}
await RemuxPlanningTest(true);
await RemuxPlanningTest(false);
Console.WriteLine("PASS: HLS preference, codec support, completed/mixed sources, selected source, request scope and restoration");

namespace Jellyfin.Api.Models.MediaInfoDtos
{
    // Exact action argument shape expected by the filter; no Jellyfin.Api dependency.
    public sealed class PlaybackInfoDto
    {
        public DeviceProfile? DeviceProfile { get; set; }
        public string? MediaSourceId { get; set; }
        public string? LiveStreamId { get; set; }
    }
}
