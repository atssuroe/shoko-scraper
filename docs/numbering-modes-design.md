# Shoko Scraper: Numbering Modes (design)

Dec 2, 2026 · owner decision: three numbering modes, chosen in one setting

## 1. Purpose

Today every `.nfo` and `.plexmatch` the plugin writes numbers episodes the TMDB way: one TMDB show, TMDB's
seasons, TMDB's episode numbers. The owner wants a choice of three:

| Mode | Show unit | Episode numbers | For |
| --- | --- | --- | --- |
| **TMDB** (default, today) | one TMDB show | TMDB season and episode: `S21E892` | Plex, Jellyfin, Kodi |
| **Absolute** | one TMDB show | one running number through the whole run: `S01E1000` | Plex, Jellyfin, Kodi |
| **AniDB** | one AniDB entry | AniDB's own numbers, restarting per entry: `S01E01` of each cour | Jellyfin, Kodi (and Plex's NFO agent) |

The IDs written stay the same in all three (TMDB, TVDB, IMDb, AniDB, each where known); what changes is the
numbering and, for AniDB, which ID is the default and which folder is the show (section 4).

**The setting is applied before anything is rendered.** The resolver hands the renderers one numbering per file;
the renderers, layout planner, diff and ledger then work as today. Switching mode re-renders every show once, and
the media servers need one metadata refresh (section 7).

**Not in scope:** moving or renaming files (the plugin never does), and serving two numberings to two libraries of
one server from the same folders: a folder holds one `.nfo` per video, so one Jellyfin or Kodi sees one numbering.
Plex and Jellyfin can differ, because they read different files (section 4).

## 2. What each mode writes

Examples: One Piece (one AniDB entry, TMDB seasons 1-21+) and Frieren (two AniDB entries = TMDB seasons 1 and 2).

| | TMDB | Absolute | AniDB |
| --- | --- | --- | --- |
| One Piece ep. 1000, episode NFO | `S21E892` | `S01E1000` | `S01E1000` |
| Frieren 2nd entry ep. 1, episode NFO | `S02E01` | `S01E29` | `S01E01` of the show "Sousou no Frieren (2026)" |
| A special | TMDB `S00Exx` | TMDB `S00Exx` | AniDB `S1` → `S00E01` |
| Credits, trailers, parodies, other | `extrasMode` | `extrasMode` | `extrasMode`, by AniDB type |
| `tvshow.nfo` | in the TMDB show folder | same | in each AniDB entry's folder |
| `season.nfo` | per single-season folder | season 1 for every regular folder | season 1 in each entry folder |
| Default `uniqueid` | `tmdb` | `tmdb` | `anidb` |
| `.plexmatch` | TMDB `SxxEyy` | `S01E{absolute}` (Plex set to absolute ordering, N0) | TMDB `SxxEyy`, unchanged (no AniDB agent in Plex) |

For a single-entry show, Absolute and AniDB give the same numbers; they differ only for shows made of several
entries, where AniDB restarts at 1 for each entry and Absolute keeps counting.

## 3. Absolute mode

**Numbers come from Shoko, not from counting.** Shoko 6.0 gives every TMDB episode an absolute number per
ordering (`IEpisode.AbsoluteEpisodeNumber`, `IEpisodeOrderingInformation.AbsoluteEpisodeNumber`):

- under a show's default ordering, the number TMDB itself gives (`AbsoluteEpisodeNumbering.Source`);
- under an episode-group ordering (the preferred ordering set in Shoko), regular episodes numbered on across the
  groups (`AbsoluteEpisodeNumbering.Continuous`).

The resolver reads it from the same ordering it numbers with today (`respectPreferredOrdering`). An episode with no
absolute number (the ordering has none) falls back to counting the ordering's regular episodes in season and episode
order; the dry-run audit notes every fallback. Specials keep TMDB's season 0 numbers in every mode.

- **Season:** every regular episode is season 1. Specials are season 0. A folder of regular episodes is a
  single-season folder (`season.nfo` with `1`, `.plexmatch` `season: 1`); season names are never written.
- **IDs:** as TMDB mode, `tmdb` default.
- **Jellyfin:** the series' *Display order* must be *Absolute*, so its TMDB provider looks episodes up by absolute
  number; or use NFO content *Full*, so titles and plots come from Shoko and no lookup is needed (N0 decides which
  the README recommends).
- **Plex:** `.plexmatch` writes `ep: S01E{absolute}` and the show's episode ordering must be *TheTVDB (Absolute)*.
  If N0 finds Plex will not follow absolute hints, `.plexmatch` stays on TMDB numbering in this mode and the
  setting says so.

## 4. AniDB mode

**Each AniDB entry is its own show.** AniDB numbers restart at 1 for each entry, so two entries in one show would
collide; this is how Shokofin presents a library, without its virtual file system.

**Numbering** (from the AniDB episode Shoko already reads for the AniDB fallback):

| AniDB episode type | Written as |
| --- | --- |
| Normal | `S01E{n}` |
| Special (`S`) | `S00E{n}` |
| Credits, trailer, parody, other | per `extrasMode`: skipped, or season 0 after the specials (as today) |

