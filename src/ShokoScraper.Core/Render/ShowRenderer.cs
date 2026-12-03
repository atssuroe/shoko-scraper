using System;
using System.Collections.Generic;
using System.Linq;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Model;

namespace ShokoScraper.Core.Render;

/// <summary>The settings that change what gets rendered (subset of the plugin configuration, section 9).</summary>
public sealed record RenderOptions
{
    /// <summary>Emit <c>.plexmatch</c> files.</summary>
    public bool WritePlexmatch { get; init; } = true;

    /// <summary>Emit NFO files.</summary>
    public bool WriteNfo { get; init; } = true;

    /// <summary>How much the NFO files say.</summary>
    public NfoMode NfoMode { get; init; } = NfoMode.Identity;

    /// <summary>Add <c>&lt;lockdata&gt;true&lt;/lockdata&gt;</c>.</summary>
    public bool LockData { get; init; }

    /// <summary>Name seasons after their AniDB entry (<c>namedseason</c>, <c>season.nfo</c> title).</summary>
    public bool SeasonNamesFromAnidb { get; init; } = true;

    /// <summary>How episodes are numbered (numbering-modes design).</summary>
    public NumberingMode Numbering { get; init; } = NumberingMode.Tmdb;

    /// <summary>
    ///   In absolute numbering, whether <c>.plexmatch</c> follows it (Plex set to absolute ordering) or keeps TMDB
    ///   numbering. Settled by server check N-T0b; on until then, as the design proposes.
    /// </summary>
    public bool PlexmatchFollowsAbsolute { get; init; } = true;
}

/// <summary>The files one show should have on disk.</summary>
/// <param name="ShowKey">The show's key.</param>
/// <param name="IsDeferred">
///   The show holds a <see cref="MediaKind.Pending"/> file, so nothing was rendered and the caller must neither
///   write nor delete anything for it.
/// </param>
/// <param name="Files">Desired files by absolute path, with their exact bytes.</param>
/// <param name="Warnings">Things worth a log line.</param>
/// <param name="IsPerFolderLayout">The show's episodes have no show folder (Layout B); Jellyfin then shows one series per folder.</param>
public sealed record RenderResult(string ShowKey, bool IsDeferred, IReadOnlyDictionary<string, byte[]> Files, IReadOnlyList<string> Warnings, bool IsPerFolderLayout = false);

