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
    bool PerFolderLayout = false);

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
public sealed record LibrarySnapshot(
    DateTimeOffset At,
    bool FromAudit,
    int Shows,
    int OwnedFiles,
    int Deferred,
    IReadOnlyList<SkippedFile> Skipped,
    IReadOnlyList<string> PerFolderShows,
    IReadOnlyList<string> Conflicts,
    IReadOnlyList<string> Failures);

/// <summary>What a sync pass did.</summary>
/// <param name="Shows">One summary per show.</param>
/// <param name="DeferredAnime">AniDB entries of shows held back by pending files; re-check them later.</param>
/// <param name="Skipped">Files of the collected entries that get nothing written.</param>
public sealed record SyncOutcome(IReadOnlyList<ShowRunSummary> Shows, IReadOnlyList<int> DeferredAnime, IReadOnlyList<SkippedFile> Skipped);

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
    ILogger<SidecarSync> logger)
{
    private const int RecentLimit = 100;
    private readonly SemaphoreSlim _gate = new(1, 1);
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
            return SyncCore(keys, dryRunOverride, token);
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
                if (!config.DryRun)
                    ledgerStore.Save();
                logger.LogWarning("Shoko Scraper: purge {Mode}: {Deleted} file(s) deleted, {Forgotten} already gone, {Conflicts} left in place (marker removed), {Failures} failure(s).",
                    config.DryRun ? "(dry run, nothing deleted)" : "finished", summary.Deleted, summary.Forgotten, summary.Conflicts.Count, summary.Failures.Count);
                return summary;
            }
            finally
            {
                _gate.Release();
            }
        });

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
        var batches = anime.Select(id => "anidb:" + id.ToString(CultureInfo.InvariantCulture)).Concat(showKeys).Chunk(20).ToList();
        var summaries = new Dictionary<string, ShowRunSummary>(StringComparer.Ordinal);
        var skipped = new Dictionary<string, SkippedFile>(StringComparer.Ordinal);
        progress?.Report(0);
        for (var i = 0; i < batches.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var outcome = await SyncAsync(batches[i], dryRun, token).ConfigureAwait(false);
            foreach (var show in outcome.Shows)
                summaries[show.ShowKey] = show;
            foreach (var file in outcome.Skipped)
                skipped[file.Path] = file;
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
            [.. shows.SelectMany(show => show.Failures).Order(StringComparer.Ordinal)]);
        return shows;
    }

    private SyncOutcome SyncCore(IReadOnlyCollection<string> keys, bool? dryRunOverride, CancellationToken token)
    {
        var config = settings.Current;
        var rules = LibraryPaths.Rules;
        var ledger = ledgerStore.Ledger;
        var dryRun = dryRunOverride ?? config.DryRun;
        var resolverOptions = ResolverOptions.From(config);
        var renderOptions = config.ToRenderOptions();
        var allRoots = videoService.GetAllManagedFolders().ToList();
        var includedRoots = (config.IncludeManagedFolders.Count == 0 ? allRoots : allRoots.Where(folder => config.IncludeManagedFolders.Contains(folder.ID)))
            .Select(folder => PathRules.Normalize(folder.Path)).ToList();
        var allRootPaths = allRoots.Select(folder => PathRules.Normalize(folder.Path)).ToList();
        var safety = new SafetyRules(includedRoots, rules);
        var excluded = new PathGlob(config.ExcludePathGlobs, rules);
        var fileMode = ParseFileMode(config.FileMode);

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
                showKeys.UnionWith(ledger.All().Where(entry => rules.IsUnderOrEqual(PathRules.FolderOf(entry.Path), key[7..])).Select(entry => entry.ShowKey));
        }

        foreach (var id in anime.ToList())
            showKeys.UnionWith(ledger.EntriesCovering(id).Select(entry => entry.ShowKey));
        foreach (var showKey in showKeys)
            anime.UnionWith(AnimeOfShow(showKey, ledger));

        // 2. Whole shows.
        var sets = new Dictionary<string, ShowSet>(StringComparer.Ordinal);
        var skipped = new List<SkippedFile>();
        var collected = new HashSet<int>();
        foreach (var id in anime.Order())
        {
            token.ThrowIfCancellationRequested();
            if (!collected.Add(id))
                continue;
            var collection = collector.CollectForAnime(id, resolverOptions, rules);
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
        var changed = false;
        foreach (var showKey in sets.Keys.Union(showKeys).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyDictionary<string, byte[]> desired = new Dictionary<string, byte[]>();
            IEnumerable<int>? showAnime = null;
            var perFolder = false;
            if (sets.TryGetValue(showKey, out var set))
            {
                var files = set.Files.Where(file => file.Kind == MediaKind.Pending || includedRoots.Any(root => rules.AreEqual(file.ManagedFolderRoot, root))).ToList();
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
                desired = render.Files.Where(pair => !excluded.Matches(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value, rules.Comparer);
                showAnime = set.Files.Select(file => file.AnidbEntry.AnimeId).Where(id => id > 0);
            }

            // Leave alone what the settings put out of reach: excluded paths, and folders deselected in the settings.
            // Files under a managed folder Shoko no longer has are ours to clean up.
            var plan = DiffEngine.Diff(showKey, desired, ledger, fileSystem, safety, showAnime)
                .Without(action => excluded.Matches(action.Path)
                    || (allRootPaths.Any(root => rules.IsStrictlyUnder(action.Path, root)) && !includedRoots.Any(root => rules.IsStrictlyUnder(action.Path, root))));
            var result = SyncExecutor.Apply(plan, fileSystem, ledger, new ApplyOptions { DryRun = dryRun, FileMode = fileMode, Clock = clock });
            changed |= !dryRun && (result.Written + result.Deleted + result.Adopted + result.Forgotten > 0 || result.Conflicts.Any(c => c.ReleaseOwnership));

            var summary = new ShowRunSummary(
                clock.GetUtcNow(), showKey, false, dryRun, result.Written, result.Unchanged, result.Deleted, result.Adopted,
                [.. result.Conflicts.Select(conflict => $"{conflict.Path} ({conflict.Reason})")],
                [.. result.Failures.Select(failure => $"{failure.Path}: {failure.Error}")],
                perFolder);
            summaries.Add(summary);
            Log(summary, plan, dryRun);
        }

        if (changed)
            ledgerStore.Save();
        foreach (var summary in summaries)
        {
            _recent.Enqueue(summary);
            while (_recent.Count > RecentLimit)
                _recent.TryDequeue(out _);
        }

        return new SyncOutcome(summaries, [.. deferred.Order()], [.. skipped.DistinctBy(file => file.Path)]);
    }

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
