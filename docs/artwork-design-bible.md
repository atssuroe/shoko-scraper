# Shoko Scraper v2 — Artwork Design Bible

Dec 2, 2026

## 1. Purpose, scope and the v1 contract

v2 adds one capability to Shoko Scraper: it copies artwork Shoko has **already downloaded** (show, season, episode and movie images) into the media folders, under file names Plex, Jellyfin and Kodi all read. Everything v1 writes (`.plexmatch`, NFO) stays byte-identical, and the v1 golden tests must pass unchanged.

This bible extends the v1 design bible and `docs/shoko-api-notes.md`; anything not restated here works as those documents say. Names, routes and the marker follow the shipped plugin (**Shoko Scraper**, `/plugin/shoko-scraper`).

**Goals**

- **A1 — Local artwork for three servers.** Poster, backdrop, logo and banner per show; poster per season; thumbnail per episode; poster, backdrop and logo per movie. One file set that Plex, Jellyfin and Kodi each pick up with built-in local-asset support.
- **A2 — Shoko is the source of truth.** Images come from Shoko's own image store, honouring the image the user marked *preferred* in Shoko. The plugin never calls TMDB or AniDB itself. Its one outside service is the opt-in fanart.tv contributor (section 15), which hands fanart.tv's images to Shoko like any other source; Shoko downloads and stores them.
- **A3 — Same pipeline, same guarantees.** Artwork goes through v1's dirty-key queue, layout planner, diff engine and ledger: event-driven, debounced, atomic, idempotent, never touches a file it does not own.
- **A4 — Cheap at rest.** A steady-state pass reads no image bytes: it compares image identities and file sizes from the ledger, and copies only when the chosen image changed.

**Non-goals**

- No image editing: no resizing, re-encoding, cropping or text overlay. Bytes are copied as Shoko stored them.
- No image sources beyond Shoko's own and fanart.tv (section 15).
- No theme music, character/actor images, disc art or extrafanart sets in v2.0.

**The v1 contract v2 must keep** (each is a regression test, section 12)

| Area | Invariant |
| --- | --- |
| Text output | Every `.plexmatch` and `.nfo` is byte-identical with artwork on or off, unless the opt-in `nfoArtworkTags` is set |
| Resolution | `FileIdentity` numbering, show keys, Pending/grace behaviour and layout decisions are unchanged |
| Ownership | Only ledger-owned files are overwritten or deleted; foreign files are reported, never touched |
| Folder rules | No folder-level file in a managed-folder root or a shared folder; extension allowlist still enforced (now extended) |
| Purge | *Purge all* removes owned artwork too, and nothing else |
| Cost | Idle library: no writes, no reads of image bytes |

## 2. Architecture

v2 adds one renderer, the `ArtworkPlanner`, beside v1's text renderers, and extends the diff engine to handle images by identity. Every other component is v1's, so a bug in artwork cannot change what the identity files say.

The resolver now also hands over the candidate images Shoko holds for each show, season, episode and movie. The diff engine opens image bytes only when it must copy one, and it asks Shoko to download a chosen image that is missing (dashed arrow) instead of fetching it itself.

## 3. Shoko 6 image API

Shoko already downloads and links images for every entry its metadata sources cover, including a default image per type that the user can override, so v2 only reads that store; it never asks a source for an image. Items marked *(verify)* go to milestone A0.

**What is confirmed (Shoko.Abstractions 6.0, Metadata/Providers README)**

- `ImageType` has five values: `Primary` (poster), `Backdrop`, `Logo`, `Banner`, `Disc`. **An episode's thumbnail is stored as a `Backdrop`** on the episode.
- Each image carries `Width`, `Height`, `LanguageCode` (text in the image), `CountryCode`, `Rating` (1–10) and `RatingVotes`.
- Series, seasons, episodes, movies and collections hold a default image per type (`DefaultImageResourceIDs`). The default is always downloaded first, whatever its language. The user changes it in Shoko's Images tab (*Set As Preferred*).
- Downloads follow per-source, per-type settings (on/off and a maximum count) and a language order. So **a slot may have no local image** simply because that type is switched off or capped in Shoko.
- `IMetadataRefreshService.DownloadImages` queues Shoko's own image jobs for an entry. This is the only way v2 causes a download, and it goes through Shoko's rate limits.
- Since Shoko 5.1, an image's stream accessor returns **local data only**, never fetching remotely. That is exactly the behaviour v2 wants.

**What A0 pinned down** (details in `docs/shoko-api-notes.md` section 7; one item, where the Web UI stores *Set As Preferred*, still needs the live check)

| Need | Expected shape | Status |
| --- | --- | --- |
| An entity's images of one type, default first | `IWithImages.GetImages(ImageFilteringOptions { ImageType, IsAvailable, LinkedEntityImages = false })`, `GetPreferredImageForType`, `GetDefaultImageForType` on `ISeries` / `ISeason` / `IEpisode` / `IMovie` / `IShokoSeries` | confirmed (enum is `ImageEntityType`) |
| Is the file on disk? | `IImage.IsAvailable`, `LocalPath` | confirmed |
| Open the bytes | `IImage.GetStream()`, null when not local | confirmed |
| A stable image identity | `IImage.ID` (Guid from source + resource ID) | confirmed |
| File format | `IImage.ContentType`; sniff the first bytes when empty | confirmed |
| Change notification | `IImageManager.ImageDownloaded` / `ImageUpdated` / `ImageRemoved` and `ImageCrossReferenceAdded` / `Updated` / `Removed` | confirmed: no daily refresh needed |
| The TMDB season entity of a season number | `ISeries.Seasons` → `ISeason.SeasonNumber` | confirmed |
| The AniDB poster of an entry | `IShokoSeries.GetImages(Primary, LinkedEntityImages = false)` | confirmed |
| Request a download | `IImageManager.ScheduleDownloadOfImage(image, force)` for the one chosen image; `IMetadataRefreshService.DownloadImages(entryID, force, immediate, prioritize, ct)` for a whole entry | confirmed |

**Rules for the agent**

