# Shoko Sidecar Writer — Design Bible

Dec 2, 2026 · @Joe

> **Renamed to Shoko Scraper (2026-12-02).** Code, routes (`/plugin/shoko-scraper`) and the file marker (`managed-by: shoko-scraper`) now use that name; files carrying the old `managed-by: shoko-sidecar-writer` marker still count as owned and are rewritten with the new one. The rest of this document keeps the working name.

## 1. Purpose and goals

Build a Shoko Server plugin (working name **Shoko Sidecar Writer**) that writes Shoko's hash-verified identity for every anime file to plain sidecar files next to the media: `.plexmatch` for Plex and `.nfo` for Jellyfin. The media servers then match by ID from files on disk, with no virtual file system (VFS), no media-server plugin, and no extra library scan cost beyond what they already do.

**Goals**

- **G1 — Correct identity on disk.** Every file Shoko has matched gets a series ID (TMDB, plus TVDB/IMDb when known), a season number and an episode number that Plex and Jellyfin accept as authoritative.
- **G2 — Bridge AniDB to TMDB seasons.** AniDB treats each season or cour as its own anime. The plugin uses Shoko's AniDB→TMDB cross-references to write the TMDB show ID and the TMDB season/episode numbers, so several AniDB entries land in one show with proper seasons.
- **G3 — Event-driven and cheap.** Writes happen in response to Shoko events (file matched, series updated, file moved/deleted). No polling, no full rescans in steady state, no background VFS rebuilds.
- **G4 — Fast pickup.** A new file is identified by Shoko, its sidecars are written within seconds, and the media server's own file watcher or next scan picks it up correctly on the first pass.
- **G5 — Safe.** The plugin only ever writes or deletes files it created itself, never touches media files, and is idempotent (re-running produces byte-identical output).

**Non-goals**

- Not a media-server plugin. Nothing is installed in Plex or Jellyfin beyond enabling their built-in readers.
- Not a renamer or mover. Shoko's own renamer, or the user, decides the folder layout; this plugin adapts to it.
- No artwork downloading in v1 (Jellyfin and Plex fetch art from TMDB once the IDs are known). Optional later.
- No watched-state sync (Shokofin/Shoko Relay feature). Out of scope.

**Success criteria**

- A multi-season anime spread across 3+ AniDB entries shows up in both Plex and Jellyfin as **one** show with correct season and episode numbers and no manual fixes.
- Adding one new episode file results in sidecar writes touching only that file's folder, within 10 seconds of Shoko finishing the match.
- Plugin CPU and memory are negligible at idle (no timers beyond a debounce queue).

## 2. Background: the problem being solved

Shoko knows exactly what every file is, but Plex and Jellyfin only see file names, and the tools that bridge the two do it by maintaining a parallel link tree.

**How Shoko identifies files.** Shoko hashes each file (ED2K and others) and looks the hash up on AniDB, so identity does not depend on the file name. The result is an AniDB anime ID plus an AniDB episode ID and type (regular, special, credit, trailer, parody, other).

**The structural mismatch.** AniDB gives every season, cour, OVA and movie its own anime entry. TMDB (and TVDB) model one show with numbered seasons. Example: an anime with three AniDB entries is one TMDB show with Seasons 1–3. Media servers use the TMDB/TVDB model, so a folder per AniDB entry shows up as three separate shows, or gets mismatched.

**What Shoko already has.** Since Shoko 5.0, Shoko links AniDB anime to TMDB shows and movies, and links individual AniDB episodes to TMDB episodes (with TMDB season and episode numbers). Shoko 6.0 (released late November 2026) moved TMDB into a bundled first-party plugin and stores these as cross-source links, keyed by `MetadataGuid` strings such as `tmdb://…`. That cross-reference data is the input this plugin turns into sidecars.

**Why the current bridges are heavy.**

- **Shokofin (Jellyfin)** and **Shoko Relay (Plex)** both present Shoko's structure to the media server through a virtual file system: a second tree of symlinks (hard links on Windows) laid out the way the media server expects. Shoko Relay keeps it in a `!ShokoRelayVFS` folder inside each managed folder.
- Every file add, match, rename, move, delete, flag change or TMDB link change triggers a VFS update, followed by a media-server partial scan and metadata refresh.
- The media server also calls back into Shoko for metadata on every refresh, so a library refresh can keep the media server busy for minutes.

**The idea.** Write Shoko's answer once, as small text files next to the real media, at the moment Shoko learns it. The media servers' built-in, well-optimised local readers (`.plexmatch` hints in Plex, NFO in Jellyfin) do the rest, and fetch artwork and descriptions from TMDB by ID. No symlink tree, no callbacks, no plugin inside the media server.

## 3. Architecture

One Shoko plugin with two halves: a thin Shoko-facing layer (events, resolver, worker) and a Shoko-free core (layout, renderers, diff) that holds all file-format logic.

&#91;embedded content: architecture · plugin inside Shoko, sidecars on disk, servers read them\]

Read left to right: Shoko events mark a show dirty, the resolver turns its files into TMDB season and episode numbers, the core renders and writes only changed sidecars, and each media server reads them with its own built-in local reader.

## 4. Shoko plugin API surface (target: Shoko Server 6.x)

Target **Shoko Server 6.0+ and `Shoko.Abstractions` 6.x on .NET 10** only. Plugins built against 5.x (`Shoko.Plugin.Abstractions`) do not load on 6.0, and 6.0 is where TMDB became a plugin with first-class cross-source links, so there is no reason to support 5.x.

> **Agent instruction:** names marked *(verify)* were not confirmed from published docs. Before coding against them, read the `Shoko.Abstractions` source and its per-namespace `README.md` files (Video, Metadata, Metadata/Services, Metadata/Providers, Plugin, Core/Services) in the ShokoServer repo, and use the reference plugins listed below.

**Project setup (confirmed)**

