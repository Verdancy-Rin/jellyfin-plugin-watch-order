# Watch order format

Most people will build orders with the visual builder (Dashboard → Watch Order → New order), which writes this format for you. This page is for writing or sharing order files by hand.

An order is a JSON file with a list of entries, watched top to bottom. Comments (`//`) and trailing commas are allowed. Add `"$schema"` to get autocomplete and validation in VS Code and other editors.

```jsonc
{
  "$schema": "../../schema/watch-order.schema.json",
  "schemaVersion": 1,
  "id": "my-franchise",            // lowercase letters, digits, hyphens; also the file name
  "name": "My Franchise (chronological)",
  "description": "Optional text shown in the UI",
  "author": "Who made this order",
  "version": 1,                    // raise when you publish a change
  "source": "https://example.com/my-franchise.json",  // optional: where the latest copy lives
  "entries": [ ... ]
}
```

`version` is the order's own version number. Start at 1 and raise it each time you publish a changed copy, so the plugin can tell people with an older copy that a newer one exists. Files without it count as version 1. `source` is an optional link to where the latest copy of the file is published.

Servers that imported your order check for updates once a day: at the link they imported it from, or, for a file they downloaded, at its `source`. They offer the admin an update when `version` is higher than their copy's. `source` must be a public https link to be checked (a link to this server's own network, or plain http, is ignored), and a file without one is never checked. Nothing changes on their server until they choose to update, and a copy they've edited is only replaced when they say so. If you move the file, set `source` to the new link and publish one last update at the old one: servers that update follow `source` from then on. A change you publish without raising `version` isn't offered.

## Entry types

| `type` | Required fields | Expands to |
| --- | --- | --- |
| `movie` | `title` or `providerIds` | one film |
| `episode` | `series` or `providerIds`, `season`, `episode` | one episode |
| `episodes` | `series` or `providerIds`, `season`, `from`, `to` | every episode from `from` to `to` (inclusive) |
| `season` | `series` or `providerIds`, `season` | every episode in that season that's in your library |

Every entry can also have `year` (used to tell remakes and reboots apart), `note` (shown beside it) and `optional: true` for filler, spin-offs or side stories. An optional entry that's worth watching anyway can also have `recommended: true`.

Each user chooses per order what to do with optional entries: watch them all, skip them but keep the recommended ones, or skip them all. Skipped entries don't count towards progress and are never queued or autoplayed. Older plugin versions that don't know `recommended` treat those entries as plain optional ones.

Season `0` is Specials.

