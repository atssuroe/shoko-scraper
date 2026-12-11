using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Video.Services;
using ShokoScraper.Core.Artwork;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Model;
using ShokoScraper.Core.Render;
using ShokoScraper.Core.Sync;
using ShokoScraper.Plugin.Shoko;

namespace ShokoScraper.Plugin.Sync;

/// <summary>What one show's sync did (or would do, in a dry run).</summary>
public sealed record ShowRunSummary(
    DateTimeOffset At,
    string ShowKey,
    bool Deferred,
    bool DryRun,
    int Written,
    int Unchanged,
    int Deleted,
    int Adopted,
    IReadOnlyList<string> Conflicts,
    IReadOnlyList<string> Failures,
    bool PerFolderLayout = false,
    ArtworkRun? Artwork = null);

/// <summary>What one show's artwork step did (artwork bible, milestone A4).</summary>
/// <param name="Copied">Images copied.</param>
/// <param name="Linked">Hard links made.</param>
/// <param name="Deleted">Owned images deleted.</param>
/// <param name="Unchanged">Images already right.</param>
/// <param name="Kept">Owned images kept while Shoko downloads their replacement (stale).</param>
/// <param name="Deferred">Copies left for a later pass by the byte budget.</param>
/// <param name="BytesCopied">Bytes copied.</param>
/// <param name="Empty">Slots with no usable image in Shoko.</param>
/// <param name="Waiting">Slots whose image Shoko has not downloaded yet.</param>
/// <param name="Requested">Downloads asked of Shoko in this pass.</param>
public sealed record ArtworkRun(int Copied, int Linked, int Deleted, int Unchanged, int Kept, int Deferred, long BytesCopied, int Empty, int Waiting, int Requested);

/// <summary>A file the plugin writes nothing for, and why.</summary>
public sealed record SkippedFile(string Path, string Kind, string Reason);

/// <summary>The state of the whole library after the last full rebuild or audit (the dashboard).</summary>
/// <param name="At">When the pass finished.</param>
/// <param name="FromAudit">An audit (dry run) rather than a rebuild.</param>
/// <param name="Shows">Shows covered.</param>
/// <param name="OwnedFiles">Files the ledger holds after the pass.</param>
/// <param name="Deferred">Shows waiting for Shoko to link them.</param>
/// <param name="Skipped">Files that get nothing written, with the reason.</param>
/// <param name="PerFolderShows">Shows with no show folder (Layout B): one series per folder in Jellyfin.</param>
/// <param name="Conflicts">Files left alone because the plugin does not own them.</param>
/// <param name="Failures">Files that could not be written.</param>
/// <param name="ArtworkEmpty">Artwork slots with no usable image in Shoko.</param>
/// <param name="ArtworkWaiting">Artwork slots waiting for a Shoko download.</param>
public sealed record LibrarySnapshot(
    DateTimeOffset At,
    bool FromAudit,
    int Shows,
    int OwnedFiles,
    int Deferred,
    IReadOnlyList<SkippedFile> Skipped,
    IReadOnlyList<string> PerFolderShows,
    IReadOnlyList<string> Conflicts,
    IReadOnlyList<string> Failures,
    int ArtworkEmpty = 0,
    int ArtworkWaiting = 0);

/// <summary>What a sync pass did.</summary>
/// <param name="Shows">One summary per show.</param>
/// <param name="DeferredAnime">AniDB entries of shows held back by pending files; re-check them later.</param>
/// <param name="Skipped">Files of the collected entries that get nothing written.</param>
/// <param name="Rechecks">Shows to sync again after a delay: copies left by the byte budget, or images Shoko is downloading.</param>
public sealed record SyncOutcome(IReadOnlyList<ShowRunSummary> Shows, IReadOnlyList<int> DeferredAnime, IReadOnlyList<SkippedFile> Skipped, IReadOnlyList<(string Key, TimeSpan After)>? Rechecks = null);

