using System;
using System.Collections.Generic;
using System.Linq;
using ShokoScraper.Core.Model;

namespace ShokoScraper.Core.Layout;

/// <summary>How a show's files sit on disk (design bible section 5, "Grouping and folder layout").</summary>
public enum LayoutKind
{
    /// <summary>Layout A: one show folder holds every file of the show, and nothing else.</summary>
    ShowFolder,

    /// <summary>Layout B: no such folder; each folder holding files of the show is its own root.</summary>
    PerFolder,
}

/// <summary>One folder the renderers write into.</summary>
/// <param name="Path">Absolute folder path.</param>
/// <param name="Files">The show's files directly in this folder, sorted by path. Empty for a show root with no files of its own.</param>
/// <param name="IsShowRoot">Show-level files (<c>tvshow.nfo</c>, the IDs in <c>.plexmatch</c>) go here.</param>
/// <param name="IsSeasonFolder">A folder below the show root (Layout A), which may get <c>season.nfo</c>.</param>
/// <param name="IsShared">
///   The folder is the managed-folder root, or holds videos of another show at any depth. Only per-video NFO
///   files are written there: a folder-level <c>.plexmatch</c> or <c>tvshow.nfo</c> would also apply to the
///   other show.
/// </param>
/// <param name="SingleSeason">The season every episode in the folder belongs to, or null when they differ or the folder has none.</param>
/// <param name="CoveredFiles">For a show root, every file its show-level files speak for (the folder and its subfolders); empty otherwise.</param>
/// <param name="IsPerFolder">
///   A Layout B folder: its own root because the show has no single show folder there. Artwork treats it unlike a
///   Layout A root (artwork bible section 6): no show or season art, since Plex merges such folders into one show.
/// </param>
public sealed record FolderPlan(
    string Path,
    IReadOnlyList<FileIdentity> Files,
    bool IsShowRoot,
    bool IsSeasonFolder,
    bool IsShared,
    int? SingleSeason,
    IReadOnlyList<FileIdentity> CoveredFiles,
    bool IsPerFolder = false);

/// <summary>Where one show's sidecars go.</summary>
/// <param name="ShowKey">The show's key.</param>
/// <param name="Show">Show-level data (taken from the show's first file by path).</param>
/// <param name="Layout"><see cref="LayoutKind.PerFolder"/> if any managed folder holding the show needed it.</param>
/// <param name="Folders">Every folder to write into, sorted by path.</param>
/// <param name="Warnings">Things worth a log line or a dashboard counter.</param>
public sealed record ShowPlan(
    string ShowKey,
    ShowRef Show,
    LayoutKind Layout,
    IReadOnlyList<FolderPlan> Folders,
    IReadOnlyList<string> Warnings);

/// <summary>A film's folder: whether the film has it to itself.</summary>
/// <param name="Path">Absolute folder path.</param>
/// <param name="Files">The film's files in this folder (several when there are versions), sorted by path.</param>
/// <param name="IsAlone">No other video and not the managed-folder root, so <c>movie.nfo</c> and <c>.plexmatch</c> may be written.</param>
public sealed record MovieFolderPlan(string Path, IReadOnlyList<FileIdentity> Files, bool IsAlone);

/// <summary>Decides which folder gets which sidecar. Pure; reads nothing from disk.</summary>
public static class LayoutPlanner
{
    /// <summary>Plans the folders for one show's episode files.</summary>
    /// <param name="showKey">The show's key; every file must carry it.</param>
    /// <param name="files">The show's resolved episode files.</param>
    /// <param name="foreignVideoPaths">
    ///   Videos in the same managed folders that resolve to a <b>different</b> show or film. Leave out unmatched,
    ///   pending and ignored videos: they belong to no show, and counting them would flip a clean show folder
    ///   to Layout B until Shoko catches up.
    /// </param>
    /// <param name="rules">Path comparison for the library.</param>
    public static ShowPlan PlanShow(string showKey, IReadOnlyList<FileIdentity> files, IReadOnlyCollection<string> foreignVideoPaths, PathRules rules)
    {
        if (files.Count == 0)
            throw new ArgumentException("A show needs at least one file.", nameof(files));
        foreach (var file in files)
        {
            if (file.Kind != MediaKind.Episode)
                throw new ArgumentException($"'{file.VideoPath}' is {file.Kind}, not an episode.", nameof(files));
            if (file.ShowKey != showKey)
                throw new ArgumentException($"'{file.VideoPath}' belongs to {file.ShowKey}, not {showKey}.", nameof(files));
        }

        var sorted = files.OrderBy(file => file.VideoPath, StringComparer.Ordinal).ToList();
        var folders = new List<FolderPlan>();
        var warnings = new List<string>();
        var layout = LayoutKind.ShowFolder;

        foreach (var byRoot in sorted.GroupBy(file => PathRules.Normalize(file.ManagedFolderRoot), rules.Comparer))
        {
            var managedRoot = byRoot.Key;
            var byFolder = byRoot
                .GroupBy(file => PathRules.FolderOf(file.VideoPath), rules.Comparer)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<FileIdentity>)[.. group], rules.Comparer);

