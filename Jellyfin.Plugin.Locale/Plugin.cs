using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Locale;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    private readonly Lock _configurationLock = new();

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin Instance { get; private set; } = null!;

    public override string Name => "Locale";

    public override Guid Id => Guid.Parse("ba7cb3ac-7573-464f-9ece-656653257ac9");

    public override string Description => "Shows titles, descriptions and posters in each user's own language, from one shared library.";

    public IEnumerable<PluginPageInfo> GetPages() =>
        [new PluginPageInfo { Name = Name, EmbeddedResourcePath = "config.html" }];

    /// <summary>Gets the language a user picked, or null when they see the library's own text.</summary>
    public string? GetLanguage(Guid userId) => Configuration.Users.Find(u => u.UserId == userId)?.Language;

    public void SetLanguage(Guid userId, string? language)
    {
        lock (_configurationLock)
        {
            // Requests read the list without a lock, so it is replaced and never edited in place.
            var users = Configuration.Users.Where(u => u.UserId != userId).ToList();
            if (!string.IsNullOrEmpty(language))
            {
                users.Add(new UserLanguage { UserId = userId, Language = language });
            }

            Configuration.Users = users;
            SaveConfiguration();
        }
    }

    public void SetPosters(bool enabled)
    {
        lock (_configurationLock)
        {
            Configuration.Posters = enabled;
            SaveConfiguration();
        }
    }

    /// <summary>Sets the name the admin typed for an item. An empty one removes it.</summary>
    public void SetCustomName(Guid itemId, string language, string? name)
    {
        lock (_configurationLock)
        {
            // Replaced and never edited in place, like the users.
            var names = Configuration.CustomNames.Where(n => n.ItemId != itemId || n.Language != language).ToList();
            if (!string.IsNullOrWhiteSpace(name))
            {
                names.Add(new CustomName { ItemId = itemId, Language = language, Name = name.Trim() });
            }

            Configuration.CustomNames = names;
            SaveConfiguration();
        }
    }
}

public class PluginConfiguration : BasePluginConfiguration
{
    public List<UserLanguage> Users { get; set; } = [];

    public List<CustomName> CustomNames { get; set; } = [];

    /// <summary>Gets or sets a value indicating whether main posters are downloaded and shown in the user's language.</summary>
    public bool Posters { get; set; }
}

public class UserLanguage
{
    public Guid UserId { get; set; }

    public string Language { get; set; } = string.Empty;
}

/// <summary>An item's name in one language, typed by the admin. It wins over a downloaded one.</summary>
public class CustomName
{
    public Guid ItemId { get; set; }

    public string Language { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
}

public class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<TranslationStore>();
        serviceCollection.AddTransient<IStartupFilter, ScriptInjection>();
        serviceCollection.Configure<MvcOptions>(o =>
        {
            o.Filters.Add<TranslationFilter>();
            o.Filters.Add<PosterFilter>();
            o.Filters.Add<SortFilter>();
            o.Filters.Add<PersonSearchFilter>();
        });
    }
}
