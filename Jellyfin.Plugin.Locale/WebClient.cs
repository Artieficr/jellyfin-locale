using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Locale;

/// <summary>The language picker's script, and the endpoints it uses.</summary>
[ApiController]
[Route("Locale")]
public partial class LocaleController(
    IUserManager userManager,
    ILibraryManager libraryManager,
    ILocalizationManager localization,
    TranslationStore store,
    ITaskManager taskManager) : ControllerBase
{
    [HttpGet("locale.js")]
    [AllowAnonymous] // loaded by the page before sign-in; it's the same public script for everyone
    public ActionResult GetScript()
        => File(typeof(Plugin).Assembly.GetManifestResourceStream("locale.js")!, "application/javascript; charset=utf-8");

    [HttpGet("Users/{userId}/Language")]
    [Authorize]
    public ActionResult GetLanguage(Guid userId) =>
        MayAccess(userId) && (Plugin.Instance.GetLanguage(userId) ?? string.Empty) is var language
            ? Ok(new { Language = language, Letters = SortFilter.LettersOf(language) })
            : Forbid();

    /// <summary>Sets a user's language. An empty one shows the library's own text.</summary>
    [HttpPost("Users/{userId}/Language")]
    [Authorize]
    public ActionResult SetLanguage(Guid userId, [FromQuery] string? language)
    {
        if (!MayAccess(userId))
        {
            return Forbid();
        }

        if (userManager.GetUserById(userId) is null)
        {
            return NotFound();
        }

        language = language?.ToLowerInvariant();

        // The language also becomes a file name, so only plain codes are accepted.
        if (!string.IsNullOrEmpty(language) && (!LanguageCode().IsMatch(language) || localization.FindLanguageInfo(language) is null))
        {
            return BadRequest("Unknown language");
        }

        Plugin.Instance.SetLanguage(userId, language);
        taskManager.QueueScheduledTask<FetchTask>();
        return NoContent();
    }

    /// <summary>
    /// Lists the libraries, collections and genres with their names in every language picked by a user, and any
    /// other item that has a typed name.
    /// </summary>
    [HttpGet("Names")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult GetNames()
    {
        var configuration = Plugin.Instance.Configuration;
        var items = libraryManager.GetUserRootFolder().Children.OfType<CollectionFolder>().OrderBy(i => i.Name)
            .Concat(libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.BoxSet], Recursive = true }).OrderBy(i => i.SortName))
            .Concat(libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Genre] }).OrderBy(i => i.Name))
            .ToList();
        return Ok(configuration.Users.Select(u => u.Language).Distinct().Select(language =>
        {
            var texts = new Texts(language, store.Get(language), configuration, localization);
            var others = configuration.CustomNames.Where(n => n.Language == language)
                .Select(n => libraryManager.GetItemById(n.ItemId))
                .OfType<BaseItem>()
                .Where(i => i is not (CollectionFolder or BoxSet or Genre))
                .OrderBy(FullName);
            return new
            {
                Language = language,
                Items = items.Concat(others).Select(i => new
                {
                    i.Id,
                    Name = FullName(i),
                    Kind = i is CollectionFolder ? "library" : i is Genre ? "genre" : null,
                    Automatic = texts.AutomaticName(i.Id, i.GetBaseItemKind(), i.Name),
                    Custom = texts.CustomName(i.Id)
                }).ToList()
            };
        }).ToList());
    }

    /// <summary>Sets the name of an item in one language. An empty one goes back to the automatic name.</summary>
    [HttpPost("Names/{itemId}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult SetName(Guid itemId, [FromQuery] string language, [FromQuery] string? name)
    {
        if (libraryManager.GetItemById(itemId) is null)
        {
            return NotFound();
        }

        Plugin.Instance.SetCustomName(itemId, language, name);
        taskManager.QueueScheduledTask<FetchTask>(); // the name is drawn into the library's card
        return NoContent();
    }

    [HttpGet("Posters")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult GetPosters() => Ok(new { Enabled = Plugin.Instance.Configuration.Posters });

    [HttpPost("Posters")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult SetPosters([FromQuery] bool enabled)
    {
        Plugin.Instance.SetPosters(enabled);
        taskManager.QueueScheduledTask<FetchTask>();
        return NoContent();
    }

    private static string FullName(BaseItem item) => item switch
    {
        Episode { IndexNumber: { } number } episode => $"{episode.SeriesName} {episode.ParentIndexNumber}x{number:00} {episode.Name}",
        Episode episode => $"{episode.SeriesName} {episode.Name}",
        Season season => $"{season.SeriesName} {season.Name}",
        _ => item.Name
    };

    private bool MayAccess(Guid userId) =>
        User.IsInRole("Administrator") || (Guid.TryParse(User.FindFirstValue("Jellyfin-UserId"), out var own) && own == userId);

    // The same codes as in locale.js: the ones TMDb knows ("ru", "pt-br", "es-419").
    [GeneratedRegex("^[a-z]{2}(-([a-z]{2}|419))?\\z")]
    private static partial Regex LanguageCode();
}

/// <summary>
/// Adds the script tag to the web client's index.html while it is served. The file on disk is never
/// touched, so it survives server updates and read-only installs (Docker).
/// </summary>
public class ScriptInjection : IStartupFilter
{
    private static readonly string Tag =
        $"<script defer src=\"../Locale/locale.js?v={typeof(Plugin).Assembly.GetName().Version}\"></script>";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            var path = context.Request.Path.Value ?? string.Empty;
            if (!HttpMethods.IsGet(context.Request.Method)
                || !(path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase)))
            {
                await nextMiddleware().ConfigureAwait(false);
                return;
            }

            // Always produce the full, uncompressed page: a 304 or a gzipped body can't be edited.
            context.Request.Headers.Remove("If-None-Match");
            context.Request.Headers.Remove("If-Modified-Since");
            context.Request.Headers.Remove("Accept-Encoding");

            // Capture the body. A feature without a "prior" one keeps the real response from starting
            // (static files are sent with SendFileAsync, which would otherwise bypass a swapped Body stream).
            var realBody = context.Features.Get<IHttpResponseBodyFeature>()!;
            using var buffer = new MemoryStream();
            context.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(buffer));
            try
            {
                await nextMiddleware().ConfigureAwait(false);
            }
            finally
            {
                context.Features.Set(realBody);
            }

            var bytes = buffer.ToArray();
            var html = Encoding.UTF8.GetString(bytes);
            var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
            if (context.Response.StatusCode == StatusCodes.Status200OK && end >= 0)
            {
                bytes = Encoding.UTF8.GetBytes(html.Insert(end, Tag));
                // The page no longer matches the file, so drop its validators: otherwise a browser that
                // cached the page before the plugin was installed keeps getting "304, use your copy".
                context.Response.Headers.Remove("ETag");
                context.Response.Headers.Remove("Last-Modified");
                context.Response.Headers.CacheControl = "no-cache";
            }

            context.Response.ContentLength = bytes.Length;
            await context.Response.Body.WriteAsync(bytes).ConfigureAwait(false);
        });
        next(app);
    };
}
