// Self-check for the rules that decide what counts as a translation. Run: dotnet run test/Check.cs
#:project ../Jellyfin.Plugin.Locale/Jellyfin.Plugin.Locale.csproj
#:package Jellyfin.Controller@12.4.0
#:property PublishAot=false

using Jellyfin.Plugin.Locale;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

static void Check(bool ok, string what)
{
    if (!ok)
    {
        throw new InvalidOperationException("FAILED: " + what);
    }
}

// The original title is only a translation when the original is in the wanted language.
Check(FetchTask.PickName("Le Samouraï", "Le Samouraï", "fr", "de") is null, "original title in another language");
Check(FetchTask.PickName("Le Samouraï", "Le Samouraï", "fr", "fr") == "Le Samouraï", "original title in the same language");
Check(FetchTask.PickName("Cidade de Deus", "Cidade de Deus", "pt", "pt-br") == "Cidade de Deus", "regional variant of the original language");
Check(FetchTask.PickName("Der eiskalte Engel", "Le Samouraï", "fr", "de") == "Der eiskalte Engel", "translated title");
Check(FetchTask.PickName(null, null, null, "de") is null, "no title");

// Made-up episode titles
foreach (var name in new[] { "Episode 5", "5 серия", "Серия №5", "第5話", "第 5 集", "5. Bölüm", "Folge 5", "Episode 05", "Episode 5 / Episode 6" })
{
    Check(FetchTask.IsNumberOnly(name, 5), name + " only says the number");
}

foreach (var name in new[] { "Episode 6", "Chapter 5: The Return", "Five", "", "5 Days Later On" })
{
    Check(!FetchTask.IsNumberOnly(name, 5), name + " is a real title");
}

Check(FetchTask.Clean(" / ") is null && FetchTask.Clean(" ") is null && FetchTask.Clean(" a ") == "a", "Clean");

// When to look an item up
var now = DateTime.UtcNow;
Check(FetchTask.NeedsFetch(null, "1", now), "never looked up");
Check(FetchTask.NeedsFetch(new Translation("1", now, "a", "b", null), "2", now), "identified again");
Check(!FetchTask.NeedsFetch(new Translation("1", now.AddYears(-1), "a", "b", null, People: []), "1", now), "complete");
Check(!FetchTask.NeedsFetch(new Translation("1", now.AddDays(-1), "a", null, null, People: []), "1", now), "incomplete, looked up recently");
Check(FetchTask.NeedsFetch(new Translation("1", now.AddDays(-30), "a", null, null, People: []), "1", now), "incomplete, looked up long ago");
Check(FetchTask.NeedsFetch(new Translation("1", now, "a", "b", null), "1", now), "people never looked up");
Check(FetchTask.Capitalize("драма", "ru") == "Драма" && FetchTask.Capitalize("ドラマ", "ja") == "ドラマ", "capital letter");

// Genres sent back by clients
string[] genres = ["Drama", "Sci-Fi", "Science Fiction", "Short"];
string[] LibraryGenres(string[] names, params string[] own) => TranslationFilter.LibraryGenres(names, own, genres, g => g switch { "Drama" => "Драма", "Sci-Fi" or "Science Fiction" => "Фантастика", _ => null });
Check(LibraryGenres(["Фантастика", "Short"]).SequenceEqual(["Sci-Fi", "Science Fiction", "Short"]), "filter by a genre with two names");
Check(LibraryGenres(["Драма", "Фантастика", "New"], "Drama", "Sci-Fi").SequenceEqual(["Drama", "Sci-Fi", "New"]), "save an item's genres");

// Swapping: missing fields keep the library's text, and fields the client didn't ask for stay out
var id = Guid.NewGuid();
var series = Guid.NewGuid();
var collection = Guid.NewGuid();
var translations = new Dictionary<Guid, Translation>
{
    [id] = new("1", now, "Name*", "Overview*", null),
    [series] = new("2", now, "Series*", null, null, now, "1f"),
    [collection] = new("3", now, "Downloaded", null, null)
};
// Names typed by the admin win, and only count for their own language
var texts = new Texts(
    "de",
    translations,
    new PluginConfiguration { Posters = true, CustomNames = [new CustomName { ItemId = collection, Language = "de", Name = "Typed" }, new CustomName { ItemId = series, Language = "fr", Name = "Typed" }] },
    null!);
Check(texts.Name(collection) == "Typed" && texts.AutomaticName(collection, null, null) == "Downloaded" && texts.Name(series) == "Series*", "custom names");

var dto = new BaseItemDto { Id = id, Name = "Name", SeriesId = series, SeriesName = "Series", SeriesPrimaryImageTag = "x", ImageTags = new() { [ImageType.Primary] = "y" }, SeasonId = Guid.NewGuid(), SeasonName = "Season", Taglines = ["Tagline"] };
TranslationFilter.Translate(dto, texts);
Check(dto is { Name: "Name*", SeriesName: "Series*", SeasonName: "Season", Overview: null } && dto.Taglines[0] == "Tagline", "Translate");

// Posters: only the series has one here. Tags come back from anyone, so odd ones are refused
Check(dto.SeriesPrimaryImageTag == "locale_de_1f" && dto.ImageTags[ImageType.Primary] == "y", "poster tags");
Check(PosterFilter.LanguageInTag("locale_pt-br_1f") == "pt-br" && PosterFilter.LanguageInTag(PosterFilter.TagFor("de", "1f")) == "de", "language in tag");
foreach (var tag in new[] { "locale_../../etc_1f", "locale_de_1f\n", "locale_de_", "0123456789abcdef", "xlocale_de_1f" })
{
    Check(PosterFilter.LanguageInTag(tag) is null, "refused tag " + tag);
}

