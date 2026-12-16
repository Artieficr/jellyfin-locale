# Jellyfin Locale

<p align="center">
  <a href="https://github.com/Artieficr/jellyfin-locale/releases/latest"><img alt="Current Version" src="https://img.shields.io/github/v/release/Artieficr/jellyfin-locale?style=for-the-badge&label=Current%20Version"></a>
  <a href="https://github.com/Artieficr/jellyfin-locale/releases"><img alt="Total Download Count" src="https://img.shields.io/github/downloads/Artieficr/jellyfin-locale/total?label=Downloads&style=for-the-badge"></a>
  <img alt="Jellyfin Minimum Version" src="https://img.shields.io/badge/dynamic/json.svg?url=https%3A%2F%2Fraw.githubusercontent.com%2FArtieficr%2Fjellyfin-locale%2Fmain%2Fmanifest.json&label=Jellyfin%20Version&query=$[0].versions[0].targetAbi&colorB=green&style=for-the-badge">
  <a href="https://ko-fi.com/artieficr"><img alt="Ko-fi" src="https://img.shields.io/badge/Ko--fi-Support-FF5E5B?style=for-the-badge&logo=ko-fi&logoColor=white"></a>
</p>

<img width="100%" alt="Jellyfin Locale: a jellyfish with two speech bubbles, one with a Latin letter and one with a Chinese character" src=".github/assets/cover-rounded.webp" />

One Jellyfin library, shown to every user in their own language.

*A community-made plugin, not affiliated with or endorsed by the Jellyfin project.*

<img width="100%" alt="The same eight films in three rows, with titles and posters in English, Russian and Japanese" src=".github/assets/one-library.webp" />

*The same library, seen by three users.*

- **Titles, descriptions and taglines** of movies, series, seasons, episodes and collections.
- **Genres and names of people**, from directors to guest stars.
- **Posters** in the user's language, also the wide ones in Continue Watching (optional).
- **Library names**, also on the library cards on the home page.
- **Search and sorting** by the translated titles, in the language's own alphabet. Searching for the
  library's own titles still works too.
- **No second library:** no duplicate files or folders. Your library isn't changed, so removing the
  plugin brings everything back as it was.
- **Nothing goes blank:** whatever has no translation is shown in the library's language.
- **No API key needed:** translations come from [TMDB](https://www.themoviedb.org), through the TMDb
  plugin that is part of Jellyfin.

## Install

Needs Jellyfin **12.4** or newer. No other plugins needed.

1. Dashboard → Plugins → **Repositories** → add this URL:
   ```
   https://raw.githubusercontent.com/Artieficr/jellyfin-locale/main/manifest.json
   ```
2. Find **Locale** in the plugin catalog, install it, and restart the server.

## Use

**Pick the languages** in Dashboard → Plugins → **Locale**, for each user. Users can also pick their own
in the web client, under their display settings.

The download starts right away, and titles change as they arrive. About 900 items took 5 minutes.
After that, new items are translated after every library scan and once an hour.

**On the same page:**

- **Posters in each user's language:** downloads the main posters and the wide pictures with the title,
  and redraws the library cards with the translated name. Backgrounds, logos and episode pictures stay
  the same.
- **Library, collection and genre names:** standard names such as "Music" are translated automatically. Type
  the others yourself, in each language. Genres, and collections with a TMDB id, get
  their name from TMDB, except for a few genres it doesn't have, such as "Short".

<img width="60%" alt="The plugin's page with a language for each user, the poster setting, and the names of libraries in Russian" src=".github/assets/settings.webp" />

**Film series** stay together if you number them. Give the films sort titles with the same text and a
number ("Alien 1", "Alien 2") in Jellyfin's metadata editor. They then stay in that order in every
language, listed under the translated title of the first film.

## Where it works

The text is translated on the server, before it is sent, so apps need no support for it. So far it has been
tested in the web client and on Android TV. The language picker in the display settings only shows up in the web
client and apps built on it. For everyone else, pick the language on the plugin's page.

## Known limitations

- Only lists of movies, series and collections are sorted by the translated title. Episodes and music, for
  example, keep the library's order.
- The letters next to a list are the language's own only in the web client. Other apps show A to Z, and so
  does the web client for languages without a short alphabet, such as Japanese. There, "M" also finds titles
  that start with "М".
- All translations come from TMDB, so items need a TMDB id in Jellyfin. Movies and series without one can
  still be found on TMDB by their IMDb id, and series by their TVDB id too.
- Text in live updates, such as what another user is playing right now, can show up untranslated.
- The "Playlists" library, studios, tags, names of roles and biographies stay in the library's language.
- Regional variants of a language share their posters: Brazilian Portuguese can get one from Portugal.

If you edit metadata with a language set for your own account, the editor shows translated text. Saving
keeps the library's own text in every field you didn't change. To edit a description, switch your
account to the library's language first.

## Uninstall

Remove the plugin and restart the server. To delete the downloads too, remove the two
`Jellyfin.Plugin.Locale` folders in Jellyfin's data folder: `plugins/configurations/` has the texts,
`data/` the posters.

## Development

Build with `dotnet build Jellyfin.Plugin.Locale -c Release` (.NET 10 SDK). `dotnet run test/Check.cs` runs
the self-check.

## License

[MIT © Artyom Tsoy](LICENSE.txt)

This product uses the TMDB API but is not endorsed or certified by TMDB.
