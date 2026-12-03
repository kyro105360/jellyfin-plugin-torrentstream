using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.SeerrStream;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;

var item = Guid.NewGuid();
var user = Guid.NewGuid();
byte[] Body(string info) => Encoding.UTF8.GetBytes("{\"id\":123,\"title\":\"Test\",\"mediaInfo\":" + info + "}");
void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

var processing = Body("""{"status":3,"status4k":1,"jellyfinMediaId":null,"requests":[{"id":2,"status":2}]}""");
var result = await ResponsePolicy.EnrichAsync(processing, 123, () => Task.FromResult<Guid?>(item));
Check(result != null, "Processing movie not enriched");
var expected = JsonNode.Parse(processing)!;
expected["mediaInfo"]!["jellyfinMediaId"] = item.ToString("N");
Check(JsonNode.DeepEquals(expected, JsonNode.Parse(result!)), "Changed fields other than ID");

var existingMovie = Body($$"""{"status":5,"status4k":1,"jellyfinMediaId":"{{item:N}}","requests":[{"id":2,"status":2}]}""");
var heldMovie = await ResponsePolicy.EnrichAsync(existingMovie, 123, () => throw new Exception("unexpected lookup"),
    id => Task.FromResult(id == item));
var heldExpected = JsonNode.Parse(existingMovie)!;
heldExpected["mediaInfo"]!["status"] = 3;
heldExpected["mediaInfo"]!["jellyfinMediaId"] = null;
Check(JsonNode.DeepEquals(heldExpected, JsonNode.Parse(heldMovie!)), "Unready ID was not held with processing status");
Check(await ResponsePolicy.EnrichAsync(existingMovie, 123, () => throw new Exception("unexpected lookup"),
    _ => Task.FromResult(false)) is null, "Ready, completed or unknown file should keep its ID");
var otherItem = Guid.NewGuid();
var twoVersions = Body($$"""{"status":5,"status4k":5,"jellyfinMediaId":"{{item:N}}","jellyfinMediaId4k":"{{otherItem:N}}"}""");
var heldHd = await ResponsePolicy.EnrichAsync(twoVersions, 123, () => throw new Exception("unexpected lookup"),
    id => Task.FromResult(id == item));
var remaining = JsonNode.Parse(heldHd!)!["mediaInfo"]!;
Check(remaining["jellyfinMediaId"] is null && remaining["jellyfinMediaId4k"]!.GetValue<string>() == otherItem.ToString("N")
    && remaining["status4k"]!.GetValue<int>() == 5, "Unready HD source masked or changed the ready 4K version");

foreach (var info in new[] {
    "null", "{}", """{"status":1}""", """{"status":2}""", """{"status":4}""",
    """{"status":5}""", """{"status":6}""", """{"status":3,"jellyfinMediaId":"existing"}""",
    """{"status":3,"jellyfinMediaId4k":"existing"}""", """{"status":3,"jellyfinMediaId":42}"""
})
    Check(await ResponsePolicy.EnrichAsync(Body(info), 123, () => throw new Exception("unexpected lookup")) is null, "Modified unrelated state");
Check(await ResponsePolicy.EnrichAsync(processing, 124, () => throw new Exception("wrong title")) is null, "Wrong TMDB ID");
Check(await ResponsePolicy.EnrichAsync(processing, 123, () => Task.FromResult<Guid?>(null)) is null, "No match must pass through");
Check(await ResponsePolicy.EnrichAsync(processing, 123, () => Task.FromResult<Guid?>(Guid.Empty)) is null, "Empty GUID");
Check(await ResponsePolicy.EnrichAsync(new byte[ResponsePolicy.MaximumBodyBytes + 1], 123, () => Task.FromResult<Guid?>(item)) is null, "Oversized response");
var fourK = await ResponsePolicy.EnrichAsync(Body("""{"status":1,"status4k":3,"jellyfinMediaId":""}"""), 123, () => Task.FromResult<Guid?>(item));
Check(JsonNode.Parse(fourK!)!["mediaInfo"]!["jellyfinMediaId4k"]!.GetValue<string>() == item.ToString("N"), "4K ID");
Check(JsonNode.Parse(fourK!)!["mediaInfo"]!["jellyfinMediaId"] is null, "Empty HD masks 4K");
Check(ResponsePolicy.TryMoviePath("movie/123", out var tmdb) && tmdb == 123, "Movie route");
foreach (var path in new[] { "tv/123", "movie/123/related", "movie/-1", "movie/0", "discover/movie", "movie/123?x=1" })
    Check(!ResponsePolicy.TryMoviePath(path, out _), "Accepted wrong route");