/// <summary>Renders every sidecar of one show (or film): layout, then both renderers. Pure and deterministic.</summary>
public static class ShowRenderer
{
    /// <summary>Renders one show.</summary>
    /// <param name="showKey">The show's key.</param>
    /// <param name="files">Every file currently resolving to the show, of any kind.</param>
    /// <param name="foreignVideoPaths">Videos of other shows or films in the same managed folders (see <see cref="LayoutPlanner.PlanShow"/>).</param>
    /// <param name="options">Render settings.</param>
    /// <param name="rules">Path comparison for the library.</param>
    public static RenderResult Render(string showKey, IReadOnlyList<FileIdentity> files, IReadOnlyCollection<string> foreignVideoPaths, RenderOptions options, PathRules rules)
    {
        var desired = new Dictionary<string, byte[]>(rules.Comparer);
        var warnings = new List<string>();

        if (files.FirstOrDefault(file => file.Kind == MediaKind.Pending) is { } pending)
        {
            warnings.Add($"{showKey}: deferred, '{pending.VideoPath}' is pending ({pending.SkipReason ?? "waiting for links"}).");
            return new RenderResult(showKey, IsDeferred: true, desired, warnings);
        }

        // The numbering mode is applied before anything is planned. .plexmatch keeps TMDB numbering in AniDB mode
        // (Plex has no AniDB agent), and in absolute mode unless Plex cannot follow absolute hints.
        var (numbered, numberingWarnings) = Numbering.Apply(files, options.Numbering);
        warnings.AddRange(numberingWarnings);
        var forPlexmatch = options.Numbering == NumberingMode.Absolute && options.PlexmatchFollowsAbsolute ? numbered : files;

        var perFolder = false;
        var plexEpisodes = Episodes(forPlexmatch);
        var nfoEpisodes = Episodes(numbered);
        ShowPlan? tmdbPlan = null;
        if (plexEpisodes.Count > 0)
        {
            tmdbPlan = LayoutPlanner.PlanShow(showKey, plexEpisodes, foreignVideoPaths, rules);

            // In AniDB numbering, entry folders in the library are the recommended layout, not a show missing its folder.
            var anidb = options.Numbering == NumberingMode.Anidb;
            perFolder = !anidb && tmdbPlan.Layout == LayoutKind.PerFolder;
            warnings.AddRange(anidb ? tmdbPlan.Warnings.Where(warning => !warning.Contains("Layout B", StringComparison.Ordinal)) : tmdbPlan.Warnings);
            if (options.WritePlexmatch)
                Add(desired, PlexmatchRenderer.RenderShow(tmdbPlan), warnings);
        }

        if (options.WriteNfo && nfoEpisodes.Count > 0)
        {
            if (ReferenceEquals(forPlexmatch, numbered) && tmdbPlan is not null)
            {
                Add(desired, NfoRenderer.RenderShow(tmdbPlan, options), warnings);
            }
            else if (options.Numbering == NumberingMode.Anidb)
            {
                // Each AniDB entry is its own show: planned alone, its sibling entries' videos count as another
                // show's, so its show files stop at its own folder.
                foreach (var entry in nfoEpisodes.GroupBy(file => file.ShowKey).OrderBy(group => group.Key, StringComparer.Ordinal))
                {
                    var siblings = nfoEpisodes.Where(file => file.ShowKey != entry.Key).Select(file => file.VideoPath);
                    var plan = LayoutPlanner.PlanShow(entry.Key, [.. entry], [.. foreignVideoPaths, .. siblings], rules);
                    warnings.AddRange(plan.Warnings.Where(warning => !warning.Contains("Layout B", StringComparison.Ordinal)));
                    foreach (var root in plan.Folders.Where(folder => folder.IsShowRoot && !folder.IsShared))
                    {
                        var managedRoot = PathRules.Normalize(root.Files.Concat(root.CoveredFiles).First().ManagedFolderRoot);
                        if (!rules.AreEqual(PathRules.FolderOf(root.Path), managedRoot))
                            warnings.Add($"{entry.Key}: '{root.Path}' is not directly in its library folder; Jellyfin may take its parent folder for the series (server check N-T0c).");
                    }

                    Add(desired, NfoRenderer.RenderShow(plan, options), warnings);
                }
            }
            else
            {
                var plan = LayoutPlanner.PlanShow(showKey, nfoEpisodes, foreignVideoPaths, rules);
                Add(desired, NfoRenderer.RenderShow(plan, options), warnings);
            }
        }

        var movies = numbered.Where(file => file.Kind == MediaKind.Movie).ToList();
        if (movies.Count > 0)
        {
            foreach (var folder in LayoutPlanner.PlanMovie(movies, foreignVideoPaths, rules))
            {
                if (!folder.IsAlone)
                    warnings.Add($"{showKey}: '{folder.Path}' holds other videos; a film needs its own folder for both servers to match it.");
                if (options.WritePlexmatch && PlexmatchRenderer.RenderMovie(folder) is { } plexmatch)
                    Add(desired, [plexmatch], warnings);
                if (options.WriteNfo)
                    Add(desired, NfoRenderer.RenderMovie(folder, options), warnings);
            }
        }

        return new RenderResult(showKey, IsDeferred: false, desired, warnings, perFolder);
    }

    private static List<FileIdentity> Episodes(IReadOnlyList<FileIdentity> files)
        => [.. files.Where(file => file.Kind == MediaKind.Episode && file.Episodes.Count > 0)];

    private static void Add(Dictionary<string, byte[]> desired, IEnumerable<KeyValuePair<string, byte[]>> files, List<string> warnings)
    {
        foreach (var (path, bytes) in files)
        {
            // Two videos sharing a base name (a.mkv and a.mp4) share one NFO path: the first by path wins.
            if (desired.TryGetValue(path, out var existing))
            {
                if (!existing.AsSpan().SequenceEqual(bytes))
                    warnings.Add($"'{path}' would be written twice with different content; kept the first.");
                continue;
            }

            desired[path] = bytes;
        }
    }
}
