using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using System.Globalization;

namespace Jellyfin.Plugin.SeerrStream;

internal sealed class MovieLookup(ILibraryManager library, IUserManager users) : IMovieLookup
{
    public Guid? Find(Guid userId, int tmdbId)
    {
        var user = users.GetUserById(userId);
        if (user is null) return null;
        var id = tmdbId.ToString(CultureInfo.InvariantCulture);
        var query = new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Movie],
            Recursive = true,
            IsVirtualItem = false,
            HasAnyProviderId = new Dictionary<string, string> { ["Tmdb"] = id }
        };
        // Only a unique, visible, existing local movie. Never guess among versions
        // or reveal an item from a library outside the authenticated user's scope.
        var matches = library.GetItemList(query)
            .Where(item => item.Id != Guid.Empty && item.IsVisible(user)
                && item.ProviderIds.TryGetValue("Tmdb", out var providerId)
                && providerId == id && !string.IsNullOrWhiteSpace(item.Path)
                && File.Exists(item.Path))
            .Select(item => item.Id).Distinct().Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
}
