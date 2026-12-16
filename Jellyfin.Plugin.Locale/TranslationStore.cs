using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Locale;

/// <summary>One item's text in one language. A null field has no translation: the library's own text is shown.</summary>
/// <param name="Key">What was looked up (provider id, season, episode). A different key means the item was identified again.</param>
/// <param name="Fetched">When it was last looked up.</param>
/// <param name="Name">The title.</param>
/// <param name="Overview">The description.</param>
/// <param name="Tagline">The tagline.</param>
/// <param name="PosterFetched">When a poster was last looked up, or null if it never was.</param>
/// <param name="Poster">The version of the downloaded poster, or null when there is none in this language.</param>
/// <param name="Thumb">The same for the wide picture with the title on it. Empty when there is none, null when it was never looked up.</param>
/// <param name="Genres">A movie's or series' genres as TMDb lists them.</param>
/// <param name="People">Names of the cast and crew by TMDb id, or null when they were never looked up.</param>
public record Translation(
    string Key,
    DateTime Fetched,
    string? Name,
    string? Overview,
    string? Tagline,
    DateTime? PosterFetched = null,
    string? Poster = null,
    string? Thumb = null,
    string[]? Genres = null,
    Dictionary<string, string>? People = null);

/// <summary>
/// Translations by language and item id: in memory, with one JSON file per language. Only the fetch task writes.
/// People and genres are items too.
/// </summary>
public class TranslationStore(IApplicationPaths paths, ILogger<TranslationStore> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, Translation>> _languages = new();

    // Next to the plugin's configuration. BasePlugin.DataFolderPath can contain the plugin's version,
    // so files there would be lost on every update.
    private readonly string _folder = Path.Combine(paths.PluginConfigurationsPath, "Jellyfin.Plugin.Locale");

    public string PosterPath(string language, Guid itemId, ImageType type = ImageType.Primary) =>
        Path.Combine(paths.DataPath, "Jellyfin.Plugin.Locale", "posters", language, itemId.ToString("N") + (type == ImageType.Thumb ? "-thumb.jpg" : ".jpg"));

    public ConcurrentDictionary<Guid, Translation> Get(string language) => _languages.GetOrAdd(language, Load);

    public void Save(string language)
    {
        Directory.CreateDirectory(_folder);
        var file = FileFor(language);
        File.WriteAllBytes(file + ".tmp", JsonSerializer.SerializeToUtf8Bytes(Get(language), JsonOptions));
        File.Move(file + ".tmp", file, true);
    }

    private string FileFor(string language) => Path.Combine(_folder, language + ".json");

    private ConcurrentDictionary<Guid, Translation> Load(string language)
    {
        try
        {
            return JsonSerializer.Deserialize<ConcurrentDictionary<Guid, Translation>>(File.ReadAllBytes(FileFor(language))) ?? new();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new();
        }
        catch (JsonException ex)
        {
            logger.LogError(ex, "The stored translations for {Language} are damaged and will be downloaded again", language);
            return new();
        }
    }
}
