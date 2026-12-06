using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SeerrStream;

internal interface IMovieLookup
{
    Task<Guid?> Find(Guid userId, int tmdbId, CancellationToken ct);
    Task<bool> HoldExisting(Guid userId, int tmdbId, Guid itemId, CancellationToken ct);
    Task<bool?> ValidateExisting(Guid userId, int tmdbId, Guid itemId, CancellationToken ct)
        => Task.FromResult<bool?>(null);
}

internal interface ISeriesLookup
{
    Task<Guid?> Find(Guid userId, int tmdbId, int? tvdbId, CancellationToken ct);
    Task<bool> HoldExisting(Guid userId, int tmdbId, int? tvdbId, Guid itemId, CancellationToken ct);
    Task<bool?> ValidateExisting(Guid userId, int tmdbId, int? tvdbId, Guid itemId, CancellationToken ct)
        => Task.FromResult<bool?>(null);
}

internal sealed class SeerrResultFilter(IMovieLookup movies, ISeriesLookup series, ILogger<SeerrResultFilter> log) : IAsyncResultFilter
{
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        // Moonbase returns FileContentResult after its own authentication and parental checks.
        // No middleware buffering, duplicate routes, credentials or mutation of Seerr itself.
        try
        {
            var http = context.HttpContext;
            if (context.ActionDescriptor is ControllerActionDescriptor action
                && action.ControllerName == "SeerrProxy" && action.ActionName == "ProxyGet"
                && string.Equals(http.Request.Method, "GET", StringComparison.OrdinalIgnoreCase)
                && http.Response.StatusCode == 200
                && http.User.Identity?.IsAuthenticated == true
                && Guid.TryParse(http.User.FindFirst("Jellyfin-UserId")?.Value, out var userId) && userId != Guid.Empty
                && ResponsePolicy.TryDetailPath(context.RouteData.Values["path"]?.ToString(), out var tmdbId, out var isSeries)
                && context.Result is FileContentResult file
                && file.ContentType.Contains("json", StringComparison.OrdinalIgnoreCase)
                && !http.RequestAborted.IsCancellationRequested)
            {
                void NoStore()
                {
                    file.EntityTag = null;
                    file.LastModified = null;
                    http.Response.Headers.Remove("ETag");
                    http.Response.Headers.Remove("Last-Modified");
                    http.Response.Headers["Cache-Control"] = "private, no-store";
                }

                var bytes = await ResponsePolicy.EnrichAsync(file.FileContents, tmdbId, tvdbId =>
                {
                    // Processing may gain a playable ID on the next poll.
                    NoStore();
                    return isSeries ? series.Find(userId, tmdbId, tvdbId, http.RequestAborted)
                        : movies.Find(userId, tmdbId, http.RequestAborted);
                }, (itemId, tvdbId) => isSeries ? series.HoldExisting(userId, tmdbId, tvdbId, itemId, http.RequestAborted)
                    : movies.HoldExisting(userId, tmdbId, itemId, http.RequestAborted), isSeries,
                    (itemId, tvdbId) => isSeries ? series.ValidateExisting(userId, tmdbId, tvdbId, itemId, http.RequestAborted)
                        : movies.ValidateExisting(userId, tmdbId, itemId, http.RequestAborted));
                if (bytes is not null)
                {
                    NoStore();
                    file.FileContents = bytes;
                    http.Response.ContentLength = null;
                    log.LogDebug("SeerrStream updated Play availability for TMDB {TmdbId}", tmdbId);
                }
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "SeerrStream lookup failed; leaving Moonbase response unchanged");
        }
        await next();
    }
}
