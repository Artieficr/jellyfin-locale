using Jellyfin.Data.Enums;
using MediaBrowser.Model.Globalization;

namespace Jellyfin.Plugin.Locale;

/// <summary>Everything in one language: names typed by the admin, downloaded translations and posters, and the server's own words.</summary>
public class Texts(string language, IReadOnlyDictionary<Guid, Translation> translations, PluginConfiguration configuration, ILocalizationManager localization)
{
    // The server's keys for the sections it names itself. Libraries are often called the same.
    private static readonly string[] SectionKeys = ["Movies", "Shows", "Music", "Collections", "Folders", "HeaderLiveTV"];

    private readonly Dictionary<Guid, string> _customNames = configuration.CustomNames
        .Where(n => n.Language == language)
        .DistinctBy(n => n.ItemId)
        .ToDictionary(n => n.ItemId, n => n.Name);

    public string Language => language;

    /// <summary>Gets everything in the language a user picked, or null when they see the library's own text.</summary>
    public static Texts? For(Guid? userId, TranslationStore store, ILocalizationManager localization) =>
        userId is { } id && Plugin.Instance.GetLanguage(id) is { Length: > 0 } language
            ? new Texts(language, store.Get(language), Plugin.Instance.Configuration, localization)
            : null;

    /// <summary>Gets all items that have a name in this language.</summary>
    public IEnumerable<(Guid Id, string Name)> Names() =>
        _customNames.Select(n => (n.Key, n.Value))
            .Concat(translations.Where(t => t.Value.Name is not null && !_customNames.ContainsKey(t.Key)).Select(t => (t.Key, t.Value.Name!)));

    public Translation? Get(Guid id) => translations.GetValueOrDefault(id);

    /// <summary>Gets an item's name, or null when the library's own has to be shown.</summary>
    public string? Name(Guid id, BaseItemKind? kind = null, string? libraryName = null) =>
        CustomName(id) ?? AutomaticName(id, kind, libraryName);

    /// <summary>Gets the image tag that makes <see cref="PosterFilter"/> serve the poster in this language.</summary>
    public string? PosterTag(Guid id) => Tag(Get(id)?.Poster);

    /// <summary>Gets the same for the wide picture.</summary>
    public string? ThumbTag(Guid id) => Tag(Get(id)?.Thumb);

    private string? Tag(string? version) =>
        configuration.Posters && !string.IsNullOrEmpty(version) ? PosterFilter.TagFor(language, version) : null;

    public string? CustomName(Guid id) => _customNames.GetValueOrDefault(id);

    public string? AutomaticName(Guid id, BaseItemKind? kind, string? libraryName)
    {
        if (Get(id)?.Name is { } name)
        {
            return name;
        }

        return kind is BaseItemKind.CollectionFolder or BaseItemKind.UserView or BaseItemKind.ManualPlaylistsFolder or BaseItemKind.PlaylistsFolder
            && Array.Find(SectionKeys, k => localization.GetServerLocalizedString(k) == libraryName) is { } key
                ? localization.GetLocalizedString(key, language)
                : null;
    }
}
