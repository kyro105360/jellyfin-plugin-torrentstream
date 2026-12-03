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
