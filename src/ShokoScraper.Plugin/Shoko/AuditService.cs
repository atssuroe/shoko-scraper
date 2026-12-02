using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Video.Services;
using ShokoScraper.Core.Model;
using ShokoScraper.Core.Render;
using ShokoScraper.Core.Sync;

namespace ShokoScraper.Plugin.Shoko;

/// <summary>A finished dry-run audit.</summary>
/// <param name="Title">The series audited.</param>
/// <param name="AnidbAnimeId">Its AniDB ID.</param>
/// <param name="Report">The full report text.</param>
/// <param name="ReportPath">Where the report was saved.</param>
/// <param name="ShowCount">Render units covered.</param>
/// <param name="FileCount">Files covered.</param>
public sealed record AuditResult(string Title, int AnidbAnimeId, string Report, string ReportPath, int ShowCount, int FileCount);

/// <summary>
///   The dry-run audit (milestone M3): what the plugin would write for one series and its whole TMDB show, compared
///   with what is on disk, without writing anything.
/// </summary>
public sealed class AuditService(
    ShowCollector collector,
    IVideoService videoService,
    ConfigurationProvider<ShokoScraperConfig> configurationProvider,
    PluginPaths<ShokoScraperPlugin> paths,
    TimeProvider clock,
    ShokoScraper.Plugin.Sync.LedgerStore ledgerStore,
    ILogger<AuditService> logger)
{
    /// <summary>Audits one series and saves the report under the plugin's cache folder.</summary>
    public AuditResult Audit(IShokoSeries series, CancellationToken token = default)
    {
        var config = configurationProvider.Load();
        var rules = LibraryPaths.Rules;
        var collection = collector.CollectForAnime(series.AnidbAnimeID, ResolverOptions.From(config), rules);
        var sets = collection.Sets;
        var fileSystem = new PhysicalFileSystem();
        var safety = new SafetyRules([.. videoService.GetAllManagedFolders().Select(folder => folder.Path)], rules);

        var report = new StringBuilder();
        var title = IdentityResolver.ChooseTitle(series, config.PreferredTitleLanguage);
        report.Append(CultureInfo.InvariantCulture, $"Shoko Scraper dry-run audit: {title} (AniDB {series.AnidbAnimeID})\n");
        report.Append(CultureInfo.InvariantCulture, $"Generated {clock.GetLocalNow():yyyy-MM-dd HH:mm:ss}. Nothing was written.\n");
        if (sets.Count == 0)
            report.Append("\nNo file of this series resolves to anything that would be written.\n");
        if (collection.Skipped.Count > 0)
        {
            report.Append(CultureInfo.InvariantCulture, $"\n==== Not written ({collection.Skipped.Count} file(s))\n\n");
            foreach (var skipped in collection.Skipped.OrderBy(r => r.Identity.VideoPath, StringComparer.Ordinal))
                report.Append(CultureInfo.InvariantCulture, $"[{skipped.Identity.Kind}] {skipped.Identity.SkipReason}\n    {skipped.Identity.VideoPath}\n");
        }

        foreach (var set in sets)
        {
            token.ThrowIfCancellationRequested();
            report.Append(CultureInfo.InvariantCulture, $"\n==== {set.ShowKey} ({set.Files.Count} file(s), {set.ForeignVideoPaths.Count} other video(s) nearby)\n\n");
            foreach (var resolution in set.Resolutions
                .OrderBy(r => r.Identity.Episodes.Count == 0 ? (int.MaxValue, 0) : r.Identity.Episodes.Min(e => (e.Season == 0 ? int.MaxValue - 1 : e.Season, e.Episode)))
                .ThenBy(r => r.Identity.VideoPath, StringComparer.Ordinal))
            {
                report.Append(CultureInfo.InvariantCulture, $"{Describe(resolution.Identity)}\n    {resolution.Identity.VideoPath}\n");
                foreach (var note in resolution.Notes)
                    report.Append(CultureInfo.InvariantCulture, $"    note: {note}\n");
            }

            var render = ShowRenderer.Render(set.ShowKey, set.Files, set.ForeignVideoPaths, config.ToRenderOptions(), rules);
            foreach (var warning in render.Warnings)
                report.Append(CultureInfo.InvariantCulture, $"warning: {warning}\n");
            if (render.IsDeferred)
            {
                report.Append("\nDeferred: nothing would be written or deleted until the pending files resolve.\n");
                continue;
            }

            // The diff only reads the ledger; nothing is applied.
            var plan = DiffEngine.Diff(set.ShowKey, render.Files, ledgerStore.Ledger, fileSystem, safety);
            report.Append(CultureInfo.InvariantCulture, $"\nPlan: {plan.Count(SyncActionKind.Write)} to write, {plan.Count(SyncActionKind.Unchanged) + plan.Count(SyncActionKind.Adopt)} already up to date, {plan.Count(SyncActionKind.Conflict)} conflict(s)\n");
            foreach (var action in plan.Actions)
            {
                report.Append(CultureInfo.InvariantCulture, $"\n--- {action.Kind}: {action.Path}{(action.Reason is null ? "" : " (" + action.Reason + ")")}\n");
                if (render.Files.TryGetValue(action.Path, out var bytes))
                    report.Append(Encoding.UTF8.GetString(bytes));
            }
        }

        var file = paths.GetCacheFile(Path.Combine("audit", $"{series.AnidbAnimeID}-{clock.GetLocalNow():yyyyMMdd-HHmmss}.txt"));
        var text = report.ToString();
        File.WriteAllText(file, text, new UTF8Encoding(false));
        var fileCount = sets.Sum(set => set.Files.Count);
        logger.LogInformation(
            "Shoko Scraper: dry-run audit of {Title} (AniDB {AnidbID}) covers {Shows} show(s) and {Files} file(s); full report: {Report}",
            title, series.AnidbAnimeID, sets.Count, fileCount, file);
        return new AuditResult(title, series.AnidbAnimeID, text, file, sets.Count, fileCount);
    }

    private static string Describe(FileIdentity identity)
    {
        var episodes = identity.Episodes.Count == 0 ? "" : " " + string.Join(" ", EpisodeNumbering.Tokens(identity.Episodes));
        return identity.Kind switch
        {
            MediaKind.Episode => $"[{identity.Source}]{episodes} — {identity.Show.Title} ({identity.Show.Year?.ToString(CultureInfo.InvariantCulture) ?? "?"}) from AniDB {identity.AnidbEntry.AnimeId}",
            MediaKind.Movie => $"[{identity.Source}] movie {identity.TmdbMovieId?.ToString(CultureInfo.InvariantCulture) ?? "(AniDB only)"} — {identity.Show.Title}",
            _ => $"[{identity.Kind}] {identity.SkipReason}",
        };
    }
}