async Task RunFilter(byte[] original, bool authenticated = true, int status = 200, string path = "movie/123",
    string method = "GET", string controller = "SeerrProxy", string action = "ProxyGet", string contentType = "application/json",
    bool fails = false, bool match = true, bool enrich = false, bool hold = false)
{
    var http = new DefaultHttpContext();
    http.Request.Method = method;
    http.Response.StatusCode = status;
    http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", user.ToString())], authenticated ? "test" : null));
    var descriptor = new ControllerActionDescriptor { ControllerName = controller, ActionName = action };
    var routes = new RouteData();
    routes.Values["path"] = path;
    var ctx = new ActionContext(http, routes, descriptor, new ModelStateDictionary());
    var file = new FileContentResult(original, contentType)
    {
        EntityTag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue("\"original\""),
        LastModified = DateTimeOffset.UnixEpoch,
    };
    var filters = new List<IFilterMetadata>();
    var executing = new ResultExecutingContext(ctx, filters, file, new object());
    var calls = 0;
    var fake = new FakeLookup((u, t) =>
    {
        Check(u == user && t == 123, "Incorrect user/title lookup");
        calls++;
        if (fails) throw new IOException("mock failure");
        return match ? item : null;
    }, (u, t, id) =>
    {
        Check(u == user && t == 123 && id == item, "Incorrect existing ID lookup");
        return hold;
    });
    var filter = new SeerrResultFilter(fake, NullLogger<SeerrResultFilter>.Instance);
    var nextCalls = 0;
    await filter.OnResultExecutionAsync(executing, () =>
    {
        nextCalls++;
        return Task.FromResult(new ResultExecutedContext(ctx, filters, file, new object()));
    });
    Check(nextCalls == 1, "Result pipeline not executed exactly once");
    if (calls == 1 || hold)
    {
        Check(http.Response.Headers.CacheControl.ToString() == "private, no-store", "Processing response can be cached");
        Check(file.EntityTag is null && file.LastModified is null, "Processing response still has cache validators");
    }
    else
    {
        Check(file.EntityTag is not null && file.LastModified.HasValue, "Unrelated response lost cache validators");
    }
    if (enrich)
    {
        Check(calls == 1 && !original.SequenceEqual(file.FileContents), "Expected response enrichment");
        Check(http.Response.Headers.CacheControl.ToString() == "private, no-store", "Missing private cache control");
    }
    else if (hold) Check(JsonNode.DeepEquals(heldExpected, JsonNode.Parse(file.FileContents)), "Existing ID rewrite did not reach the response");
    else Check(ReferenceEquals(original, file.FileContents), "Response not preserved");
}
await RunFilter(processing, enrich: true);
await RunFilter(processing, authenticated: false);
await RunFilter(processing, status: 403);
await RunFilter(processing, path: "tv/123");
await RunFilter(processing, method: "POST");
await RunFilter(processing, controller: "Other");
await RunFilter(processing, action: "ProxyPost");
await RunFilter(processing, contentType: "text/html");
await RunFilter(processing, fails: true);
await RunFilter(processing, match: false);
await RunFilter(existingMovie, hold: true);
await RunFilter(existingMovie);
await RunFilter(Body("""{"status":5,"jellyfinMediaId":"existing"}"""));
await RunFilter(Encoding.UTF8.GetBytes("{not json"));
Console.WriteLine("SeerrStream response regression tests passed.");

sealed class FakeLookup(Func<Guid, int, Guid?> find, Func<Guid, int, Guid, bool> hold) : IMovieLookup
{
    public Task<Guid?> Find(Guid userId, int tmdbId, CancellationToken ct) => Task.FromResult(find(userId, tmdbId));
    public Task<bool> HoldExisting(Guid userId, int tmdbId, Guid itemId, CancellationToken ct) => Task.FromResult(hold(userId, tmdbId, itemId));
}