**IDs and the default.** `tvshow.nfo` and every episode NFO carry `anidb` as the default `uniqueid`. Recommended:
the TMDB and TVDB show IDs are **left out** of an AniDB-mode `tvshow.nfo`. With a TMDB series ID present, Jellyfin's
TMDB provider would look up "S01E01" of the second cour on TMDB, which is TMDB's first season, and show the wrong
titles. Episode NFOs keep their TMDB episode ID as a second `uniqueid` (harmless: Jellyfin looks episodes up through
the series). Metadata then comes from Jellyfin's AniDB plugin, or from NFO content *Full*; the setting page says so,
and the dashboard warns when AniDB mode is on with *Identity* content. *(Decided: left out.)*

**Plex keeps TMDB.** Plex has no AniDB agent: a `.plexmatch` can name a TMDB or TVDB ID, never an AniDB one, and
Plex matching an AniDB entry by title would land on the whole TVDB or TMDB show. So in AniDB mode `.plexmatch` stays
exactly as in TMDB mode, and Plex keeps one show with TMDB seasons while Jellyfin shows one series per entry. This
is the one place the servers differ, and it works because they read different files. *(Decided.)*

**Folders.** Both servers treat the folder directly under the library as the series:

- **Recommended layout for AniDB mode: each entry's folder directly in the library** (`Anime/Sousou no Frieren/`,
  `Anime/Sousou no Frieren (2026)/`). Jellyfin sees one series per entry; Plex, reading `.plexmatch`, still merges
  the folders into one TMDB show by ID (bible section 5, Layout B). This is the layout TMDB mode calls Layout B and
  only tolerates; for AniDB mode it is the right one.
- **TMDB mode's recommended layout** (`Anime/Frieren/Sousou no Frieren/`, entries nested in a show folder) gives
  Jellyfin one series, `Frieren`, with the entries as its folders: AniDB numbering would then collide. N0 checks
  whether a `tvshow.nfo` in each nested entry folder makes Jellyfin treat it as its own series; if not, the dashboard
  lists every show in this layout under "AniDB mode needs entry folders at the top", and only per-episode NFOs are
  written for it (no `tvshow.nfo` that would mislead).
- An entry sharing a folder with another entry or show: per-episode NFOs only, as for any shared folder today.

**Pending files.** The TMDB link grace (`linkGraceMinutes`) still applies, since `.plexmatch` needs TMDB links;
AniDB-mode NFOs could be written at once, but one rule for both keeps a show's files consistent.

## 5. Model and pipeline changes

The change stays at the edges; layout, diff, ledger and the worker keep their shape.

- **`FileIdentity`** carries, besides today's TMDB `Episodes`, the file's `AnidbEpisodes` (AniDB type and number)
  and each TMDB episode's `Absolute` number. The resolver fills all three, so switching mode needs no new resolve.
- **`RenderOptions.Numbering`** (`Tmdb` | `Absolute` | `Anidb`) and `PlexmatchNumbering` (derived: `Tmdb` for TMDB
  and AniDB, `Absolute` for Absolute unless N0 says otherwise).
- **Numbering is applied before rendering:** a small `Numbering.Apply(files, mode)` maps each `FileIdentity` to the
  `EpisodeRef`s of the chosen mode (season, episode, IDs). The NFO and `.plexmatch` renderers stay unchanged apart
  from which list they read.