- Read images only through the abstraction, never by guessing paths in Shoko's image folder. The store's layout is an implementation detail and may change.
- Treat a missing local image as normal, not an error (section 8).
- If A0 finds no image-change event, fall back to a scheduled action, *Refresh artwork*, that runs daily by default and compares image identities only (cheap, section 8).

## 4. Artwork slots and image selection

Each show, season, episode and movie has a fixed set of **slots**; each slot gets at most one image, chosen by one deterministic rule. Which images the rule may choose from is the user's choice of **art source**.

**Art source (`artworkSource`, owner decision 2026-12-02)**

| Value | Candidates for a slot | Who decides the pick |
| --- | --- | --- |
| `shoko` (default) | The images Shoko holds for the entity that stands for the slot (table below): the TMDB show for show art, the AniDB entry that is the season (else the TMDB season) for a season poster, the Shoko episode for a still, the Shoko series for a film | Shoko: that entity's preferred image, else its default image, i.e. what Shoko's own Web UI shows for it. The ranking below only breaks a tie when Shoko has neither |
| `tmdb` | Only images whose source is TMDB, read from the TMDB show, season, episode or movie | The ranking below, after a preferred image (step 1) |
| `anidb` | Only images whose source is AniDB, read from the AniDB entry | The ranking below, after a preferred image (step 1) |

- **An AniDB entry is a season of the TMDB show** (owner correction 2026-12-02): Shoko has no seasons, each AniDB entry is one. So an AniDB picture is a *season* poster, never a show poster, for a show linked to TMDB; show art is the TMDB show's (TMDB's and fanart.tv's images). Only a show with no TMDB link at all is its AniDB entry and takes its picture as the show poster; a film is its own entry and takes its picture too.
- AniDB has only those pictures: no show-level art, backdrops, logos, banners or episode stills. With `anidb`, those slots fall back to TMDB when `artworkSourceFallback` is on (default), else stay empty. In the other direction, with `tmdb` a slot TMDB cannot fill falls back to AniDB's picture under the same setting where one applies (a season poster, or the show poster of a show with no TMDB link). `shoko` needs no fallback.
- Every slot's choice is logged with the source it came from, and the dry-run audit shows it, so the user can see why a poster was picked.
- Changing `artworkSource` re-queues every show (section 9). Owned files whose chosen image changed are replaced in that pass; nothing else moves.

**Slots (v2.0)**

| Slot | Entity read | Shoko `ImageEntityType` | Default on |
| --- | --- | --- | --- |
| `show.poster` | TMDB show (a show with no TMDB link: its AniDB entry) | `Primary` | yes |
| `show.backdrop` | TMDB show | `Backdrop` | yes |
| `show.logo` | TMDB show | `Logo` | yes |
| `show.banner` | TMDB show | `Banner` | yes (owner decision 2026-12-02; often empty, since TMDB has few banners) |
| `season.poster` | TMDB season, and the AniDB entry that is exactly that season (below) | `Primary` | yes |
| `episode.thumb` | Shoko episode and TMDB episode | `Backdrop` (Shoko stores stills there) | yes |
| `movie.poster` / `.backdrop` / `.logo` | TMDB movie and the AniDB entry (Shoko series) | `Primary` / `Backdrop` / `Logo` | yes |

**Which entry stands for a show, a season or an episode**

- **Show:** the TMDB show itself, with its own preferred and default image; a Shoko series' preferred image counts when it is one of the show's images. With no TMDB link, the show's (only) AniDB entry.
- **Season:** the AniDB entry that is exactly that season, the same test v1 uses for season names: every regular episode of the entry is in that season (a split cour: the first entry by air date). Specials: an entry holding only specials (an OVA). An entry spanning seasons (a long-runner) stands for none of them, and a season with no such entry takes only the TMDB season's poster. Under `shoko` the season reads that entry as Shoko shows it, else the TMDB season as Shoko shows it.
- **Episode:** the Shoko episode of the file's first `EpisodeRef`, with its linked TMDB episode.

**Selection rule, per slot** (first match wins, over the candidates the art source allows)

