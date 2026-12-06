using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Jellyfin.Plugin.SeerrStream;

internal static class ResponsePolicy
{
    internal const int MaximumBodyBytes = 2 * 1024 * 1024;

    internal static bool TryDetailPath(string? path, out int tmdbId, out bool isSeries)
    {
        tmdbId = 0;
        isSeries = path?.StartsWith("tv/", StringComparison.OrdinalIgnoreCase) == true;
        if (!isSeries && path?.StartsWith("movie/", StringComparison.OrdinalIgnoreCase) != true) return false;
        return int.TryParse(path.AsSpan(isSeries ? 3 : 6), NumberStyles.None, CultureInfo.InvariantCulture, out tmdbId) && tmdbId > 0;
    }

    // Null means pass through the original bytes exactly. Changes are confined
    // to the current detail response; Seerr's records are never written.
    internal static async Task<byte[]?> EnrichAsync(byte[] original, int tmdbId, Func<int?, Task<Guid?>> lookup,
        Func<Guid, int?, Task<bool>>? holdExisting = null, bool isSeries = false,
        Func<Guid, int?, Task<bool?>>? validateExisting = null)
    {
        if (original.Length > MaximumBodyBytes || original.Length == 0) return null;
        if (JsonNode.Parse(original) is not JsonObject root
            || root["id"] is not JsonValue rootId || !rootId.TryGetValue<int>(out var actualId) || actualId != tmdbId
            || root["mediaInfo"] is not JsonObject info) return null;
        int? tvdbId = isSeries && info["tvdbId"] is JsonValue tvdb
            && tvdb.TryGetValue<int>(out var number) && number > 0 ? number : null;
        if (!Missing(info["jellyfinMediaId"]) || !Missing(info["jellyfinMediaId4k"]))
        {
            var changed = false;
            if (validateExisting is not null)
            {
                changed |= await ClearStaleId(info, "jellyfinMediaId", "status", validateExisting, isSeries, tvdbId);
                changed |= await ClearStaleId(info, "jellyfinMediaId4k", "status4k", validateExisting, isSeries, tvdbId);
            }
            if (holdExisting is not null)
            {
                changed |= await HoldUnreadyId(info, "jellyfinMediaId", "status", holdExisting, isSeries, tvdbId);
                changed |= await HoldUnreadyId(info, "jellyfinMediaId4k", "status4k", holdExisting, isSeries, tvdbId);
            }
            return changed ? JsonSerializer.SerializeToUtf8Bytes(root) : null;
        }
        // A returning series can have a season downloading while its overall status is partially available.
        string? field = Processing(info, "status", isSeries) ? "jellyfinMediaId"
            : Processing(info, "status4k", isSeries) ? "jellyfinMediaId4k" : null;
        if (field is null) return null;
        var match = await lookup(tvdbId);
        if (match is null || match == Guid.Empty) return null;
        // Core uses ?? rather than an empty-string check for the HD preference.
        // A blank HD string would mask a 4K id, so set HD to null in that case.
        if (field == "jellyfinMediaId4k" && info["jellyfinMediaId"] is JsonValue)
            info["jellyfinMediaId"] = null;
        info[field] = match.Value.ToString("N");
        return JsonSerializer.SerializeToUtf8Bytes(root);
    }

    private static async Task<bool> ClearStaleId(JsonObject info, string idField, string statusField,
        Func<Guid, int?, Task<bool?>> validateExisting, bool isSeries, int? tvdbId)
    {
        if (info[idField] is not JsonValue value || !value.TryGetValue<string>(out var id)
            || !Guid.TryParse(id, out var itemId) || itemId == Guid.Empty
            || await validateExisting(itemId, tvdbId) is not false) return false;

        info[idField] = null;
        // DELETED lets Moonfin offer a fresh request instead of following a dead
        // Jellyfin item ID. Processing requests remain processing while Arr catches up.
        if (info[statusField] is JsonValue status && status.TryGetValue<int>(out var code)
            && (code == 5 || (isSeries && code == 4)))
            info[statusField] = 7;
        return true;
    }

    private static async Task<bool> HoldUnreadyId(JsonObject info, string idField, string statusField,
        Func<Guid, int?, Task<bool>> holdExisting, bool isSeries, int? tvdbId)
    {
        if (info[statusField] is not JsonValue status || !status.TryGetValue<int>(out var code) || (code is not (3 or 5) && !(isSeries && code == 4))
            || info[idField] is not JsonValue value || !value.TryGetValue<string>(out var id)
            || !Guid.TryParse(id, out var itemId) || itemId == Guid.Empty || !await holdExisting(itemId, tvdbId)) return false;

        info[idField] = null;
        // The matched file is still downloading. Keep Moonfin polling this
        // view even when Seerr's library scanner already labeled it Available.
        info[statusField] = 3;
        return true;
    }

    private static bool Missing(JsonNode? node) => node is null
        || node is JsonValue value && value.TryGetValue<string>(out var s) && string.IsNullOrWhiteSpace(s);
    private static bool Processing(JsonObject info, string status, bool isSeries)
    {
        if (info[status] is not JsonValue value || !value.TryGetValue<int>(out var code)) return false;
        return code == 3 || (isSeries && code == 4 && info["seasons"] is JsonArray seasons
            && seasons.OfType<JsonObject>().Any(season => season[status] is JsonValue seasonStatus
                && seasonStatus.TryGetValue<int>(out var seasonCode) && seasonCode == 3));
    }
}
