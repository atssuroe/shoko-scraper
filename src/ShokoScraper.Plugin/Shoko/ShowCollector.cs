using System;
using System.Collections.Generic;
using System.Linq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Services;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Model;

namespace ShokoScraper.Plugin.Shoko;

/// <summary>Everything one render needs: the show's files and the other shows' videos around them.</summary>
/// <param name="ShowKey">The render unit.</param>
/// <param name="Files">Every file resolving to the show, plus pending files of its AniDB entries (which defer it).</param>
/// <param name="ForeignVideoPaths">Videos of other shows or films in the same managed folders.</param>
/// <param name="Resolutions">How each file of the show was resolved, with notes, for logging and the audit.</param>
public sealed record ShowSet(string ShowKey, IReadOnlyList<FileIdentity> Files, IReadOnlyList<string> ForeignVideoPaths, IReadOnlyList<Resolution> Resolutions);

/// <summary>What collecting an AniDB entry found.</summary>
/// <param name="Sets">The render units.</param>
/// <param name="Skipped">Files that resolve to nothing to write (unresolved or skipped extras), with their reasons.</param>
public sealed record Collection(IReadOnlyList<ShowSet> Sets, IReadOnlyList<Resolution> Skipped);

/// <summary>
///   Expands a dirty AniDB entry into the full render units it takes part in (design bible section 8, step 3). A TMDB
///   show pulls in every AniDB entry linked to it, so a split cour or a multi-season show always renders whole.
/// </summary>
public sealed class ShowCollector(IMetadataService metadataService, IVideoService videoService, IdentityResolver resolver)
{
    /// <summary>The render units an AniDB entry's files belong to.</summary>
    /// <param name="anidbAnimeId">The AniDB entry.</param>
    /// <param name="options">Resolver settings.</param>
    /// <param name="rules">Path comparison for the library.</param>
    /// <param name="videos">
    ///   The managed folders' videos, shared by the collections of one pass so each folder is read once; a fresh one
    ///   when not given.
    /// </param>
    public Collection CollectForAnime(int anidbAnimeId, ResolverOptions options, PathRules rules, VideoIndex? videos = null)
    {
        videos ??= new VideoIndex(videoService, rules);
        var resolved = new Dictionary<int, List<Resolution>>();
        var pending = new HashSet<int> { anidbAnimeId };
        Resolve(anidbAnimeId);

        // Pull in every AniDB entry sharing a TMDB show with what was found, until nothing new turns up.
        var seenShows = new HashSet<string>(StringComparer.Ordinal);
        bool grew;
        do
        {
            grew = false;
            var showIds = resolved.Values.SelectMany(list => list)
                .Select(resolution => resolution.Identity.Show.TmdbShowId)
                .OfType<int>()
                .Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Where(seenShows.Add)
                .ToList();
            foreach (var showId in showIds)
            {
                foreach (var sibling in SiblingAnime(showId))
                {
                    if (pending.Add(sibling))
                    {
                        Resolve(sibling);
                        grew = true;
                    }
                }
            }
        }
        while (grew);

        var all = resolved.Values.SelectMany(list => list).ToList();
        var claimed = all.Where(resolution => resolution.Identity.Kind is MediaKind.Episode or MediaKind.Movie).ToList();
        var sets = new List<ShowSet>();
        foreach (var group in claimed.GroupBy(resolution => resolution.Identity.ShowKey))
        {
            var animeInShow = group.Select(resolution => resolution.Identity.AnidbEntry.AnimeId).ToHashSet();
            var deferring = all.Where(resolution => resolution.Identity.Kind == MediaKind.Pending && animeInShow.Contains(resolution.Identity.AnidbEntry.AnimeId));
            var members = group.Concat(deferring).ToList();
            var foreign = ForeignVideos(group.Key, members, claimed, rules, videos);
            sets.Add(new ShowSet(group.Key, [.. members.Select(resolution => resolution.Identity)], foreign, members));
        }

        // An entry whose files are all pending still gets a (deferred) set, so the worker knows to come back.
        foreach (var anime in pending)
        {
            var own = resolved.GetValueOrDefault(anime) ?? [];
            if (own.Count > 0 && own.All(resolution => resolution.Identity.Kind is MediaKind.Pending or MediaKind.Unresolved or MediaKind.Extra)
                && own.Any(resolution => resolution.Identity.Kind == MediaKind.Pending))
                sets.Add(new ShowSet("anidb:" + anime.ToString(System.Globalization.CultureInfo.InvariantCulture), [.. own.Select(r => r.Identity)], [], own));
        }

        var skipped = all.Where(resolution => resolution.Identity.Kind is MediaKind.Unresolved or MediaKind.Extra).ToList();
        return new Collection([.. sets.OrderBy(set => set.ShowKey, StringComparer.Ordinal)], skipped);

        void Resolve(int anime)
        {
            if (metadataService.GetShokoSeriesByAnidbID(anime) is not { } series)
            {
                resolved[anime] = [];
                return;
            }

            resolved[anime] = [.. FilesOf(series).Select(file => resolver.Resolve(file, options))];
        }
    }