1. Shoko's **preferred** image for that entity and type, if it is available locally, `respectShokoPreferred` is on, and it comes from the chosen source (the first tier) or fanart.tv. A preferred image from a fallback source counts only inside that fallback, when the chosen source has nothing. A preferred image not downloaded yet is named for download while the best local image is written meanwhile. It is read through the Shoko series or episode, which also sees a preference set on a linked TMDB or AniDB entry, so a *Set As Preferred* in the Web UI counts wherever Shoko stored it.
2. `shoko` only: Shoko's **default** image for that type (`GetDefaultImageForType`), if available locally.
3. Otherwise, among locally available, enabled candidates: prefer languages in this order: the configured `imageLanguages` (default `en`, then the show's original language, then any). For `Backdrop` and episode thumbs, **text-less images** (no language) come first, since text on a backdrop clashes with the server's own title.
4. Then highest `Rating`, then most `RatingVotes`, then largest `Width × Height`, then the image ID in ordinal order (a stable tie-break, so output never flips between passes).
5. No local candidate: the source fallback above, then fanart.tv images (section 15) for the types it contributes, then the slot is **empty** (section 8 says what happens to an existing file).

The rule is a pure function in the core (`ArtworkSelector`), fed plain `ImageInfo` records (each carrying its source and its preferred and default flags) by the resolver, and unit-tested without Shoko.

**Multi-episode and split files**

- A file holding several episodes takes the thumb of its **first** `EpisodeRef`.
- Variations (two encodes of one episode) each get their own thumb file, with the same image.

## 5. File naming for Plex, Jellyfin and Kodi

Show and movie art uses names all three servers share (`poster`, `fanart`, `clearlogo`, `banner`). Seasons and episodes have no single shared name, so v2 writes a small, fixed set of aliases, and only those needed by the servers the user selects in `artworkTargets`.

**Naming matrix** (✓ documented, ? verify in A0, — not read)

| Slot | File written | Where | Plex | Jellyfin | Kodi |
| --- | --- | --- | --- | --- | --- |
| show.poster | `poster.<ext>` | show root | ✓ | ✓ | ✓ |
| show.backdrop | `fanart.<ext>` | show root | ✓ | ✓ | ✓ |
| show.logo | `clearlogo.png` | show root | ✓ | ✓ | ✓ |
| show.banner | `banner.<ext>` | show root | ✓ | ✓ | ✓ |
| season.poster (regular) | `season01-poster.<ext>` | show root | ? | ? (its own saver writes this name) | ✓ |
| season.poster (regular), Plex alias | `Season01.<ext>` | the entry folder, only if it maps to exactly one season | ✓ | — | — |
| season.poster (specials) | `season-specials-poster.<ext>` | show root | ✓ | ✓ | ✓ |
| episode.thumb | `<video name>-thumb.<ext>` | beside the video | — | ✓ | ✓ |
| episode.thumb, Plex alias | `<video name>.<ext>` | beside the video | ✓ | ? | — |
| movie.poster / .backdrop / .logo | `poster.<ext>`, `fanart.<ext>`, `clearlogo.png` | movie folder, only if the movie is alone in it | ✓ | ✓ | ✓ |

`<video name>` is the video's file name without its extension, exactly as v1 names episode NFOs. Season numbers are two digits minimum (`season01`, `season12`, `season100`). Season and specials words stay in English whatever the library language.

**Rules that keep the servers from confusing each other**

- **Never write `poster`, `folder`, `show`, `cover`, `fanart`, `backdrop`, `thumb` or `landscape` images inside an entry/season folder.** Plex can take a `poster.jpg` in a season folder as the show's poster, and Jellyfin reads it as that folder's season image, so the two would disagree. Season art goes in the show root by number, plus the Plex-only `SeasonNN` alias.
- Show-level art is written only at a Layout A show root, which in the recommended layout is exactly one level above the videos. Plex looks for show art only one folder up from the media (section 6).
- Formats: only `jpg` (from JPEG) and `png` (from PNG). Anything else (WebP, SVG logos) is skipped with a log line and the slot is empty; v2 never re-encodes. A logo is always `.png`, so a non-PNG logo is skipped.
- When the chosen image's format changes (`poster.jpg` → `poster.png`), the old owned file is deleted in the same pass, so two posters never coexist.
- `artworkTargets` filters aliases: Plex adds `SeasonNN.*` and `<video name>.*`; Jellyfin and Kodi add `<video name>-thumb.*`. Shared names are always written when any target is selected.
- **Plex NFO agent** (`plexAgent = nfo`, owner decision 2026-12-02): the Plex aliases (`SeasonNN.*`, `<video name>.*`) are not written, even with Plex a target. The plugin cannot see which agent a Plex library uses, so the user says so in this setting.
- With `dedupeWithHardlinks` on, the second episode-thumb alias is a **hard link** to the first (same folder, same file system), so it costs no disk space. If linking fails (SMB, some FUSE mounts), it falls back to a copy and logs once per managed folder.

## 6. Placement across layouts

Artwork placement reuses v1's `LayoutPlanner` output unchanged: folder-level art goes exactly where v1 already writes `tvshow.nfo` and `season.nfo`, and nowhere else. The planner gains no new decisions; a new `ArtworkPlanner` maps its result to paths.

| Folder kind (v1 terms) | Show art | Season art | Plex `SeasonNN` alias | Episode thumbs | Movie art |
| --- | --- | --- | --- | --- | --- |
| Layout A show root | yes | yes (`seasonNN-poster`, `season-specials-poster`) | — | yes, for videos directly in it | — |
| Layout A entry folder mapping to one season | — | — | yes | yes | — |
| Layout A entry folder spanning seasons | — | — | no | yes | — |
| Layout B folder (its own root) | no | no | no | yes | — |
| Shared folder or managed-folder root | no | no | no | yes | no |
| Movie alone in its folder | — | — | — | — | yes |
| Movie not alone | — | — | — | — | no (log once) |

**Why Layout B gets no show or season art.** In Layout B each AniDB folder is its own root. Jellyfin shows each folder as its own series (v1 section 5), so per-folder show art would be correct for Jellyfin but wrong for Plex, which merges those folders into one show and would see several competing `poster.jpg` files. Writing none keeps v1's rule that a folder-level file is written only where it is unambiguous. The dashboard's Layout B counter now also reads "no folder art".

**Example (Layout A, targets Plex + Jellyfin + Kodi)**

```
Frieren - Beyond Journey's End/
  tvshow.nfo  .plexmatch                       (v1, unchanged)
  poster.jpg  fanart.jpg  clearlogo.png
  season01-poster.jpg  season02-poster.jpg  season-specials-poster.jpg
  Sousou no Frieren/
    season.nfo  .plexmatch                      (v1, unchanged)
    Season01.jpg                                 (Plex alias)
    [Group] Frieren - 01.mkv
    [Group] Frieren - 01.nfo                     (v1, unchanged)
    [Group] Frieren - 01-thumb.jpg
    [Group] Frieren - 01.jpg                     (Plex alias; hard link)
```

## 7. Interaction with NFO and `.plexmatch`

By default v2 changes no text file. All three servers find local art by file name, without any NFO tag, so the identity files and the artwork stay independent: either can be switched off without touching the other.

- `.plexmatch` has no artwork hint, so nothing changes there. Plex reads local art through the Plex Series agent's *Use local assets* option (section 11).
- NFO: Jellyfin and Kodi pick up `poster.jpg`, `season01-poster.jpg`, `*-thumb.jpg` and the rest from the folder whether or not the NFO lists them. Plex's NFO agent uses local images too.
- The renderers for text files get **no new inputs**. `ArtworkPlanner` is a separate renderer that runs after them, on the same `FileIdentity` list and layout, and returns its own set of desired files. That separation is what keeps the v1 golden tests byte-identical (section 12).

**Opt-in `nfoArtworkTags` (default off).** Some Kodi setups and third-party tools want art named inside the NFO. When on:

- `tvshow.nfo` gains `<thumb aspect="poster">poster.jpg</thumb>`, `<thumb aspect="clearlogo">clearlogo.png</thumb>`, `<thumb aspect="poster" type="season" season="1">season01-poster.jpg</thumb>` per season, and `<fanart><thumb>fanart.jpg</thumb></fanart>`;
- episode NFOs gain `<thumb><video name>-thumb.jpg</thumb>`; `movie.nfo` gains its poster and fanart.
- Paths are relative file names only, never absolute paths or URLs, so the files stay valid when the library is mounted at another path in another container.
- Tags are written only for art actually on disk after this pass. Turning the setting on or off rewrites the affected NFO files once, through the normal diff.

**Order within a pass.** The artwork and text renderers run on the same snapshot, and the diff engine writes artwork before text. A server that reacts to an NFO change mid-pass then finds the art already there.

## 8. Pipeline changes

The v1 pipeline stays: dirty keys, debounce, resolve, render, diff, atomic write, ledger. The change is that a desired file may now be an image, described by **identity and size** rather than by bytes in memory, so a steady-state pass never opens an image.

**Model (core, still Shoko-free)**

```csharp
record ImageInfo(string ImageId, ImageKind Kind, ArtSource Source, bool IsDefault, string? Language, double? Rating, int? Votes,
                 int? Width, int? Height, bool IsPreferred, bool IsLocal, ImageFormat Format);
record ShowArtwork(IReadOnlyDictionary<ArtSlot, IReadOnlyList<ImageInfo>> Candidates);   // per show / season / episode / movie
interface IImageSource { Stream? Open(string imageId); long? Size(string imageId); }  // plugin implements via Shoko

abstract record DesiredFile(string Path);
record DesiredText(string Path, byte[] Bytes) : DesiredFile(Path);                        // v1, unchanged
record DesiredImage(string Path, string ImageId, long Size, string? LinkTo) : DesiredFile(Path); // LinkTo = hard-link target
```

The resolver attaches candidate `ImageInfo` lists to the show, seasons, episodes and movie it already resolves. It does this only when artwork is enabled, so v1-only runs do no image lookups at all.

**Diff rules for images**

| On disk vs ledger vs desired | Action |
| --- | --- |
| Ledger has same path with same `imageId` and size, file exists with that size | skip: no read, no write |
| Different `imageId`, or size differs, or missing | copy: open the stream, write `<name>.scrtmp`, flush, rename; record SHA-256 in the ledger while streaming |
| `LinkTo` set | create a hard link to the target after it is written; on failure copy instead |
| Owned by the ledger, no longer desired | delete, **except** when the slot is only empty because the image is not local (next list) |
| Exists, not in the ledger | foreign: never touched, conflict reported. Adopt only if its SHA-256 equals the desired image's (lost-ledger case); a binary file carries no marker, so the hash is the only proof |

**When Shoko has no local copy of the chosen image**

- An owned file already in that slot **stays** as it is (stale beats missing, and avoids flapping while Shoko downloads), and is tagged `stale` on the dashboard.
- If `requestMissingImages` is on, the worker calls `IMetadataRefreshService.DownloadImages` for that entry at most once per entry per 24 h (tracked in the ledger), and re-queues the show when the image-change event arrives, or after 15 min without one.
- The slot is cleared (owned file deleted) only when the entity has no image of that type at all, the slot was switched off, or the show or file is gone.

**Ledger v2**

- Entries gain `kind` (`text` | `image` | `link`), `imageId`, `size` and `sha256`. A `schemaVersion: 2` field is added; a v1 ledger loads as-is (all entries `text`).
- The ownership check for images is ledger entry + size + (on audit) SHA-256, instead of the text marker. *Purge all* deletes an image only if its SHA-256 still matches the ledger, so a user's replaced poster survives a purge.
- Extension allowlist grows to `.jpg`, `.png` (plus v1's `.plexmatch`, `.nfo`, `.scrtmp`).

**Load and I/O limits**

- Image copies in one pass are capped by `artworkMaxBytesPerPass` (default 200 MB). The remainder re-queues the show, so a first full build on a large library spreads out instead of saturating the NAS.
- *Rebuild all* runs artwork at concurrency 1. Text-only passes keep v1's concurrency.
- A rough sense of size, for a library of 100 shows and 2,000 episodes: show art about 1.5 MB per show, season posters about 0.3 MB each, episode stills about 0.15 MB each. That comes to about 0.5 GB with hard links, or about 0.8 GB if the second thumb alias is a copy. *Audit* reports the real total.

## 9. New configuration

All new settings live in an `Artwork` group of the existing config class and appear on the plugin's own page (`/plugin/shoko-scraper`), since Shoko's Web UI renders no plugin settings page (v1 M3 finding). **Artwork is off after an upgrade** and on for a fresh install, so updating the plugin never starts gigabytes of copying unasked.

| Setting | Type | Default | Meaning |
| --- | --- | --- | --- |
| `artworkEnabled` | bool | false on upgrade, true on new install | Master switch for everything in this bible |
| `artworkTargets` | set of `plex` / `jellyfin` / `kodi` | all three | Which servers' aliases to write (section 5) |
| `plexAgent` | `series` / `nfo` | series | `nfo`: the Plex libraries use the Plex NFO agent, so no Plex aliases are written (section 5) |
| `fanartEnabled`, `fanartPersonalKey`, `fanartProjectKey`, `fanartBanners` / `Logos` / `Backdrops` / `Posters` | | on (inert without a key), empty, empty, banners only | The fanart.tv contributor (section 15); keys are write-only |
| `slots` | set of slot names | all | Section 4 table |
| `artworkSource` | `shoko` / `tmdb` / `anidb` | shoko | Where images come from and who picks them (section 4) |
| `artworkSourceFallback` | bool | true | Fill a slot the chosen source cannot fill from the other source (section 4) |
| `respectShokoPreferred` | bool | true | The image marked preferred in Shoko wins, if the art source allows it |
| `imageLanguages` | list of language codes | `en`, original, any | Language order for posters and logos |
| `textlessBackdrops` | bool | true | Prefer images with no language for backdrops and thumbs |
| `requestMissingImages` | bool | true | Ask Shoko to download a missing chosen image, once per entry per 24 h |
| `dedupeWithHardlinks` | bool | true | Second episode-thumb alias as a hard link |
| `artworkMaxBytesPerPass` | int (MB) | 200 | Copy budget per worker pass |
| `nfoArtworkTags` | bool | false | Section 7; changes NFO bytes once when toggled |
| `artworkRefreshSchedule` | scheduled action trigger | daily, only if A0 finds no image-change event | Cheap identity-only re-check of all shows |

Changing any artwork setting re-queues every show, as v1 does for output settings. Passes where nothing changed cost only ledger lookups.

**Dashboard additions:** artwork files owned and total size, slots empty (no image in Shoko), slots stale (waiting on a Shoko download), skipped formats, artwork conflicts with foreign files, and whether hard links are working per managed folder.

## 10. Edge cases and required behaviour

Each row becomes at least one test against `ArtworkSelector`, `ArtworkPlanner` or the image diff.

| Case | Required behaviour |
| --- | --- |
| User sets a different preferred poster in Shoko | Next pass copies the new image over the owned `poster.*`; if the format changed, the old file is deleted in the same pass |
| User replaced our `poster.jpg` by hand | Ledger size or hash mismatch: file is foreign from now on, never overwritten; conflict listed, with a per-file "manage this again" button on the plugin page that lets the next pass overwrite it |
| `poster.jpg` already exists from tinyMediaManager or Jellyfin's image saver | Foreign: untouched, conflict listed. Adopted only if byte-identical |
| Chosen image not downloaded in Shoko | Existing owned file kept and marked stale; one `DownloadImages` request; re-render on event or after 15 min |
| Entity has no image of that type | Slot empty; an owned file in that slot is deleted |
| TMDB logo is SVG, or poster is WebP | Skipped with Info log; slot empty; nothing converted |
| Split cour: two entries fill TMDB season 1 | One `season01-poster`; no Plex `Season01` alias in either entry folder unless that folder maps to only season 1 (it does, so both get it) |
| Long-runner: one entry, seasons 1–21 | All `seasonNN-poster` in the show root; no Plex alias (folder spans seasons) |
| Episode linked to no TMDB episode, or no still | No thumb; an owned thumb is deleted only if the episode itself is gone |
| Double-length or multi-episode file | Thumb of the first episode |
| Video renamed or moved by Shoko | Thumbs follow like episode NFOs: old pair deleted, new pair written (v1 move rule) |
| Hard link fails (SMB, FUSE, cross-device) | Copy instead; warn once per managed folder |
| Layout B or shared folder | Episode thumbs only (section 6) |
| Movie not alone in its folder | No movie art; Info log once |
| AniDB fallback show | `poster.*` from the AniDB picture only |
| `artworkSource` switched (e.g. `shoko` → `anidb`) | Every show re-queued; slots whose chosen image changed are rewritten in place; others untouched |
| `anidb` source, show has a backdrop on TMDB | Backdrop from TMDB with `artworkSourceFallback` on; slot empty with it off |
| `shoko` source, user uploaded a poster in Shoko and set it preferred | That upload is written as `poster.*` |
| Artwork turned off | Owned artwork stays on disk until *Purge artwork* (new scheduled action) or *Purge all*; text files unaffected |
| Case-insensitive file system with an existing `Poster.JPG` | Treated as the same path; foreign unless in the ledger |
| Read-only folder | Same as v1: log once, show marked failed, retry on next event |

## 11. Media server setup changes

Each server needs at most one switch flipped, and one thing turned off so it does not write competing art into the same folders.

**Plex**

- Library → Advanced (Plex Series and Plex Movie agents): **Use local assets: on**.
- Plex keeps a poster a user picked by hand. Shows that already have a selected poster need *Refresh Metadata* once (or a poster re-pick) to switch to the local file. After that, new shows take local art on first scan.
- With the Plex NFO agent instead of `.plexmatch`, set `plexAgent` to `nfo` (no Plex aliases are written) and keep Plex Local Media in the agent chain so local images are read.

**Jellyfin**

- Library → **Save artwork into media folders: off.** Otherwise Jellyfin writes its own `poster.jpg`, `season01-poster.jpg` and `*-thumb.jpg` beside ours, and they show up as foreign conflicts. This matches v1's "NFO saver off" rule.
- Remote image fetchers can stay on; local images take precedence. Existing items need *Refresh metadata* with *Replace existing images* once.

**Kodi**

- Add the folder as TV shows / movies with the TMDB scraper (or *Local information only*) and NFO reading on. Kodi takes local art by these names on scan. For already-scanned items, *Refresh* the show once.
- Kodi reads season art from the show root only, which is why `seasonNN-poster` lives there (section 5).

**Shoko**

- Metadata → TMDB images: enable posters, backdrops and logos (and episode thumbnails) with a maximum count of at least 1 each, or slots stay empty.
- Pick per-show preferred images in the series Images tab; v2 follows them on the next pass.

## 12. Testing and acceptance

The first gate is that every v1 golden file still matches byte for byte with artwork on; the rest of the suite proves the artwork itself.

**Automated (CI)**

- **v1 regression:** run the full v1 golden suite twice, with `artworkEnabled` false and true; both must match the existing expected files exactly.
- **Selector tests:** each `artworkSource` value on the same candidate set (`shoko` follows Shoko's preferred then default; `tmdb` and `anidb` drop other sources' images); fallback on and off for `anidb` backdrops and for `tmdb` with no TMDB link; preferred wins; language order; text-less backdrops; rating and size tie-breaks; ordinal last tie-break; non-local images ignored.
- **Planner golden tests:** for each section 10 row and each `artworkTargets` combination, the exact set of artwork paths (no bytes) plus each one's `imageId` and `LinkTo`.
- **Image diff tests** on the in-memory file system: steady state reads 0 bytes; preferred-image change rewrites one file; format change deletes the old extension; foreign file untouched; byte-identical foreign file adopted; stale slot kept; purge spares a user-replaced image.
- **Budget test:** a show needing 500 MB with a 200 MB budget finishes in 3 passes and is correct after the last.
- **Ledger migration:** a v1 `ledger.json` loads, is upgraded to schema 2 on first save, and every v1 entry is still owned. Downgrading to v1 is not supported: v1 would drop the image entries, leaving those files foreign (documented in the release notes).

**Manual acceptance (real servers)**

| ID | Scenario | Pass when |
| --- | --- | --- |
| A-T0 | Naming spike (A0): one show with every alias, in Plex, Jellyfin and Kodi | Every "?" in the section 5 matrix replaced by ✓ or —, and the bible updated |
| A-T1 | Layout A show, 2 seasons + specials | Show, season and specials posters, backdrop, logo and episode thumbs shown in all three servers |
| A-T2 | Change preferred poster in Shoko | New poster on disk within one debounce; servers show it after a metadata refresh |
| A-T3 | Foreign `poster.jpg` present | Untouched; conflict listed |
| A-T4 | Image not downloaded in Shoko | Slot stale or empty; after Shoko's download, file appears without user action |
| A-T5 | Rename an episode through Shoko | Thumb pair follows; no orphaned thumbs |
| A-T6 | Hard links on the NAS share | Second alias shares an inode, or falls back with one warning |
| A-T7 | Enable artwork on a 2,000-episode library | Completes in budgeted passes; Shoko stays responsive; second *Rebuild all* writes 0 files and reads 0 image bytes |
| A-T8 | v1 acceptance T1–T11 rerun with artwork on | All still pass |
| A-T9 | *Purge artwork* | Only owned images removed; NFO and `.plexmatch` untouched |

## 13. Build order for the coding agent

The same discipline as v1: each milestone's exit check passes before the next starts, and the Shoko-free core comes before server integration. Rough Pro-plan effort: 6–10 five-hour sessions, since the v1 pipeline already exists.

1. **A0 — Spike (1 session + your time on the servers).** Resolve every *(verify)* in section 3 against `Shoko.Abstractions` 6.x source and append the answers to `docs/shoko-api-notes.md`. Then build a hand-made test show with every alias from section 5, and record what each server shows (acceptance A-T0). *Exit:* no "?" left in the naming matrix; the bible updated with any name that changed.
2. **A1 — Core (1–2 sessions).** `ImageInfo`, `ArtSlot`, `ArtworkSelector`, `ArtworkPlanner`, `DesiredImage`, alias rules, `artworkTargets` filtering. *Exit:* selector and planner golden tests green; the v1 golden suite is untouched and green. **Done 2026-12-02**: `Core/Artwork`, 21 planner golden cases (`ArtworkGolden/`), selector tests, and a contract test over every v1 case (no artwork path collides with a sidecar; folder art only where v1 writes a folder-level file). The one v1 change is an optional `IsPerFolder` flag on `FolderPlan`, which no renderer reads; every v1 golden file is byte-identical.
3. **A2 — Image diff and ledger v2 (1–2 sessions).** Streaming copy with SHA-256, hard links with fallback, the stale rule, byte budget, schema migration, foreign/adopt rules, *Purge artwork*. *Exit:* image diff, budget and migration tests green. **Done 2026-12-02**: `Core/Sync/ImageSync.cs` (`ImageDiff`, `ImageSyncExecutor`, `IImageSource`), ledger entries with `kind`, `imageId` and `size`, and `IFileSystem` streaming, length and hard-link calls (`link()` on Linux, `CreateHardLinkW` on Windows). Notes from building it:
   - The ledger is saved as version 1 while it holds no image, so going back to a v1 build stays possible until artwork is first written; from then on it is version 2.
   - v1's text diff and text purge skip image entries (they carry no marker and would be disowned).
   - An owned image is overwritten or deleted only after its size *and* SHA-256 still match the ledger; a steady-state pass checks lengths only. So A3 must take `ImageInfo.Size` from the length of Shoko's local file, or the diff would see a size change on every pass and copy again.
   - The planner reports `KeepStems` for slots waiting on a download, so an owned `poster.jpg` survives even when the awaited image is a PNG.
   - A failed hard link is copied and reported (`LinkFallbacks`); the copy is then accepted on later passes, linking is not retried every pass.
4. **A3 — Resolver images (1–2 sessions).** `IImageSource` over Shoko, candidate lists per entity, the three art sources and their fallback, the show/season/episode entry rules. The dry-run audit on the plugin page lists planned artwork per show. *Exit:* dry-run for the same 5 real series as v1 M3 matches by hand. **Built 2026-12-02** (exit check on the live server to go): `Plugin/Shoko/ArtworkResolver.cs` and `ShokoImageSource`; the *Artwork* settings group (the write switch stays hidden until A4); an *Artwork* section per show in the dry-run audit with every slot's choice and reason and the copy, link, keep and conflict plan against the disk. Notes:
   - Show and film slots read the representative Shoko series with linked entries' images, plus the TMDB show or film itself; preferred flags always come through the Shoko series, the default flag only under the Shoko source.
   - Season posters follow the same TMDB ordering v1 numbers episodes with (`respectPreferredOrdering`).
   - Sizes are the lengths of Shoko's local files, as A2 requires; an image whose file is missing counts as not downloaded.
   - Artwork settings re-render nothing until A4, which re-queues shows itself.
5. **A4 — Worker integration (1 session).** Image-change event (or the scheduled refresh), `DownloadImages` requests with the 24 h throttle, settings page group, dashboard counters. *Exit:* A-T1 to A-T6 pass.
   **Built 2026-12-03** (A-T1 to A-T6 on the live servers to go): the sync pass runs the artwork step after each show's
   text files when *Write artwork* is on (resolver, planner in the chosen numbering, image diff, executor), sharing one
   byte budget across the pass; shows with copies left, or with images Shoko is downloading, are re-checked (30 s and
   15 min). Shoko's image events (`ImageAdded`, `ImageUpdated`, `ImageDownloaded`, `ImageRemoved`, and the three
   cross-reference events, which include *Set As Preferred*) re-queue the shows using the image, so no daily refresh
   action was needed. Missing chosen images are requested with `IImageManager.ScheduleDownloadOfImage`, at most once
   a day per image (`Ledger.TryRecordImageRequest`, kept in the ledger file). *Purge artwork* (scheduled action and
   page button) and *Purge all* remove owned images only. Artwork turns on for a new install and stays off on an
   upgrade, decided once at the first start (`ArtworkDefaultApplied`). Dashboard: artwork files and size, waiting and
   empty slots, folders where hard links fell back to copies. An artwork failure is logged and never stops a show's
   sidecars.
6. **A5 — Hardening and release (1–2 sessions).** A-T7 to A-T9, README additions from section 11, release notes (upgrade default off; no downgrade). *Exit:* all A-T and v1 T1–T11 pass on the NAS.
   **Released as v2.0.0 on 2026-12-03** after the owner confirmed A-T1 to A-T9 and v1 T1 to T11 on the NAS.
   **Code side done 2026-12-03** (A-T1 to A-T9 and v1 T1 to T11 on the NAS to go): *Rebuild all* shares one copy budget
   across the whole run and hands its re-checks to the worker (`SidecarSync.RecheckSink`), so enabling artwork on a
   large library is spread over the worker's passes; before, a rebuild dropped them. `ArtworkScaleTests` runs the
   offline half of A-T7 (100 shows, 2,000 episodes, every slot: finishes in budgeted passes, then a steady-state pass
   reads no image byte and writes nothing). The library audit report counts artwork. README notes on going back to an
   older version; `CHANGELOG.md` holds the 2.0 release notes (artwork off after an upgrade; no downgrade below 1.3
   once artwork is written).
7. **F0 — fanart.tv spike.** **Done 2026-12-02** from fanart.tv's OpenAPI specification (v3.2): endpoints, key rules and JSON shape are in `docs/shoko-api-notes.md` section 8. The first call with a real key is F-T1.
8. **F1 — fanart.tv contributor (1 session).** **Built 2026-12-02**: `Core/Fanart` (parser, client), `Plugin/Fanart` (source, contributor, *Fetch fanart.tv Images* action), the settings and page fields, 45 tests. It does not depend on A1–A4: banners show up in Shoko's own Images tab as soon as it ships, so it can go out in a v1.x release before artwork files are written. *Exit:* F-T1 and F-T2 pass on a live server.
9. **Later:** `nfoArtworkTags` if not done in A4; extrafanart and season backdrops; fanart.tv season art once its season numbering can be mapped (section 15).

## 14. Risks and open questions

The largest uncertainty is season poster naming in Plex; the A0 naming spike exists to settle it before any code depends on it.

| Risk | Impact | Mitigation |
| --- | --- | --- |
| Plex does not read `season01-poster.*` from the show root | No season posters in Plex | The `SeasonNN.*` alias in single-season entry folders covers Layout A; A-T0 confirms which works; long-runner folders may stay without Plex season art |
| Jellyfin treats the Plex episode alias `<video name>.jpg` as something other than the episode image | Wrong or duplicate thumbs in Jellyfin | A-T0 checks it; if it misbehaves, write that alias only when Jellyfin is not a target and document the trade-off |
| Plex keeps previously selected posters | Users think art "didn't work" | Setup note: one *Refresh Metadata*; dashboard tip |
| Shoko image settings cap or disable a type | Empty slots | Dashboard "empty" counter names the setting to change; `requestMissingImages` |
| Shoko image API names differ from section 3 | Rework in A3 | A0 before any Shoko-facing code |
| No image-change event in 6.x | Preferred-image changes land late | Daily identity-only refresh action (cheap) plus a manual *Refresh artwork* button |
| Disk use on large libraries | Hundreds of MB to a few GB | Off on upgrade; slot toggles; hard links; size shown on dashboard |
| First enable floods the NAS and media-server rescans | Slow library for a while | 200 MB per-pass budget, concurrency 1 |
| fanart.tv key or API changes | Banners stop arriving | Failures logged once per day with the HTTP status; already-downloaded images stay; F0 pins the API |
| A TMDB show fanart.tv cannot map (it keys TV by TheTVDB internally) | No fanart.tv art for that show | 404 handled as "nothing"; the dashboard counts such shows |
| Image licensing | TMDB, AniDB and fanart.tv images are for personal use | Copies stay in the user's own library; nothing is published; README note |

**Open questions for the owner**

*Decided 2026-12-02:* art source is a user choice of Shoko, TMDB or AniDB (`artworkSource`, section 4), replacing `seasonPosterSource`. `show.banner` defaults to on. fanart.tv is added as an opt-in banner source with the user's own key (section 15). With the Plex NFO agent no Plex aliases are written (`plexAgent`).

No open questions remain.


## 15. fanart.tv image contributor (owner decision 2026-12-02)

TMDB has few banners, so the plugin can fetch them from fanart.tv. Each user supplies their own fanart.tv key. The plugin does not download fanart.tv images itself: it registers as a **Shoko image contributor** (`IMetadataImageContributor`, Shoko 6.0), tells Shoko which fanart.tv images exist, and Shoko downloads them with its own jobs, settings and rate limits. They then sit in Shoko's image store beside TMDB's and AniDB's, show up in Shoko's Images tab (where *Set As Preferred* works on them too), and reach the media folders through the normal artwork pipeline.

The fanart.tv facts below come from its OpenAPI specification, API version 3.2 (supplied by the owner, 2026-12-02), summarised in `docs/shoko-api-notes.md` section 8.

**How it plugs into Shoko** (confirmed against `Shoko.Abstractions` 6.0.0)

- A source of the plugin's own, registered from a static constructor touched in `RegisterServices`: `MetadataSource.Register("fanart.tv", "fanart-tv", ["fanart", "fanarttv"], isLocal: false, "Artwork from fanart.tv")`.
- A default template URL, registered on every start: `IImageManager.RegisterTemplateUrl(source, "https://assets.fanart.tv/fanart/{0}")`. Each image's `ResourceID` is its `url` with that prefix removed (for example `tv/<id>/tvbanner/<file>.jpg`): stable, and an image whose URL has another prefix or a remainder over 128 characters is skipped with a Debug log.
- `Scope`: TMDB series and TMDB movies. Each pair can be switched off in Shoko's settings by the admin. `MaxConcurrentJobs`: 1.
- `GetImages(entity)`:
  - TMDB show: `GET https://webservice.fanart.tv/v3.2/tv/<tmdb id>?source=tmdb`. The `source=tmdb` is required: TMDB and TheTVDB IDs are both numbers, and without it a TheTVDB show with the same number wins. **No TVDB ID is needed.**
  - TMDB movie: `GET https://webservice.fanart.tv/v3.2/movies/<tmdb id>?source=tmdb`.
  - Map each returned image of an enabled type to an `ImageCandidate`: `ImageType` by the table below; `LanguageCode` from `lang`, with `00` (language-neutral) as null; `RatingVotes` from `likes`; `Width` and `Height` from v3.2's `width` and `height`. The numbers arrive as strings and are parsed; an unparsable one is left null. `copyright`, `added` and `season` are not used.
  - Return every image of the enabled types, as the contract asks. HTTP 404 (fanart.tv has nothing for that ID) returns an empty list. No key, `fanartEnabled` off, 401, 429 or any other failure returns **null**, which leaves already-linked images alone.

**Type mapping** (one switch per role: `fanartBanners` on, `fanartLogos`, `fanartBackdrops`, `fanartPosters` off)

| fanart.tv type | Shoko `ImageEntityType` | Default |
| --- | --- | --- |
| `tvbanner`, `moviebanner` | `Banner` | on |
| `hdtvlogo`, `clearlogo`, `hdmovielogo`, `movielogo` | `Logo` | off |
| `showbackground`, `show4kbackground`, `moviebackground`, `movie4kbackground` | `Backdrop` | off |
| `tvposter`, `movieposter` | `Primary` | off |
| season types (`seasonposter`, `seasonbanner`, `seasonthumb`) | — | not offered: fanart.tv keeps TV shows under TheTVDB and numbers seasons as TheTVDB does, which often differs from TMDB for anime |
| `clearart`, `hdclearart`, `characterart`, `tvthumb`, `moviethumb`, `hdmovieclearart`, `moviedisc` | — | not offered: no slot writes them in v2.0 |

**Where fanart.tv images rank.** Under `artworkSource = shoko` they are part of Shoko's pool and follow Shoko's preferred and default rules. Under `tmdb` and `anidb` they are a last fallback, after the other source (section 4, step 5), so a TMDB banner still wins over a fanart.tv banner. A fanart.tv image marked preferred in Shoko wins under every source.

**Keys**

- The user enters a **personal API key** (fanart.tv account page, *Personal API Keys*). fanart.tv accepts it on its own, gives it the personal tier (new images after 2 days instead of the project tier's 7), and exempts it from project rate limits. An optional **project key** field is there for users who have one; it is sent alongside.
- Keys go only in request headers (`client-key`, and `api-key` for a project key), never in a URL, so they cannot leak into a logged URL or exception message.
- The keys live in the plugin's settings file like other settings, but they are **write-only on the plugin page**: the settings API returns only whether a key is set, never its value, and keys are never logged or written into audit reports.
- No key, or `fanartEnabled` off: the contributor stays registered (Shoko registers contributors at start-up) but returns null and makes no calls. `fanartEnabled` defaults to on, so pasting a key is the only step.
- The keys carry `[PasswordPropertyText]`, so Shoko's own configuration API masks them as well (`***SECRET-UNCHANGED:…***`). The plugin page uses the same placeholder: sending it back keeps the stored key, an empty field with *Remove* clears it.
- Shoko's default image settings download banners (up to 10 per entry) for any source, the fanart.tv source included, so nothing needs changing in Shoko. An admin can switch the source's types or the TMDB pairs off in Shoko's settings.

**Load.** fanart.tv is called once per TMDB show or movie whenever Shoko refreshes that entry's images, not on every plugin pass. Responses are cached in memory for 24 h per ID. A 401 is logged once a day ("fanart.tv refused the key"). A 429 (rare: fanart.tv says most keys have no limit) pauses all calls for the `Retry-After` seconds, doubling on repeats up to an hour.

**Tests and acceptance**

- Unit tests on recorded v3.2 JSON (no network in CI): type mapping and `fanartTypes` filtering; `00` → null language; string numbers parsed, bad ones null; URL prefix stripped and long or foreign URLs skipped; `source=tmdb` on both requests; keys sent as headers only; 404 → empty list; 401, 429 and timeouts → null; 429 honours `Retry-After`; no key → no request at all; the key absent from every log line and API response.
- **F-T1:** enter a personal key, then *Fetch fanart.tv images* on the plugin page (or refresh one show's images in Shoko): the show's fanart.tv banners appear in Shoko's Images tab. Once A4 ships, the chosen one is also written as `banner.jpg` in the show folder.
- **F-T2:** remove the key: no calls to fanart.tv, already-downloaded banners stay.

## Sources

- v1 design bible and `docs/shoko-api-notes.md` (Shoko Scraper repo, 2026-12-02)
- [Shoko.Abstractions metadata providers README (image types, defaults, downloads)](https://github.com/shokoanime/shokoserver/blob/master/Shoko.Abstractions/Metadata/Providers/README.md)
- [Shoko Server 5.1.0 notes (local-only image streams)](https://newreleases.io/project/github/ShokoAnime/ShokoServer/release/v5.1.0) and [changelog (image events, 5.2)](https://docs.shokoanime.com/changelog/shoko-server)
- [Shoko TMDB features (preferred images)](https://docs.shokoanime.com/shoko-server/tmdb-features)
- [Plex: local media assets for TV shows](https://support.plex.tv/articles/200220717-local-media-assets-tv-shows/) and [Plex blog: making TV shows look great](https://plex.tv/blog/making-your-tv-shows-look-great-in-plex)
- [Plex forum: art only one folder above the media](https://forums.plex.tv/t/bug-plex-cannot-find-tv-posters-backgrounds-etc-unless-they-are-only-1-level-up-from-media-files/826399)
- [Jellyfin: shows (image names)](https://jellyfin.org/docs/general/server/media/shows) and [movies](https://jellyfin.org/docs/general/server/media/movies)
- [Jellyfin forum: season posters saved as season01-poster in the series folder](https://forum.jellyfin.org/t-solved-choose-which-images-to-save-locally?pid=40401)
- fanart.tv OpenAPI specification, API version 3.2 (supplied by the owner, 2026-12-02); [fanart.tv: personal API keys](https://medium.com/fanart-tv/what-are-fanart-tv-personal-api-keys-472f60222856)
- [Kodi wiki: season artwork](https://kodi.wiki/view/Artwork/Season), [artwork types](https://kodi.wiki/view/Artwork_types)
