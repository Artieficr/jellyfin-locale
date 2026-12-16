using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Locale;

/// <summary>Downloads missing translations, for every language a user picked, through the server's own TMDb provider.</summary>
public partial class FetchTask(
    ILibraryManager libraryManager,
    IProviderManager providerManager,
    ILocalizationManager localization,
    IApplicationHost applicationHost,
    IImageProcessor imageProcessor,
    TranslationStore store,
    ILogger<FetchTask> logger) : IScheduledTask
{
    private const int MaxConnectionFailures = 3;
    private const int SaveEvery = 100;

    private const string Tmdb = "TheMovieDb";

    /// <summary>Other databases' names for TMDb's genres.</summary>
    private static readonly Dictionary<string, string> GenreAliases = new() { ["Science Fiction"] = "Sci-Fi" };

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long an item without a full translation is left alone before it is looked up again.</summary>
    private static readonly TimeSpan RetryIncompleteAfter = TimeSpan.FromDays(14);

    private List<IRemoteImageProvider>? _imageProviders;

    public string Name => "Download translations";

    public string Key => "LocaleFetchTranslations";

    public string Description => "Downloads titles, descriptions, genres, names of people and posters in the languages picked by users, and draws the library cards.";

    public string Category => "Locale";

    // Hourly, because new episodes usually arrive without a full library scan.
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        [new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(1).Ticks }];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var languages = Plugin.Instance.Configuration.Users.Select(u => u.Language).Distinct().ToList();
        if (languages.Count == 0)
        {
            return;
        }

        if (Plugin.Instance.Configuration.Posters)
        {
            // Needs no connection, so it comes before everything that can fail without one.
            foreach (var language in languages)
            {
                DrawCards(language);
            }
        }

        var items = libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.BoxSet, BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode],
                Recursive = true
            })
            .Select(item => (Item: item, Key: KeyFor(item)))
            .Where(x => x.Key is not null)
            .OrderBy(x => x.Item is Episode ? 2 : x.Item is Season ? 1 : 0) // what people see first
            .ToList();

        // All text first: it is quick to download, and posters are not.
        var steps = languages.Select(language => (Language: language, Posters: false)).ToList();
        if (Plugin.Instance.Configuration.Posters)
        {
            steps.AddRange(languages.Select(language => (language, true)));
        }

        for (var i = 0; i < steps.Count; i++)
        {
            var done = i;
            var (language, posters) = steps[i];
            var translations = store.Get(language);
            var pending = items.Where(x => posters
                ? x.Item is not Episode && NeedsPoster(translations.GetValueOrDefault(x.Item.Id), x.Key!, DateTime.UtcNow)
                : NeedsFetch(translations.GetValueOrDefault(x.Item.Id), x.Key!, DateTime.UtcNow)).ToList();
            var reachable = await FetchAll(
                language,
                pending,
                posters ? FetchPoster : FetchText,
                fraction => progress.Report(100 * (done + fraction) / steps.Count),
                cancellationToken).ConfigureAwait(false);
            if (!posters)
            {
                NamePeople(language);
                reachable = reachable && await NameGenres(language, items.Select(x => x.Item), cancellationToken).ConfigureAwait(false);
            }

            if (!reachable)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Gives the library's people the names that came with the movies and episodes. Done on every run,
    /// because the server adds new people to the library some time after their movie.
    /// </summary>
    private void NamePeople(string language)
    {
        var translations = store.Get(language);
        var names = new Dictionary<string, string>();
        foreach (var (id, name) in translations.Values.SelectMany(t => t.People ?? []))
        {
            names.TryAdd(id, name);
        }

        var changed = false;
        foreach (var person in libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Person] }))
        {
            if (person.TryGetProviderId(MetadataProvider.Tmdb, out var id)
                && names.TryGetValue(id, out var name)
                && name != (translations.GetValueOrDefault(person.Id)?.Name ?? person.Name))
            {
                translations[person.Id] = new Translation($"{MetadataProvider.Tmdb}:{id}", DateTime.UtcNow, name, null, null);
                changed = true;
            }
        }

        if (changed)
        {
            store.Save(language);
        }
    }

    /// <summary>
    /// Finds out which of the library's genres TMDb's translated ones are. TMDb lists a movie's genres in the
    /// same order in every language, so looking up a few movies in the library's language is enough.
    /// Returns false when TMDb can't be reached.
    /// </summary>
    private async Task<bool> NameGenres(string language, IEnumerable<BaseItem> items, CancellationToken cancellationToken)
    {
        const string KeyPrefix = "genre:";
        var translations = store.Get(language);
        var known = translations.Values.Where(t => t.Key.StartsWith(KeyPrefix, StringComparison.Ordinal)).Select(t => t.Key[KeyPrefix.Length..]).ToHashSet();
        var changed = false;
        foreach (var item in items)
        {
            if (translations.GetValueOrDefault(item.Id)?.Genres is not { } translated || translated.All(known.Contains))
            {
                continue;
            }

            string[] original;
            try
            {
                original = (await Fetch(item, item.GetPreferredMetadataLanguage(), cancellationToken).ConfigureAwait(false)).Genres ?? [];
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Could not get the genres of {Item} ({Error}). They are looked up again on the next run", item.Name, ex.Message);
                return ex is not (HttpRequestException or OperationCanceledException);
            }

            known.UnionWith(translated); // each genre is tried once per run
            if (original.Length != translated.Length)
            {
                continue;
            }

            foreach (var (genre, name) in original.Zip(translated))
            {
                var translation = new Translation(KeyPrefix + name, DateTime.UtcNow, Capitalize(name, language), null, null);
                translations[libraryManager.GetGenreId(genre)] = translation;
                if (GenreAliases.TryGetValue(genre, out var alias))
                {
                    translations[libraryManager.GetGenreId(alias)] = translation;
                }

                changed = true;
            }
        }

        if (changed)
        {
            store.Save(language);
        }

        return true;
    }

    /// <summary>TMDb has genres in lower case in some languages. The library's start with a capital.</summary>
    internal static string Capitalize(string name, string language) =>
        name.Length == 0 ? name : char.ToUpper(name[0], CultureInfo.GetCultureInfo(language)) + name[1..];

    /// <summary>
    /// The server draws a library's name into its card and changes the picture from time to time.
    /// This draws the same kind of card with the translated name, again whenever either one changes.
    /// </summary>
    private void DrawCards(string language)
    {
        if (!imageProcessor.SupportsImageCollageCreation)
        {
            return;
        }

        var translations = store.Get(language);
        var texts = new Texts(language, translations, Plugin.Instance.Configuration, localization);
        var changed = false;
        foreach (var library in libraryManager.GetUserRootFolder().Children.OfType<CollectionFolder>())
        {
            try
            {
                var name = texts.Name(library.Id, BaseItemKind.CollectionFolder, library.Name);
                var key = CardKey(name, library.Name, library.GetImageInfo(ImageType.Primary, 0), library.GetInternalMetadataPath());
                var file = store.PosterPath(language, library.Id);
                if (key is null)
                {
                    changed |= translations.TryRemove(library.Id, out _);
                }
                else if ((translations.GetValueOrDefault(library.Id)?.Key != key || !File.Exists(file)) && PicturesFor(library) is { Count: > 0 } pictures)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    var drawing = Path.ChangeExtension(file, ".tmp.jpg"); // the extension decides the format
                    imageProcessor.CreateImageCollage(
                        new ImageCollageOptions { InputPaths = pictures, OutputPath = drawing, Width = 960, Height = 540 }, name);
                    File.Move(drawing, file, true);
                    translations[library.Id] = new Translation(key, DateTime.UtcNow, null, null, null, DateTime.UtcNow, NewVersion());
                    changed = true;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not draw the card of {Library} in {Language}", library.Name, language);
            }
        }

        if (changed)
        {
            store.Save(language);
        }
    }

    /// <summary>
    /// Identifies a card by its name and the server's current one. Null when the server's has to be shown:
    /// there is no other name, or the picture was chosen by someone, which is then stored elsewhere.
    /// </summary>
    internal static string? CardKey(string? name, string libraryName, ItemImageInfo? card, string generatedPath) =>
        name is not null && name != libraryName
        && card is { IsLocalFile: true } && card.Path.StartsWith(generatedPath + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? $"{name} {card.DateModified.Ticks}"
            : null;

    /// <summary>Gets a few random pictures from a library. The card shows the first one that can be read.</summary>
    private static List<string> PicturesFor(CollectionFolder library)
    {
        foreach (var type in new[] { ImageType.Backdrop, ImageType.Primary })
        {
            var pictures = library.GetItemList(new InternalItemsQuery
                {
                    CollapseBoxSetItems = false,
                    Recursive = true,
                    ImageTypes = [type],
                    Limit = 8,
                    OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)]
                })
                .Select(i => i.GetImageInfo(type, 0))
                .Where(i => i is { IsLocalFile: true })
                .Select(i => i.Path)
                .ToList();
            if (pictures.Count > 0)
            {
                return pictures;
            }
        }

        return [];
    }

    private static string NewVersion() => DateTime.UtcNow.Ticks.ToString("x", CultureInfo.InvariantCulture);

    /// <summary>Runs one kind of download for all pending items. Returns false when TMDb can't be reached.</summary>
    private async Task<bool> FetchAll(
        string language,
        List<(BaseItem Item, string? Key)> pending,
        Func<BaseItem, string, string, CancellationToken, Task> fetchOne,
        Action<double> report,
        CancellationToken cancellationToken)
    {
        if (pending.Count == 0)
        {
            return true;
        }

        var failures = 0;
        var fetched = 0;
        try
        {
            for (var i = 0; i < pending.Count; i++)
            {
                var (item, key) = pending[i];
                try
                {
                    await fetchOne(item, key!, language, cancellationToken).ConfigureAwait(false);
                    failures = 0;
                    if (++fetched % SaveEvery == 0)
                    {
                        store.Save(language);
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    // Nothing is stored, so the item is tried again on the next run.
                    if (++failures >= MaxConnectionFailures)
                    {
                        logger.LogWarning("TMDb can't be reached ({Error}). The remaining translations are downloaded on a later run", ex.Message);
                        return false;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Could not get {Item} in {Language}", item.Name, language);
                }

                report((i + 1.0) / pending.Count);
            }
        }
        finally
        {
            if (fetched > 0)
            {
                store.Save(language);
                logger.LogInformation("Looked up {Count} of {Total} items in {Language}", fetched, pending.Count, language);
            }
        }

        return true;
    }

    private async Task FetchText(BaseItem item, string key, string language, CancellationToken cancellationToken)
    {
        var text = await Fetch(item, language, cancellationToken).ConfigureAwait(false);

        // A field that came back empty keeps what is stored for the same key.
        var translations = store.Get(language);
        var old = translations.GetValueOrDefault(item.Id);
        old = old?.Key == key ? old : new Translation(key, default, null, null, null);
        translations[item.Id] = old with
        {
            Fetched = DateTime.UtcNow,
            Name = text.Name ?? old.Name,
            Overview = text.Overview ?? old.Overview,
            Tagline = text.Tagline ?? old.Tagline,
            Genres = text.Genres ?? old.Genres,
            People = text.People ?? old.People ?? []
        };
    }

    private async Task FetchPoster(BaseItem item, string key, string language, CancellationToken cancellationToken)
    {
        // Asked directly, because IProviderManager hides connection errors behind an empty list.
        _imageProviders ??= applicationHost.GetExports<IRemoteImageProvider>(false).Where(p => p.Name == Tmdb).ToList();
        var provider = _imageProviders.FirstOrDefault(p => p.Supports(item))
            ?? throw new InvalidOperationException("The server's TMDb plugin is not available");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        var images = await provider.GetImages(item, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);

        var translations = store.Get(language);
        var stored = translations[item.Id];
        var poster = stored.Poster ?? await Download(ImageType.Primary, "w780").ConfigureAwait(false);
        var thumb = string.IsNullOrEmpty(stored.Thumb) ? await Download(ImageType.Thumb, "w1280").ConfigureAwait(false) : stored.Thumb;
        translations[item.Id] = stored with { PosterFetched = DateTime.UtcNow, Poster = poster, Thumb = thumb ?? string.Empty };

        // Returns the version of the downloaded picture, or null when there is none in this language.
        // The widths are plenty for a card, and the files around a tenth of the originals' size.
        // ponytail: the region is ignored, so pt-br can get a pt-pt poster. The provider only reports
        // regions for the library's language; telling them apart needs own TMDb requests.
        async Task<string?> Download(ImageType type, string width)
        {
            if (images.FirstOrDefault(i => i.Type == type
                && string.Equals(i.Language?.Split('-')[0], language.Split('-')[0], StringComparison.OrdinalIgnoreCase))?.Url is not { } url)
            {
                return null;
            }

            using var response = await provider.GetImageResponse(url.Replace("/t/p/original/", $"/t/p/{width}/", StringComparison.Ordinal), timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var file = store.PosterPath(language, item.Id, type);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllBytesAsync(file + ".tmp", await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false), timeout.Token).ConfigureAwait(false);
            File.Move(file + ".tmp", file, true);
            return NewVersion();
        }
    }

    /// <summary>Text comes first, so an item without a stored translation for this key waits for the next run.</summary>
    internal static bool NeedsPoster(Translation? stored, string key, DateTime now) =>
        stored?.Key == key
        && (stored.PosterFetched is not { } fetched
            || stored.Thumb is null
            || ((stored.Poster is null || stored.Thumb.Length == 0) && now - fetched > RetryIncompleteAfter));

    internal static bool NeedsFetch(Translation? stored, string key, DateTime now) =>
        stored is null
        || stored.Key != key
        || stored.People is null
        || ((stored.Name is null || stored.Overview is null) && now - stored.Fetched > RetryIncompleteAfter);

    /// <summary>
    /// Identifies what TMDb is asked for. Null when the item has no id to look up: the provider would
    /// then search by file name and could return a different film's text.
    /// </summary>
    private static string? KeyFor(BaseItem item)
    {
        switch (item)
        {
            case BoxSet:
                return Id(item, MetadataProvider.Tmdb);
            case Movie:
                return Id(item, MetadataProvider.Tmdb) ?? Id(item, MetadataProvider.Imdb);
            case Series:
                return Id(item, MetadataProvider.Tmdb) ?? Id(item, MetadataProvider.Imdb) ?? Id(item, MetadataProvider.Tvdb);
            case Season { IndexNumber: { } number, Series: { } series }:
                return Id(series, MetadataProvider.Tmdb) is { } seasonOf ? $"{seasonOf} s{number}" : null;
            case Episode { IsVirtualItem: false, IndexNumber: { } number, Series: { } series } episode:
                return Id(series, MetadataProvider.Tmdb) is { } episodeOf
                    ? $"{episodeOf} s{episode.ParentIndexNumber}e{number}-{episode.IndexNumberEnd} {series.DisplayOrder}".TrimEnd(' ', '-')
                    : null;
            default:
                return null;
        }

        static string? Id(BaseItem item, MetadataProvider provider) =>
            item.TryGetProviderId(provider, out var id) ? $"{provider}:{id}" : null;
    }

    private Task<Found> Fetch(BaseItem item, string language, CancellationToken cancellationToken) => item switch
    {
        BoxSet collection => Fetch<BoxSet, BoxSetInfo>(collection, language, cancellationToken),
        Movie movie => Fetch<Movie, MovieInfo>(movie, language, cancellationToken),
        Series series => Fetch<Series, SeriesInfo>(series, language, cancellationToken),
        Season season => Fetch<Season, SeasonInfo>(season, language, cancellationToken),
        Episode episode => Fetch<Episode, EpisodeInfo>(episode, language, cancellationToken),
        _ => throw new ArgumentException("Unexpected item type", nameof(item))
    };

    private async Task<Found> Fetch<TItem, TInfo>(TItem item, string language, CancellationToken cancellationToken)
        where TItem : BaseItem, IHasLookupInfo<TInfo>
        where TInfo : ItemLookupInfo, new()
    {
        // Disabled providers are included so that locked items, and libraries that only read local
        // metadata, are translated too: nothing fetched here is written to the library.
        var provider = providerManager.GetMetadataProviders<TItem>(item, libraryManager.GetLibraryOptions(item), true)
            .OfType<IRemoteMetadataProvider<TItem, TInfo>>()
            .FirstOrDefault(p => p.Name == Tmdb)
            ?? throw new InvalidOperationException("The server's TMDb plugin is not available");

        var info = item.GetLookupInfo();
        info.MetadataLanguage = language;

        // WaitAsync as well, because the provider doesn't pass the token to all of its requests.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        var result = await provider.GetMetadata(info, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);

        var found = result.HasMetadata ? result.Item : null;
        var name = PickName(Clean(found?.Name), found?.OriginalTitle, found?.OriginalLanguage, language);
        if (item is Season or Episode && item.IndexNumber is { } number)
        {
            var libraryHasNoName = IsNumberOnly(item.Name, number);
            if (name is not null && !libraryHasNoName && IsNumberOnly(name, number))
            {
                name = null;
            }

            if (item is Season && libraryHasNoName)
            {
                name ??= string.Format(CultureInfo.InvariantCulture, localization.GetLocalizedString("NameSeasonNumber", language), number);
            }
        }

        return new Found(
            name,
            Clean(found?.Overview),
            Clean(found?.Tagline),
            found is Movie or Series && found.Genres.Length > 0 ? found.Genres : null,
            result.People is { Count: > 0 } people ? NamesById(people) : null);
    }

    private static Dictionary<string, string> NamesById(IEnumerable<PersonInfo> people)
    {
        var names = new Dictionary<string, string>();
        foreach (var person in people)
        {
            if (person.TryGetProviderId(MetadataProvider.Tmdb, out var id) && Clean(person.Name) is { } name)
            {
                names[id] = name;
            }
        }

        return names;
    }

    /// <summary>
    /// TMDb fills in the original title when it has no translated one, so that only counts as a
    /// translation when the original is in the wanted language.
    /// </summary>
    internal static string? PickName(string? name, string? originalTitle, string? originalLanguage, string language) =>
        name == originalTitle?.Trim() && !string.Equals(originalLanguage, language.Split('-')[0], StringComparison.OrdinalIgnoreCase) ? null : name;

    /// <summary>
    /// Whether a title only says which number it is ("Episode 5", "5 серия", "第5話"). TMDb makes these up
    /// for episodes without a title. Files with several episodes have their titles joined with " / ".
    /// </summary>
    internal static bool IsNumberOnly(string? name, int number) =>
        (name ?? string.Empty).Split(" / ").Select((part, i) => (Match: NumberOnly().Match(part), Number: number + i))
            .Any(x => x.Match.Success && int.TryParse(x.Match.Groups[1].Value, CultureInfo.InvariantCulture, out var n) && n == x.Number);

    /// <summary>Null for text that is empty, or that is only the " / " left from joining empty texts.</summary>
    internal static string? Clean(string? text) => string.IsNullOrEmpty(text?.Trim(' ', '\n', '\r', '\t', '/')) ? null : text.Trim();

    private sealed record Found(string? Name, string? Overview, string? Tagline, string[]? Genres, Dictionary<string, string>? People);

    [GeneratedRegex(@"^\s*\p{L}*[\s.#№]*([0-9]+)[\s.]*\p{L}*\s*$")]
    private static partial Regex NumberOnly();
}

/// <summary>Looks for new items after every library scan.</summary>
public class PostScanTask(ITaskManager taskManager) : ILibraryPostScanTask
{
    public Task Run(IProgress<double> progress, CancellationToken cancellationToken)
    {
        taskManager.QueueScheduledTask<FetchTask>();
        return Task.CompletedTask;
    }
}
