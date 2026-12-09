using System;
using System.Collections.Generic;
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
using ShokoScraper.Core.Artwork;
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
    ArtworkResolver artworkResolver,
    IImageSource imageSource,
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
        // The settings' folders and exclusions, as a real pass applies them.
        var scope = ShokoScraper.Plugin.Sync.SyncScope.From(config, videoService.GetAllManagedFolders(), rules);

        var report = new StringBuilder();
        var title = IdentityResolver.ChooseTitle(series, config.PreferredTitleLanguage);
        report.Append(CultureInfo.InvariantCulture, $"Shoko Scraper dry-run audit: {title} (AniDB {series.AnidbAnimeID})\n");
        report.Append(CultureInfo.InvariantCulture, $"Generated {clock.GetLocalNow():yyyy-MM-dd HH:mm:ss}. Nothing was written.\n");
        report.Append(CultureInfo.InvariantCulture, $"Episode numbering: {config.Numbering}{(config.Numbering == NumberingChoice.Absolute && !config.PlexmatchFollowsAbsolute ? " (.plexmatch keeps TMDB seasons)" : config.Numbering == NumberingChoice.Anidb ? " (NFO files; .plexmatch keeps TMDB seasons)" : "")}.\n");
        foreach (var advice in config.NumberingAdvice())
            report.Append(CultureInfo.InvariantCulture, $"  {advice}\n");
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
                if (OtherNumberings(resolution.Identity) is { } other)
                    report.Append(CultureInfo.InvariantCulture, $"    {other}\n");
                foreach (var note in resolution.Notes)
                    report.Append(CultureInfo.InvariantCulture, $"    note: {note}\n");
            }

            var files = scope.FilesInScope(set.Files);
            if (files.Count < set.Files.Count)
                report.Append(CultureInfo.InvariantCulture, $"note: {set.Files.Count - files.Count} file(s) are in managed folders the settings leave out; nothing is written for them.\n");
            var render = ShowRenderer.Render(set.ShowKey, files, set.ForeignVideoPaths, config.ToRenderOptions(), rules);
            foreach (var warning in render.Warnings)
                report.Append(CultureInfo.InvariantCulture, $"warning: {warning}\n");
            if (render.IsDeferred)
            {
                report.Append("\nDeferred: nothing would be written or deleted until the pending files resolve.\n");
                continue;
            }

            // The diff only reads the ledger; nothing is applied.
            var plan = scope.Trim(DiffEngine.Diff(set.ShowKey, scope.Desired(render.Files), ledgerStore.Ledger, fileSystem, scope.Safety));
            report.Append(CultureInfo.InvariantCulture, $"\nPlan: {plan.Count(SyncActionKind.Write)} to write, {plan.Count(SyncActionKind.Unchanged) + plan.Count(SyncActionKind.Adopt)} already up to date, {plan.Count(SyncActionKind.Conflict)} conflict(s)\n");
            foreach (var action in plan.Actions)
            {
                report.Append(CultureInfo.InvariantCulture, $"\n--- {action.Kind}: {action.Path}{(action.Reason is null ? "" : " (" + action.Reason + ")")}\n");
                if (render.Files.TryGetValue(action.Path, out var bytes))
                    report.Append(Encoding.UTF8.GetString(bytes));
            }

            AppendArtwork(report, set, files, config, fileSystem, scope);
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

    // The artwork the show would get (milestone A3): every slot's choice and why, then what a pass would do on disk.
    private void AppendArtwork(StringBuilder report, ShowSet set, IReadOnlyList<FileIdentity> files, ShokoScraperConfig config, IFileSystem fileSystem, ShokoScraper.Plugin.Sync.SyncScope scope)
    {
        var options = config.ToArtworkOptions() with { Enabled = true };
        var targets = options.Targets == ArtworkTargets.None ? "none" : options.Targets.ToString();
        report.Append(CultureInfo.InvariantCulture, $"\n==== Artwork for {set.ShowKey} (source: {options.Source}{(options.Source == ArtworkSourceMode.Shoko || options.SourceFallback ? "" : ", no fallback")}; for: {targets}; Plex agent: {options.PlexAgent})\n");
        if (!config.ArtworkEnabled)
            report.Append("Artwork is off in the settings: this is what turning it on would do.\n");

        var artwork = artworkResolver.Resolve(files, options, config.RespectPreferredOrdering);
        var result = ArtworkPlanner.Plan(set.ShowKey, files, set.ForeignVideoPaths, artwork, options, LibraryPaths.Rules, config.NumberingMode, config.PlexmatchFollowsAbsolute);
        if (result.IsDeferred)
        {
            report.Append("Deferred, as above.\n");
            return;
        }

        report.Append('\n');
        foreach (var slot in result.Slots)
        {
            var choice = slot.Choice;
            var subject = SubjectOf(slot.Slot, slot.Subject);
            report.Append(CultureInfo.InvariantCulture, $"{Label(slot.Slot)}, {subject}: ");
            report.Append(choice.State switch
            {
                SlotState.Chosen => $"{Describe(choice.Image!)} - {choice.Reason}",
                SlotState.NotLocal => $"waiting for Shoko to download {(choice.Missing is { } missing ? Describe(missing) : "it")} - {choice.Reason}",
                _ => $"nothing - {choice.Reason}",
            });
            report.Append('\n');
            foreach (var path in slot.Paths)
                report.Append(CultureInfo.InvariantCulture, $"    {path}\n");
        }

        foreach (var warning in result.Warnings)
            report.Append(CultureInfo.InvariantCulture, $"warning: {warning}\n");

        // Reads lengths (and, only to prove a foreign file identical, bytes); applies nothing.
        var budget = (long)config.ArtworkMaxMbPerPass * 1024 * 1024;
        var plan = scope.Trim(ImageDiff.Diff(scope.Trim(result), ledgerStore.Ledger, fileSystem, scope.Safety, imageSource, budget));
        report.Append(CultureInfo.InvariantCulture, $"\nArtwork plan: {plan.Count(ImageActionKind.Copy)} to copy ({plan.PlannedBytes / 1024.0 / 1024.0:0.0} MB), {plan.Count(ImageActionKind.Link)} hard link(s), {plan.Count(ImageActionKind.Unchanged) + plan.Count(ImageActionKind.Adopt)} already up to date, {plan.Count(ImageActionKind.Delete)} to delete, {plan.Count(ImageActionKind.Keep)} kept while Shoko downloads, {plan.Count(ImageActionKind.Deferred)} left for later passes, {plan.Count(ImageActionKind.Conflict)} conflict(s)\n");
        foreach (var action in plan.Actions.Where(action => action.Kind is not ImageActionKind.Unchanged))
            report.Append(CultureInfo.InvariantCulture, $"  {action.Kind}: {action.Path}{(action.LinkTo is null ? "" : " -> " + Path.GetFileName(action.LinkTo))}{(action.Reason is null ? "" : " (" + action.Reason + ")")}\n");
    }

    /// <summary>What a slot is for, as the report names it: an episode still's video by file name (any OS), else the subject.</summary>
    internal static string SubjectOf(ArtSlot slot, string subject)
        => slot == ArtSlot.EpisodeThumb ? subject[(subject.LastIndexOfAny(['/', '\\']) + 1)..] : subject;

    private static string Label(ArtSlot slot) => slot switch
    {
        ArtSlot.ShowPoster or ArtSlot.MoviePoster => "poster",
        ArtSlot.ShowBackdrop or ArtSlot.MovieBackdrop => "backdrop",
        ArtSlot.ShowLogo or ArtSlot.MovieLogo => "logo",
        ArtSlot.ShowBanner => "banner",
        ArtSlot.SeasonPoster => "season poster",
        _ => "still",
    };

    private static string Describe(ImageInfo image)
    {
        var parts = new List<string> { image.Source switch { ArtSource.Tmdb => "TMDB", ArtSource.Anidb => "AniDB", ArtSource.Fanart => "fanart.tv", _ => "other" } };
        if (image.Width is { } width && image.Height is { } height)
            parts.Add($"{width}x{height}");
        parts.Add(image.Language is { } language ? "text: " + language : "no text");
        if (image.Size is { } size)
            parts.Add($"{size / 1024.0:0} KB");
        parts.Add("image " + image.ImageId);
        return string.Join(", ", parts);
    }

    /// <summary>How the file would be numbered in the other numbering modes (numbering-modes design, milestone N2).</summary>
    internal static string? OtherNumberings(FileIdentity identity)
    {
        if (identity.Kind != MediaKind.Episode || identity.Source != IdentitySource.Tmdb || identity.Episodes.Count == 0)
            return null;

        string Show(NumberingMode mode)
        {
            var numbered = Numbering.Apply([identity], mode).Files[0];
            return numbered.Kind == MediaKind.Episode
                ? string.Join(" ", EpisodeNumbering.Tokens(numbered.Episodes)) + (mode == NumberingMode.Anidb ? $" of \"{numbered.Show.Title}\"" : "")
                : "not possible: " + numbered.SkipReason;
        }

        return $"absolute: {Show(NumberingMode.Absolute)}; AniDB: {Show(NumberingMode.Anidb)}";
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