- One assembly, exactly one public class implementing `IPlugin` with a stable `Guid ID`, `Name`, `Description`, and a public parameterless constructor (no constructor injection on the plugin class).
- `<PackageReference Include="Shoko.Abstractions" Version="6.*" ExcludeAssets="runtime" />`. Without `ExcludeAssets="runtime"` the plugin loads its own copy of `IPlugin` and is silently skipped.
- Add `Shoko.BuildTools.Targets` with `PrivateAssets="All"` to embed package metadata. `PackageID` must equal `IPlugin.ID`. Set `<PluginNamespace>` to a kebab-case value, e.g. `sidecar-writer`.
- Everything Shoko must discover is `public`; internal types are skipped silently.

**Lifecycle and DI (confirmed)**

| Step | Hook | Use it for |
| --- | --- | --- |
| Service registration | `IPluginServiceRegistration.RegisterServices(IServiceCollection, IApplicationPaths)` (public static) | Register `SidecarWriter`, `IdentityResolver`, renderers, the write queue as singletons; a hosted service for the debounce loop |
| Setup | `IPlugin.Setup(IServiceProvider)` | Resolve services, subscribe to events |
| Ready | `IPlugin.Ready()` | Nothing needed |
| Database open | `AboutToStart` / `Started` server events | Start processing the queue only after `Started` (DB needed for lookups) |

- Plugin data folder: inject `PluginPaths<SidecarWriterPlugin>` (config, database, cache folders). Use it for the ownership ledger (section 8).
- Logging: `ILogger<T>` via DI in services (not in the `IPlugin` class).

**Configuration (confirmed)**

- A public class implementing `IConfiguration` is discovered automatically and gets a generated settings page in the Shoko Web UI. *(M3 correction: the server serves its schema, but the Web UI current at 6.0 (built 2026-11-29) renders no page for a plugin's configuration and lists no plugin executable actions. The plugin therefore serves its own page at `/plugin/sidecar-writer`, listed through `IPlugin.GetPages()` under Settings → Plugins, carrying the settings and the dry-run audit.)* Load it with `ConfigurationProvider<SidecarWriterConfig>.Load()`. Schema in section 9.

**Services to call**

| Need | Service | Status |
| --- | --- | --- |
| Enumerate video files, their locations and managed folders | `IVideoService` | confirmed name; members *(verify)* |
| Which episodes a file contains (release info) | `IVideoReleaseService` | confirmed name; members *(verify)* |
| Series, episodes, groups, orderings | `IMetadataService`, `IMetadataOrderingService` | confirmed names |
| AniDB↔TMDB links, episode links with TMDB season/episode numbers | cross-source links via `MetadataGuid`; `IMetadataLinkingService` | link model confirmed; read API *(verify)* |
| Bulk jobs (“Rebuild all sidecars”) | `IExecutableAction` / `IScheduledAction` (auto-registered) or `Shoko.QueueProcessor` `IQueueJob` | confirmed |

**Events to subscribe to**

| Event | Source | Why |
| --- | --- | --- |
| `SeriesAdded`, `SeriesUpdated` (check `MetadataSource`) | `IMetadataService` (confirmed) | AniDB or TMDB data changed: titles, links, episode numbering |
| Release saved / matched | `IVideoReleaseService` *(verify name)* | A file was identified: primary trigger |
| Release removed | `IVideoReleaseService` *(verify)* | File unlinked: remove its sidecars |
| File relocated (moved/renamed) | `IVideoService` / `IVideoRelocationService` *(verify)* | Move or rewrite sidecars at new path |
| File deleted | `IVideoService` *(verify)* | Delete owned sidecars, clean empty-folder files |
| TMDB link added/removed/changed, preferred ordering changed | TMDB plugin / linking service *(verify)* | Re-resolve the whole affected show |
| Episode hidden/shown, video ignored/variation | *(verify)* | Exclude or re-include |

Shoko Relay reacts to the same set of triggers for its VFS (files added/matched, unlinked, renamed, moved, deleted; ignore/variation flags; hidden episodes; series deletion; TMDB link and ordering changes), so its source is a good map of the exact 6.x event names.

**Reference code to read first**

- `revam/dotnet-shoko-plugin-release-exporter`: by a Shoko maintainer; writes a sidecar next to each video when a release is matched or updated, moves it on relocation, optional delete on removal, and exposes “export all” / “purge” actions. Closest existing match to this project's shape.
- `revam/dotnet-shoko-plugin-relocation-plus`: moves extra files along with their video.
- `natyusha/ShokoRelay`: a 6.x plugin that resolves TMDB numbering, merged series and ordering for Plex; reuse its resolution logic ideas, not its VFS.
- `ShokoAnime/Shokofin`: AniDB/Shoko/TMDB structure modes and per-series overrides.

## 5. Identity resolution: AniDB → TMDB show, season, episode

The `IdentityResolver` turns one video file into one `FileIdentity` record, using only data Shoko already holds; it never calls TMDB or AniDB itself. Renderers (sections 6–7) consume `FileIdentity` and never touch Shoko services.

**Output model (pure data, no Shoko types)**

```csharp
record ShowRef(int? TmdbShowId, int? TvdbId, string? ImdbId, string Title, int? Year,
               string? Plot = null);                            // Plot: full NFO mode only
record AnidbEntryRef(int AnimeId, string Title);                // the AniDB entry a file comes from
record EpisodeRef(int Season, int Episode, int? TmdbEpisodeId, int AnidbEpisodeId,
                  string? Title, DateOnly? Aired, string? Plot,
                  int? AirsBeforeSeason, int? AirsBeforeEpisode); // special placement, full mode
record FileIdentity(string VideoPath, string ManagedFolderRoot,
                    MediaKind Kind,                                // Episode | Movie | Extra | Pending | Unresolved
                    ShowRef Show, AnidbEntryRef AnidbEntry,
                    IReadOnlyList<EpisodeRef> Episodes,            // >1 = multi-episode file
                    int? TmdbMovieId, IdentitySource Source,       // Tmdb | AnidbFallback
                    string? SkipReason)
{ string ShowKey { get; } }                                     // tmdb:ID | anidb:ID | tmdb-movie:ID | anidb-movie:ID
```

**Algorithm, per video file**

1. **Release.** Get the file's release info (AniDB episodes it contains). No release, or the video is ignored → `Unresolved` (sidecars removed if present).
2. **Episode type filter.** For each AniDB episode: regular → continue; special → continue (may map to TMDB season 0 or a regular TMDB episode); credit / trailer / parody / other → `Extra`, handled by the `extrasMode` setting (default: skip). Hidden episodes are skipped.
3. **Movie check.** If the Shoko series is linked to a TMDB **movie** (and not to a TMDB show for this episode), emit `Movie` with `TmdbMovieId`. AniDB entries of type Movie with no TMDB link fall back to title + year.
4. **TMDB episode links.** Read the AniDB episode's links to TMDB episodes. Shoko stores the TMDB season and episode number on these links. Rules:
   - One AniDB ep → one TMDB ep: use its season/episode.
   - One AniDB ep → several TMDB eps (double-length episode): emit a range `SxxEyy-Ezz`, sorted.
   - Several AniDB eps in one file: concatenate in order; if they are contiguous in one TMDB season emit a range, otherwise list them (NFO supports several `<episodedetails>`; `.plexmatch` gets one `ep:` line per episode number range).
   - Several AniDB eps → one TMDB ep (split episode): both files map to the same TMDB number; Plex treats them as parts; Jellyfin shows two versions. Log at Info.
5. **Ordering.** If the user picked a preferred TMDB ordering (episode group) for the show in Shoko and `respectPreferredOrdering` is on, use the season/episode numbers from that ordering instead of the default TMDB numbering. The media server must be set to the same ordering (section 11). If the preferred ordering leaves an episode out (its place in that ordering is `null`), fall back to the default TMDB numbering for that episode and log at Info. *(Decided 2026-12-02.)* *(M3)* Only TMDB-sourced orderings are followed: a user's local ordering in Shoko cannot be set in Plex or Jellyfin, so it falls back to default numbering with a note.
6. **Show.** Take the TMDB show ID from the episode link (not the series link), so one AniDB entry that spans two TMDB shows still resolves correctly. Add TVDB and IMDb IDs from the TMDB show's external IDs when Shoko has them.
7. **Link grace period.** If the file has no TMDB link yet, or its Shoko episode does not exist yet, **and** TMDB auto-linking is enabled for the series **and** the series was created less than `linkGraceMinutes` ago: emit `Pending` and write nothing (existing sidecars stay as they are). The `SeriesAdded`/`SeriesUpdated`/`LinksChanged` event that follows re-renders it. The worker also re-queues the show for when the grace period ends, so a series TMDB never links still gets step 8. Reason: on a new anime, Shoko raises the release event before the series and its TMDB links exist, and writing AniDB fallback sidecars first gives the media server a wrong first match (section 15). *(Decided 2026-12-02.)*
8. **Fallback (no TMDB link).** If `anidbFallback` is on: season 1 = AniDB regular episode number, season 0 = AniDB special number, show = AniDB main title + year, `Source = AnidbFallback`. Otherwise `Unresolved` with `SkipReason = "no TMDB link"`. Never guess a TMDB ID. *(M3)* The fallback applies only to AniDB entries with **no** TMDB link at all. An unlinked episode of an entry that is linked to TMDB stays `Pending` during the grace period, then `Unresolved` until Shoko links it: AniDB numbering inside a TMDB show would collide with TMDB's (part 2's episode 1 is not S01E01). The same goes for extras written as specials: in a TMDB show only linked extras are written; in a fallback show they are numbered after the last real special. The grace clock starts when the release was saved, since the series may not exist yet.
9. **Consistency check.** If episodes in one file resolve to different TMDB shows, emit `Unresolved` with a reason, and write nothing for that file.

