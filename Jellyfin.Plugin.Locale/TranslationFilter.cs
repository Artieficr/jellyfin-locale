using System.Reflection;
using System.Security.Claims;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Search;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Locale;

/// <summary>
/// Puts the signed-in user's language into every API response, so it works in all clients. The library's
/// own data is never changed. Requests made with an API key have no user and get the library's text.
/// Names that clients send back, to filter by a genre or to save an item, become the library's own again.
/// When something goes wrong in here, the response goes out in the library's language.
/// </summary>
public class TranslationFilter(TranslationStore store, ILibraryManager libraryManager, ILocalizationManager localization, ILogger<TranslationFilter> logger) : IActionFilter, IResultFilter
{
    private static readonly Func<object, object> ShallowCopy = typeof(object)
        .GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!
        .CreateDelegate<Func<object, object>>();

    public void OnActionExecuting(ActionExecutingContext context)
    {
        // Not caught when an item is being saved: going on could write translations into the library.
        try
        {
            RestoreLibraryNames(context);
        }
        catch (Exception ex) when (!context.ActionArguments.Values.OfType<BaseItemDto>().Any())
        {
            logger.LogError(ex, "Could not read the names in a request");
        }
    }

    private void RestoreLibraryNames(ActionExecutingContext context)
    {
        if (TextsFor(context.HttpContext.User) is not { } texts)
        {
            return;
        }

        var arguments = context.ActionArguments;
        if (arguments.TryGetValue("genres", out var value) && value is string[] { Length: > 0 } genres)
        {
            arguments["genres"] = LibraryGenres(genres, [], texts);
        }

        if (arguments.TryGetValue("genreName", out value) && value is string genre)
        {
            arguments["genreName"] = LibraryGenres([genre], [], texts)[0];
        }

        if (arguments.Values.OfType<BaseItemDto>().FirstOrDefault() is { } posted
            && arguments.TryGetValue("itemId", out value)
            && value is Guid itemId
            && libraryManager.GetItemById(itemId) is { } item)
        {
            RestoreLibraryText(posted, item, texts);
        }
    }

    /// <summary>
    /// The metadata editor loads an item, translated like any other response, and posts all of its fields
    /// back. Fields that still hold the translation get the library's own text again, so that saving
    /// doesn't write the translation into the library.
    /// </summary>
    private void RestoreLibraryText(BaseItemDto posted, BaseItem item, Texts texts)
    {
        if (Same(posted.Name, texts.Name(item.Id, item.GetBaseItemKind(), item.Name)))
        {
            posted.Name = item.Name;
        }

        if (texts.Get(item.Id) is { } own)
        {
            if (Same(posted.Overview, own.Overview))
            {
                posted.Overview = item.Overview;
            }

            if (Same(posted.Taglines?.FirstOrDefault(), own.Tagline))
            {
                posted.Taglines = string.IsNullOrEmpty(item.Tagline) ? [] : [item.Tagline];
            }
        }

        if (item is IHasSeries child && Same(posted.SeriesName, texts.Name(child.SeriesId)))
        {
            posted.SeriesName = child.SeriesName;
        }

        if (posted.Genres is not null)
        {
            posted.Genres = LibraryGenres(posted.Genres, item.Genres, texts);
        }

        foreach (var person in posted.People ?? [])
        {
            if (Same(person.Name, texts.Name(person.Id)) && libraryManager.GetItemById(person.Id) is { } known)
            {
                person.Name = known.Name;
            }
        }
    }

