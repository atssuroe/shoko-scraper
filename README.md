<p align="center"><img src="assets/logo.svg" width="160" alt="Shoko Scraper logo"></p>

# Shoko Scraper

A Shoko Server 6 plugin that makes Plex, Jellyfin and Kodi show your anime library the way Shoko knows it: every
file matched to the right show and episode, with the right artwork, from plain files written next to the media.
No virtual file system and no plugin inside the media server.

Shoko already knows exactly what each file is, from its hash. Shoko Scraper writes that knowledge to disk:

- **Identity files.** A `.plexmatch` for Plex and Kodi-style `.nfo` files for Jellyfin, Kodi and Plex's NFO agent,
  carrying the TMDB, TVDB, IMDb and AniDB IDs and the exact season and episode of every file. The media servers
  match by ID instead of guessing from file names.
- **Artwork.** The posters, backdrops, logos, banners, season posters and episode stills Shoko has downloaded,
  copied next to the media under the names all three servers read. They follow the image you set as preferred in
  Shoko, and update when Shoko gets a new one.
- **Your choice of numbering.** TMDB seasons (several AniDB entries become one show with proper seasons), one
  absolute number through the whole run, or AniDB's numbering with each AniDB entry its own show.
- **fanart.tv banners.** With your own fanart.tv key, banners (and optionally logos, backgrounds and posters) are
  added to Shoko for TMDB shows and films. A page in the plugin shows and chooses them, since Shoko's own *Images* tab
  has no banners view.

It is **event-driven**: files are written a few seconds after Shoko matches, moves, renames or deletes something,
and only when their content changed; nothing runs while nothing happens. It is **safe**: it writes only inside
Shoko's managed folders, never moves your files, and only overwrites or deletes files it wrote itself (recorded in a
ledger, text files also marked `managed-by: shoko-scraper`). Anything else in the way is left alone and reported.

```
Anime/
  Frieren - Beyond Journey's End/
    .plexmatch  tvshow.nfo                        <- the show's IDs
    poster.jpg  fanart.jpg  clearlogo.png  banner.jpg
    season01-poster.jpg  season02-poster.jpg
    Sousou no Frieren/                            <- AniDB entry = TMDB season 1
      .plexmatch  season.nfo  Season01.jpg
      [Group] Frieren - 01.mkv
      [Group] Frieren - 01.nfo                    <- S01E01, TMDB and AniDB episode IDs
      [Group] Frieren - 01-thumb.jpg              <- episode still (+ a Plex copy, hard-linked)
    Sousou no Frieren (2026)/                     <- next AniDB entry = TMDB season 2
```

## Requirements

- Shoko Server **6.0+** with the bundled **TMDB plugin** enabled and auto-linking on
- One or more of: Plex Media Server **1.25.9+** (`.plexmatch`) or **1.43.1+** (NFO agent), Jellyfin, Kodi
- Shoko must see the media read-write, under the same file names the media servers see (folder prefixes may differ
  between containers; file names must not)

## Install

### From Shoko's plugin browser

In Shoko: *Settings → Plugins → Repositories*, add

```
https://raw.githubusercontent.com/atssuroe/shoko-scraper/metadata/manifest.json
```

