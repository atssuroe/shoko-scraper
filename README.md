# Shoko Scraper

A Shoko Server 6.x plugin that writes Shoko's hash-verified identity for every anime file to plain sidecar
files next to the media: `.plexmatch` for Plex and Kodi-style `.nfo` for Jellyfin (and Plex's NFO agent).
Plex and Jellyfin then match by TMDB ID from files on disk, with no virtual file system and no plugin
inside the media server.

- **One show, proper seasons.** Several AniDB entries (seasons, cours, OVAs) land in one TMDB show with TMDB's
  season and episode numbers, taken from the links Shoko already keeps.
- **Event-driven and cheap.** Files are written when Shoko matches, moves, renames or deletes something, a few
  seconds after the show goes quiet, and only when their content changed. Nothing runs while nothing happens.
- **Safe.** The plugin only ever writes `.plexmatch` and `.nfo` files, only inside Shoko's managed folders, and only
  overwrites or deletes files it wrote itself (they carry a `managed-by: shoko-scraper` marker and are recorded in a
  ledger). Anything else is left alone and reported.

The full design is in [docs/design-bible.md](docs/design-bible.md) (written under the working name
*Shoko Sidecar Writer*), and what was learned about Shoko 6.0's plugin API is in
[docs/shoko-api-notes.md](docs/shoko-api-notes.md).

## Requirements

- Shoko Server **6.0+** with the bundled **TMDB plugin** enabled and auto-linking on
- Plex Media Server **1.25.9+** (`.plexmatch`) or **1.43.1+** (NFO agent), and/or Jellyfin
- Shoko must see the media read-write, under the same file names the media servers see
  (folder prefixes may differ between containers; file names must not)

## Install

### From Shoko's plugin browser

In Shoko: *Settings → Plugins → Repositories*, add

```
https://raw.githubusercontent.com/atssuroe/shoko-scraper/metadata/manifest.json
```

then install **Shoko Scraper** from *Browse* and restart Shoko when asked. Updates show up there too.

### By hand

1. Download `ShokoScraper-<version>-any.zip` from the
   [releases](https://github.com/atssuroe/shoko-scraper/releases), or build it:
   `dotnet publish src/ShokoScraper.Plugin -c Release -o out/ShokoScraper`.
2. Stop Shoko and put the files in a folder of their own under `<Shoko data folder>/plugins/`, e.g.
   `plugins/ShokoScraper/` (Docker image: `/home/shoko/.shoko/Shoko.CLI/plugins/ShokoScraper/`). Keep it a
   folder: the `.deps.json` inside makes Shoko load `ShokoScraper.Core.dll` with it.
3. Start Shoko.

**Going back to an older version:** 1.3 to 1.5 read the ledger and leave copied images alone (they stay on disk
until you return to 1.6 or later and use *Purge artwork*); before 1.3 the ledger is set aside once artwork has been
written, so every file counts as foreign until it is rewritten. Purge artwork before going back below 1.3.

**Upgrading from a build before the rename** (folder `SidecarWriter`): delete that folder first. The plugin ID is
the same, so your settings and ledger carry over, and files carrying the old `managed-by: shoko-sidecar-writer`
marker are recognised and get the new marker on their next write.

## First run

The plugin has its own page: *Settings → Plugins → Shoko Scraper* in the Web UI, or
`http://<shoko>:8111/plugin/shoko-scraper` (admins only). Writing is on by default, so before anything else:

1. Turn off Jellyfin's own NFO saver for these libraries (see below), or the two will overwrite each other.
2. On the plugin page tick **Dry run** and save.
3. Click **Audit library**, then **View last library audit**, and **Show details** under *Library*. Check the
   numbers, the files that would not be written and why, and any shows without a show folder.
4. Untick **Dry run**, save, and click **Rebuild all**. A second **Rebuild all** should write nothing.

To check a single series, use **Dry-run audit** on the same page: it shows every file it would write, with the
exact content, for that series and every AniDB entry on the same TMDB show. Its *Artwork* section previews the images v2 will
copy, following the *Artwork* settings, and what a real pass would copy, link or leave alone.

## Artwork

With *Settings → Artwork → Write artwork* on, the plugin copies the images Shoko has **already downloaded** next to the
media, under names Plex, Jellyfin and Kodi all read ([design](docs/artwork-design-bible.md)). It never downloads from a
site itself: an image Shoko has not downloaded yet is requested from Shoko (at most once a day) and copied when it
arrives. Nothing is resized or converted; only JPEG and PNG are written.

| File | Where |
|---|---|
| `poster`, `fanart`, `clearlogo.png`, `banner` | the show folder (and a film's own folder) |
| `season01-poster`, `season-specials-poster` | the show folder |
| `Season01` (Plex) | an AniDB entry folder that is exactly one season |
| `<video>-thumb` (Jellyfin, Kodi) and `<video>` (Plex, a hard link to it) | beside each episode |

- **Art source:** *Shoko* uses what Shoko shows (set a poster as preferred in Shoko and it follows); *TMDB* or *AniDB*
  prefer that site's images. The plugin page's *Images* view shows every image, banners included.
- **Off by default after an upgrade**, on for a new install, so an update never starts copying unasked. Turning it off
  leaves copied images in place; *Purge artwork* removes them (images you replaced by hand stay).
- A large library is filled over several passes (*Most MB copied per pass*, 200 by default). The dashboard shows the
  files, their size, slots still waiting for Shoko, and slots Shoko has no image for.
- Images you put there yourself (or Jellyfin's image saver) are never overwritten; they are listed as conflicts.

One-time setup on the servers:

- **Plex:** library *Advanced* → **Use local assets: on**. Shows that already have a poster picked need one
  *Refresh Metadata*. With the Plex NFO agent, set *Plex agent* to *Plex NFO agent* in the plugin's Artwork settings.
- **Jellyfin:** library → **Save artwork into media folders: off** (otherwise it writes its own `poster.jpg` beside
  the plugin's). Existing items need *Refresh metadata → Replace existing images* once.
- **Kodi:** scan as usual with NFO reading on; *Refresh* an already-scanned show once.
- **Shoko:** *Settings → Metadata* image settings decide what Shoko downloads: enable posters, backdrops, logos (and
  episode thumbnails) with at least one each, or those slots stay empty.

## Episode numbering

*Settings → Output → Episode numbering* picks how episodes are numbered in the files the plugin writes
([design](docs/numbering-modes-design.md)). The IDs written are the same in every mode; the numbers change.

| Mode | One Piece ep. 1000 | Frieren's 2nd cour, ep. 1 | Show in the media server | What the servers need |
|---|---|---|---|---|
| **TMDB seasons** (default) | `S21E892` | `S02E01` | one show, TMDB's seasons | nothing extra |
| **Absolute** | `S01E1000` | `S01E29` | one show, one season | Jellyfin: *Display order: Absolute* on the show (or NFO content *Full*); Plex: episode ordering *TheTVDB (Absolute)*, or turn off *Absolute numbering in .plexmatch too* to keep Plex on TMDB seasons |
| **AniDB** | `S01E1000` | `S01E01` of its own show | each AniDB entry its own show | NFO files only: Plex keeps TMDB seasons through `.plexmatch`. Jellyfin: its AniDB plugin, or NFO content *Full* (the NFO files carry only AniDB IDs). Each entry's folder directly in the library folder |

- In **AniDB** mode, keep each AniDB entry's folder directly in the library (`Anime/Sousou no Frieren/`,
  `Anime/Sousou no Frieren (2026)/`): Jellyfin takes the folder under the library for the series, and Plex still
  merges the folders into one TMDB show by ID. Entries nested in a show folder get a warning.
- Specials keep TMDB's season 0 in absolute mode; in AniDB mode they are AniDB's specials (`S1` is `S00E01`), with
  credits and trailers after them when *Credits, trailers and other extras* is *As specials*.
- After switching, refresh the library in Jellyfin and Kodi with *Replace all metadata*: episodes they already placed
  keep their old numbers otherwise. The plugin rewrites every NFO on its next pass and moves `tvshow.nfo` where needed.
- The plugin page lists what the chosen mode needs under *Status*, and the dry-run audit shows every file's number in
  all three modes.

## fanart.tv banners (optional)

TMDB has few banners, so the plugin can add fanart.tv's to Shoko. It tells Shoko which images fanart.tv has for each
TMDB show and movie, and Shoko downloads them like its own: they appear in the series' *Images* tab, where you can
set one as preferred.

1. On [fanart.tv](https://fanart.tv/get-an-api-key/), sign in and copy your **personal API key**.
2. Paste it under *fanart.tv* on the plugin page and save. The key is sent only to fanart.tv and is never shown again,
   by the plugin page or by Shoko's own settings API.
3. Click **Fetch fanart.tv images** once. New shows get theirs whenever Shoko refreshes their images.

Shoko 6.0's own *Images* tab has no Banners view, so the plugin page has one: search a series, click **Images**,
and pick a tab (Banners, Posters, Backdrops, Logos, Discs). **Set as preferred** there does what Shoko's *Set As
Preferred* does, and v2 will follow that choice when it writes `banner.jpg`. An image Shoko has not downloaded yet has a
**Download** button.

Banners only by default; logos, backgrounds and posters can be ticked too. fanart.tv shows a new image to personal
keys after 2 days. The images go through Shoko's image settings for the *fanart.tv* source (banners are on by
default). With *Write artwork* on, the chosen banner is copied to the show folder as `banner.jpg`.

## Media server setup

Point both servers at the real media folders, never at a VFS folder.

### Plex

- Library type **TV Shows**, scanner **Plex TV Series**, agent **Plex Series**. Films go in a separate **Movies**
  library with **Plex Movie**.
- Episode ordering (library, *Advanced*): **The Movie Database (Aired)**, so Plex numbers episodes the way the
  plugin writes them. If a show uses another TMDB ordering in Shoko, set the same ordering on that show in Plex.
- Turn on *Scan my library automatically* and *Run a partial scan when changes are detected*.
- Alternative: agent **Plex NFO Series** (PMS 1.43.1+) reads the NFO files instead. Pick one per library.
- If you used Shoko Relay: remove its provider and its `!ShokoRelayVFS` folders from these libraries.

### Jellyfin

- Library type **Shows** (and **Movies** for films), pointed at the real anime folders.
- Metadata downloaders: **TheMovieDb** enabled and first. The AniDB plugin is optional, only for shows with no
  TMDB link (written with AniDB IDs).
- **Metadata savers: Nfo off.** Otherwise Jellyfin rewrites the plugin's files and the plugin reports them as
  conflicts.
- Turn on real-time monitoring so new sidecars are picked up quickly.
- If you used Shokofin: remove it from these libraries (or make new ones) so its VFS is not built.

### Folder layout

The plugin adapts to your folders and never moves files, but both servers treat the folder directly under the
library as the series, so the best layout is **one folder per TMDB show**:

```
Anime/
  Frieren - Beyond Journey's End/        <- show files: tvshow.nfo, .plexmatch with the IDs
    Sousou no Frieren/                   <- one AniDB entry = TMDB season 1: season.nfo
      Frieren - 01.mkv  (+ .nfo)
    Sousou no Frieren (2026)/            <- next AniDB entry = TMDB season 2
```

A single-season show can simply be `Anime/<Show>/<files>`. When a show's entries sit in separate top-level
folders, each folder is treated as its own show: Plex merges them by ID, but Jellyfin shows one series per folder.
The plugin page lists such shows under *Library*.

## What gets written

| File | Where | For |
|---|---|---|
| `.plexmatch` | the show folder (IDs, title, year) and each folder with episodes (`ep:` lines with exact file names) | Plex |
| `tvshow.nfo` | the show folder | Jellyfin, Plex NFO agent |
| `season.nfo` | each AniDB entry folder that is exactly one TMDB season | Jellyfin |
| `<video name>.nfo` | next to each episode; one `<episodedetails>` per episode for multi-episode files | Jellyfin, Plex NFO agent |
| `movie.nfo` (+ `.plexmatch`) | a film's own folder; `<video name>.nfo` when the folder is shared | both |

Numbers come from Shoko's TMDB episode links (and the show's preferred TMDB ordering). Files of series with no TMDB
link at all are written with AniDB numbering; an episode Shoko has not linked yet in a linked show is left
unwritten until it is, so AniDB numbers never land inside a TMDB show.

## Settings

On the plugin page. The ones worth knowing:

| Setting | Default | What it does |
|---|---|---|
| Dry run | off | Logs and reports every change, writes nothing |
| Write .plexmatch / Write NFO | on / on | Turn either output off; files already written are removed |
| Episode numbering | TMDB seasons | TMDB seasons, absolute, or AniDB (see above) |
| NFO content | Identity only | *Full* adds plots, air dates and special placement |
| Fall back to AniDB numbering | on | For series with no TMDB link at all |
| Wait for TMDB links | 10 min | How long a newly matched file waits for Shoko to link it to TMDB |
| Use the preferred TMDB ordering | on | Follow the show's TMDB episode group set in Shoko |
| Only these managed folders / Never write into | all / none | Keep the plugin out of drop or staging folders |
| File mode | inherit | e.g. `0664` when the media server runs as another user (Docker) |
| Write artwork | off after an upgrade, on for a new install | Copy Shoko's images next to the media (see Artwork) |
| Art source | Shoko | Shoko, TMDB or AniDB images first |
| fanart.tv: personal API key | not set | Turns on fanart.tv images in Shoko (see above) |
| fanart.tv: banners / logos / backgrounds / posters | on / off / off / off | Which fanart.tv images Shoko gets |

Saving a setting that changes what is written re-renders every series (the fanart.tv settings do not).

## Troubleshooting

- **Logs:** every line starts with `Shoko Scraper:`. Writes, deletes and conflicts are at Information or Warning;
  per-event detail is at Debug.
- **A conflict on `tvshow.nfo`** usually means Jellyfin's NFO saver or another tool wrote it. Delete the file (or
  turn the other writer off) and the next change to the show writes the plugin's own.
- **No fanart.tv images:** look for `fanart.tv refused the API key` in the log (re-enter the key), check that the
  show has a TMDB link (fanart.tv is asked by TMDB ID), and that Shoko's image settings for the *fanart.tv* source
  download banners. A show fanart.tv does not know simply gets none.
- **Artwork slots stay empty:** Shoko has no image of that type, or has not downloaded it. Check Shoko's image
  settings; the dashboard counts both. A `poster.jpg` the plugin did not write is a conflict and is left alone.
- **Remove everything the plugin wrote:** **Purge all** on the plugin page. Files you edited by hand (marker
  removed) are left in place.
- **Known limits:** a folder holding two different shows gets per-episode NFO files but no `.plexmatch`; a video
  file name starting with a space relies on Plex keeping that space in its `ep:` line.

## Releasing

Either publish a GitHub release with a **version tag** like `v1.0.0`, or push an annotated version tag, whose
message becomes the release notes:

```bash
git tag -a v1.2.0 -F release-notes.md
```

```bash
git push origin v1.2.0
```

Other tags, such as `latest`, are refused. A tag with a suffix such as `v1.1.0-beta.1` goes out on the Dev channel as
a pre-release. The `release` workflow runs the tests, builds the zip with `shoko-build`, creates the release if the tag
was pushed, attaches the zip, and records it in `manifest.json` on the `metadata` branch, which is what Shoko's plugin
browser reads.

## License

[MIT](LICENSE): use, copy, change and share it as you like, keeping the copyright notice. Parts adapted from other
projects are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Development

```bash
dotnet test ShokoScraper.slnx
```

| Path | What |
|---|---|
| `src/ShokoScraper.Core` | Model, layout planner, `.plexmatch` and NFO renderers, artwork selector and planner, diff engine, debounce queue, ledger, fanart.tv client. No Shoko reference (a test enforces it) |
| `src/ShokoScraper.Plugin` | Shoko-facing half: identity resolver, show collector, event bridge, worker, bulk actions, the plugin page and its API |
| `tests/ShokoScraper.Core.Tests` | Golden tests (`Golden/<case>/input.json` → exact bytes in `expected/`; `ArtworkGolden/<case>` → planned artwork in `expected.txt`) and unit tests |
| `tests/ShokoScraper.Plugin.Tests` | Resolver, collector and end-to-end sync tests on fake Shoko data and an in-memory disk |
| `spike/ApiSpike` | Compiles every Shoko API the plugin uses, so a breaking change in `Shoko.Abstractions` shows up there first |

After a deliberate change to rendered output, regenerate the golden files and review the diff before committing:

```bash
UPDATE_GOLDEN=1 dotnet test tests/ShokoScraper.Core.Tests
```

### Milestones

| Milestone | State |
|---|---|
| M0 — API spike | **done** |
| M1 — Shoko-free core | **done** |
| M2 — Plugin skeleton loading in Shoko 6 | **done**, checked on a live server |
| M3 — Identity resolver and dry-run audit | **done**, 5 real series audited |
| M4 — Worker, writes, bulk actions | **done**, owner's acceptance run good (2026-12-02) |
| M5 — Hardening and release (with the v1.1 dashboard folded in) | **built**: library dashboard, setup guide, release pipeline; acceptance tests T3, T4, T8, T10, T11 and the first release to go |
| v2 A0 — Artwork API and naming spike ([artwork bible](docs/artwork-design-bible.md)) | API half **done** (notes section 7); naming check A-T0 on the servers to go |
| v2 F0/F1 — fanart.tv image contributor | **done** (F-T1 passed live) |
| v2 A1 — Artwork core: image selector and planner | **done**: 21 planner golden cases, selector and v1-contract tests |
| v2 A2 — Image diff and ledger v2 | **done**: copy, hard link, stale, budget, purge and migration tests |
| v2 A3 — Shoko images and the audit's artwork preview | **built**; dry runs of 5 real series to check |
| v2 A4 — Artwork written by the worker | **built**: image events, download requests, budget, dashboard, Purge artwork; A-T1 to A-T6 to go |
| v2 A5 — Hardening and release | **code done**: rebuild budget and re-checks, large-library test, release notes; A-T7 to A-T9 and v1 T1 to T11 to go |
| Numbering modes N1 — core (TMDB, absolute, AniDB) | **done**: 16 golden cases, mode-switch test; not selectable yet (N3) |
| Numbering modes N2 — resolver (absolute and AniDB numbers) | **built**: shown in the dry-run audit; check on real series |
| Numbering modes N3 — setting, page, artwork | **built**; server checks N-T0 and acceptance N-T1/N-T2 to go |
