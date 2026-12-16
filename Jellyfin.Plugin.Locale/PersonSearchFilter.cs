using System.Security.Claims;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Locale;

/// <summary>
/// Adds people found by their translated name to the server's search for people, which has its own endpoint
/// and doesn't use search providers.
/// </summary>
public class PersonSearchFilter(
    TranslationStore store,
    ILibraryManager libraryManager,
    IUserManager userManager,
    IDtoService dtoService,
    ILocalizationManager localization,
    ILogger<PersonSearchFilter> logger) : IAsyncActionFilter
{
    private const int MaxAdded = 24;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var executed = await next().ConfigureAwait(false);
        try
        {
            AddPeople(context, executed);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not search for people by their translated names");
        }
    }

    private void AddPeople(ActionExecutingContext context, ActionExecutedContext executed)
    {
        if (context.ActionDescriptor is not ControllerActionDescriptor { ControllerName: "Persons", ActionName: "GetPersons" }
            || executed.Result is not ObjectResult { Value: QueryResult<BaseItemDto> found } result
            || Argument("searchTerm") is not string search
            || TranslatedSearch.Simplify(search) is not { Length: > 0 } term
            || Argument("startIndex") is > 0
            || !Guid.TryParse(context.HttpContext.User.FindFirstValue("Jellyfin-UserId"), out var signedIn)
            || Texts.For(signedIn, store, localization) is not { } texts
            || userManager.GetUserById(Argument("userId") is Guid { } id && id != Guid.Empty ? id : signedIn) is not { } user)
        {
            return;
        }

        var limit = Argument("limit") is int and > 0 and var asked ? asked : int.MaxValue;
        var options = SortFilter.OptionsFrom(context.ActionArguments);
        var known = found.Items.Select(i => i.Id).ToHashSet();
        var added = texts.Names()
            .Select(n => (n.Id, Score: TranslatedSearch.Score(TranslatedSearch.Simplify(n.Name), term)))
            .Where(n => n.Score > 0 && !known.Contains(n.Id))
            .OrderByDescending(n => n.Score)
            .Select(n => libraryManager.GetItemById(n.Id))
            .OfType<Person>()
            .Select(person => TranslatedSearch.FindPerson(libraryManager, person, user, new InternalPeopleQuery(
                Argument("personTypes") as string[] ?? [], Argument("excludePersonTypes") as string[] ?? [])
            {
                IsFavorite = Argument("isFavorite") as bool? ?? (Argument("filters") is ItemFilter[] filters && filters.Contains(ItemFilter.IsFavorite) ? true : null),
                AppearsInItemId = Argument("appearsInItemId") as Guid? ?? Guid.Empty,
                ParentId = Argument("parentId") as Guid?
            }))
            .OfType<BaseItem>()
            .Take(Math.Min(MaxAdded, Math.Max(0, limit - found.Items.Count)))
            .Select(person => dtoService.GetItemByNameDto(person, options, null, user))
            .ToList();
        if (added.Count > 0)
        {
            result.Value = new QueryResult<BaseItemDto>(0, found.TotalRecordCount + added.Count, [.. found.Items, .. added]);
        }

        object? Argument(string name) => context.ActionArguments.TryGetValue(name, out var value) ? value : null;
    }
}
