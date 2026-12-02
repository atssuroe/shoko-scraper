# Shoko 6.0 API notes (M0 spike)

Output of milestone M0 in [the design bible](design-bible.md#14-build-order-for-the-coding-agent).
Resolves every *(verify)* item in section 4 of the bible against the real source.

**Checked against**

- `ShokoAnime/ShokoServer` tag `v6.0.0` (= `Shoko.Abstractions-v6.0.0`), commit `634dd21`.
- NuGet: `Shoko.Abstractions` **6.0.0**, `Shoko.QueueProcessor` 6.0.0, `Shoko.BuildTools.Targets` **0.8.1**.
- `revam/dotnet-shoko-plugin-release-exporter` @ `66b3c77`, `natyusha/ShokoRelay` @ `97eeada`.

**Proof:** [`spike/ApiSpike`](../spike/ApiSpike/ApiSurface.cs) uses every member listed below and builds
against `Shoko.Abstractions` 6.0.0 with warnings-as-errors (`dotnet build spike/ApiSpike`). If a later
package renames something, that build fails first.

---

## 1. Project and plugin shape

Everything the bible marked *confirmed* holds. Two refinements, both taken from the release exporter:

- **Let the build tools generate the `IPlugin` class.** In the csproj set `PluginGenerateClass=true`,
  `PluginID`, `PluginName`, `PluginOverview`, `PluginTags`, `PluginNamespace`. Our hand-written half is
  `public partial class Plugin : IPlugin<ShokoScraperConfig>, IPluginServiceRegistration` holding only
  `RegisterServices`. This keeps `PackageID == IPlugin.ID` automatically.
- **Config class implements `IPluginConfiguration`** (a marker that extends `IConfiguration`) and is named
  through `IPlugin<TConfig>`, so the Web UI shows it as the plugin's own settings. Read it with an injected
  `ConfigurationProvider<ShokoScraperConfig>`; `.Load()` per use (cheap, picks up edits), `.Saved` event
  for changes. Attributes: `[Display(Name=…)]`, `[DefaultValue(…)]`, `[Visibility(Advanced=true)]`,
  `[Badge]`, `[TextArea]`, `[CustomAction]` (a config-page button method). All from
  `Shoko.Abstractions.UI.Attributes` and `System.ComponentModel(.DataAnnotations)`.

```xml
<PackageReference Include="Shoko.Abstractions" Version="6.0.0" ExcludeAssets="runtime" />
<PackageReference Include="Shoko.BuildTools.Targets" Version="0.8.1" PrivateAssets="All" ExcludeAssets="runtime" />
<PackageReference Include="Microsoft.Extensions.Hosting.Abstractions" Version="10.0.7" ExcludeAssets="runtime" />
<PackageReference Include="Microsoft.Extensions.Logging.Abstractions" Version="10.0.7" ExcludeAssets="runtime" />
<!-- plus <EnableDynamicLoading>true</EnableDynamicLoading>, net10.0 -->
```

Note `ExcludeAssets="runtime"` on the `Microsoft.Extensions.*` references too: the server already loads them.

### Lifecycle, corrected

| Step | What we do there |
|---|---|
| `RegisterServices(IServiceCollection, IApplicationPaths)` | `AddSingleton` the worker, resolver, renderers, ledger; `AddHostedService(sp => sp.GetRequiredService<SidecarWorker>())` (the exporter's pattern, so the singleton and the hosted service are one object) |
| Hosted service `StartAsync` (step 5) | **Subscribe to events here**, not in `IPlugin.Setup`. The README calls a hosted service the natural home for subscriptions; it also gives `StopAsync` to unsubscribe. The DB is **not** open yet |
| `ISystemService.Started` / `ISystemService.IsStarted` | Gate the worker: queue keys from the start, process none until `IsStarted` is true. Load the ledger here |

`PluginPaths<TPlugin>` is injectable; `paths.GetDatabaseFile("ledger.json")` returns a path in the plugin's
own data folder and creates the parent folder. A plugin with constructor parameters on its `IPlugin`
class is never loaded at all (no error in the plugin list), so the generated class is the safe choice.

---

### What the Web UI shows (checked in M3, Shoko-WebUI @ `604e110`, 2026-11-29)

- **No generated settings page for a plugin's configuration.** The dynamic form exists, but only the metadata
  provider and renamer screens use it, and it supports booleans, numbers, strings, passwords and code blocks only
  (no enums, lists, selects or descriptions yet).
- **No list of executable actions.** Series, episode and file actions are hard-coded buttons; only scheduled actions
  (`/api/v3/Action/Scheduled`) are listed. A plugin's `SeriesAction` is registered and callable through
  `POST /api/v3/Action/{id}`, but has no button.
- **Plugin pages are.** `IPlugin.GetPages()` entries appear under Settings → Plugins and are embedded in a
  same-origin iframe (`allow-scripts allow-same-origin`). The signed-in user's API key is in
  `sessionStorage["state"].apiSession.apikey` (and `localStorage["apiSession"].apikey` with "remember me").
  So the plugin serves its own page (`/plugin/shoko-scraper`) backed by an admin-only API
  (`/api/plugin/shoko-scraper/...`, `[Authorize("admin")]`), following the routing convention in
  `Web/Services/README.md`.

## 2. Services

All singletons, constructor-injectable. Namespaces in brackets.

| Need | Member | Notes |
|---|---|---|
| Managed folders | `IVideoService.GetAllManagedFolders()`, `GetManagedFolderByID(int)` [`Video.Services`] | `IManagedFolder { ID, Name, Path, DropFolderType, WatchForNewFiles }` |
| Files in a folder | `IVideoService.GetVideoFilesInManagedFolder(folder, relativePath?)` | prefix match; `null` = whole folder |
| One file's data | `IVideoFile { Path, RelativePath, FileName, ManagedFolder, Video, IsAvailable }` | `IVideo` has no path; one `IVideo` can have several `IVideoFile`s |
| Video flags | `IVideo.IsIgnored`, `IsVariation`, `IsRecognized`, `ReleaseInfo` | `ReleaseInfo == null` = unmatched |
| Which episodes a file holds | `IVideo.CrossReferences : IReadOnlyList<IVideoCrossReference>` | each has `AnidbAnimeID`, `AnidbEpisodeID`, `ShokoEpisode`, `ShokoSeries`, `PercentageStart/End`, and the TMDB links directly (`MetadataEpisodeCrossReferences`, `MetadataMovieCrossReferences`, …) |
| Release service | `IVideoReleaseService.GetCurrentReleaseForVideo(video)` | not needed in the resolver; `IVideo.CrossReferences` is enough |
| Series / episodes by ID | `IMetadataService.GetShokoSeriesByAnidbID`, `GetShokoEpisodeByAnidbID`, `GetShokoSeriesByID`, `GetAllShokoSeries`, `GetSeries(MetadataGuid)`, `GetEpisode(MetadataGuid)`, `GetEpisode(id, orderingID)`, `GetEntry(MetadataGuid)` [`Metadata.Services`] | `GetEntry` resolves any `tmdb://…` GUID from the stores without calling TMDB |
| TMDB links by AniDB ID | `IMetadataService.GetEpisodeCrossReferences(anidbEpisodeID, MetadataSource.TMDB)`, `GetEpisodeCrossReferencesForSeries(anidbAnimeID, …)`, `GetSeriesCrossReferences(…)`, `GetMovieCrossReferences(…)`, `GetCrossReferencesForProviderEntry(MetadataGuid)` | the last one returns only links pointing *at* that entry: for a show GUID that is series-level links, not the episode links whose parent is the show |
| TMDB show → its Shoko series | `show.ShokoSeries` plus `show.MetadataEpisodeCrossReferences[].ShokoSeries` | the union covers entries linked only per episode (split cours); ShokoRelay does the same in `OnPreferredOrderingChanged` |
| Bulk actions | `IScheduledAction` (preferred) or `IExecutableAction` [`ScheduledActions` / `Actions`] | discovered automatically, built per run; see section 5 |

`IMetadataLinkingService` is only needed for its `LinksChanged` event: links are **read** from the entries
and `IMetadataService`, never through it.

---

## 3. Events (the bible's section 4 table, resolved)

All `EventHandler<T>`. They are raised synchronously on the thread that made the change (often a queue
job inside a DB save), so handlers must only compute a dirty key and enqueue. `ReleaseSaved` is raised
inside a try/catch that logs; do not rely on that for the others. A slow handler slows Shoko's import.

| Bible row | Real event | Args (useful members) | Dirty key(s) |
|---|---|---|---|
| Release saved / matched | `IVideoReleaseService.ReleaseSaved` | `VideoReleaseSavedEventArgs { Video, ReleaseInfo }` | `Video.CrossReferences[].AnidbAnimeID` |
| Release removed | `IVideoReleaseService.ReleaseDeleted` | `{ Video?, ReleaseInfo, NewReleaseInfo? }` | `Video?.Series`, else `ReleaseInfo.CrossReferences[].IDs` (AniDB GUIDs) → anime IDs |
| (search finished, nothing found) | `IVideoReleaseService.SearchCompleted` | `{ Video, IsSuccessful, IsSaved, Exception }` | not needed; useful for the dashboard |
| File relocated | `IVideoService.VideoFileRelocated` (= `IVideoRelocationService.FileRelocated`) | `VideoFileRelocatedEventArgs { Path, PreviousPath, ManagedFolder, PreviousManagedFolder, Moved, Renamed, Series }` | `Series[].AnidbAnimeID` **+ old folder** |
| File deleted | `IVideoService.VideoFileDeleted` | `VideoFileEventArgs { Path, RelativePath, ManagedFolder, Video, Series }` | `Series[].AnidbAnimeID` **+ its folder** |
| Video ignored / variation | `IVideoService.VideoUpdated` | `{ Video, Changes: VideoChanges (Ignored \| Variation) }` | `Video.Series` |
| Episode hidden / shown | `IMetadataOrderingService.EpisodeHiddenChanged` | `{ EpisodeID: MetadataGuid, IsHidden }` | `GetEpisode(EpisodeID)`: a Shoko episode → its series; a TMDB episode → `.ShokoEpisodes[].ShokoSeriesID` |
| TMDB link added/removed/changed | `IMetadataLinkingService.LinksChanged` | `{ Reason: MetadataLinkChangeReason, Changes[] { Source, EntityType, AnidbAnimeID, AnidbEpisodeID?, ProviderID?, PreviousProviderID? } }` | each change with `Source == TMDB` → `AnidbAnimeID`; **also** the shows named by `ProviderID`/`PreviousProviderID` so the old show is re-rendered |
| Preferred ordering changed | `IMetadataOrderingService.PreferredOrderingChanged` | `{ SeriesID, OrderingID?, PreviousOrderingID? }` | if `SeriesID.Source == TMDB`: the TMDB show key |
| Series data changed | `IMetadataService.SeriesAdded/SeriesUpdated/SeriesRemoved` | `SeriesInfoUpdatedEventArgs { SeriesInfo: ISeries, Reason, Episodes[] }` | `SeriesInfo is IShokoSeries s` → `s.AnidbAnimeID`; `SeriesInfo.Source == TMDB` → TMDB show key |
| (TMDB episode renumbered) | `IMetadataService.EpisodeUpdated` | `{ EpisodeInfo, SeriesInfo }` | covered by `SeriesUpdated` for the show; optional |
| Movie data changed | `IMetadataService.MovieAdded/Updated/Removed` | `{ MovieInfo }` | `MovieInfo.ShokoSeries[].AnidbAnimeID` |
| Managed folder removed | `IVideoService.ManagedFolderRemoved` | `{ Folder }` | ledger entries under that path (purge, no render) |

ShokoRelay's `VfsWatcher` subscribes to the file, release, `SeriesRemoved`, `LinksChanged`, hidden and
ordering events in this table, which is a good sign the list is complete. The extra metadata events
(`SeriesAdded/Updated`, `Movie*`, `ManagedFolderRemoved`) are ours: Relay serves metadata live, while we
write it to disk and must re-render when it changes.

### Timing that changes the design

Read in `Shoko.Server/Services/VideoReleaseService.cs` around the `ReleaseSaved` raise:

1. **`ReleaseSaved` fires before the renamer moves the file.** Relocation is *chained* to run after the
   current job (`ChainAutoRelocationForVideo`), and the event is raised just after that is scheduled.
   So the first render after a match can target the drop-folder path, and `VideoFileRelocated` follows
   moments later. The debounce (3 s) usually absorbs this; the worker must still be correct when it
   doesn't (old folder in the dirty key, ledger deletes the stale files). Matches the bible's
   section 8 "Moves" design; no change, but T6 should test it.
2. **For a brand-new anime, `ReleaseSaved` fires before the Shoko series exists and before any TMDB link
   exists.** The same method schedules the AniDB refresh (`ScheduleForXrefs`); the series arrives later
   (`SeriesAdded`), then TMDB auto-linking (`LinksChanged`, `Reason = AutoLink`). With
   `anidbFallback = true` the plugin would write AniDB-numbered sidecars first and rewrite them a minute
   later, which is exactly the wrong-first-match race in bible section 15.
   **Decided (2026-12-02), now bible §5 step 7 and §9:** when a file resolves without a TMDB link *and*
   `!series.IsAutoLinkingDisabled(MetadataSource.TMDB)` *and* `series.CreatedAt` is less than
   `linkGraceMinutes` (default 10) ago, it is `Pending` and nothing is written; the `LinksChanged`
   or `SeriesUpdated` that follows re-renders it. The worker also re-queues the show at
   `CreatedAt + linkGraceMinutes`, so a series that never gets a TMDB link still falls back.
   Same for `video.CrossReferences[i].ShokoEpisode == null` (episode not created yet).
   **Seen live (M2 build):** `ReleaseSaved` for a newly imported anime arrived with `IVideo.Series` empty, and
   `IVideo.CrossReferences[].AnidbAnimeID` still named the AniDB entry, so the dirty key was correct.
   **Seen live, same import:** `LinksChanged/AutoLink` arrived about **16 s** after `ReleaseSaved`, and a second
   `LinksChanged/Other` (per-episode matching after the show refresh) at about **27 s**. So a new show is fully
   linked in about half a minute; the 10-minute `linkGraceMinutes` default only matters when AniDB or TMDB is slow,
   and costs nothing otherwise. Without it, AniDB-numbered sidecars would have been written a few seconds after the
   match and rewritten half a minute later.
   **Consequence for the grace clock (M3):** before the series exists there is no `series.CreatedAt` to time the
   grace period from. Time it from the release instead (`IReleaseInfo.CreatedAt`, falling back to
   `IVideo.ImportedAt`). When the grace period ends and the Shoko series or episode still does not exist (AniDB slow
   or banned), the file is `Unresolved` ("metadata not imported yet"), not an AniDB fallback, since there are no
   AniDB titles or numbers to write; `SeriesAdded` re-renders it once they arrive.
   **Also seen:** a batch import matches about one file every 6 s (AniDB UDP), so one show's files arrive over
   minutes and render in several debounced passes; and an unmatched file raises `SearchCompleted` once per file,
   so that log line must be Debug, not Information, from M4 on.

---

## 4. Identity resolution: where each `FileIdentity` field comes from

Namespaces: `Shoko.Abstractions.Metadata` (+ `.Shoko`, `.CrossReferences`, `.Enums`).

```
IVideoFile file
 └ file.Video                                  → IsIgnored, IsVariation, ReleaseInfo (null ⇒ Unresolved)
    └ .CrossReferences[]  (IVideoCrossReference, in file order; PercentageStart/End for split files)
       └ .ShokoEpisode   (IShokoEpisode; null ⇒ metadata not imported yet ⇒ pending)
          ├ .AnidbEpisodeID, .EpisodeNumber, .Type (EpisodeType), .IsHidden, .AirDate,
          │  .PreferredTitle?.Value, .PreferredOverview?.Value
          ├ .GetMetadataEpisodeCrossReferences(MetadataSource.TMDB)   → IMetadataEpisodeCrossReference[]
          │    .ProviderID        tmdb://episode/<id>   (null = deliberately linked to nothing)
          │    .ProviderParentID  tmdb://series/<show id>   ← take the show from here (bible §5 step 6)
          │    .SeasonNumber, .EpisodeNumber             ← default TMDB numbering, stored on the link
          │    .Ordering (order among this episode's links), .MatchRating
          │    .Provider as IEpisode → .PreferredOrdering (IEpisodeOrderingInformation?)
          │         { IsDefault: false } ⇒ use .SeasonNumber / .EpisodeNumber of the place,
          │         plus AirsBeforeSeasonNumber / AirsBeforeEpisodeNumber for specials;
          │         null ⇒ the show's chosen ordering leaves this episode out
          ├ .GetMetadataMovieCrossReferences(MetadataSource.TMDB)     → .ProviderID = tmdb://movie/<id>
          └ .Series (IShokoSeries)
               .AnidbAnimeID, .AnidbAnime.Type (AnimeType.Movie …), .AirDate?.Year, .PreferredTitle
```

Show-level IDs: `metadata.GetSeries(link.ProviderParentID)` (the TMDB `ISeries`), then

```csharp
var tvdb = show.GetCrossSourceIDs(MetadataSource.Parse("tvdb", null)).FirstOrDefault(id => id.EntityType == MetadataEntityType.Series)?.ID;
var imdb = show.GetCrossSourceIDs(MetadataSource.Parse("imdb", null)).FirstOrDefault()?.ID;   // "tt…"
```

The core registers only `shoko`, `user`, `generated`, `anidb`, `tmdb` as named `MetadataSource` statics;
TVDB and IMDb are parsed by value (`"tvdb"`, `"imdb"`), which is how the server's own migration writes them
(`DatabaseFixes.TmdbData.cs`). Cache the two parsed instances once.

**Things that differ from the bible's assumptions**

- **AniDB episode types** are `EpisodeType { Episode=1, Credits=2, Special=3, Trailer=4, Parody=5, Other=6 }`.
- **Season-level links are never stored**; `IMetadataSeasonCrossReference` is derived from the episode
  links. So "does this AniDB entry map to exactly one TMDB season" (bible §5, `season.nfo`) is computed from
  the episode links of the files in the folder, which is what the bible's layout planner does anyway.
- **Preferred ordering lives on the TMDB show**, not on the Shoko series: `showSeries.PreferredOrdering`
  and, per episode, `tmdbEpisode.PreferredOrdering`. ShokoRelay reads it exactly this way
  (`PlexMapping.GetOrderingCoords`). `PreferredOrderingChanged.SeriesID` is the TMDB show.
- **There is no "primary series" flag** for a crossover file (bible §10). `IVideo.CrossReferences` is
  ordered, and ShokoRelay uses its own override table. **Decided:** primary = the series of the first
  cross reference (`IVideo.CrossReferences[0].ShokoSeries`); log the others.
- **Hidden episodes** are `IEpisode.IsHidden` on the Shoko episode (users can also hide TMDB episodes;
  `EpisodeHiddenChanged` covers both).
- **Dirty keys should be AniDB anime IDs, not TMDB show IDs.** Every event carries an AniDB anime ID (or a
  Shoko series), while the TMDB show is often unknown at event time (see section 3, timing point 2). The
  worker expands an anime ID to its TMDB show(s) via the episode links, then pulls in every sibling AniDB
  entry of that show (`show.ShokoSeries` ∪ `show.MetadataEpisodeCrossReferences[].ShokoSeries`) so the
  whole show renders together. The render unit stays "one TMDB show" as the
  bible says; only the queue key changes.

---

## 5. Bulk actions

Two contracts exist; both are discovered automatically and built per run (constructor injection works).

| | `IScheduledAction` [`Shoko.Abstractions.ScheduledActions`] | `IExecutableAction` [`Shoko.Abstractions.Actions`] |
|---|---|---|
| Run signature | `Execute(IProgress<decimal>, CancellationToken)` | `Execute(CancellationToken)` |
| Progress in UI | yes | no |
| Admin can schedule | yes (`DefaultTriggers`, empty = manual only) | no |
| Confirmation | `RequiresConfirmation`, `ConfirmationMessage` | same, plus `Permission` (`Admin`, …) |

**Use `IScheduledAction`** for *Rebuild all*, *Audit* and *Purge all*, as the release exporter does: it
gets progress reporting, and the config page can expose them as buttons through a
`[CustomAction]` method calling `IScheduledActionService.InvokeAsync(action.ID)`. Set
`Category => ActionCategory.PluginInferred` and implement `Validate` to refuse while another bulk run is
active.

---

## 6. Open items handed to later milestones

| Item | Milestone | Why not now |
|---|---|---|
| Does the generated settings page render `List<int>` (managed-folder IDs) and enums as pickers? | M2 | needs a running server |
| Confirm event ordering on a live import (release → relocation → series → links) and tune `debounceSeconds` / grace period | M2 (log-only handlers) | needs a running server |

**Decided by the owner (2026-12-02):** crossover files use the first cross reference's series; an
episode the preferred ordering leaves out (`PreferredOrdering == null`) uses default TMDB numbering with an
Info log; `linkGraceMinutes` is added (default 10). All three are written into the design bible.

---

## 7. Images (v2 milestone A0, checked against `Shoko.Abstractions` 6.0.0)

Answers to the *(verify)* items in section 3 of [the artwork bible](artwork-design-bible.md). Every member
named here is compiled in `spike/ApiSpike/ApiSurface.cs`.

| Need | What 6.0 has |
|---|---|
| Image type enum | `Metadata.Enums.ImageEntityType`: `None`, `Primary`, `Backdrop`, `Logo`, `Banner`, `Disc` (the bible's `ImageType`) |
| Entities with images | `IWithImages` on `ISeries`, `ISeason`, `IEpisode`, `IMovie`, `IShokoSeries`, `IShokoEpisode`, `IAnidbAnime`, `IAnidbEpisode` (and collections, groups, people) |
| Images of one type | `entity.GetImages(new ImageFilteringOptions { ImageType = …, IsAvailable = true, LinkedEntityImages = false })`. **Set `LinkedEntityImages = false`**: the default (`null`) lets Shoko mix in images of linked entries |
| Preferred / default / best | `GetPreferredImageForType(type)` (null when none is set), `GetDefaultImageForType(type, primaryImage)`, `GetBestImageForType(type, primaryImage)`; `IImage.IsPreferred` |
| On disk? | `IImage.IsAvailable`; `IImage.LocalPath` is null when it is not |
| Bytes | `IImage.GetStream()`: local copy only, **null when unavailable**; caller disposes |
| Identity | `IImage.ID` (`Guid`, derived from source + resource ID). `PrimaryID` groups the same picture from several sources (a "linked image list") |
| Format | `IImage.ContentType` (MIME). Sniffing the first bytes stays as the fallback when it is empty |
| Size in bytes | No property. `new FileInfo(image.LocalPath).Length`, or the stream's `Length` |
| Language, rating, size | `LanguageCode` (null = no text in the image), `CountryCode`, `Rating`, `RatingVotes`, `Width`, `Height` (all nullable) |
| TMDB season of a number | `ISeries.Seasons` → `ISeason.SeasonNumber`, `IsSpecial`; also `ISeason.LinkedSeasons` |
| AniDB poster of an entry | `IShokoSeries` (or its `AnidbAnime`) `GetImages(… ImageType = Primary …)` |
| Request a download | `IMetadataRefreshService.DownloadImages(MetadataGuid entryID, bool force, bool immediate, bool prioritize, CancellationToken)` for a series, film or collection (and what is stored under it). Finer: `IImageManager.ScheduleDownloadOfImage(IImage, bool force)` for exactly the chosen image |
| Change events | **Yes.** `IImageManager`: `ImageAdded`, `ImageUpdated`, `ImageDownloaded`, `ImageRemoved` (`ImageEventArgs.Image`), and `ImageCrossReferenceAdded` / `Updated` / `Removed` (`ImageCrossReferenceEventArgs.ImageCrossReference`, whose `EntityID` names the entity and whose `IsPreferred`, `IsEnabled`, `IsAvailable` carry the state). `UpdateReason` also has `ImageAdded` / `ImageUpdated` / `ImageRemoved` for `SeriesUpdated` |

**Consequences for the design**

- The daily *Refresh artwork* fallback (bible sections 3 and 9) is not needed: `ImageDownloaded` covers
  "file appears after Shoko's download", and `ImageCrossReferenceUpdated` covers "user picked another
  preferred image". The event bridge maps `ImageCrossReference.EntityID` to a show key; a manual
  *Refresh artwork* button can stay for peace of mind.
- `ScheduleDownloadOfImage` asks for the one image the selector chose instead of a whole entry's image set,
  so `requestMissingImages` costs one image job, still through Shoko's queue and rate limits.
- Images can be disabled (`IsEnabled = false`, the user hid them in Shoko). The selector skips them.

**Open for the live check (A-T0)**

- **Where does *Set As Preferred* in the Web UI land?** Preferred status lives on a cross-reference of one
  entity. The bible (section 4) now reads preferred images through the Shoko series or episode, whose
  `GetPreferredImageForType` also inherits a preference set on a linked TMDB or AniDB entry, so the choice is
  found either way. The live check confirms it: mark a poster preferred in Shoko and see the dry-run audit
  pick it under all three art sources (when it is a candidate).
- Whether TMDB episode stills really arrive as `Backdrop` on the TMDB episode (the providers README says so).

---

## 8. fanart.tv (v2 milestone F0, from its OpenAPI specification, API version 3.2)

| Item | What the specification says |
|---|---|
| Base URL, version | `https://webservice.fanart.tv`; versions `v3`, `v3.1`, `v3.2` in the path; v3.2 is current and recommended |
| TV show | `GET /v3.2/tv/{id}`. `id` is TheTVDB by default; `source=tmdb` (also `imdb`, `wikidata`) takes another provider's ID. Always pass `source=tmdb` with a TMDB ID, since a TheTVDB show with the same number otherwise wins. Unknown `source` → 400 |
| Movie | `GET /v3.2/movies/{id}`. `id` is TMDB by default; `source` may be `tmdb`, `imdb`, `tmdb_collection`, `wikidata` |
| Keys | Project key (`api_key` query or `api-key` header; 7-day delay for new images). Personal key (`client_key` query or `client-key` header; 2-day delay); it may be sent **alone** or with a project key, takes priority when both are sent, and bypasses project rate limits. VIP membership removes the delay |
| Errors | 401 missing or invalid key; 404 nothing for that ID (v3.1+; v3 answers 200 `{}`); 429 rare, with `Retry-After` seconds and `X-RateLimit-*` headers. Bodies are `{"error": "…"}` |
| TV response | `name`, `thetvdb_id`, `image_count`, and arrays: `hdtvlogo`, `clearlogo`, `tvposter`, `showbackground`, `show4kbackground`, `tvbanner`, `tvthumb`, `clearart`, `hdclearart`, `characterart`, `seasonposter`, `seasonthumb`, `seasonbanner` |
| Movie response | `name`, `tmdb_id`, `imdb_id`, `image_count`, and arrays: `movieposter`, `moviebackground`, `movie4kbackground`, `hdmovielogo`, `movielogo`, `moviebanner`, `moviethumb`, `moviedisc`, `hdmovieclearart` |
| Image object | Required: `id`, `url`, `lang` (ISO 639-1, or `00` for language-neutral), `likes`, `copyright` (`"Unknown"` when not recorded). Optional: `copyright_link`, `season`, `disc`, `disc_type`, `size`; v3.1 adds `added`; v3.2 adds `width`, `height`. **All numbers are strings** |
| Image URLs | `https://assets.fanart.tv/fanart/<kind>/<id>/<type>/<file>`; `/preview/` (200 px) and `/bigpreview/` (400 px) serve thumbnails of the same file. `width`/`height` describe the full-size file |
| Rate limits | "Very rarely applied"; most keys unlimited; token bucket with growing penalties for repeated violations |

Not in the specification: a fixed banner size (1000 × 185 is fanart.tv's usual), and any terms for open-source clients beyond "projects should let users enter a personal key".
