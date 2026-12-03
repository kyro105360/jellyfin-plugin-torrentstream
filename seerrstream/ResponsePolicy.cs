using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Jellyfin.Plugin.SeerrStream;

internal static class ResponsePolicy
{
    internal const int MaximumBodyBytes = 2 * 1024 * 1024;

    internal static bool TryMoviePath(string? path, out int tmdbId)
    {
        tmdbId = 0;
        if (path is null || !path.StartsWith("movie/", StringComparison.OrdinalIgnoreCase)) return false;
        return int.TryParse(path.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out tmdbId) && tmdbId > 0;
    }

    // Null means pass through the original bytes exactly. Changes are confined
    // to the current detail response; Seerr's records are never written.
    internal static async Task<byte[]?> EnrichAsync(byte[] original, int tmdbId, Func<Task<Guid?>> lookup,
        Func<Guid, Task<bool>>? holdExisting = null)
    {
        if (original.Length > MaximumBodyBytes || original.Length == 0) return null;
        if (JsonNode.Parse(original) is not JsonObject root
            || root["id"] is not JsonValue rootId || !rootId.TryGetValue<int>(out var actualId) || actualId != tmdbId
            || root["mediaInfo"] is not JsonObject info) return null;
        if (!Missing(info["jellyfinMediaId"]) || !Missing(info["jellyfinMediaId4k"]))
        {
            if (holdExisting is null) return null;
            var heldHd = await HoldUnreadyId(info, "jellyfinMediaId", "status", holdExisting);
            var held4k = await HoldUnreadyId(info, "jellyfinMediaId4k", "status4k", holdExisting);
            return heldHd || held4k ? JsonSerializer.SerializeToUtf8Bytes(root) : null;
        }
        // Processing (3) only. Other states, including blacklisted and pending, are untouched.
        string? field = Processing(info["status"]) ? "jellyfinMediaId"
            : Processing(info["status4k"]) ? "jellyfinMediaId4k" : null;
        if (field is null) return null;
        var match = await lookup();
        if (match is null || match == Guid.Empty) return null;
        // Core uses ?? rather than an empty-string check for the HD preference.
        // A blank HD string would mask a 4K id, so set HD to null in that case.
        if (field == "jellyfinMediaId4k" && info["jellyfinMediaId"] is JsonValue)
            info["jellyfinMediaId"] = null;
        info[field] = match.Value.ToString("N");
        return JsonSerializer.SerializeToUtf8Bytes(root);
    }

    private static async Task<bool> HoldUnreadyId(JsonObject info, string idField, string statusField,
        Func<Guid, Task<bool>> holdExisting)
    {
        if (info[statusField] is not JsonValue status || !status.TryGetValue<int>(out var code) || code is not (3 or 5)
            || info[idField] is not JsonValue value || !value.TryGetValue<string>(out var id)
            || !Guid.TryParse(id, out var itemId) || itemId == Guid.Empty || !await holdExisting(itemId)) return false;

        info[idField] = null;
        // The matched file is still downloading. Keep Moonfin polling this
        // view even when Seerr's library scanner already labeled it Available.
        info[statusField] = 3;
        return true;
    }

    private static bool Missing(JsonNode? node) => node is null
        || node is JsonValue value && value.TryGetValue<string>(out var s) && string.IsNullOrWhiteSpace(s);
    private static bool Processing(JsonNode? node) => node is JsonValue value
        && value.TryGetValue<int>(out var status) && status == 3;
}
