using System.Collections.Generic;
using System.Linq;
using Shoko.Abstractions.Video;
using ShokoScraper.Core.Artwork;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Model;
using ShokoScraper.Core.Sync;

namespace ShokoScraper.Plugin.Sync;

/// <summary>
///   What the settings put in reach of a pass: the managed folders included (<c>IncludeManagedFolders</c>, empty for
///   all) and the paths excluded (<c>ExcludePathGlobs</c>). The sync and the dry-run audit both go through it, so the
///   audit shows what a real pass would do.
/// </summary>
public sealed class SyncScope
{
    private readonly PathRules _rules;

    private SyncScope(IReadOnlyList<string> allRoots, IReadOnlyList<string> includedRoots, PathGlob excluded, PathRules rules)
    {
        _rules = rules;
        AllRoots = allRoots;
        IncludedRoots = includedRoots;
        Excluded = excluded;
        Safety = new SafetyRules(includedRoots, rules);
    }

    /// <summary>Every managed folder Shoko has, normalized.</summary>
    public IReadOnlyList<string> AllRoots { get; }

    /// <summary>The managed folders the settings include, normalized.</summary>
    public IReadOnlyList<string> IncludedRoots { get; }

    /// <summary>Excluded paths.</summary>
    public PathGlob Excluded { get; }

    /// <summary>Where writes may happen at all: the included managed folders.</summary>
    public SafetyRules Safety { get; }

    /// <summary>The scope of the settings over Shoko's managed folders.</summary>
    public static SyncScope From(ShokoScraperConfig config, IEnumerable<IManagedFolder> managedFolders, PathRules rules)
    {
        var all = managedFolders.ToList();
        var included = config.IncludeManagedFolders.Count == 0 ? all : all.Where(folder => config.IncludeManagedFolders.Contains(folder.ID));
        return new SyncScope(
            [.. all.Select(folder => PathRules.Normalize(folder.Path))],
            [.. included.Select(folder => PathRules.Normalize(folder.Path))],
            new PathGlob(config.ExcludePathGlobs, rules),
            rules);
    }

    /// <summary>A show's files the pass renders: those in an included managed folder, and pending ones (which defer the show).</summary>
    public List<FileIdentity> FilesInScope(IEnumerable<FileIdentity> files)
        => [.. files.Where(file => file.Kind == MediaKind.Pending || IncludedRoots.Any(root => _rules.AreEqual(file.ManagedFolderRoot, root)))];

    /// <summary>Rendered files less the excluded paths.</summary>
    public Dictionary<string, byte[]> Desired(IReadOnlyDictionary<string, byte[]> rendered)
        => rendered.Where(pair => !Excluded.Matches(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value, _rules.Comparer);

    /// <summary>
    ///   Whether a path is out of the pass's reach: excluded, or in a managed folder the settings leave out. Files
    ///   under a managed folder Shoko no longer has are in reach, so they can be cleaned up.
    /// </summary>
    public bool IsOutOfReach(string path)
        => Excluded.Matches(path)
            || (AllRoots.Any(root => _rules.IsStrictlyUnder(path, root)) && !IncludedRoots.Any(root => _rules.IsStrictlyUnder(path, root)));

    /// <summary>A text plan without the steps out of reach.</summary>
    public SyncPlan Trim(SyncPlan plan) => plan.Without(action => IsOutOfReach(action.Path));

    /// <summary>Planned artwork less the excluded paths.</summary>
    public ArtworkResult Trim(ArtworkResult artwork)
        => artwork with { Images = [.. artwork.Images.Where(image => !Excluded.Matches(image.Path))] };

    /// <summary>An image plan without the steps out of reach.</summary>
    public ImagePlan Trim(ImagePlan plan) => plan with { Actions = [.. plan.Actions.Where(action => !IsOutOfReach(action.Path))] };
}
