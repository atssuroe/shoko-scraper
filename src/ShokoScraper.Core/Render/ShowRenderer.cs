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

        var perFolder = false;
        var episodes = files.Where(file => file.Kind == MediaKind.Episode && file.Episodes.Count > 0).ToList();
        if (episodes.Count > 0)
        {
            var plan = LayoutPlanner.PlanShow(showKey, episodes, foreignVideoPaths, rules);
            perFolder = plan.Layout == LayoutKind.PerFolder;
            warnings.AddRange(plan.Warnings);
            if (options.WritePlexmatch)
                Add(desired, PlexmatchRenderer.RenderShow(plan), warnings);
            if (options.WriteNfo)
                Add(desired, NfoRenderer.RenderShow(plan, options), warnings);
        }

        var movies = files.Where(file => file.Kind == MediaKind.Movie).ToList();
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
