using System.Text.RegularExpressions;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Locale;

/// <summary>Answers image requests that carry one of this plugin's tags with the poster or wide picture in that language.</summary>
public partial class PosterFilter(TranslationStore store, ILibraryManager libraryManager, IImageProcessor imageProcessor, ILogger<PosterFilter> logger) : IAsyncActionFilter
{
    public static string TagFor(string language, string version) => $"locale_{language}_{version}";

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        try
        {
            context.Result = await FindPicture(context).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not read a translated picture");
        }

        if (context.Result is null)
        {
            // The server answers with the library's own picture.
            await next().ConfigureAwait(false);
        }
    }

    private async Task<IActionResult?> FindPicture(ActionExecutingContext context)
    {
        if (Argument("tag") is not string tag
            || LanguageInTag(tag) is not { } language
            || Argument("itemId") is not Guid itemId
            || Argument("imageType") is not ImageType type
            || type is not (ImageType.Primary or ImageType.Thumb)
            || new FileInfo(store.PosterPath(language, itemId, type)) is not { Exists: true } file
            || libraryManager.GetItemById(itemId) is not { } item)
        {
            return null;
        }

        var request = context.HttpContext.Request;
        ImageFormat[] formats = Argument("format") is ImageFormat format ? [format]
            : request.Headers.Accept.ToString().Contains("image/webp", StringComparison.OrdinalIgnoreCase) ? [ImageFormat.Webp, ImageFormat.Jpg, ImageFormat.Png]
            : [ImageFormat.Jpg, ImageFormat.Png];

        // Without the size, the image processor ignores FillWidth and FillHeight and returns the whole file.
        var size = imageProcessor.GetImageDimensions(file.FullName);
        var (path, mimeType, _) = await imageProcessor.ProcessImage(new ImageProcessingOptions
        {
            Item = item,
            ItemId = itemId,
            Image = new ItemImageInfo { Path = file.FullName, Type = type, DateModified = file.LastWriteTimeUtc, Width = size.Width, Height = size.Height },
            Width = Number("width"),
            Height = Number("height"),
            MaxWidth = Number("maxWidth"),
            MaxHeight = Number("maxHeight"),
            FillWidth = Number("fillWidth"),
            FillHeight = Number("fillHeight"),
            Quality = Number("quality") ?? 100,
            Blur = Number("blur"),
            UnplayedCount = Number("unplayedCount") is > 0 and var count ? count : null,
            PercentPlayed = Argument("percentPlayed") is double percent and > 0 and < 100 ? percent : 0,
            BackgroundColor = Argument("backgroundColor") as string,
            ForegroundLayer = Argument("foregroundLayer") as string,
            SupportedOutputFormats = formats
        }).ConfigureAwait(false);

        // A new picture gets a new tag, so this address always means the same picture.
        context.HttpContext.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        context.HttpContext.Response.Headers.Append("Vary", "Accept");
        return new PhysicalFileResult(path, mimeType ?? "image/jpeg");

        object? Argument(string name) => context.ActionArguments.TryGetValue(name, out var value) ? value : null;

        int? Number(string name) => Argument(name) as int?;
    }

    /// <summary>The language becomes part of a file path and the tag can come from anyone, so it is checked strictly.</summary>
    internal static string? LanguageInTag(string tag) => Tag().Match(tag) is { Success: true } match ? match.Groups[1].Value : null;

    [GeneratedRegex("^locale_([a-z]{2}(?:-(?:[a-z]{2}|419))?)_[0-9a-f]+\\z")]
    private static partial Regex Tag();
}