            // A show folder lies strictly below the managed folder and holds no other show's videos at any depth.
            bool IsClean(string folder)
                => rules.IsStrictlyUnder(folder, managedRoot) && !foreignVideoPaths.Any(video => rules.IsStrictlyUnder(video, folder));

            var showRoot = rules.CommonAncestor(byFolder.Keys);
            if (IsClean(showRoot))
            {
                // Climb to the highest clean folder, so a show whose only AniDB entry sits in
                // "Show/Entry/" gets its show files in "Show/", the folder the media servers treat as the series.
                while (PathRules.FolderOf(showRoot) is var parent && IsClean(parent))
                    showRoot = parent;

                IReadOnlyList<FileIdentity> covered = [.. byRoot];
                if (!byFolder.ContainsKey(showRoot))
                    folders.Add(new FolderPlan(showRoot, [], IsShowRoot: true, IsSeasonFolder: false, IsShared: false, SingleSeason: null, covered));

                foreach (var (folder, folderFiles) in byFolder)
                {
                    var isRoot = rules.AreEqual(folder, showRoot);
                    folders.Add(new FolderPlan(folder, folderFiles, isRoot, !isRoot, IsShared: false, SingleSeasonOf(folderFiles), isRoot ? covered : []));
                }

                continue;
            }

            layout = LayoutKind.PerFolder;
            warnings.Add($"{showKey}: no single show folder under '{managedRoot}'; each of its {byFolder.Count} folder(s) is treated as its own show (Layout B).");
            foreach (var (folder, folderFiles) in byFolder)
            {
                var isShared = rules.AreEqual(folder, managedRoot)
                    || foreignVideoPaths.Any(video => rules.IsStrictlyUnder(video, folder));
                if (isShared)
                    warnings.Add($"{showKey}: '{folder}' is shared with other videos or is the managed-folder root; only per-video NFO files are written there.");
                folders.Add(new FolderPlan(folder, folderFiles, IsShowRoot: !isShared, IsSeasonFolder: false, isShared, SingleSeasonOf(folderFiles), isShared ? [] : folderFiles, IsPerFolder: true));
            }
        }

        folders.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return new ShowPlan(showKey, sorted[0].Show, layout, folders, warnings);
    }

    /// <summary>Plans the folders for one film's files (several when there are versions).</summary>
    /// <param name="files">The film's files; every one must be a <see cref="MediaKind.Movie"/> with the same key.</param>
    /// <param name="foreignVideoPaths">Videos of other shows or films, as for <see cref="PlanShow"/>.</param>
    /// <param name="rules">Path comparison for the library.</param>
    public static IReadOnlyList<MovieFolderPlan> PlanMovie(IReadOnlyList<FileIdentity> files, IReadOnlyCollection<string> foreignVideoPaths, PathRules rules)
    {
        if (files.Any(file => file.Kind != MediaKind.Movie))
            throw new ArgumentException("Only movie files can be planned as a movie.", nameof(files));

        return files
            .OrderBy(file => file.VideoPath, StringComparer.Ordinal)
            .GroupBy(file => PathRules.FolderOf(file.VideoPath), rules.Comparer)
            .Select(group =>
            {
                var folder = group.Key;
                var isAlone = !rules.AreEqual(folder, group.First().ManagedFolderRoot)
                    && !foreignVideoPaths.Any(video => rules.IsStrictlyUnder(video, folder));
                return new MovieFolderPlan(folder, [.. group], isAlone);
            })
            .OrderBy(plan => plan.Path, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    ///   The one season the folder's episodes belong to. Specials (season 0) next to a single regular season do not
    ///   count, as in the bible's section 6 example: an AniDB entry folder holds its own specials, and their
    ///   <c>SPxx</c> hints override the folder's season anyway.
    /// </summary>
    private static int? SingleSeasonOf(IReadOnlyList<FileIdentity> files)
    {
        var seasons = files.SelectMany(file => file.Episodes).Select(episode => episode.Season).Distinct().ToList();
        var regular = seasons.Where(season => season != 0).ToList();
        return regular.Count switch
        {
            1 => regular[0],
            0 when seasons.Count == 1 => 0,
            _ => null,
        };
    }
}
