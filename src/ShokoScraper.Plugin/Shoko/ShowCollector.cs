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
    public Collection CollectForAnime(int anidbAnimeId, ResolverOptions options, PathRules rules)
    {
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
            var foreign = ForeignVideos(group.Key, members, claimed, rules);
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
    private List<string> ForeignVideos(string showKey, List<Resolution> members, List<Resolution> claimed, PathRules rules)
    {
        var own = new HashSet<string>(members.Select(resolution => resolution.Identity.VideoPath), rules.Comparer);
        var known = new HashSet<string>(claimed.Select(resolution => resolution.Identity.VideoPath), rules.Comparer);
        var foreign = claimed.Where(resolution => resolution.Identity.ShowKey != showKey).Select(resolution => resolution.Identity.VideoPath).ToList();

        var roots = members.Select(resolution => resolution.Identity.ManagedFolderRoot).Distinct(rules.Comparer);
        foreach (var root in roots)
        {
            if (videoService.GetManagedFolderByPath(root) is not { } folder)
                continue;
            foreach (var file in videoService.GetVideoFilesInManagedFolder(folder, null))
            {
                if (own.Contains(file.Path) || known.Contains(file.Path))
                    continue;
                if (file.Video is { IsRecognized: true, IsIgnored: false } video && video.Series.Count > 0)
                    foreign.Add(file.Path);
            }
        }

        return [.. foreign.Distinct(rules.Comparer).Order(StringComparer.Ordinal)];
    }
}