then install **Shoko Scraper** from *Browse* and restart Shoko when asked. Updates show up there too (GitHub can
take a few minutes to serve a new release's entry).

### By hand

1. Download `ShokoScraper-<version>-any.zip` from the
   [releases](https://github.com/atssuroe/shoko-scraper/releases), or build it:
   `dotnet publish src/ShokoScraper.Plugin -c Release -o out/ShokoScraper`.
2. Stop Shoko and put the files in a folder of their own under `<Shoko data folder>/plugins/`, e.g.
   `plugins/ShokoScraper/` (Docker image: `/home/shoko/.shoko/Shoko.CLI/plugins/ShokoScraper/`). Keep it a
   folder: the `.deps.json` inside makes Shoko load `ShokoScraper.Core.dll` with it.
3. Start Shoko.

## Getting started

The plugin has its own page: *Settings → Plugins → Shoko Scraper* in the Web UI, or
`http://<shoko>:8111/plugin/shoko-scraper` (admins only). Writing is on by default, so before anything else:

1. Set up the media servers (next section). Above all, turn off Jellyfin's own NFO and artwork savers for these
   libraries, or the two will overwrite each other.
2. On the plugin page tick **Dry run** and save.
3. Click **Audit library**, then **View last library audit**, and **Show details** under *Library*. Check the
   numbers, the files that would not be written and why, and any shows without a show folder.
4. Pick a series under **Dry-run audit**: it shows every file the plugin would write for that series and its whole
   TMDB show, with the exact content, each file's number in all three numberings, and the artwork it would copy
   (which image, from where, and why).
5. Untick **Dry run**, save, and click **Rebuild all**. A second **Rebuild all** should write nothing.

Artwork is **on for a new install** and **off after an upgrade** from an older version, so an update never starts
copying unasked; turn it on under *Artwork → Write artwork*. A large library fills in over several passes.

## Media server setup

Point every server at the real media folders, never at a VFS folder.

### Plex

- Library type **TV Shows**, scanner **Plex TV Series**, agent **Plex Series**. Films go in a separate **Movies**
  library with **Plex Movie**.
- Episode ordering (library, *Advanced*): **The Movie Database (Aired)**, so Plex numbers episodes the way the
  plugin writes them. If a show uses another TMDB ordering in Shoko, set the same ordering on that show in Plex.
- Artwork: library *Advanced* → **Use local assets: on**. Shows that already have a poster picked need one *Refresh
  Metadata* to switch to the local file.
- Turn on *Scan my library automatically* and *Run a partial scan when changes are detected*.
- Alternative: agent **Plex NFO Series** (PMS 1.43.1+) reads the NFO files instead. Pick one per library, and set
  *Plex agent* to *Plex NFO agent* in the plugin's Artwork settings.
- If you used Shoko Relay: remove its provider and its `!ShokoRelayVFS` folders from these libraries.

### Jellyfin

- Library type **Shows** (and **Movies** for films), pointed at the real anime folders.
- Metadata downloaders: **TheMovieDb** enabled and first. The AniDB plugin is needed only for shows with no TMDB
  link, and for AniDB numbering (or use NFO content *Full*, so titles come from Shoko).
- **Metadata savers: Nfo off** and **Save artwork into media folders: off**. Otherwise Jellyfin rewrites the
  plugin's files, or writes its own `poster.jpg` beside them, and the plugin reports them as conflicts.
- Turn on real-time monitoring so new files are picked up quickly. Existing items need *Refresh metadata → Replace
  existing images* once after artwork is turned on.
- If you used Shokofin: remove it from these libraries (or make new ones) so its VFS is not built.

### Kodi

- Add the folder as TV shows (and movies) with the TMDB scraper or *Local information only*, NFO reading on. Kodi
  takes local art by these names on scan; *Refresh* an already-scanned show once.

### Shoko

- *Settings → Metadata* image settings decide what Shoko downloads, and so what the plugin can copy: enable posters,
  backdrops, logos and episode thumbnails with at least one each, or those artwork slots stay empty.

## Folder layout

The plugin adapts to your folders and never moves files, but every server treats the folder directly under the
library as the series, so the best layout is **one folder per TMDB show**, with one subfolder per AniDB entry (as in
the example at the top). A single-season show can simply be `Anime/<Show>/<files>`.

When a show's entries sit in separate top-level folders, each folder is treated as its own show: Plex merges them by
ID, but Jellyfin shows one series per folder, and only episode stills are copied there. The plugin page lists such
shows under *Library*. (With AniDB numbering this top-level layout is the right one; see below.)

## What gets written

| File | Where | For |
|---|---|---|
| `.plexmatch` | the show folder (IDs, title, year) and each folder with episodes (`ep:` lines with exact file names) | Plex |
| `tvshow.nfo` | the show folder | Jellyfin, Kodi, Plex NFO agent |
| `season.nfo` | each AniDB entry folder that is exactly one season | Jellyfin, Kodi |
| `<video name>.nfo` | next to each episode; one `<episodedetails>` per episode for multi-episode files | Jellyfin, Kodi, Plex NFO agent |
| `movie.nfo` (+ `.plexmatch`) | a film's own folder; `<video name>.nfo` when the folder is shared | all |
| `poster`, `fanart`, `clearlogo.png`, `banner` | the show folder, and a film's own folder | all |
| `season01-poster`, `season-specials-poster` | the show folder | all |
| `Season01` | an AniDB entry folder that is exactly one season | Plex |
| `<video name>-thumb` and `<video name>` | beside each episode (the second a hard link to the first) | Jellyfin and Kodi; Plex |

Numbers come from Shoko's TMDB episode links (and the show's preferred TMDB ordering). Files of series with no TMDB
link at all are written with AniDB numbering; an episode Shoko has not linked yet in a linked show is left unwritten
until it is, so AniDB numbers never land inside a TMDB show. Images are copied as Shoko stored them, never resized or
converted; only JPEG and PNG are written.

## Artwork

With *Write artwork* on, the plugin copies the images Shoko has **already downloaded**
([design](docs/artwork-design-bible.md)). It never downloads from a site itself: an image Shoko has not downloaded
yet is requested from Shoko (at most once a day) and copied when it arrives.

- **Art source:** *Shoko* uses what Shoko shows (set a poster as preferred in Shoko and it follows); *TMDB* or
  *AniDB* prefer that site's images. A show's poster is the TMDB show's; an AniDB entry's picture is that season's
  poster. The plugin page's **Images** view shows every image of a series, banners included, and sets the preferred
  one.
- A large library is filled over several passes (*Most MB copied per pass*, 200 by default). The dashboard shows the
  files, their size, slots still waiting for Shoko, and slots Shoko has no image for.
- Images you put there yourself (or another tool's) are never overwritten; they are listed as conflicts. Turning
  artwork off leaves copied images in place; **Purge artwork** removes them (images you replaced by hand stay).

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
  merges the folders into one TMDB show by ID. Each entry folder gets its own show art. Entries nested in a show
  folder get a warning.
- Specials keep TMDB's season 0 in absolute mode; in AniDB mode they are AniDB's specials (`S1` is `S00E01`), with
  credits and trailers after them when *Credits, trailers and other extras* is *As specials*.
- After switching, refresh the library in Jellyfin and Kodi with *Replace all metadata*: episodes they already placed
  keep their old numbers otherwise. The plugin rewrites every NFO on its next pass and moves `tvshow.nfo` where needed.
- The plugin page lists what the chosen mode needs under *Status*.

## fanart.tv (optional)

TMDB has few banners, so the plugin can add fanart.tv's to Shoko. It tells Shoko which images fanart.tv has for each
TMDB show and film, and Shoko downloads them like its own: they appear in the series' images, where you can set one
as preferred, and with *Write artwork* on the chosen banner becomes the show's `banner.jpg`.

1. On [fanart.tv](https://fanart.tv/get-an-api-key/), sign in and copy your **personal API key**.
2. Paste it under *fanart.tv* on the plugin page and save. The key is sent only to fanart.tv and is never shown again,
   by the plugin page or by Shoko's own settings API.
3. Click **Fetch fanart.tv images** once. New shows get theirs whenever Shoko refreshes their images.

Banners only by default; logos, backgrounds and posters can be ticked too. fanart.tv shows a new image to personal
keys after 2 days. The images go through Shoko's image settings for the *fanart.tv* source (banners are on by
default).

## Settings

On the plugin page. The ones worth knowing:

| Setting | Default | What it does |
|---|---|---|
| Dry run | off | Logs and reports every change, writes nothing |
| Write .plexmatch / Write NFO | on / on | Turn either output off; files already written are removed |
| Episode numbering | TMDB seasons | TMDB seasons, absolute, or AniDB |
| NFO content | Identity only | *Full* adds plots, air dates and special placement |
| Fall back to AniDB numbering | on | For series with no TMDB link at all |
| Wait for TMDB links | 10 min | How long a newly matched file waits for Shoko to link it to TMDB |
| Use the preferred TMDB ordering | on | Follow the show's TMDB episode group set in Shoko |
| Only these managed folders / Never write into | all / none | Keep the plugin out of drop or staging folders |
| File mode | inherit | e.g. `0664` when the media server runs as another user (Docker) |
| Write artwork | on for a new install, off after an upgrade | Copy Shoko's images next to the media |
| Art source | Shoko | Shoko, TMDB or AniDB images first |
| For Plex / Jellyfin / Kodi, Plex agent | all / Plex Series | Which servers' image names to write |
| fanart.tv: personal API key | not set | Turns on fanart.tv images in Shoko |
| fanart.tv: banners / logos / backgrounds / posters | on / off / off / off | Which fanart.tv images Shoko gets |

Saving a setting that changes what is written re-renders every series (the fanart.tv settings do not).

## Troubleshooting

- **Logs:** every line starts with `Shoko Scraper:`. Writes, deletes and conflicts are at Information or Warning;
  per-event detail is at Debug.
- **A conflict on `tvshow.nfo` or `poster.jpg`** usually means Jellyfin's NFO or artwork saver, or another tool,
  wrote it. Delete the file (or turn the other writer off) and the next change to the show writes the plugin's own.
- **Artwork slots stay empty:** Shoko has no image of that type, or has not downloaded it yet. Check Shoko's image
  settings; the dashboard counts both.
- **No fanart.tv images:** look for `fanart.tv refused the API key` in the log (re-enter the key), check that the
  show has a TMDB link (fanart.tv is asked by TMDB ID), and that Shoko's image settings for the *fanart.tv* source
  download banners. A show fanart.tv does not know simply gets none.
- **Remove everything the plugin wrote:** **Purge all** on the plugin page (**Purge artwork** for the images
  only). Files you edited or replaced by hand are left in place.
- **Known limits:** a folder holding two different shows gets per-episode NFO files and stills but no `.plexmatch`
  or show art; a video file name starting with a space relies on Plex keeping that space in its `ep:` line.

## Upgrading and going back

- **Going back to an older version:** 1.3 to 1.5 read the ledger and leave copied images alone (they stay on disk
  until you return to 1.6 or later and use *Purge artwork*); before 1.3 the ledger is set aside once artwork has been
  written, so every file counts as foreign until it is rewritten. Purge artwork before going back below 1.3.
- **From a build before the rename** (folder `SidecarWriter`): delete that folder first. The plugin ID is the same,
  so your settings and ledger carry over, and files carrying the old `managed-by: shoko-sidecar-writer` marker are
  recognised and get the new marker on their next write.
- What changed in each release: [CHANGELOG.md](CHANGELOG.md).

## License

[MIT](LICENSE): use, copy, change and share it as you like, keeping the copyright notice. Parts adapted from other
projects are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

---

## For contributors

### Design documents

- [docs/design-bible.md](docs/design-bible.md): identity files (written under the working name *Shoko Sidecar
  Writer*)
- [docs/artwork-design-bible.md](docs/artwork-design-bible.md): artwork and the fanart.tv contributor
- [docs/numbering-modes-design.md](docs/numbering-modes-design.md): TMDB, absolute and AniDB numbering
- [docs/shoko-api-notes.md](docs/shoko-api-notes.md): what was learned about Shoko 6.0's plugin API and fanart.tv's
- [docs/milestones.md](docs/milestones.md): build milestones and their state

### Development

```bash
dotnet test ShokoScraper.slnx
```

| Path | What |
|---|---|
| `src/ShokoScraper.Core` | Model, layout planner, numbering, `.plexmatch` and NFO renderers, artwork selector and planner, diff engines, debounce queue, ledger, fanart.tv client. No Shoko reference (a test enforces it) |
| `src/ShokoScraper.Plugin` | Shoko-facing half: identity and artwork resolvers, show collector, event bridge, worker, bulk actions, fanart.tv contributor, the plugin page and its API |
| `tests/ShokoScraper.Core.Tests` | Golden tests (`Golden/<case>/input.json` → exact bytes in `expected/`; `ArtworkGolden/<case>` → planned artwork in `expected.txt`) and unit tests |
| `tests/ShokoScraper.Plugin.Tests` | Resolver, collector and end-to-end sync tests on fake Shoko data and an in-memory disk |
| `spike/ApiSpike` | Compiles every Shoko API the plugin uses, so a breaking change in `Shoko.Abstractions` shows up there first |

After a deliberate change to rendered output, regenerate the golden files and review the diff before committing:

```bash
UPDATE_GOLDEN=1 dotnet test tests/ShokoScraper.Core.Tests
```

### Releasing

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