    /// <summary>Every location of every video linked to a series.</summary>
    public static IEnumerable<IVideoFile> FilesOf(IShokoSeries series)
        => series.Videos.SelectMany(video => video.Files).DistinctBy(file => file.ID).OrderBy(file => file.Path, StringComparer.Ordinal);

    private IEnumerable<int> SiblingAnime(string tmdbShowId)
    {
        if (metadataService.GetSeries(new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Series, tmdbShowId)) is not { } show)
            return [];
        return show.ShokoSeries.Select(series => series.AnidbAnimeID)
            .Concat(show.MetadataSeriesCrossReferences.Select(link => link.AnidbAnimeID))
            .Concat(show.MetadataEpisodeCrossReferences.Select(link => link.AnidbAnimeID))
            .Where(id => id > 0)
            .Distinct();
    }

    /// <summary>
    ///   Videos in the show's managed folders that belong to something else: files of the collected entries resolving
    ///   to another key, and recognized, non-ignored videos of entries not collected at all. Unmatched and pending
    ///   videos do not count (bible section 5).
    /// </summary>
    private static List<string> ForeignVideos(string showKey, List<Resolution> members, List<Resolution> claimed, PathRules rules, VideoIndex videos)
    {
        // Only videos in the top-level folders (under the managed folder) holding the show's files can change its
        // layout: the layout looks for other videos below folders that lie under the managed folder and above the
        // show's files. Narrowing to those keeps a large library from being checked in full for every show.
        var tops = new HashSet<string>(members.Select(resolution => VideoIndex.TopFolder(resolution.Identity.VideoPath, resolution.Identity.ManagedFolderRoot, rules)).OfType<string>(), rules.Comparer);
        var own = new HashSet<string>(members.Select(resolution => resolution.Identity.VideoPath), rules.Comparer);
        var known = new HashSet<string>(claimed.Select(resolution => resolution.Identity.VideoPath), rules.Comparer);
        var foreign = claimed
            .Where(resolution => resolution.Identity.ShowKey != showKey
                && VideoIndex.TopFolder(resolution.Identity.VideoPath, resolution.Identity.ManagedFolderRoot, rules) is { } top && tops.Contains(top))
            .Select(resolution => resolution.Identity.VideoPath)
            .ToList();

        foreach (var root in members.Select(resolution => resolution.Identity.ManagedFolderRoot).Distinct(rules.Comparer))
        {
            var byTop = videos.Recognized(root);
            foreach (var top in tops)
            {
                if (byTop.TryGetValue(top, out var paths))
                    foreign.AddRange(paths.Where(path => !own.Contains(path) && !known.Contains(path)));
            }
        }

        return [.. foreign.Distinct(rules.Comparer).Order(StringComparer.Ordinal)];
    }
}

/// <summary>
///   The recognized, non-ignored videos linked to a series in each managed folder, read once and grouped by top-level
///   folder (the folder directly under the managed folder). One per pass: a batch of shows reads each managed folder
///   once instead of once per show.
/// </summary>
public sealed class VideoIndex(IVideoService videoService, PathRules rules)
{
    private readonly Dictionary<string, IReadOnlyDictionary<string, List<string>>> _roots = new(rules.Comparer);

    /// <summary>How many managed folders were read.</summary>
    public int FoldersRead { get; private set; }

    /// <summary>The managed folder's recognized videos by top-level folder; videos directly in it are left out.</summary>
    public IReadOnlyDictionary<string, List<string>> Recognized(string managedRoot)
    {
        var root = PathRules.Normalize(managedRoot);
        if (_roots.TryGetValue(root, out var cached))
            return cached;

        var byTop = new Dictionary<string, List<string>>(rules.Comparer);
        if (videoService.GetManagedFolderByPath(root) is { } folder)
        {
            FoldersRead++;
            foreach (var file in videoService.GetVideoFilesInManagedFolder(folder, null))
            {
                if (file.Video is not { IsRecognized: true, IsIgnored: false } video || video.Series.Count == 0)
                    continue;
                if (TopFolder(file.Path, root, rules) is not { } top)
                    continue;
                if (!byTop.TryGetValue(top, out var list))
                    byTop[top] = list = [];
                list.Add(file.Path);
            }
        }

        _roots[root] = byTop;
        return byTop;
    }

    /// <summary>
    ///   The folder directly under the managed folder that holds the path, or null for a path in the managed folder
    ///   itself or outside it.
    /// </summary>
    public static string? TopFolder(string path, string managedRoot, PathRules rules)
    {
        var folder = PathRules.FolderOf(path);
        if (!rules.IsStrictlyUnder(folder, managedRoot))
            return null;
        while (PathRules.FolderOf(folder) is { Length: > 0 } parent && !rules.AreEqual(parent, managedRoot) && !rules.AreEqual(parent, folder))
            folder = parent;
        return PathRules.Normalize(folder);
    }
}