Check(FetchTask.NeedsPoster(new Translation("1", now, null, null, null), "1", now), "poster never looked up");
Check(!FetchTask.NeedsPoster(new Translation("1", now, null, null, null, now.AddDays(-1), Thumb: ""), "1", now), "no poster, looked up recently");
Check(!FetchTask.NeedsPoster(new Translation("1", now, null, null, null, now.AddDays(-99), "1f", "1f"), "1", now), "has both pictures");
Check(FetchTask.NeedsPoster(new Translation("1", now, null, null, null, now.AddDays(-99), "1f", ""), "1", now), "no wide picture, looked up long ago");
Check(FetchTask.NeedsPoster(new Translation("1", now, null, null, null, now.AddDays(-1), "1f"), "1", now), "wide picture never looked up");
Check(!FetchTask.NeedsPoster(null, "1", now), "text comes first");

// Library cards: only the ones the server generated are drawn again
var card = new ItemImageInfo { Path = "/meta/1/poster.png", Type = ImageType.Primary, DateModified = now };
var cardKey = FetchTask.CardKey("Filme", "Films", card, "/meta/1");
Check(cardKey is not null && cardKey == FetchTask.CardKey("Filme", "Films", card, "/meta/1"), "card stays");
Check(cardKey != FetchTask.CardKey("Kino", "Films", card, "/meta/1"), "card with a new name");
Check(cardKey != FetchTask.CardKey("Filme", "Films", new ItemImageInfo { Path = card.Path, DateModified = now.AddDays(7) }, "/meta/1"), "card with a new picture");
Check(FetchTask.CardKey("Filme", "Films", card, "/meta/12") is null && FetchTask.CardKey("Filme", "Films", card, "/meta") is not null, "uploaded card");
Check(FetchTask.CardKey(null, "Films", card, "/meta/1") is null && FetchTask.CardKey("Films", "Films", card, "/meta/1") is null && FetchTask.CardKey("Filme", "Films", null, "/meta/1") is null, "no card");

// Search: accents, case and punctuation don't matter, words can be left out or swapped
static float Score(string name, string term) => TranslatedSearch.Score(TranslatedSearch.Simplify(name), TranslatedSearch.Simplify(term));
Check(Score("Унесённые призраками", "УНЕСЕННЫЕ призраками") == 100, "search: same name");
Check(Score("Амели: Фильм", "амели") == 80 && Score("Le Fabuleux Destin", "destin") == 75, "search: start of the name or of a word");
Check(Score("Война и мир", "мир война") == 60 && Score("Подсолнухи", "солнух") == 50 && Score("Война и мир", "мирный") == 0, "search: words");

// Sorting: the language's alphabet, numbers by value, and series of films in the library's order
Check(SortFilter.StartsWith("Ёлки", "Е", "ru") && !SortFilter.StartsWith("Йеллоустоун", "И", "ru") && !SortFilter.StartsWith("Цирк", "Т", "ru"), "native letters");
foreach (var (language, letters) in SortFilter.NativeLetters)
{
    var each = letters.Select(l => l.ToString()).ToArray();
    Check(each.SequenceEqual(each.Order(SortFilter.Alphabet(language))), $"letters in order: {language}: {string.Concat(each.Order(SortFilter.Alphabet(language)))}");
    Check(each.All(l => each.Count(other => SortFilter.StartsWith(l + "a", other, language)) == 1), $"every title is under one letter: {language}");
}

Check(SortFilter.StartsWith("기생충", "ㄱ", "ko") && SortFilter.StartsWith("꿈", "ㄱ", "ko") && !SortFilter.StartsWith("인터스텔라", "ㄱ", "ko") && SortFilter.StartsWith("힣", "ㅎ", "ko"), "Korean letters");
Check(SortFilter.HasNoLetter("Kingsman", "ru") && SortFilter.HasNoLetter("1917", "ru") && !SortFilter.HasNoLetter("Ёлки", "ru") && !SortFilter.HasNoLetter("Alien", "de"), "names under #");
var order = new[] { "Яблоко", "ёжик", "Жук", "Ель", "Фильм 10", "Фильм 2" }.Order(SortFilter.Alphabet("ru")).ToArray();
Check(order.SequenceEqual(["ёжик", "Ель", "Жук", "Фильм 2", "Фильм 10", "Яблоко"]), "alphabet: " + string.Join(", ", order));
SortFilter.Sortable Film(string? translated, string? forced, string sortName = "") => new(Guid.NewGuid(), translated, forced, sortName);
SortFilter.Sortable[] films = [Film("Чужие", "Alien, 2"), Film("Чужой", "Alien, 1"), Film(null, "Alien, 3.5", "alien"), Film("«Амели»", "Amelie"), Film("Шоссе", "Route 60"), Film(null, null, "zebra")];
var keys = SortFilter.SortKeys(films);
Check(keys[films[0].Id] == ("Чужой", 2) && keys[films[1].Id] == ("Чужой", 1) && keys[films[2].Id] == ("Чужой", 3.5), "series of films");
Check(keys[films[3].Id] == ("Амели", 0) && keys[films[4].Id] == ("Шоссе", 0) && keys[films[5].Id] == ("zebra", 0), "single films");

Check(TranslationFilter.Same("a\nb ", "a\r\nb") && !TranslationFilter.Same(null, null) && !TranslationFilter.Same("a", "b"), "Same");

Console.WriteLine("check OK");
