using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Extensions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Globalization;

namespace Jellyfin.Plugin.Locale;

/// <summary>
/// Finds items by their name in the user's language. The server loads this class by itself and, because
/// it is an internal provider, adds its results to those of the normal search.
/// </summary>
public class TranslatedSearch(ILibraryManager libraryManager, IUserManager userManager, TranslationStore store, ILocalizationManager localization) : IInternalSearchProvider
{
    public string Name => "Locale";

    public MetadataPluginType Type => MetadataPluginType.SearchProvider;

    public int Priority => 50;

    // SearchAsync checks the language. The server catches errors there, but not here.
    public bool CanSearch(SearchProviderQuery query) => true;

    public Task<IReadOnlyList<SearchResult>> SearchAsync(SearchProviderQuery query, CancellationToken cancellationToken)
    {
        var term = Simplify(query.SearchTerm);
        if (term.Length == 0
            || Texts.For(query.UserId, store, localization) is not { } texts
            || userManager.GetUserById(query.UserId!.Value) is not { } user)
        {
            return Task.FromResult<IReadOnlyList<SearchResult>>([]);
        }

        // Internal providers have to check themselves what the user may see.
        // ponytail: goes through all names on every search. An index pays off from about 100,000 items.
        IReadOnlyList<SearchResult> results = texts.Names()
            .Select(n => new SearchResult(n.Id, Score(Simplify(n.Name), term)))
            .Where(r => r.Score > 0)
            .OrderByDescending(r => r.Score)
            .Where(r => libraryManager.GetItemById(r.ItemId) is { } item && Matches(item, query) && MaySee(item, user))
            .Take(query.Limit ?? 100)
            .ToList();
        return Task.FromResult(results);
    }

    private bool MaySee(BaseItem item, User user) =>
        item is Person person ? FindPerson(libraryManager, person, user, new InternalPeopleQuery()) is not null : item.IsVisibleStandalone(user);

    /// <summary>
    /// Asks the server for one person, with the given limits. People belong to no library: whether a user may
    /// see them depends on the items they worked on, and the server checks that in its own query.
    /// </summary>
    internal static BaseItem? FindPerson(ILibraryManager libraryManager, Person person, User user, InternalPeopleQuery query)
    {
        var access = new InternalItemsQuery(user) { IncludeOwnedItems = true };
        if (access.UserHasContentRestrictions)
        {
            libraryManager.ConfigureUserAccess(access, user);
            query.AccessFilter = access;
        }

        query.User = user;
        query.NameContains = person.Name;
        query.EnableTotalRecordCount = false;
        return libraryManager.GetPeopleItems(query).Items.FirstOrDefault(i => i.Id == person.Id);
    }

    private static bool Matches(BaseItem item, SearchProviderQuery query)
    {
        var kind = item.GetBaseItemKind();
        if (item is Person or Genre)
        {
            return query.IncludeItemTypes.Contains(kind); // not part of a library, so only when asked for
        }

        return !item.IsVirtualItem
            && item is not ICollectionFolder
            && item is not Video { PrimaryVersionId: not null }
            && (query.IncludeItemTypes.Length > 0 ? query.IncludeItemTypes.Contains(kind) : !query.ExcludeItemTypes.Contains(kind))
            && (query.MediaTypes.Length == 0 || query.MediaTypes.Contains(item.MediaType))
            && (query.ParentId is not { } parentId || parentId == Guid.Empty || item.GetAncestorIds().Contains(parentId));
    }

    /// <summary>Uses the scores of the server's own search, so that both kinds of results mix well.</summary>
    internal static float Score(string name, string term)
    {
        if (name == term)
        {
            return 100;
        }

        if (name.StartsWith(term, StringComparison.Ordinal))
        {
            return 80;
        }

        var words = " " + name;
        if (words.Contains(" " + term, StringComparison.Ordinal))
        {
            return 75;
        }

        // Words that were left out or are in another order.
        if (term.Split(' ').All(word => words.Contains(" " + word, StringComparison.Ordinal)))
        {
            return 60;
        }

        return name.Contains(term, StringComparison.Ordinal) ? 50 : 0;
    }

    /// <summary>Lower case, without punctuation and accents. Russian text often has е where ё is meant.</summary>
    internal static string Simplify(string text) => text.GetCleanValue().Replace('ё', 'е');
}