/// <summary>
///   Turns dirty keys into files on disk (design bible section 8, steps 3 to 7): expand to whole shows, resolve,
///   render, diff against the ledger and the disk, apply, save the ledger. One pass at a time, so the worker and the
///   bulk actions never interleave.
///   <para>Keys: <c>anidb:&lt;id&gt;</c> (an AniDB entry), <c>show:&lt;show key&gt;</c> (e.g. <c>show:tmdb:1</c>),
///   <c>folder:&lt;path&gt;</c> (re-check the shows owning files there).</para>
/// </summary>
public sealed class SidecarSync(
    ShowCollector collector,
    IMetadataService metadataService,
    IVideoService videoService,
    ISidecarSettings settings,
    LedgerStore ledgerStore,
    IFileSystem fileSystem,
    TimeProvider clock,
    ILogger<SidecarSync> logger,
    ArtworkResolver artworkResolver,
    IImageSource imageSource,
    IImageManager imageManager)
{
    private const int RecentLimit = 100;

    /// <summary>A show copies again soon after the budget ran out, and later after asking Shoko for images.</summary>
    private static readonly TimeSpan BudgetRecheck = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan DownloadRecheck = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RequestInterval = TimeSpan.FromHours(24);
    private readonly HashSet<string> _linkWarned = new(StringComparer.Ordinal);

    /// <summary>
    ///   Where re-checks from a bulk run go (the worker's queue, set when it starts). A rebuild calls this class
    ///   directly, not through the worker, so without it copies left by the budget would wait for an unrelated change.
    /// </summary>
    public Action<IReadOnlyList<(string Key, TimeSpan After)>>? RecheckSink { get; set; }

    // One rebuild or audit, carried from batch to batch. Only the run's own batches see it: events synced between
    // batches keep their own budget and never spend or drain the run's.
    private sealed class BulkRun(long budgetBytes)
    {
        // One budget for the whole run, not one per batch, so enabling artwork on a large library is spread over the
        // worker's later passes instead of copied in one go (artwork bible, A-T7).
        public long BudgetLeft { get; set; } = budgetBytes;

        // Shows already synced in this run. A show is reached through each of its AniDB entries and again through the
        // ledger; a second pass would find nothing to do, overwrite the first pass's counts and, in an audit, count
        // its planned copies against the budget twice.
        public HashSet<string> Done { get; } = new(StringComparer.Ordinal);

        // AniDB entries already collected in this run. Collecting an entry resolves every file of it and of the
        // entries sharing its TMDB shows, and yields every show those files make, so a later batch has nothing to add:
        // skipping it is the same as one batch over the whole library, without resolving the files again.
        public HashSet<int> Collected { get; } = [];
    }

    /// <summary>Keys synced at a time by a rebuild, an audit and the worker, so events slip in and progress is saved between batches.</summary>
    internal const int BatchSize = 20;

    /// <summary>Managed folders where hard links failed and stills were copied instead.</summary>
    public IReadOnlyCollection<string> LinkFallbackFolders
    {
        get
        {
            lock (_linkWarned)
                return [.. _linkWarned.Order(StringComparer.Ordinal)];
        }
    }
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentQueue<string> _failedRequests = new();
    private readonly ConcurrentQueue<ShowRunSummary> _recent = new();
    private int _bulkRunning;

    /// <summary>The latest show summaries, newest first.</summary>
    public IReadOnlyList<ShowRunSummary> Recent => [.. _recent.Reverse()];

    /// <summary>Whether a rebuild, audit or purge is running.</summary>
    public bool IsBulkRunning => Volatile.Read(ref _bulkRunning) == 1;

    /// <summary>The library after the last full rebuild or audit, if any since Shoko started.</summary>
    public LibrarySnapshot? LastLibrary { get; private set; }

    /// <summary>The report of the last library audit, if any.</summary>
    public (DateTimeOffset At, string Text)? LastLibraryAudit { get; private set; }

    /// <summary>Syncs the shows behind the keys.</summary>
    public async Task<SyncOutcome> SyncAsync(IReadOnlyCollection<string> keys, bool? dryRunOverride = null, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return SyncCore(keys, dryRunOverride, null, token);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///   One worker wake-up, synced in batches like a rebuild: one copy budget for all its batches (not one each, which
    ///   would multiply <c>ArtworkMaxMbPerPass</c> by the number of batches), and each show synced once.
    /// </summary>
    public Burst StartBurst() => new(this, (long)settings.Current.ArtworkMaxMbPerPass * 1024 * 1024);

    /// <summary>A worker wake-up in progress (see <see cref="StartBurst"/>).</summary>
    public sealed class Burst
    {
        private readonly SidecarSync _sync;
        private readonly BulkRun _run;

        internal Burst(SidecarSync sync, long budgetBytes)
        {
            _sync = sync;
            _run = new BulkRun(budgetBytes);
        }

        /// <summary>Syncs one batch of the wake-up's keys.</summary>
        public Task<SyncOutcome> SyncAsync(IReadOnlyCollection<string> keys, CancellationToken token) => _sync.SyncBatchAsync(keys, null, _run, token);
    }

    private async Task<SyncOutcome> SyncBatchAsync(IReadOnlyCollection<string> keys, bool? dryRunOverride, BulkRun run, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return SyncCore(keys, dryRunOverride, run, token);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Re-renders every series Shoko has, a few at a time so events can slip in between.</summary>
    public Task<IReadOnlyList<ShowRunSummary>> RebuildAllAsync(IProgress<decimal>? progress, CancellationToken token)
        => RunBulk(async () =>
        {
            var summaries = await SyncAll(dryRun: null, fromAudit: false, progress, token).ConfigureAwait(false);
            logger.LogInformation("Shoko Scraper: rebuild finished: {Shows} show(s), {Written} written, {Deleted} deleted, {Conflicts} conflict(s), {Failures} failure(s).",
                summaries.Count, summaries.Sum(s => s.Written), summaries.Sum(s => s.Deleted), summaries.Sum(s => s.Conflicts.Count), summaries.Sum(s => s.Failures.Count));
            return summaries;
        });

    /// <summary>A dry run over the whole library; the report lists every show where disk and plan differ.</summary>
    public Task<IReadOnlyList<ShowRunSummary>> AuditAllAsync(IProgress<decimal>? progress, CancellationToken token)
        => RunBulk(async () =>
        {
            var summaries = await SyncAll(dryRun: true, fromAudit: true, progress, token).ConfigureAwait(false);
            var report = new StringBuilder();
            report.Append(CultureInfo.InvariantCulture, $"Shoko Scraper library audit, {clock.GetLocalNow():yyyy-MM-dd HH:mm:ss}. Nothing was written.\n");
            report.Append(CultureInfo.InvariantCulture, $"{summaries.Count} show(s): {summaries.Sum(s => s.Written)} file(s) to write, {summaries.Sum(s => s.Deleted)} to delete, {summaries.Sum(s => s.Unchanged + s.Adopted)} up to date, {summaries.Sum(s => s.Conflicts.Count)} conflict(s), {summaries.Count(s => s.Deferred)} deferred.\n");
            var art = summaries.Select(s => s.Artwork).OfType<ArtworkRun>().ToList();
            if (art.Count > 0)
                report.Append(CultureInfo.InvariantCulture, $"Artwork: {art.Sum(a => a.Copied)} image(s) to copy ({art.Sum(a => a.BytesCopied) / 1048576.0:0.0} MB this pass, {art.Sum(a => a.Deferred)} more in later passes), {art.Sum(a => a.Linked)} hard link(s), {art.Sum(a => a.Deleted)} to delete, {art.Sum(a => a.Unchanged)} up to date; {art.Sum(a => a.Waiting)} slot(s) waiting for Shoko to download, {art.Sum(a => a.Empty)} with no image in Shoko.\n");
            foreach (var show in summaries.Where(s => s.Written + s.Deleted + s.Conflicts.Count + s.Failures.Count > 0 || s.Deferred).OrderBy(s => s.ShowKey, StringComparer.Ordinal))
            {
                report.Append(CultureInfo.InvariantCulture, $"\n{show.ShowKey}: {(show.Deferred ? "deferred (pending files)" : $"{show.Written} to write, {show.Deleted} to delete, {show.Unchanged + show.Adopted} up to date")}\n");
                foreach (var conflict in show.Conflicts)
                    report.Append(CultureInfo.InvariantCulture, $"    conflict: {conflict}\n");
                foreach (var failure in show.Failures)
                    report.Append(CultureInfo.InvariantCulture, $"    failure: {failure}\n");
            }

            if (LastLibrary is { } library)
            {
                if (library.PerFolderShows.Count > 0)
                    report.Append(CultureInfo.InvariantCulture, $"\nNo show folder (Layout B; Jellyfin shows one series per folder): {string.Join(", ", library.PerFolderShows)}\n");
                foreach (var reason in library.Skipped.GroupBy(file => file.Reason).OrderByDescending(group => group.Count()))
                {
                    report.Append(CultureInfo.InvariantCulture, $"\nNot written, {reason.Key} ({reason.Count()}):\n");
                    foreach (var file in reason.OrderBy(file => file.Path, StringComparer.Ordinal))
                        report.Append(CultureInfo.InvariantCulture, $"    {file.Path}\n");
                }
            }

            LastLibraryAudit = (clock.GetUtcNow(), report.ToString());
            logger.LogInformation("Shoko Scraper: library audit finished: {Shows} show(s), {Written} to write, {Deleted} to delete, {Conflicts} conflict(s).",
                summaries.Count, summaries.Sum(s => s.Written), summaries.Sum(s => s.Deleted), summaries.Sum(s => s.Conflicts.Count));
            return summaries;
        });

    /// <summary>Deletes every owned file that still carries the marker and empties the ledger (respects dry run).</summary>
    public Task<SyncSummary> PurgeAllAsync(CancellationToken token)
        => RunBulk(async () =>
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var config = settings.Current;
                var ledger = ledgerStore.Ledger;
                var summary = SyncExecutor.Apply(DiffEngine.PlanPurge(ledger, fileSystem), fileSystem, ledger, new ApplyOptions { DryRun = config.DryRun, Clock = clock });
                var images = PurgeImages(config.DryRun);
                if (!config.DryRun)
                    ledgerStore.Save();
                logger.LogWarning("Shoko Scraper: purge {Mode}: {Deleted} file(s) and {Images} image(s) deleted, {Forgotten} already gone, {Conflicts} left in place (changed by hand), {Failures} failure(s).",
                    config.DryRun ? "(dry run, nothing deleted)" : "finished", summary.Deleted, images.Deleted, summary.Forgotten + images.Forgotten, summary.Conflicts.Count + images.Conflicts.Count, summary.Failures.Count + images.Failures.Count);
                return summary;
            }
            finally
            {
                _gate.Release();
            }
        });

    /// <summary>Deletes every owned image still exactly as written; text files are left (artwork bible section 10).</summary>
    public Task<ImageSyncSummary> PurgeArtworkAsync(CancellationToken token)
        => RunBulk(async () =>
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var dryRun = settings.Current.DryRun;
                var summary = PurgeImages(dryRun);
                if (!dryRun)
                    ledgerStore.Save();
                logger.LogWarning("Shoko Scraper: artwork purge {Mode}: {Deleted} image(s) deleted, {Forgotten} already gone, {Conflicts} left in place (changed by hand), {Failures} failure(s).",
                    dryRun ? "(dry run, nothing deleted)" : "finished", summary.Deleted, summary.Forgotten, summary.Conflicts.Count, summary.Failures.Count);
                return summary;
            }
            finally
            {
                _gate.Release();
            }
        });

    private ImageSyncSummary PurgeImages(bool dryRun)
        => ImageSyncExecutor.Apply(ImageDiff.PlanPurge(ledgerStore.Ledger, fileSystem), fileSystem, ledgerStore.Ledger, imageSource, new ApplyOptions { DryRun = dryRun, Clock = clock });

    private async Task<T> RunBulk<T>(Func<Task<T>> work)
    {
        if (Interlocked.Exchange(ref _bulkRunning, 1) == 1)
            throw new InvalidOperationException("Another rebuild, audit or purge is already running.");
        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _bulkRunning, 0);
        }
    }

    private async Task<IReadOnlyList<ShowRunSummary>> SyncAll(bool? dryRun, bool fromAudit, IProgress<decimal>? progress, CancellationToken token)
    {
        var anime = metadataService.GetAllShokoSeries().Select(series => series.AnidbAnimeID).Distinct().Order().ToList();

        // Shows the ledger knows but Shoko no longer has are cleaned up too.
        var showKeys = ledgerStore.Ledger.All().Select(entry => "show:" + entry.ShowKey).Distinct().ToList();
        var batches = anime.Select(id => "anidb:" + id.ToString(CultureInfo.InvariantCulture)).Concat(showKeys).Chunk(BatchSize).ToList();
        var summaries = new Dictionary<string, ShowRunSummary>(StringComparer.Ordinal);
        var skipped = new Dictionary<string, SkippedFile>(StringComparer.Ordinal);
        progress?.Report(0);
        var run = new BulkRun((long)settings.Current.ArtworkMaxMbPerPass * 1024 * 1024);
        for (var i = 0; i < batches.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var outcome = await SyncBatchAsync(batches[i], dryRun, run, token).ConfigureAwait(false);
            foreach (var show in outcome.Shows)
                summaries[show.ShowKey] = show;
            foreach (var file in outcome.Skipped)
                skipped[file.Path] = file;
            if (outcome.Rechecks is { Count: > 0 } rechecks && !(dryRun ?? settings.Current.DryRun))
                RecheckSink?.Invoke(rechecks);
            progress?.Report(100m * (i + 1) / batches.Count);
        }

        var shows = summaries.Values.ToList();
        LastLibrary = new LibrarySnapshot(
            clock.GetUtcNow(),
            fromAudit,
            shows.Count,
            ledgerStore.Ledger.Count,
            shows.Count(show => show.Deferred),
            [.. skipped.Values.OrderBy(file => file.Path, StringComparer.Ordinal)],
            [.. shows.Where(show => show.PerFolderLayout).Select(show => show.ShowKey).Order(StringComparer.Ordinal)],
            [.. shows.SelectMany(show => show.Conflicts).Order(StringComparer.Ordinal)],
            [.. shows.SelectMany(show => show.Failures).Order(StringComparer.Ordinal)],
            shows.Sum(show => show.Artwork?.Empty ?? 0),
            shows.Sum(show => show.Artwork?.Waiting ?? 0));
        return shows;
    }

    private SyncOutcome SyncCore(IReadOnlyCollection<string> keys, bool? dryRunOverride, BulkRun? run, CancellationToken token)
    {
        var config = settings.Current;
        var rules = LibraryPaths.Rules;
        var ledger = ledgerStore.Ledger;
        var dryRun = dryRunOverride ?? config.DryRun;
        var resolverOptions = ResolverOptions.From(config);
        var renderOptions = config.ToRenderOptions();
        var scope = SyncScope.From(config, videoService.GetAllManagedFolders(), rules);
        var fileMode = ParseFileMode(config.FileMode);
        var budgetLeft = run?.BudgetLeft ?? (long)config.ArtworkMaxMbPerPass * 1024 * 1024;
        var rechecks = new List<(string Key, TimeSpan After)>();

        // 1. Keys to AniDB entries and show keys, including every show an entry was written into before.
        var anime = new HashSet<int>();
        var showKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (key.StartsWith("anidb:", StringComparison.Ordinal) && int.TryParse(key.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                anime.Add(id);
            else if (key.StartsWith("show:", StringComparison.Ordinal))
                showKeys.Add(key[5..]);
            else if (key.StartsWith("folder:", StringComparison.Ordinal))
                showKeys.UnionWith(ledger.All().Where(entry => IsAffectedBy(PathRules.FolderOf(entry.Path), key[7..], scope.AllRoots, rules)).Select(entry => entry.ShowKey));
        }

        foreach (var id in anime.ToList())
            showKeys.UnionWith(ledger.EntriesCovering(id).Select(entry => entry.ShowKey));
        if (run is not null)
            showKeys.ExceptWith(run.Done);
        foreach (var showKey in showKeys)
            anime.UnionWith(AnimeOfShow(showKey, ledger));

        // 2. Whole shows.
        var sets = new Dictionary<string, ShowSet>(StringComparer.Ordinal);
        var skipped = new List<SkippedFile>();
        var collected = run?.Collected ?? [];
        // Read once per batch, not once per run: a video added while a long rebuild runs is seen by the next batch.
        var videos = new VideoIndex(videoService, rules);
        foreach (var id in anime.Order())
        {
            token.ThrowIfCancellationRequested();
            if (!collected.Add(id))
                continue;
            var collection = collector.CollectForAnime(id, resolverOptions, rules, videos);
            skipped.AddRange(collection.Skipped.Select(resolution => new SkippedFile(resolution.Identity.VideoPath, resolution.Identity.Kind.ToString(), resolution.Identity.SkipReason ?? "")));
            foreach (var set in collection.Sets)
            {
                sets.TryAdd(set.ShowKey, set);
                collected.UnionWith(set.Files.Select(file => file.AnidbEntry.AnimeId));
            }
        }

        // 3. Render, diff, apply, per show. A show nothing resolves to any more gets an empty plan, which deletes its files.
        var summaries = new List<ShowRunSummary>();
        var deferred = new HashSet<int>();
        // Download requests Shoko failed to schedule since the last pass may be asked again now.
        var changed = false;
        while (_failedRequests.TryDequeue(out var failedImage))
            changed |= ledger.ForgetImageRequest(failedImage);
        // Saved even when a show throws or the pass is cancelled: the files earlier shows wrote are on disk, and a
        // ledger that forgot them would take them for someone else's after a restart.
        try
        {
            foreach (var showKey in sets.Keys.Union(showKeys).Order(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (run is not null && !run.Done.Add(showKey))
                    continue;
                IReadOnlyDictionary<string, byte[]> desired = new Dictionary<string, byte[]>();
                IEnumerable<int>? showAnime = null;
                IReadOnlyList<FileIdentity>? showFiles = null;
                var perFolder = false;
                if (sets.TryGetValue(showKey, out var set))
                {
                    var files = scope.FilesInScope(set.Files);
                    var render = ShowRenderer.Render(showKey, files, set.ForeignVideoPaths, renderOptions, rules);
                    foreach (var warning in render.Warnings)
                        logger.LogDebug("Shoko Scraper: {Warning}", warning);
                    if (render.IsDeferred)
                    {
                        deferred.UnionWith(set.Files.Select(file => file.AnidbEntry.AnimeId).Where(id => id > 0));
                        summaries.Add(new ShowRunSummary(clock.GetUtcNow(), showKey, true, dryRun, 0, 0, 0, 0, [], []));
                        logger.LogDebug("Shoko Scraper: {ShowKey} is waiting for pending files; nothing written or deleted.", showKey);
                        continue;
                    }

                    perFolder = render.IsPerFolderLayout;
                    desired = scope.Desired(render.Files);
                    showAnime = set.Files.Select(file => file.AnidbEntry.AnimeId).Where(id => id > 0);
                    showFiles = files;
                }

                // Leave alone what the settings put out of reach: excluded paths, and folders deselected in the settings.
                // Files under a managed folder Shoko no longer has are ours to clean up.
                var plan = scope.Trim(DiffEngine.Diff(showKey, desired, ledger, fileSystem, scope.Safety, showAnime));
                var result = SyncExecutor.Apply(plan, fileSystem, ledger, new ApplyOptions { DryRun = dryRun, FileMode = fileMode, Clock = clock });
                changed |= !dryRun && (result.Written + result.Deleted + result.Adopted + result.Forgotten > 0 || result.Conflicts.Any(c => c.ReleaseOwnership));

                // Artwork after the text files, so a server reacting to an NFO finds the art already there for the next
                // show. Off: owned images stay until Purge artwork (artwork bible section 10). A failure here never stops
                // the sidecars.
                var conflicts = result.Conflicts.Select(conflict => $"{conflict.Path} ({conflict.Reason})").ToList();
                var failures = result.Failures.Select(failure => $"{failure.Path}: {failure.Error}").ToList();
                ArtworkRun? artwork = null;
                if (config.ArtworkEnabled)
                {
                    try
                    {
                        var outcome = SyncArtwork(showKey, showFiles, set?.ForeignVideoPaths ?? [], showAnime, config, scope, dryRun, fileMode, ref budgetLeft, rechecks);
                        artwork = outcome.Run;
                        conflicts.AddRange(outcome.Summary.Conflicts.Select(conflict => $"{conflict.Path} ({conflict.Reason})"));
                        failures.AddRange(outcome.Summary.Failures.Select(failure => $"{failure.Path}: {failure.Error}"));
                        changed |= !dryRun && (outcome.Summary.Copied + outcome.Summary.Linked + outcome.Summary.Deleted + outcome.Summary.Adopted + outcome.Summary.Forgotten + artwork.Requested > 0
                            || outcome.Summary.Conflicts.Any(c => c.ReleaseOwnership));
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        logger.LogWarning(exception, "Shoko Scraper: artwork for {ShowKey} failed; its sidecars were still written. Retrying on the next change.", showKey);
                        failures.Add($"artwork: {exception.Message}");
                    }
                }

                var summary = new ShowRunSummary(
                    clock.GetUtcNow(), showKey, false, dryRun, result.Written + (artwork?.Copied ?? 0) + (artwork?.Linked ?? 0), result.Unchanged + (artwork?.Unchanged ?? 0), result.Deleted + (artwork?.Deleted ?? 0), result.Adopted,
                    conflicts, failures, perFolder, artwork);
                summaries.Add(summary);
                Log(summary, plan, dryRun);
            }

        }
        finally
        {
            if (run is not null)
                run.BudgetLeft = budgetLeft;
            if (changed)
                ledgerStore.Save();
        }
        foreach (var summary in summaries)
        {
            _recent.Enqueue(summary);
            while (_recent.Count > RecentLimit)
                _recent.TryDequeue(out _);
        }

        return new SyncOutcome(summaries, [.. deferred.Order()], [.. skipped.DistinctBy(file => file.Path)], [.. rechecks.DistinctBy(recheck => recheck.Key)]);
    }

    // Asks Shoko to download an image. A request Shoko refuses at once is not counted; one that fails later is logged
    // and handed to the next pass, which forgets it so the image is asked for again instead of after a day.
    private bool ScheduleDownload(global::Shoko.Abstractions.Metadata.Image.IImage image, string imageId)
    {
        Task scheduled;
        try
        {
            scheduled = imageManager.ScheduleDownloadOfImage(image, false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Shoko Scraper: Shoko could not schedule the download of image {ImageId}; asking again on the next pass.", imageId);
            return false;
        }

        scheduled.ContinueWith(
            task =>
            {
                logger.LogWarning(task.Exception, "Shoko Scraper: Shoko could not schedule the download of image {ImageId}; asking again on the next pass.", imageId);
                _failedRequests.Enqueue(imageId);
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return true;
    }

    /// <summary>
    ///   Whether a change of videos in a folder can change what a show with files in another folder needs: files in the
    ///   folder or below it, and show files in a folder above it, which a video arriving below may make a shared folder
    ///   (or leaving, a clean one again). Folders above stop below the managed-folder root: a change in a subfolder says
    ///   nothing about the per-video files of videos sitting in the root itself.
    /// </summary>
    internal static bool IsAffectedBy(string fileFolder, string changedFolder, IReadOnlyList<string> managedRoots, PathRules rules)
        => rules.IsUnderOrEqual(fileFolder, changedFolder)
            || (rules.IsStrictlyUnder(changedFolder, fileFolder) && managedRoots.Any(root => rules.IsStrictlyUnder(fileFolder, root)));

    // One show's artwork: resolve candidates, plan, diff by image identity and size, apply, ask Shoko for missing images.
    private (ArtworkRun Run, ImageSyncSummary Summary) SyncArtwork(
        string showKey,
        IReadOnlyList<FileIdentity>? files,
        IReadOnlyList<string> foreign,
        IEnumerable<int>? showAnime,
        ShokoScraperConfig config,
        SyncScope scope,
        bool dryRun,
        UnixFileMode? fileMode,
        ref long budgetLeft,
        List<(string Key, TimeSpan After)> rechecks)
    {
        var rules = scope.Safety.Rules;
        var options = config.ToArtworkOptions();
        ArtworkResult planned;
        if (files is null)
        {
            // Nothing resolves to the show any more: its owned images go, like its text files.
            planned = new ArtworkResult(showKey, [], [], []);
        }
        else
        {
            var candidates = artworkResolver.Resolve(files, options, config.RespectPreferredOrdering);
            planned = ArtworkPlanner.Plan(showKey, files, foreign, candidates, options, rules, config.NumberingMode, config.PlexmatchFollowsAbsolute);
            if (planned.IsDeferred)
                return (new ArtworkRun(0, 0, 0, 0, 0, 0, 0, 0, 0, 0), EmptySummary(dryRun));
            planned = scope.Trim(planned);
        }

        var plan = scope.Trim(ImageDiff.Diff(planned, ledgerStore.Ledger, fileSystem, scope.Safety, imageSource, Math.Max(0, budgetLeft), showAnime));
        var summary = ImageSyncExecutor.Apply(plan, fileSystem, ledgerStore.Ledger, imageSource, new ApplyOptions { DryRun = dryRun, FileMode = fileMode, Clock = clock });
        budgetLeft -= dryRun ? plan.PlannedBytes : summary.BytesCopied;
        if (plan.HasMore)
            rechecks.Add(("show:" + showKey, BudgetRecheck));

        // Images to fetch: a slot waiting on a download, or a preferred image not downloaded yet. Once a day each.
        var requested = 0;
        var missing = planned.Slots.Select(slot => slot.Choice.Missing).OfType<ImageInfo>().DistinctBy(image => image.ImageId).ToList();
        if (missing.Count > 0)
        {
            rechecks.Add(("show:" + showKey, DownloadRecheck));
            if (config.RequestMissingImages && !dryRun)
            {
                foreach (var image in missing)
                {
                    if (!ledgerStore.Ledger.TryRecordImageRequest(image.ImageId, clock.GetUtcNow(), RequestInterval)
                        || !Guid.TryParse(image.ImageId, out var id) || imageManager.GetImageByID(id, false) is not { } shokoImage)
                        continue;
                    if (!ScheduleDownload(shokoImage, image.ImageId))
                    {
                        ledgerStore.Ledger.ForgetImageRequest(image.ImageId);
                        continue;
                    }

                    requested++;
                }

                if (requested > 0)
                    logger.LogInformation("Shoko Scraper: {ShowKey}: asked Shoko to download {Count} image(s) the artwork needs.", showKey, requested);
            }
        }

        // Hard links failing in a managed folder (SMB, some FUSE mounts): copied instead; said once per folder.
        foreach (var path in summary.LinkFallbacks)
        {
            var root = scope.AllRoots.FirstOrDefault(candidate => rules.IsStrictlyUnder(path, candidate)) ?? PathRules.FolderOf(path);
            bool first;
            lock (_linkWarned)
                first = _linkWarned.Add(root);
            if (first)
                logger.LogWarning("Shoko Scraper: hard links do not work in '{Folder}'; episode stills there are copied instead (more disk space, nothing else changes).", root);
        }

        if (summary.Copied + summary.Linked + summary.Deleted + summary.Conflicts.Count + summary.Failures.Count > 0)
            logger.LogInformation("Shoko Scraper: {ShowKey}: artwork {Verb} {Copied} copied ({Megabytes:0.0} MB), {Linked} linked, {Deleted} deleted, {Kept} kept while Shoko downloads, {Deferred} left for later, {Conflicts} conflict(s), {Failures} failure(s).",
                showKey, dryRun ? "would be" : "", summary.Copied, summary.BytesCopied / 1048576.0, summary.Linked, summary.Deleted, summary.Kept, summary.Deferred, summary.Conflicts.Count, summary.Failures.Count);

        var run = new ArtworkRun(
            summary.Copied, summary.Linked, summary.Deleted, summary.Unchanged, summary.Kept, summary.Deferred, summary.BytesCopied,
            planned.Slots.Count(slot => slot.Choice.State == SlotState.Empty),
            planned.Slots.Count(slot => slot.Choice.State == SlotState.NotLocal),
            requested);
        return (run, summary);
    }

    private static ImageSyncSummary EmptySummary(bool dryRun) => new(0, 0, [], 0, 0, 0, 0, 0, 0, 0, [], [], dryRun);

    /// <summary>The AniDB entries behind a show key: what the ledger recorded, and what Shoko links to it now.</summary>
    private IEnumerable<int> AnimeOfShow(string showKey, Ledger ledger)
    {
        var ids = new HashSet<int>(ledger.EntriesFor(showKey).SelectMany(entry => entry.AnidbAnimeIds ?? []));
        var separator = showKey.IndexOf(':', StringComparison.Ordinal);
        if (separator < 0)
            return ids;
        var kind = showKey[..separator];
        var id = showKey[(separator + 1)..];
        switch (kind)
        {
            case "anidb" or "anidb-movie" when int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var anidbId):
                ids.Add(anidbId);
                break;
            case "tmdb" when metadataService.GetSeries(new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Series, id)) is { } show:
                ids.UnionWith(show.ShokoSeries.Select(series => series.AnidbAnimeID));
                ids.UnionWith(show.MetadataSeriesCrossReferences.Select(link => link.AnidbAnimeID));
                ids.UnionWith(show.MetadataEpisodeCrossReferences.Select(link => link.AnidbAnimeID));
                break;
            case "tmdb-movie" when metadataService.GetMovie(new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Movie, id)) is { } movie:
                ids.UnionWith(movie.ShokoSeries.Select(series => series.AnidbAnimeID));
                break;
        }

        ids.Remove(0);
        return ids;
    }

    private void Log(ShowRunSummary summary, SyncPlan plan, bool dryRun)
    {
        var verb = dryRun ? "would write" : "wrote";
        if (summary.Written + summary.Deleted + summary.Conflicts.Count + summary.Failures.Count == 0)
        {
            logger.LogDebug("Shoko Scraper: {ShowKey} up to date ({Unchanged} file(s)).", summary.ShowKey, summary.Unchanged + summary.Adopted);
            return;
        }

        logger.LogInformation(
            "Shoko Scraper: {ShowKey}: {Verb} {Written}, {DeleteVerb} {Deleted}, {Unchanged} unchanged, {Conflicts} conflict(s), {Failures} failure(s).",
            summary.ShowKey, verb, summary.Written, dryRun ? "would delete" : "deleted", summary.Deleted, summary.Unchanged + summary.Adopted, summary.Conflicts.Count, summary.Failures.Count);
        foreach (var action in plan.Actions.Where(action => action.Kind is SyncActionKind.Write or SyncActionKind.Delete))
            logger.Log(dryRun ? LogLevel.Information : LogLevel.Debug, "Shoko Scraper: {Verb} {Path}", action.Kind == SyncActionKind.Write ? verb : dryRun ? "would delete" : "deleted", action.Path);
        foreach (var conflict in summary.Conflicts)
            logger.LogWarning("Shoko Scraper: left alone {Conflict}", conflict);
        foreach (var failure in summary.Failures)
            logger.LogWarning("Shoko Scraper: could not write {Failure}; will retry on the next change to this show.", failure);
    }

    private UnixFileMode? ParseFileMode(string text)
    {
        try
        {
            return ApplyOptions.ParseFileMode(text);
        }
        catch (FormatException exception)
        {
            logger.LogWarning("Shoko Scraper: {Message} File mode ignored.", exception.Message);
            return null;
        }
    }
}