**Grouping and folder layout**

The plugin must decide where show-level files (`tvshow.nfo`, root `.plexmatch`) go. It groups every resolved file by TMDB show ID (or AniDB anime ID for fallbacks), then finds the **show root**:

- Start at the deepest common ancestor folder of all files in the group. If it lies strictly below the managed-folder root **and** contains no video of another group, climb to its parent while the parent also passes both checks; the highest folder reached is the show root. → **Layout A (show folder)**. *(M1: the climb was added so a show whose only AniDB entry sits in `Show/Entry/` gets its show files in `Show/`, the folder both servers treat as the series. Without it the root would be the entry folder.)*
- Otherwise each folder that holds files of the group is treated as its own root. → **Layout B (per-folder)**.
- A folder that is the managed-folder root, or holds another show's videos at any depth, is **shared**: it gets only per-video NFO files, never a `.plexmatch`, `tvshow.nfo` or `season.nfo`, since a folder-level file there would also steer the other show (or, at the root, every show).
- "Videos of another group" means videos resolved to a different show or film. Unmatched, pending and ignored videos do not count, so a file Shoko has not identified yet does not flip a clean show folder to Layout B.

Layout A is the one that works well in both servers. Jellyfin creates one series per series folder and does not merge two folders that share a TMDB ID, so Layout B produces duplicate shows there. Plex groups by matched ID, so Layout B should merge in Plex (acceptance test T3 must confirm this). The plugin logs a warning per show in Layout B and shows a count on its dashboard.

