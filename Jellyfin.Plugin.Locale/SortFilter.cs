using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Locale;

/// <summary>
/// Sorts lists by the names in the user's language. The server sorts by its own names and then cuts out one
/// page, so it is asked for the whole list in its shortest form, and the page is cut out here.
/// </summary>
public partial class SortFilter(
    TranslationStore store,
    ILibraryManager libraryManager,
    IUserManager userManager,
    IDtoService dtoService,
    IServerConfigurationManager configurationManager,
    ILocalizationManager localization,
    ILogger<SortFilter> logger) : IAsyncActionFilter
{
    private static readonly BaseItemKind[] SortedKinds = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.BoxSet];

    // The letters next to a list, for languages that need others than A to Z. Letters that no title starts with are left out.
    // ponytail: only alphabets that fit the height of the page. The rest (Japanese, Thai, Hindi...) keeps A to Z.
    internal static readonly Dictionary<string, string> NativeLetters = new()
    {
        ["ru"] = "АБВГДЕЖЗИЙКЛМНОПРСТУФХЦЧШЩЭЮЯ",
        ["uk"] = "АБВГҐДЕЄЖЗИІЇЙКЛМНОПРСТУФХЦЧШЩЮЯ",
        ["be"] = "АБВГДЕЖЗІЙКЛМНОПРСТУФХЦЧШЭЮЯ",
        ["bg"] = "АБВГДЕЖЗИЙКЛМНОПРСТУФХЦЧШЩЪЮЯ",
        ["mk"] = "АБВГДЃЕЖЗЅИЈКЛЉМНЊОПРСТЌУФХЦЧЏШ",
        ["el"] = "ΑΒΓΔΕΖΗΘΙΚΛΜΝΞΟΠΡΣΤΥΦΧΨΩ",
        ["he"] = "אבגדהוזחטיכלמנסעפצקרשת",
        ["ar"] = "ابتثجحخدذرزسشصضطظعغفقكلمنهوي",
        ["fa"] = "آابپتثجچحخدذرزژسشصضطظعغفقکگلمنوهی",
        ["ko"] = "ㄱㄴㄷㄹㅁㅂㅅㅇㅈㅊㅋㅌㅍㅎ",
        ["sv"] = "ABCDEFGHIJKLMNOPQRSTUVWXYZÅÄÖ",
        ["fi"] = "ABCDEFGHIJKLMNOPQRSTUVWXYZÅÄÖ",
        ["da"] = "ABCDEFGHIJKLMNOPQRSTUVWXYZÆØÅ",
        ["nb"] = "ABCDEFGHIJKLMNOPQRSTUVWXYZÆØÅ",
        ["no"] = "ABCDEFGHIJKLMNOPQRSTUVWXYZÆØÅ",
        ["es"] = "ABCDEFGHIJKLMNÑOPQRSTUVWXYZ",
        ["pl"] = "ABCĆDEFGHIJKLŁMNOÓPQRSŚTUVWXYZŹŻ",
        ["cs"] = "ABCČDEFGHIJKLMNOPQRŘSŠTUVWXYZŽ",
        ["sk"] = "ABCČDEFGHIJKLMNOPQRSŠTUVWXYZŽ",
        ["sl"] = "ABCČDEFGHIJKLMNOPQRSŠTUVWXYZŽ",
        ["hr"] = "ABCČĆDĐEFGHIJKLMNOPQRSŠTUVWXYZŽ",
        ["hu"] = "ABCDEFGHIJKLMNOÖPQRSTUÜVWXYZ",
        ["ro"] = "ABCDEFGHIÎJKLMNOPQRSȘTȚUVWXYZ",
        ["tr"] = "ABCÇDEFGHIİJKLMNOÖPQRSŞTUÜVWXYZ",
        ["vi"] = "ABCDĐEFGHIJKLMNOPQRSTUVWXYZ"
    };

    // The first consonant of each block of Korean syllables. Double consonants are listed under the single one.
    private const string KoreanConsonants = "ㄱㄱㄴㄷㄷㄹㅁㅂㅂㅅㅅㅇㅈㅈㅊㅋㅌㅍㅎ";

    private static DateTime _pausedUntil;

    /// <summary>Gets a language's own letters, or nothing when A to Z is right or the letters aren't known.</summary>
    public static string LettersOf(string? language) => NativeLetters.GetValueOrDefault(language ?? string.Empty, string.Empty);

    /// <summary>Compares by the language's letters, where "Е" also finds "Ё" but "И" doesn't find "Й".</summary>
    internal static bool StartsWith(string name, string start, string language) =>
        (name.FirstOrDefault() is >= '가' and <= '힣' and var syllable && start == KoreanConsonants[(syllable - '가') / 588].ToString())
        || CultureInfo.GetCultureInfo(language).CompareInfo.IsPrefix(name, start, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace);

    /// <summary>Whether a name belongs under "#" because none of the language's own letters finds it.</summary>
    internal static bool HasNoLetter(string name, string language) =>
        LettersOf(language) is { Length: > 0 } letters && !letters.Any(l => StartsWith(name, l.ToString(), language));

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        Action<ActionExecutedContext>? sort = null;
        try
        {
            sort = DateTime.UtcNow < _pausedUntil ? null : Prepare(context);
        }
        catch (Exception ex)
        {
            Pause(ex);
        }

        var executed = await next().ConfigureAwait(false);
        try
        {
            sort?.Invoke(executed);
        }
        catch (Exception ex)
        {
            Pause(ex);
        }
    }

    /// <summary>
    /// The request that failed is answered with a list that has no pictures. The server sorts the next ones
    /// itself for a while, so that the lists stay usable.
    /// </summary>
    private void Pause(Exception ex)
    {
        _pausedUntil = DateTime.UtcNow.AddMinutes(10);
        logger.LogError(ex, "Could not sort a list by the translated names. Lists are in the library's order for 10 minutes");
    }

    /// <summary>Changes the request to one for the whole list. Returns what has to be done with the answer, or null to leave the request alone.</summary>
    private Action<ActionExecutedContext>? Prepare(ActionExecutingContext context)
    {
        var arguments = context.ActionArguments;
        if (context.ActionDescriptor is not ControllerActionDescriptor { ControllerName: "Items", ActionName: "GetItems" or "GetItemsByUserIdLegacy" }
            || Argument("sortBy") is not ItemSortBy[] sortBy
            || Array.FindIndex(sortBy, s => s != ItemSortBy.IsFolder) is not (>= 0 and var index)
            || sortBy[index] is not (ItemSortBy.SortName or ItemSortBy.Name)
            || !string.IsNullOrWhiteSpace(Argument("searchTerm") as string)
            || Argument("adjacentTo") is not null
            || !HasSortedKinds()
            || !Guid.TryParse(context.HttpContext.User.FindFirstValue("Jellyfin-UserId"), out var signedIn)
            || Texts.For(signedIn, store, localization) is not { } texts
            || userManager.GetUserById(Argument("userId") is Guid { } id && id != Guid.Empty ? id : signedIn) is not { } user)
        {
            return null;
        }

        var order = Argument("sortOrder") as SortOrder[] ?? [];
        var descending = (order.Length > index ? order[index] : order.FirstOrDefault()) == SortOrder.Descending;
        var start = Math.Max(Argument("startIndex") as int? ?? 0, 0);
        var limit = Argument("limit") as int?;
        var startsWith = Argument("nameStartsWith") as string;
        var startsWithOrGreater = Argument("nameStartsWithOrGreater") as string;
        var lessThan = Argument("nameLessThan") as string;
        var options = OptionsFrom(arguments);

        foreach (var name in new[] { "startIndex", "limit", "nameStartsWith", "nameStartsWithOrGreater", "nameLessThan" })
        {
            arguments.Remove(name);
        }

        arguments["fields"] = new[] { ItemFields.SortName, ItemFields.Settings }; // Settings has the typed sort name
        arguments["enableImages"] = false;
        arguments["enableUserData"] = false;

        return executed =>
        {
            if (executed.Result is not ObjectResult { Value: QueryResult<BaseItemDto> all })
            {
                return;
            }

            // ponytail: the whole list is loaded for every page. Keep the sorted ids for a while if big libraries get slow.
            var items = all.Items;
            var keys = SortKeys(items.Select(i => new Sortable(i.Id, texts.Name(i.Id, i.Type, i.Name), i.ForcedSortName, i.SortName)).ToList());
            if (!string.IsNullOrWhiteSpace(startsWith + startsWithOrGreater + lessThan))
            {
                items = items.Where(i => InRange(keys[i.Id].Name)).ToList();
            }

            var foldersFirst = items.FirstOrDefault()?.IsFolder;
            var grouped = items.OrderBy(i => index > 0 && i.IsFolder != foldersFirst);
            var alphabet = Alphabet(texts.Language);
            var sorted = descending
                ? grouped.ThenByDescending(i => keys[i.Id].Name, alphabet).ThenByDescending(i => keys[i.Id].Number)
                : grouped.ThenBy(i => keys[i.Id].Name, alphabet).ThenBy(i => keys[i.Id].Number);
            var page = sorted.Skip(start).Take(limit ?? int.MaxValue).Select(i => libraryManager.GetItemById(i.Id)).OfType<BaseItem>().ToList();

            executed.Result = new ObjectResult(new QueryResult<BaseItemDto>(
                start, items.Count, dtoService.GetBaseItemDtos(page, options, user, skipVisibilityCheck: true)));
        };

        object? Argument(string name) => arguments.TryGetValue(name, out var value) ? value : null;

        // Without types a recursive list can be anything, for example all songs.
        bool HasSortedKinds() => Argument("includeItemTypes") is BaseItemKind[] { Length: > 0 } kinds
            ? kinds.Intersect(SortedKinds).Any()
            : Argument("recursive") is not true;

        // Most clients only offer the letters A to Z. Those are compared in Latin letters, like the server's own sort names.
        // "#" is sent as "less than A".
        bool InRange(string name)
        {
            var latin = Latin(name);
            return (string.IsNullOrWhiteSpace(startsWith) || StartsWith(name, startsWith, texts.Language) || (Ascii.IsValid(startsWith) && latin.StartsWith(Latin(startsWith), StringComparison.Ordinal)))
                && (string.IsNullOrWhiteSpace(startsWithOrGreater) || string.CompareOrdinal(latin, Latin(startsWithOrGreater)) >= 0)
                && (string.IsNullOrWhiteSpace(lessThan) || string.CompareOrdinal(latin, Latin(lessThan)) < 0 || (lessThan is "A" && HasNoLetter(name, texts.Language)));
        }

        string Latin(string text) => BaseItem.GetSortName(text, true, configurationManager.Configuration);
    }

    /// <summary>Reads what the client wants to know about each item, the same way the server does.</summary>
    internal static DtoOptions OptionsFrom(IDictionary<string, object?> arguments)
    {
        var options = new DtoOptions { Fields = Argument("fields") as ItemFields[] ?? [], EnableImages = Argument("enableImages") as bool? ?? true };
        options.ImageTypeLimit = Argument("imageTypeLimit") as int? ?? options.ImageTypeLimit;
        options.EnableUserData = Argument("enableUserData") as bool? ?? options.EnableUserData;
        options.ImageTypes = Argument("enableImageTypes") is ImageType[] { Length: > 0 } types ? types : options.ImageTypes;
        return options;

        object? Argument(string name) => arguments.TryGetValue(name, out var value) ? value : null;
    }

    /// <summary>The language's own alphabet, where 2 comes before 10.</summary>
    internal static StringComparer Alphabet(string language) =>
        StringComparer.Create(CultureInfo.GetCultureInfo(language), CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.NumericOrdering);

    /// <summary>
    /// Sort names typed into the library, like "Alien 1" and "Alien 2", keep a series of films together and in
    /// order. That carries over: all of them are sorted by the translated name of the first one, then by number.
    /// </summary>
    internal static Dictionary<Guid, (string Name, double Number)> SortKeys(IReadOnlyList<Sortable> items)
    {
        var keys = items.DistinctBy(i => i.Id).ToDictionary(i => i.Id, i => (i.Translated is null ? i.SortName ?? string.Empty : Clean(i.Translated), 0d));
        var numbered = items
            .Select(i => (Item: i, Match: NumberedName().Match(i.ForcedSortName ?? string.Empty)))
            .Where(x => x.Match.Success)
            .Select(x => (x.Item, Series: x.Match.Groups[1].Value.ToLowerInvariant(), Number: double.Parse(x.Match.Groups[2].Value, CultureInfo.InvariantCulture)));
        foreach (var series in numbered.GroupBy(x => x.Series))
        {
            var members = series.OrderBy(x => x.Number).ToList();
            if (members.Count > 1 && members.Find(x => x.Item.Translated is not null).Item is { } first)
            {
                foreach (var (item, _, number) in members)
                {
                    keys[item.Id] = (Clean(first.Translated!), number);
                }
            }
        }

        return keys;
    }

    private static string Clean(string name) => Punctuation().Replace(name, " ").Trim();

    [GeneratedRegex(@"^(.*?\p{L}.*?)[\s\p{P}]+([0-9]+(?:\.[0-9]+)?)\s*$")]
    private static partial Regex NumberedName();

    [GeneratedRegex(@"[^\p{L}\p{M}\p{N}]+")]
    private static partial Regex Punctuation();

    internal sealed record Sortable(Guid Id, string? Translated, string? ForcedSortName, string? SortName);
}