- **Render units.** The collector still gathers the whole TMDB show (one dirty key, one ledger show key). In AniDB
  mode the NFO renderer runs once per AniDB entry inside it, each entry planned as its own show by `LayoutPlanner`
  (its siblings' videos count as foreign, so the show root stops at the entry folder); `.plexmatch` is planned once
  for the TMDB show as today. Both results go into one desired-file set, so the diff and ledger are unchanged.
- **Artwork** (v2) follows the NFO layout: in AniDB mode the entry is the show, so its `poster` is the AniDB
  entry's picture and `season01-poster` the same; backdrop, logo and banner come from the TMDB show (fallback).
  With Plex also a target, Plex would see one `poster.jpg` per entry folder of a merged show. *(Decided: written anyway.)*

## 6. Settings and page

| Setting | Values | Default | Notes |
| --- | --- | --- | --- |
| `numbering` | TMDB / Absolute / AniDB | TMDB | One setting for the whole library |

The page explains each choice in one line, shows the server setting each needs (Jellyfin *Display order: Absolute*;
Plex *TheTVDB (Absolute)*; Jellyfin AniDB plugin or NFO *Full*), and the dry-run audit's header names the mode.
Changing it re-renders every show (it is an output setting).

## 7. Switching modes

- The next pass rewrites every NFO (numbers change) and, for AniDB, moves `tvshow.nfo` from the TMDB show folder to
  the entry folders: the old ones are owned and no longer desired, so the diff deletes them; nothing foreign is
  touched. The byte budget does not apply (text files).
- Jellyfin and Kodi then need *Refresh metadata → Replace all metadata* on the library, since episodes they already
  placed keep their old season and number otherwise. Plex needs a refresh only for Absolute.
- Going back to TMDB undoes it the same way.

## 8. Tests and acceptance

**Automated:** golden cases per mode for the existing v1 shapes (single entry, two entries as two seasons, split
cour, long-runner in one folder and in season folders, OVA in season 0, multi-episode files, extras) plus: absolute
numbers from the default ordering and from an episode group; a missing absolute number counted with a note; AniDB
specials and extras; AniDB mode with nested entry folders (per-episode NFOs only, dashboard warning); switching mode
on the in-memory disk (old `tvshow.nfo` deleted, new ones written, nothing foreign touched). The TMDB-mode golden
files must stay byte-identical.

**Manual (N0 and acceptance on the owner's servers):**

| ID | Check | Pass when |
| --- | --- | --- |
| N-T0a | Jellyfin, Display order *Absolute*, One Piece with `S01E1000` NFOs, *Identity* content | Correct titles, or the README recommends *Full* instead |
| N-T0b | Plex, *TheTVDB (Absolute)*, `.plexmatch` `S01E1000` | Episodes placed by the hint; else `.plexmatch` stays TMDB in Absolute mode |
| N-T0c | Jellyfin, entry folders nested in a show folder, `tvshow.nfo` in each | Decides the nested-folder rule in section 4 |
| N-T0d | Jellyfin AniDB plugin with `anidb` default IDs and no TMDB series ID | Titles and art from AniDB |
| N-T1 | Frieren and One Piece in each mode | Numbers as in the section 2 table in both servers |
| N-T2 | Switch TMDB → AniDB → TMDB | Old files removed, new ones written, nothing foreign touched; servers correct after one refresh |

## 9. Build order

1. **N0 — Server checks (owner's servers).** N-T0a to N-T0d; the answers settle sections 3 and 4.
2. **N1 — Core.** `Numbering` mode, `FileIdentity` additions, per-entry NFO planning, golden cases. *Exit:* new
   golden cases green, TMDB-mode golden files byte-identical. **Done 2026-12-03**: `NumberingMode` and `Numbering.Apply` (`Core/Render/Numbering.cs`), `EpisodeRef.Absolute`,
   `FileIdentity.Anidb` (`AnidbView`), `RenderOptions.Numbering` and `PlexmatchFollowsAbsolute`, per-entry NFO
   planning in `ShowRenderer`, AniDB-first episode IDs, 16 golden cases (`absolute-*`, `anidb-*`), and a mode-switch
   test on the in-memory disk. Every TMDB-mode golden file is byte-identical. Notes: a file a mode cannot number is
   skipped with a warning, never written half-numbered; in AniDB mode the TMDB planner's "Layout B" warning and
   dashboard flag are dropped, since entry folders in the library are the recommended layout there; an entry folder
   not directly in its library folder gets the N-T0c warning.
3. **N2 — Resolver.** Absolute numbers from the ordering in use, AniDB numbering and types, the counting fallback.
   *Exit:* the dry-run audit shows all three numberings for the owner's test series.
   **Built 2026-12-03** (exit check on the live server to go): `IdentityResolver` fills `EpisodeRef.Absolute` from the
   place each episode is numbered in (Shoko's number for that place, else the episode's own under the default ordering,
   else counted from the ordering's regular episodes, cached for ten minutes and noted), and `FileIdentity.Anidb` for
   every TMDB-numbered file (the entry as show, AniDB's numbers and extras order, each episode's first TMDB episode ID
   kept). The dry-run audit adds a line per file: `absolute: S01E1000; AniDB: S01E1000 of "One Piece"`. Writing still
   uses TMDB numbering until N3 adds the setting.
4. **N3 — Settings, page, dashboard, artwork, README.** *Exit:* N-T1 and N-T2 pass, and the artwork contract test
   (`ArtworkContractTests`) runs in every numbering mode: it is pinned to TMDB numbering until the artwork planner
   follows AniDB numbering's entry folders.
   **Built 2026-12-03** (N-T1, N-T2 on the live servers to go): the *Episode numbering* setting (Output) and
   *Absolute numbering in .plexmatch too* (advanced); advice per mode under *Status* and in the audit header; artwork
   follows each mode (absolute: season 1's poster is the show's; AniDB: each entry folder gets its picture as `poster`
   and `season01-poster` plus the TMDB show's backdrop, logo and banner, while Plex's `SeasonNN` names follow the TMDB
   layout Plex sees); `ShowArtwork.EntryPosters` from the resolver; the artwork contract test now runs in every
   numbering mode; three artwork golden cases (`numbering-*`); README section. Server checks N-T0a to N-T0d may still
   change the absolute `.plexmatch` default and the nested-entry rule.

## 10. Owner decisions (2026-12-03)

1. AniDB mode: the TMDB and TVDB show IDs are **left out** of `tvshow.nfo`; the AniDB ID is the default, and titles
   come from Jellyfin's AniDB plugin or NFO content *Full*.
2. AniDB mode: **Plex keeps TMDB numbering** through `.plexmatch`, unchanged from TMDB mode.
3. AniDB mode with Plex as an artwork target: **per-entry show art is written anyway**; Plex's merged show may show
   any one entry's poster, which the README notes.