Recommended folder layout (produced by Shoko's renamer/relocation, not by this plugin in v1):

```
Anime/
  Frieren - Beyond Journey's End/          <- show root: tvshow.nfo, .plexmatch
    Sousou no Frieren/                      <- AniDB entry folder = TMDB season 1: season.nfo
      [Group] Frieren - 01.mkv  (+ .nfo)
    Sousou no Frieren (2026)/               <- next AniDB entry = TMDB season 2
```

When an AniDB entry folder maps to exactly one TMDB season, the folder also gets a season-level `.plexmatch` (`season: N`) and a `season.nfo` (`<seasonnumber>N</seasonnumber>`). When it spans seasons, only per-episode hints are written and no season-level hint. Specials (season 0) next to one regular season do not count as a second season, as in the section 6 example: an entry folder holds its own specials, and their `SPxx` hints override the folder's season.

## 6. `.plexmatch` output (Plex)

The plugin writes one show-level `.plexmatch` at the show root with the IDs, and one per folder with episode hints for the files in that folder; ID hints override title, year and folder name, and episode hints override whatever Plex parses from file names. Requires Plex Media Server 1.25.9+ ([Plex docs](https://support.plex.tv/articles/plexmatch/)).

**Format rules the renderer must follow**

- File name exactly `.plexmatch` (no extension). UTF-8, no BOM, `\n` line endings.
- One `name: value` per line; names are case-insensitive; blank lines and `#` lines are ignored.
- A series-level file also applies to subfolders. A file in a subfolder can only give episode hints for files in its own folder.
- Episode hint: `ep: <number>: <file name>`. The colon must come right after the number, and the file name must match a file in that folder exactly (case included).
- Number formats: `S03E04`, `SP04` (season 0), ranges `S01E01-E02` or `S03E12-S03E13`. The plugin writes a season-0 range as `S00E04-E05`, and a range crossing seasons as two lines.
- `tmdbid`, `tvdbid`, `imdbid` override `title`, `year` and the folder name. `season:` overrides the season parsed from the folder name; an `S..E..` episode hint overrides everything.

**What the plugin writes**

| File location | Hints written | When |
| --- | --- | --- |
| Show root (Layout A) | marker comment, `title`, `year`, `tmdbid`, `tvdbid` (if known), `imdbid` (if known) | Show has at least one resolved file |
| Each folder with resolved episodes | marker comment, `season: N` (only if every file in the folder is in season N), one `ep:` line per file, sorted by season then episode | Always |
| Each folder (Layout B) | show-level hints **and** episode hints in one file | Folder is its own root |
| Movie folder | marker comment, `title`, `year`, `tmdbid`, `imdbid` | `Kind = Movie`, and the movie is alone in its folder |

Always use explicit `SxxEyy` / `SPyy` numbers in `ep:` lines, never bare numbers, so the folder name can never change the season. Fallback (AniDB-only) shows get `title` + `year` and episode hints only; no ID line, because Plex has no AniDB hint.

**Example (show root and one season folder)**

```text
# managed-by: shoko-sidecar-writer v1 — regenerated automatically, edits will be overwritten
# anidb-anime: 17617, 18897
title: Frieren: Beyond Journey's End
year: 2023
tmdbid: 209867
tvdbid: 424536
```

```text
# managed-by: shoko-sidecar-writer v1 — regenerated automatically, edits will be overwritten
# anidb-anime: 17617
season: 1
ep: S01E01: [Group] Frieren - 01.mkv
ep: S01E02: [Group] Frieren - 02.mkv
ep: SP01: [Group] Frieren - S1.mkv
```

(IDs in the example are illustrative only.)

**Not used:** `pattern:` hints (static per-file lines are simpler and exact) and `guid:` (format documented but behaviour is not).

## 7. NFO output (Jellyfin, and optionally Plex's NFO agent)

The plugin writes Kodi-spec NFO files: `tvshow.nfo` at the show root, `season.nfo` per single-season folder, `<video name>.nfo` beside each episode, and `movie.nfo` (or `<video name>.nfo`) for movies. Jellyfin always reads local NFO and gives it priority over remote providers ([Jellyfin docs](https://jellyfin.org/docs/general/server/metadata/nfo)). The same files also work with Plex's NFO agent (Plex Media Server 1.43.1+), which is an alternative to `.plexmatch` for users who prefer it ([Plex NFO docs](https://support.plex.tv/articles/using-nfo-metadata-files-with-plex/)).

**Two content modes (setting `nfoMode`)**

- `identity` (default): IDs, season/episode numbers, title, year. The media server fetches everything else (plot, art, cast) from TMDB by ID. Smallest files, nothing to keep in sync.
- `full`: also writes plot, aired date, alternate titles and AniDB ratings from Shoko. Use it when episode numbers come from a non-default TMDB ordering, so the server cannot look episodes up correctly by number, or when no TMDB link exists.

**Renderer rules**

- UTF-8 XML with `<?xml version="1.0" encoding="utf-8" standalone="yes"?>`, generated with `XmlWriter`, never string concatenation.
- First child is a marker comment: `<!-- managed-by: shoko-sidecar-writer v1 -->`.
- IDs go in `<uniqueid type="...">`, exactly one with `default="true"`: `tmdb` when known, else `anidb`. Also write `tvdb` and `imdb` when known, and `anidb` always (as non-default). Jellyfin and Plex both prefer `uniqueid`.
- Never write `<lockdata>true</lockdata>` by default (setting `lockData`, default false), so users can still edit in the UI.
- Multi-episode files: one `.nfo` holding one `<episodedetails>` block per episode, in order.
- Jellyfin's own **NFO saver must be off** for these libraries, or Jellyfin will overwrite the plugin's files (and the plugin will fight back). The plugin detects a foreign NFO (no marker) and leaves it alone (section 8).

**`tvshow.nfo` (identity mode)**

```xml
<?xml version="1.0" encoding="utf-8" standalone="yes"?>
<tvshow>
  <!-- managed-by: shoko-sidecar-writer v1 -->
  <title>Frieren: Beyond Journey's End</title>
  <year>2023</year>
  <uniqueid type="tmdb" default="true">209867</uniqueid>
  <uniqueid type="tvdb">424536</uniqueid>
  <uniqueid type="anidb">17617</uniqueid>
  <namedseason number="1">Sousou no Frieren</namedseason>
</tvshow>
```

`<namedseason>` (optional, setting `seasonNamesFromAnidb`) names each TMDB season after its AniDB entry. Plex's NFO agent reads season names only from here. *(M1)* A regular season is named only when exactly one AniDB entry fills it **and** that entry fills no other regular season; season 0 is never named. So a split cour (two entries, one season) and a long-runner (one entry, many seasons) keep TMDB's own season names, and the `season.nfo` title follows the same rule. *(2026-12-02)* The `anidb` uniqueid in `season.nfo` follows that rule too: only a season that is exactly one AniDB entry carries its ID, so a long-runner sorted into TMDB season folders (One Piece: one entry, 21+ seasons) gets plain per-season `season.nfo` files numbered by TMDB, and a split cour's halves do not each claim the season. The `anidb` uniqueid in `tvshow.nfo` is the entry the show starts with (earliest regular season, then specials). *(M3 audits)* A show whose regular seasons all come from one AniDB entry gets no season names: "Season 1" reads better than the show's full AniDB romaji title. Episode titles that are only TMDB placeholders ("Episode 10") are not written either, since Jellyfin would keep them over TMDB's later real title; a real AniDB title is used instead when there is one.

**`season.nfo`**

```xml
<season>
  <!-- managed-by: shoko-sidecar-writer v1 -->
  <seasonnumber>1</seasonnumber>
  <title>Sousou no Frieren</title>
  <uniqueid type="anidb">17617</uniqueid>
</season>
```

**Episode NFO**

```xml
<episodedetails>
  <!-- managed-by: shoko-sidecar-writer v1 -->
  <title>The Journey's End</title>
  <season>1</season>
  <episode>1</episode>
  <uniqueid type="tmdb" default="true">4800001</uniqueid>
  <uniqueid type="anidb">275001</uniqueid>
  <!-- full mode adds: <plot>, <aired>, <displayseason>/<displayepisode> for specials -->
</episodedetails>
```

Specials mapped to TMDB season 0 get `<season>0</season>`; in `full` mode also `<displayseason>`/`<displayepisode>` (or Jellyfin's `airsbefore_season` / `airsbefore_episode`) so they sort next to the right episode.

**`movie.nfo`**: `<movie>` with `<title>`, `<year>`, `<uniqueid type="tmdb" default="true">`, `imdb`, `anidb`. Movies must sit in their own folder for both servers; if not, write `<video name>.nfo` only and log a warning.

(IDs in the examples are illustrative only.)

## 8. Write pipeline: events to files on disk

Events never write files directly; they mark **shows dirty**, and a single background worker re-renders each dirty show after a short quiet period, then writes only the files whose content changed.

**Pipeline**

1. **Event handler** (in `Setup`) maps the event to one or more *dirty keys*: TMDB show ID, or AniDB anime ID for unlinked series, plus any old folder paths from move/delete events. It enqueues them and returns immediately. Handlers must never block, throw, or call the database.
2. **Debounce queue** (`SidecarWorker`, a hosted service): an in-memory set of dirty keys. A key is processed once no new event has touched it for `debounceSeconds` (default 3 s), or after `maxDelaySeconds` (default 30 s) at most. Bursts (a 26-episode batch import) collapse into one render per show.
3. **Resolve** every video of the show with `IdentityResolver` (section 5) and compute the layout (show root, per-folder groups).
4. **Render** the full set of desired files in memory: `Dictionary<path, bytes>`. Renderers are pure functions of `FileIdentity` lists, so output is deterministic (stable sort orders, no timestamps in content).
5. **Diff** desired files against the ownership ledger and the disk:
   - same bytes on disk → skip (no write, no mtime change, no media-server rescan);
   - different or missing → write;
   - owned by the ledger but not desired anymore → delete;
   - same bytes on disk but not in the ledger (lost ledger) → adopt into the ledger without writing; the bytes carry the marker, so they are ours.
   - A show holding any `Pending` file is not rendered or diffed at all: nothing is written and nothing deleted until the grace period resolves it.
6. **Write atomically:** write `<name>.sswtmp` in the same folder, flush, then rename over the target. Apply `fileMode`/owner settings if configured (Docker users with PUID/PGID).
7. **Update the ledger** and emit a structured log line per show: files written, unchanged, deleted, skipped (with reasons).

**Ownership and safety rules**

- **Ledger:** a small SQLite (or JSON) file in `PluginPaths` mapping `path → (show key, content hash, written at)`. It is the source of truth for what the plugin owns.
- The plugin only overwrites or deletes a file if (a) it is in the ledger **and** (b) the file on disk still starts with the `managed-by: shoko-sidecar-writer` marker. If either check fails the file is foreign: skip it and report a conflict. Never delete a foreign file.
- Never write outside a Shoko managed folder; never write into a folder that has no resolved video of the show (except the computed show root). Never write a folder-level file (`.plexmatch`, `tvshow.nfo`, `season.nfo`, `movie.nfo`) directly in a managed-folder root; the diff engine refuses it even if a renderer asks.
- Never touch video files, subtitles or images.
- Extension allowlist: `.plexmatch`, `.nfo`, `.sswtmp`.
- A **dry-run** setting logs the full diff without touching disk.

**Moves and deletes**

- File moved or renamed: mark the show dirty and pass the old folder too. The re-render deletes the old episode NFO (ledger-owned, no longer desired) and writes the new one. No separate “move sidecar” logic is needed, and it also covers the case where Shoko's renamer moves files before the plugin sees the match.
- File deleted: same path; the folder's `.plexmatch` loses one line; if the folder has no resolved videos left, its `.plexmatch`/`season.nfo` are deleted.
- Series removed from Shoko: delete everything the ledger holds for that key.

**Bulk operations (exposed as Shoko actions)**

- *Rebuild all sidecars*: enqueue every show; runs through the same worker at a bounded concurrency of 1–2 shows at a time.
- *Audit*: diff ledger vs disk vs desired; report drift, conflicts, orphans. Dry-run by default.
- *Purge all sidecars*: delete every ledger-owned file that still has the marker; clear the ledger.

**Startup:** no full rescan. On `Started`, the worker only loads the ledger. An optional `rebuildOnStartup` (default off) enqueues everything.

**As built in M4**
- Queue keys are `anidb:<id>` (from events), `show:<show key>` (TMDB show events) and `folder:<path>` (moves and deletes: re-check the shows owning files there). Each pass expands them to whole shows, including every show an AniDB entry was written into before: ledger entries record the AniDB entries their show was made of, so a file whose entry moved to another TMDB show is cleaned up even after a restart.
- A show nothing resolves to any more renders to an empty set, which deletes its owned files (series removed from Shoko).
- Pending shows are re-checked after `min(linkGraceMinutes, 1 min)` until they resolve; a failed pass is retried after a minute.
- Saving a setting that changes what is written re-renders every series; timing settings do not.
- `excludePathGlobs` and folders deselected in `includeManagedFolders` are never written or deleted in; owned files under a managed folder Shoko no longer has are cleaned up.
- An unreadable ledger is set aside (`ledger.json.unreadable-<time>`) and the plugin starts empty, which is safe: nothing on disk is overwritten, and byte-identical files are adopted.
- The bulk actions are Shoko scheduled actions ("Shoko Scraper: Rebuild/Audit/Purge All Sidecars", manual by default) and buttons on the plugin page; they never overlap.

## 9. Configuration

All settings live in one `SidecarWriterConfig : IConfiguration` class, so Shoko generates the settings page; defaults must give a working setup for a Plex + Jellyfin user with no changes.

| Setting | Type | Default | Meaning |
| --- | --- | --- | --- |
| `enabled` | bool | true | Master switch; off = handlers ignore events |
| `dryRun` | bool | false | Log the diff, write nothing |
| `writePlexmatch` | bool | true | Emit `.plexmatch` files |
| `writeNfo` | bool | true | Emit NFO files |
| `nfoMode` | enum `identity` / `full` | identity | Section 7 |
| `lockData` | bool | false | Add `<lockdata>true</lockdata>` |
| `seasonNamesFromAnidb` | bool | true | Write `<namedseason>` and `season.nfo` title from the AniDB entry |
| `anidbFallback` | bool | true | Write AniDB-numbered sidecars when no TMDB link exists |
| `linkGraceMinutes` | int | 10 | How long after a series is added to wait for TMDB auto-linking before falling back; 0 = no wait (section 5, step 7) |
| `respectPreferredOrdering` | bool | true | Use the show's preferred TMDB ordering from Shoko |
| `extrasMode` | enum `skip` / `specials` | skip | Credits, trailers, parodies, other: ignore, or write as season-0 specials after the real specials |
| `includeManagedFolders` | list of folder IDs | all | Limit to some managed folders (e.g. skip a staging/drop folder) |
| `excludePathGlobs` | list of strings | `[]` | Paths never written into |
| `debounceSeconds` | int | 3 | Quiet period per show |
| `maxDelaySeconds` | int | 30 | Upper bound before a busy show is flushed anyway |
| `fileMode` | string | empty | e.g. `0664`; empty = inherit |
| `rebuildOnStartup` | bool | false | Enqueue all shows on start |
| `preferredTitleLanguage` | enum `shoko` / `romaji` / `english` / `japanese` | shoko | Title written into `title:` / `<title>` |

Per-series overrides (v2): skip a series, force a TMDB show ID, force a season number for a folder. Store them in the plugin's own config, keyed by AniDB anime ID, never in the sidecar files.

**Dashboard (v1.1):** a plugin page with counters (shows written, Layout B warnings, unresolved files with reasons, conflicts with foreign files) and buttons for the three bulk actions.

## 10. Edge cases and required behaviour

Each row is a required behaviour and should become at least one unit test against the resolver or renderer.

| Case | Example shape | Required behaviour |
| --- | --- | --- |
| Split cour | 2 AniDB entries = TMDB S1 (24 eps) | Second entry's ep 1 → S01E13 via episode links |
| Long-runner | 1 AniDB entry (1000+ eps) = TMDB S1–S21 | Per-episode season from links; no folder `season:` hint |
| AniDB entry spans two TMDB shows | Sequel TMDB treats as new show | Show ID taken per episode; if one folder holds both, Layout B for that folder |
| OVA / special in TMDB season 0 | AniDB OVA entry linked to S00E05 | `SP05` / `<season>0</season>` |
| AniDB special that TMDB counts as regular | Recap ep is S01E13 on TMDB | Follow the link; AniDB type does not matter |
| Double-length episode | 1 file = TMDB E01–E02 | Range hint `S01E01-E02`; two `<episodedetails>` |
| Multi-episode file in AniDB | Batch file covers AniDB 1–3 | Concatenate; range if contiguous |
| Movie entry | AniDB type Movie, TMDB movie link | Movie output; needs its own folder |
| Movie TMDB lists as an episode | TMDB show special | Follow the link (episode), not the AniDB type |
| No TMDB link | Obscure OVA | AniDB fallback or skip per setting; never guess |
| New anime, links not made yet | File matched seconds after the anime was added to Shoko | `Pending` within `linkGraceMinutes`, no write; re-render on `LinksChanged`, or fall back when the grace period ends |
| Episode not yet on TMDB | Simulcast airing today | *(M3)* `Pending` during the grace period, then `Unresolved` (no AniDB numbering inside a TMDB show); re-render when Shoko adds the link (`LinksChanged`, `SeriesUpdated`) |
| Episode left out of the preferred ordering | Show uses a TMDB episode group that skips a recap | Default TMDB numbering for that episode; Info log |
| Variation / duplicate release | Two encodes of the same ep | Both get identical hints; servers show versions |
| Ignored video, hidden episode | User hid it in Shoko | No sidecar; remove existing |
| Crossover episode | One file linked to two AniDB series | Use the series of the file's first episode link (`IVideo.CrossReferences[0]`); log the others. Shoko has no primary flag |
| File name with special characters | `:` `#` leading spaces, non-Latin | `.plexmatch` line keeps the exact name; NFO name = video name with extension swapped. Test with Japanese titles |
| Case-insensitive filesystem | SMB share from Windows | Compare paths case-insensitively when diffing; write with exact case |
| Read-only folder | Media on a read-only mount | Log once per folder, mark show as failed, retry on next event |
| Foreign NFO already present | tinyMediaManager or Jellyfin wrote it | Never overwrite; report conflict on dashboard |
| Folder holds two unrelated shows | Messy drop folder | Layout B; never write a show-level file there |

## 11. Media server setup (ship this as the README's setup section)

Both servers use only built-in features, pointed at the real media folders rather than any VFS folder.

**Plex**

- Plex Media Server 1.25.9 or newer (1.43.1+ if using the NFO agent instead).
- Library type **TV Shows**, scanner **Plex TV Series**, agent **Plex Series** (`.plexmatch` mode). Separate **Movies** library with **Plex Movie** for AniDB movies.
- Episode ordering: set the library (Advanced) to **The Movie Database (Aired)** so Plex's numbering matches the TMDB numbers written. If a show uses a non-default ordering in Shoko, set the same ordering on that show in Plex.
- Turn on *Scan my library automatically* and *Run a partial scan when changes are detected*.
- Alternative: agent **Plex NFO Series** reads the NFO files; season names come from `<namedseason>`. Pick one mode per library.
- Remove the Shoko Relay provider and its `!ShokoRelayVFS` folders from these libraries, and remove the VFS exclusion in Shoko once Relay is gone.

**Jellyfin**

- Library type **Shows** (and **Movies** for films), pointed at the real anime folders.
- Metadata downloaders: **TheMovieDb** enabled and first. AniDB plugin optional (used only for fallback shows with `anidb` IDs).
- **Metadata savers: Nfo off.** Otherwise Jellyfin rewrites the plugin's files.
- Enable real-time monitoring so new sidecars are picked up quickly.
- Remove Shokofin from these libraries (or create new libraries) so its VFS is not built.

**Shoko**

- TMDB plugin enabled with auto-linking on, so new series get TMDB show and episode links on import.
- Recommended: a renamer/relocation setup that produces Layout A (one folder per TMDB show, a subfolder per AniDB entry). Without it, Jellyfin shows one series per AniDB folder.
- Docker: Shoko must mount the media folders read-write, at a path where the media servers see the same file names (folder prefixes may differ; file names must not).

## 12. Project layout, stack and conventions

C# on .NET 10 with nullable reference types and warnings-as-errors. The core logic (resolver output model, layout, renderers, diff) lives in a library with **no reference to Shoko**, so it can be unit-tested without a server.

```
shoko-sidecar-writer/
  global.json                       # pin .NET 10 SDK
  Shoko.Plugin.SidecarWriter.slnx
  src/
    SidecarWriter.Core/             # NO Shoko reference
      Model/        FileIdentity.cs, ShowRef.cs, EpisodeRef.cs
      Layout/       LayoutPlanner.cs          # show root, Layout A/B
      Render/       PlexmatchRenderer.cs, NfoRenderer.cs
      Sync/         DiffEngine.cs, AtomicFileWriter.cs, Ledger.cs
    SidecarWriter.Plugin/           # references Shoko.Abstractions (ExcludeAssets=runtime)
      SidecarWriterPlugin.cs        # IPlugin
      ServiceRegistration.cs        # IPluginServiceRegistration
      SidecarWriterConfig.cs        # IConfiguration
      Shoko/        IdentityResolver.cs, ShokoEventBridge.cs
      Worker/       SidecarWorker.cs (hosted service + debounce)
      Actions/      RebuildAll.cs, Audit.cs, PurgeAll.cs
  tests/
    SidecarWriter.Core.Tests/       # xUnit, golden files
      Golden/      <case>/input.json, expected/**  (exact bytes)
    SidecarWriter.Plugin.Tests/     # resolver against fake Shoko interfaces
  manifest.json                     # plugin repository manifest
  .github/workflows/build.yml       # build, test, package zip on tag
```

**Conventions**

- `IdentityResolver` is the only class that reads Shoko data. Everything after it takes plain records.
- Renderers are pure and deterministic: same input, same bytes. Golden-file tests compare bytes exactly.
- Filesystem access goes through a small `IFileSystem` interface (real + in-memory) so diff and write logic are testable.
- No new third-party dependencies beyond what Shoko already loads (`Microsoft.Extensions.*`); SQLite for the ledger only if Shoko's plugin database helper (`AddPluginDbContext`) is simpler than a JSON file. Start with JSON.
- Structured logging with show key and counts; Debug level for per-file decisions.
- Release: `shoko-build` / `Shoko.BuildTools.Targets`, zip with the DLL, published as a GitHub release and a repository manifest so it installs from Shoko's plugin browser.

## 13. Testing and acceptance

Unit and golden tests gate every commit; the acceptance tests in the table below are run by hand against real Plex and Jellyfin before each release.

**Automated (CI)**

- Golden tests: one folder per edge case in section 10, with an `input.json` of `FileIdentity` records and the exact expected files.
- Resolver tests against fake Shoko services covering every row of section 10.
- Diff/ledger tests on the in-memory filesystem: unchanged → no write; foreign file → never touched; move → old NFO deleted, new written; purge → only marked files removed.
- Debounce test: 50 events for one show in 2 s → exactly one render.
- Idempotency test: render twice → zero writes on the second pass.

**Manual acceptance (real servers, small test library)**

| ID | Scenario | Pass when |
| --- | --- | --- |
| T1 | Single-entry show, Layout A | Plex and Jellyfin match the right TMDB show; all episodes numbered right |
| T2 | 3 AniDB entries = TMDB S1–S3, Layout A | One show, three seasons, in both servers |
| T3 | Same as T2 but Layout B (folder per entry) | Plex: one merged show. Jellyfin: documented as three series (expected) |
| T4 | Split cour (S1 eps 13–24 in second AniDB entry) | Correct E13–E24 in both |
| T5 | OVA mapped to season 0 | Shows under Specials in both |
| T6 | Drop one new episode file in | Sidecars written ≤ 10 s after Shoko match; episode appears correctly with no manual refresh |
| T7 | Rename/move a file via Shoko | Old NFO gone, new NFO present, Plex/Jellyfin keep watched state |
| T8 | Movie | Correct TMDB movie in both |
| T9 | Foreign `tvshow.nfo` present | Untouched; conflict listed |
| T10 | Idle 24 h with 2,000-file library | No writes, no measurable CPU from the plugin |
| T11 | Full *Rebuild all* on 2,000 files | Completes; Shoko stays responsive; second run writes 0 files |

## 14. Build order for the coding agent

Build in this order and do not start a milestone until the previous one's exit check passes; the Shoko-free core comes before any server integration.

1. **M0 — API spike (half a day).** Clone ShokoServer at the 6.0 tag; read `Shoko.Abstractions` READMEs and the release-exporter and ShokoRelay sources. Write `docs/shoko-api-notes.md` listing the exact event names, args, and the calls that return a file's release, its AniDB episodes, their TMDB episode links (with season/number), the show's TMDB/TVDB/IMDb IDs and preferred ordering. *Exit:* every *(verify)* item in section 4 resolved.
2. **M1 — Core library.** Model records, `LayoutPlanner`, both renderers, `DiffEngine`, `AtomicFileWriter`, JSON `Ledger`, in-memory `IFileSystem`. *Exit:* all golden tests for section 10 rows pass.
3. **M2 — Plugin skeleton.** `IPlugin`, service registration, config class, loads in Shoko 6 and shows a settings page; no-op handlers that log events. *Exit:* plugin listed as running; events visible in the log while importing a file.
4. **M3 — Resolver.** `IdentityResolver` against real Shoko services, with fake-service unit tests. A *Dry-run audit* action prints the planned files for one series. *Exit:* dry-run output for 5 real series matches expectations by hand.
5. **M4 — Worker and writes.** Debounce queue, event bridge, real writes, moves/deletes, the three bulk actions. *Exit:* CI tests green; acceptance T1, T2, T5, T6, T7, T9 pass.
6. **M5 — Hardening and release.** Remaining acceptance tests, README with the section 11 setup, manifest, GitHub release. *Exit:* T1–T11 pass on a real server.
7. **M6 (v1.1)** — Dashboard page, optional media-server notify step, per-series overrides. **v2** — optional relocation provider for Layout A.

## 15. Risks and open questions

The biggest risk is the race between a new file appearing and its sidecar being written: the media server may scan the video first and match it wrong.

| Risk | Impact | Mitigation |
| --- | --- | --- |
| Media server scans the new video before the sidecar exists | Wrong or missing match on first pass (breaks G4) | Prefer Shoko drop-folder → destination moves, so the file lands only after identification; keep debounce short (3 s). v1.1: optional "notify" step that asks Plex/Jellyfin to scan just that folder after writing (Plex partial-scan URL + token; Jellyfin library refresh API key) |
| Plex may not re-read a changed `.plexmatch` for items it already matched | Corrections need a manual Fix Match / Refresh | Test in T6/T7; if confirmed, the v1.1 notify step requests a metadata refresh for the item |
| Jellyfin does not merge two folders with one TMDB ID | Duplicate series in Layout B | Document; recommend Layout A; dashboard warning; optional v2 relocation provider (`IRelocationProvider`) that produces Layout A |
| Jellyfin may take the season from the folder rather than episode NFO `<season>` | Wrong season when a folder spans seasons | Verify in T4; if confirmed, recommend one folder per TMDB season for long-runners |
| Exact 6.x event and service member names unverified | Rework during build | Milestone 0 is a spike that confirms them from source |
| TMDB link missing or wrong in Shoko | Wrong sidecar, faithfully written | Not the plugin's job to fix; Shoko's TMDB UI is the fix point; plugin re-renders on `SeriesUpdated` |
| Users with Jellyfin NFO saver on | Write wars | Detect missing marker, never overwrite, show conflict |
| Docker UID/GID mismatch | Media servers cannot read files, or Shoko cannot write | `fileMode` setting; README note on PUID/PGID |

**Open questions for the owner**

- Which renamer setup will produce Layout A on this library, and should a relocation provider be in scope for v1 instead of v2?
- Should `extrasMode` default to `skip`, or should credits/trailers go to Plex extras folders (would require moving files, out of scope today)?
- Plex: `.plexmatch` mode or the NFO agent? Writing both is cheap; the choice is per library in Plex.

## Sources

- [Shoko.Abstractions plugin author reference](https://github.com/ShokoAnime/ShokoServer/blob/master/Shoko.Abstractions/README.md)
- [Shoko.Abstractions metadata providers (events, MetadataGuid, orderings)](https://github.com/shokoanime/shokoserver/blob/master/Shoko.Abstractions/Metadata/Providers/README.md)
- [Shoko Server 6.0.0 release notes (via dependency bump)](https://github.com/Cazzar/CustomShokoRenamer/pull/28)
- [Shoko Relay VFS behaviour and triggers](https://docs.shokoanime.com/plex/additional-information)
- [Release exporter reference plugin](https://github.com/revam/dotnet-shoko-plugin-release-exporter)
- [Plex .plexmatch reference](https://support.plex.tv/articles/plexmatch/)
- [Plex NFO agent](https://support.plex.tv/articles/using-nfo-metadata-files-with-plex/)
- [Jellyfin local .nfo metadata](https://jellyfin.org/docs/general/server/metadata/nfo)
- [Kodi NFO spec: TV shows](https://kodi.wiki/view/NFO_files/TV_shows) and [episodes](https://kodi.wiki/view/NFO_files/Episodes)