An `episode` entry can also have `episodeProviderIds`: the episode's *own* ids, such as its TVDB or IMDb episode id (as opposed to `providerIds`, which are the series'). See [Matching](#matching) for what they do. Only single `episode` entries can have them.

## Sections

Long orders can be split into sections, such as "Phase One" or "Season 2", which show as headings people can fold away. Give the entry that starts a section a `section` with its heading:

```json
{ "type": "movie", "title": "Iron Man 3", "year": 2013, "section": "Phase Two" }
```

Everything from that entry until the next `section` is in that section. Entries before the first `section` go in a first section with no heading.

An order without any `section` is split automatically when it's made of a few long runs of different series (Naruto, then Naruto Shippuden): each run becomes a section named after the series, and films join the run they sit in. Orders that hop between series and films, like the MCU, aren't split unless they say where.

## Image

An order can choose the image shown on its tile and at the top of its page:

```jsonc
"image": {
  "type": "movie",                       // "movie" or "series": use that item's backdrop from the library
  "title": "The Avengers", "year": 2012,
  "providerIds": { "Tmdb": "24428" },
  "url": "https://example.com/banner.jpg" // or (and) a picture on the web
}
```

`type` with `providerIds` or `title` points at a film or show in the library; it's matched the same way entries are. `url` is a JPEG, PNG or WebP picture of up to 10 MB. The server downloads it once and keeps its own copy, so a link that stops working later doesn't matter. When both are given, the library item is used if it's in the library, and the picture otherwise.

The image is shown until someone starts the order; after that their tile shows what's up next. Orders without an image use the first item's backdrop. Admins can also upload a picture for an order in the dashboard. An uploaded picture is used instead of the file's `image`; it's kept on the server and isn't part of the file, so it isn't exported or shared.

## Matching

Each entry is matched to your library in this order:

1. **Provider ids.** `providerIds` belong to the film, or to the *series* for episode entries. Keys are case-insensitive: `Tmdb`, `Imdb`, `Tvdb` (plus any other provider Jellyfin knows). This is the reliable option, so use it in orders you share. Collection ids such as `TmdbCollection` are ignored, because every film in a collection shares one and it would match the wrong film.
2. **Title and year.** Used if no id matches and *Fall back to title and year* is on. The year may be off by one, because sources disagree on release years. These matches show as "matched by title" in the admin view so you can check them.

For episodes, the series is found first (by its ids, or its name). Then:

- **With `episodeProviderIds`**, the library episode that has one of those ids is used, whatever it's numbered. Numbering differs between sources (a two-part pilot counted as one episode or two, DVD and air order), so this keeps an order right on every server. If no episode has them, the episode at `season` and `episode` is used, unless that episode has an id of the same kind that differs: then it's known to be a different episode, and the entry shows as missing rather than pointing at the wrong one.
- **Without them**, the episode at `season` and `episode` is used. Numbers follow your library's numbering, which comes from your metadata provider; if you use an alternative episode order (DVD, absolute), write the order using that numbering.

Episodes added from your library in the order builder get their `episodeProviderIds` filled in automatically. Older plugin versions keep the field but match by number.

## Example

```json
{
  "id": "example",
  "name": "Example",
  "entries": [
    { "type": "movie", "title": "Some Film", "year": 2008, "providerIds": { "Tmdb": "12345" } },
    { "type": "season", "series": "Some Show", "season": 1 },
    { "type": "episodes", "series": "Some Show", "season": 2, "from": 1, "to": 4 },
    { "type": "episode", "series": "Crossover Show", "season": 3, "episode": 8, "note": "Crossover part 2", "optional": true },
    { "type": "episode", "series": "Stargate SG-1", "year": 1997, "season": 1, "episode": 17, "providerIds": { "Tvdb": "72449" }, "episodeProviderIds": { "Tvdb": "85860", "Imdb": "tt0709157" } }
  ]
}
```

See [`orders/examples/`](../orders/examples/) for a complete file.

## Compatibility

The format is stable at `schemaVersion: 1`. These rules keep files working across plugin versions:

- **New fields are optional and don't change `schemaVersion`.** A file that doesn't use a new field means exactly what it did before, so old files keep working in new plugins.
- **Unknown fields are kept, not dropped.** An older plugin reading a file from a newer one ignores fields it doesn't understand, but keeps them when it saves, when the order is edited in the builder, and when it's exported. Nothing is lost by passing a file through an older plugin.
- **`schemaVersion` only goes up for a change an older plugin would get wrong:** a field that changes what an entry means, a new entry type, or a new required field. A plugin refuses a file with a newer `schemaVersion` and says to update, rather than misreading it. Newer plugins keep reading older versions.
- **Fields are never renamed or given a new meaning.** A replacement gets a new name, and the old one keeps working.

### Adding a field (for developers)

A new field touches these places, so check each one:

| Where | What to do |
| --- | --- |
| `Models/WatchOrderDefinition.cs` or `WatchOrderEntry.cs` | Add the property, optional (nullable or with a default that means "as before"). |
| `Parsing/WatchOrderParser.cs` | Validate it if it has rules. Never make an existing file invalid. |
| `schema/watch-order.schema.json` | Add it, with a description. |
| This page | Document it. |
| Builder (`configPage.js`) | Add it to `KNOWN_ORDER_FIELDS` or `KNOWN_ENTRY_FIELDS` and to the form if people should edit it. Until then the builder keeps it untouched. |
| Anything that reads orders | Resolver, progress, autoplay, playlists, item pages, stats: decide whether the field changes their behaviour. If it changes what an entry means for an older plugin, that's a `schemaVersion` change. |
| Tests | Add a round-trip test, and run the tests that read every file in `orders/`. |
| Ready-made orders | Raise each order's `version` if its content changed, so admins are offered the update. |