    private string[] LibraryGenres(string[] names, string[] itemGenres, Texts texts)
    {
        var all = libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Genre] }).Select(g => g.Name).ToList();
        return LibraryGenres(names, itemGenres, all, name => texts.Name(libraryManager.GetGenreId(name)));
    }

    /// <summary>
    /// Finds the library's genres behind translated ones. There can be several, because databases call the
    /// same genre by different names. The ones the item already has are preferred.
    /// </summary>
    internal static string[] LibraryGenres(string[] names, string[] itemGenres, IReadOnlyList<string> allGenres, Func<string, string?> translate) =>
        names.SelectMany(name =>
            {
                var matches = itemGenres.Where(g => translate(g) == name).ToList();
                matches = matches.Count > 0 ? matches : allGenres.Where(g => translate(g) == name).ToList();
                return matches.Count > 0 ? matches : [name];
            })
            .Distinct()
            .ToArray();

    public void OnActionExecuted(ActionExecutedContext context)
    {
    }

    public void OnResultExecuting(ResultExecutingContext context)
    {
        try
        {
            TranslateResult(context);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not translate a response");
        }
    }

    private void TranslateResult(ResultExecutingContext context)
    {
        if (context.Result is not ObjectResult { Value: { } value } result
            || TextsFor(context.HttpContext.User) is not { } texts)
        {
            return;
        }

        switch (value)
        {
            case BaseItemDto item:
                Translate(item, texts);

                // A single item comes with all of its fields, so here an empty one means the library has no text.
                item.Overview ??= texts.Get(item.Id)?.Overview;

                break;
            case QueryResult<BaseItemDto> query:
                TranslateAll(query.Items, texts);
                if (query.Items.Count == query.TotalRecordCount && query.Items.All(i => i.Type == BaseItemKind.Genre))
                {
                    query.Items = query.Items.OrderBy(i => i.Name, SortFilter.Alphabet(texts.Language)).ToList();
                }

                break;
            case IEnumerable<BaseItemDto> items:
                TranslateAll(AsList(result, items), texts);
                break;
            case IEnumerable<RecommendationDto> recommendations:
                foreach (var row in AsList(result, recommendations))
                {
                    TranslateAll(row.Items, texts);
                    row.BaselineItemName = texts.Name(row.CategoryId) ?? row.BaselineItemName;
                }

                break;
            case QueryFilters filters:
                filters = (QueryFilters)ShallowCopy(filters);
                filters.Genres = Translated(filters.Genres, texts).OrderBy(g => g.Name, SortFilter.Alphabet(texts.Language)).ToList();
                result.Value = filters;
                break;
            case QueryFiltersLegacy filters:
                filters = (QueryFiltersLegacy)ShallowCopy(filters);
                filters.Genres = filters.Genres.Select(g => texts.Name(libraryManager.GetGenreId(g)) ?? g)
                    .Distinct().Order(SortFilter.Alphabet(texts.Language)).ToArray();
                result.Value = filters;
                break;
            case SearchHintResult hints:
                foreach (var hint in hints.SearchHints)
                {
                    hint.PrimaryImageTag = hint.PrimaryImageTag is null ? null : texts.PosterTag(hint.Id) ?? hint.PrimaryImageTag;
                    hint.Name = texts.Name(hint.Id, hint.Type, hint.Name) ?? hint.Name;
                    if (hint.Series is not null && libraryManager.GetItemById(hint.Id) is IHasSeries child)
                    {
                        hint.Series = texts.Name(child.SeriesId) ?? hint.Series;
                    }
                }

                break;
            case IEnumerable<SessionInfoDto> sessions:
                foreach (var session in AsList(result, sessions))
                {
                    // These two belong to the live session and are shared by all requests, so a copy is translated.
                    session.NowPlayingItem = TranslatedCopy(session.NowPlayingItem, texts);
                    session.NowViewingItem = TranslatedCopy(session.NowViewingItem, texts);
                }

                break;
        }
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }

    internal static void Translate(BaseItemDto dto, Texts texts)
    {
        dto.Name = texts.Name(dto.Id, dto.Type, dto.Name) ?? dto.Name;

        if (texts.Get(dto.Id) is { } own)
        {
            // Null when the client didn't ask for the field: adding it would only make lists bigger.
            if (dto.Overview is not null)
            {
                dto.Overview = own.Overview ?? dto.Overview;
            }

            if (dto.Taglines is not null && own.Tagline is not null)
            {
                dto.Taglines = [own.Tagline];
            }
        }

        TranslatePosters(dto, texts);

        // New arrays and objects, because a copied item still shares these with the original.
        if (dto.GenreItems is { Length: > 0 } genres)
        {
            dto.GenreItems = Translated(genres, texts);
            dto.Genres = dto.Genres is null ? null : dto.GenreItems.Select(g => g.Name).ToArray();
        }

        dto.People = dto.People?.Select(person =>
        {
            if (texts.Name(person.Id) is { } name)
            {
                person = (BaseItemPerson)ShallowCopy(person);
                person.Name = name;
            }

            return person;
        }).ToArray();

        if (dto.SeriesName is not null && dto.SeriesId is { } seriesId)
        {
            dto.SeriesName = texts.Name(seriesId) ?? dto.SeriesName;
        }

        if (dto.SeasonName is not null && dto.SeasonId is { } seasonId)
        {
            dto.SeasonName = texts.Name(seasonId) ?? dto.SeasonName;
        }
    }

    /// <summary>Translates genres. Two that have the same name in this language become one.</summary>
    private static NameGuidPair[] Translated(IEnumerable<NameGuidPair> genres, Texts texts) =>
        genres.Select(g => new NameGuidPair { Id = g.Id, Name = texts.Name(g.Id) ?? g.Name }).DistinctBy(g => g.Name).ToArray();

    /// <summary>
    /// Clients ask for images without signing in, but they send along the image tag from the item.
    /// So the language goes into the tag, which also keeps the languages apart in the clients' caches.
    /// </summary>
    private static void TranslatePosters(BaseItemDto dto, Texts texts)
    {
        foreach (var (type, tag) in new[] { (ImageType.Primary, texts.PosterTag(dto.Id)), (ImageType.Thumb, texts.ThumbTag(dto.Id)) })
        {
            if (tag is not null && dto.ImageTags?.ContainsKey(type) == true)
            {
                // A new dictionary, because a copied item still shares this one with the original.
                dto.ImageTags = new Dictionary<ImageType, string>(dto.ImageTags) { [type] = tag };
            }
        }

        if (dto.SeriesPrimaryImageTag is not null && dto.SeriesId is { } seriesId)
        {
            dto.SeriesPrimaryImageTag = texts.PosterTag(seriesId) ?? dto.SeriesPrimaryImageTag;
        }

        if (dto.ParentPrimaryImageTag is not null && dto.ParentPrimaryImageItemId is { } parentId)
        {
            dto.ParentPrimaryImageTag = texts.PosterTag(parentId) ?? dto.ParentPrimaryImageTag;
        }

        if (dto.ParentThumbImageTag is not null && dto.ParentThumbItemId is { } thumbId)
        {
            dto.ParentThumbImageTag = texts.ThumbTag(thumbId) ?? dto.ParentThumbImageTag;
        }

        if (dto.SeriesThumbImageTag is not null && dto.SeriesId is { } thumbSeriesId)
        {
            dto.SeriesThumbImageTag = texts.ThumbTag(thumbSeriesId) ?? dto.SeriesThumbImageTag;
        }
    }

    /// <summary>Whether a posted field is the translation. Browsers change line breaks in text boxes.</summary>
    internal static bool Same(string? posted, string? translated) =>
        posted is not null && translated is not null && posted.ReplaceLineEndings("\n").Trim() == translated.ReplaceLineEndings("\n").Trim();

    private static void TranslateAll(IEnumerable<BaseItemDto>? items, Texts texts)
    {
        foreach (var item in items ?? [])
        {
            Translate(item, texts);
        }
    }

    private static BaseItemDto? TranslatedCopy(BaseItemDto? item, Texts texts)
    {
        if (item is null)
        {
            return null;
        }

        var copy = (BaseItemDto)ShallowCopy(item);
        Translate(copy, texts);
        return copy;
    }

    /// <summary>Some endpoints return a lazy query, which creates its objects again when it is serialized.</summary>
    private static IReadOnlyList<T> AsList<T>(ObjectResult result, IEnumerable<T> items)
    {
        if (items is List<T> or T[])
        {
            return (IReadOnlyList<T>)items;
        }

        var list = items.ToList();
        result.Value = list;
        return list;
    }

    private Texts? TextsFor(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue("Jellyfin-UserId"), out var userId) ? Texts.For(userId, store, localization) : null;
}
