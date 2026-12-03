using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Model;
using ShokoScraper.Core.Render;

namespace ShokoScraper.Core.Artwork;

/// <summary>
///   Decides which image files one show or film should have, and where (artwork bible sections 5 and 6). Reuses
///   v1's <see cref="LayoutPlanner"/> unchanged and makes no layout decision of its own: show and season art go
///   exactly where v1 writes <c>tvshow.nfo</c> in a Layout A show root, the Plex season alias where v1 writes
///   <c>season.nfo</c> for a single season, and stills beside the videos. Pure and deterministic; reads nothing.
/// </summary>
public static class ArtworkPlanner
{
    /// <summary>Plans one show's artwork.</summary>
    /// <param name="showKey">The show's key.</param>
    /// <param name="files">Every file currently resolving to the show, of any kind (as for v1's renderer).</param>
    /// <param name="foreignVideoPaths">Videos of other shows or films in the same managed folders.</param>
    /// <param name="artwork">The candidate images.</param>
    /// <param name="options">The artwork settings.</param>
    /// <param name="rules">Path comparison for the library.</param>
    /// <param name="numbering">
    ///   The numbering the NFO files use (numbering-modes design, section 5). Jellyfin's and Kodi's art follows the
    ///   NFO layout; Plex's season names follow what <c>.plexmatch</c> tells Plex.
    /// </param>
    /// <param name="plexmatchFollowsAbsolute">In absolute numbering, whether <c>.plexmatch</c> follows it.</param>
    public static ArtworkResult Plan(string showKey, IReadOnlyList<FileIdentity> files, IReadOnlyCollection<string> foreignVideoPaths, ShowArtwork artwork, ArtworkOptions options, PathRules rules, NumberingMode numbering = NumberingMode.Tmdb, bool plexmatchFollowsAbsolute = true)
    {
        var builder = new Builder(showKey, artwork, options, rules);

        // A pending file defers the whole show, exactly as for the text files: nothing is planned or deleted.
        if (files.FirstOrDefault(file => file.Kind == MediaKind.Pending) is { } pending)
            return builder.Deferred(pending);
        if (!options.Enabled || options.Targets == ArtworkTargets.None)
            return builder.Result();

        var numbered = Numbering.Apply(files, numbering).Files;
        var episodes = numbered.Where(file => file.Kind == MediaKind.Episode && file.Episodes.Count > 0).ToList();
        var tmdbEpisodes = files.Where(file => file.Kind == MediaKind.Episode && file.Episodes.Count > 0).ToList();
        switch (numbering)
        {
            case NumberingMode.Tmdb when episodes.Count > 0:
                builder.AddShow(LayoutPlanner.PlanShow(showKey, episodes, foreignVideoPaths, rules), artwork, plexSeasonAliases: true);
                break;

            case NumberingMode.Absolute when episodes.Count > 0:
            {
                // Season 1 is the whole run, so its poster is the show's. Plex sees absolute only through .plexmatch.
                var seasons = new Dictionary<int, IReadOnlyList<ImageInfo>>(artwork.SeasonPosters) { [1] = artwork.For(ArtSlot.ShowPoster) };
                builder.AddShow(LayoutPlanner.PlanShow(showKey, episodes, foreignVideoPaths, rules), artwork with { SeasonPosters = seasons }, plexSeasonAliases: plexmatchFollowsAbsolute);
                if (!plexmatchFollowsAbsolute && tmdbEpisodes.Count > 0)
                    builder.AddPlexSeasonAliases(LayoutPlanner.PlanShow(showKey, tmdbEpisodes, foreignVideoPaths, rules), artwork);
                break;
            }

            case NumberingMode.Anidb when episodes.Count > 0:
            {
                // Each entry is a show: its picture is its poster and its one season's; backdrop, logo and banner stay
                // the TMDB show's. Plex keeps TMDB seasons, so its season names come from the TMDB layout.
                foreach (var entry in episodes.GroupBy(file => file.ShowKey).OrderBy(group => group.Key, StringComparer.Ordinal))
                {
                    var anime = entry.First().AnidbEntry.AnimeId;
                    var posters = artwork.EntryPosters is { } all && all.TryGetValue(anime, out var found) ? found : [];
                    var slots = new Dictionary<ArtSlot, IReadOnlyList<ImageInfo>>(artwork.Slots) { [ArtSlot.ShowPoster] = posters };
                    var seasons = new Dictionary<int, IReadOnlyList<ImageInfo>> { [1] = posters };
                    if (artwork.SeasonPosters.TryGetValue(0, out var specials))
                        seasons[0] = specials;
                    var siblings = episodes.Where(file => file.ShowKey != entry.Key).Select(file => file.VideoPath);
                    var plan = LayoutPlanner.PlanShow(entry.Key, [.. entry], [.. foreignVideoPaths, .. siblings], rules);
                    builder.AddShow(plan, artwork with { Slots = slots, SeasonPosters = seasons }, plexSeasonAliases: false, subjectPrefix: entry.Key + " ");
                }

                if (tmdbEpisodes.Count > 0)
                    builder.AddPlexSeasonAliases(LayoutPlanner.PlanShow(showKey, tmdbEpisodes, foreignVideoPaths, rules), artwork);
                break;
            }
        }

        var movies = files.Where(file => file.Kind == MediaKind.Movie).ToList();
        if (movies.Count > 0)
            foreach (var folder in LayoutPlanner.PlanMovie(movies, foreignVideoPaths, rules))
                builder.AddMovie(folder);

        return builder.Result();
    }

    /// <summary>The file name of a show or movie slot, without extension.</summary>
    public static string BaseName(ArtSlot slot) => slot switch
    {
        ArtSlot.ShowPoster or ArtSlot.MoviePoster => "poster",
        ArtSlot.ShowBackdrop or ArtSlot.MovieBackdrop => "fanart",
        ArtSlot.ShowLogo or ArtSlot.MovieLogo => "clearlogo",
        ArtSlot.ShowBanner => "banner",
        _ => throw new ArgumentOutOfRangeException(nameof(slot), slot, "Season and episode names depend on the season or video."),
    };

    /// <summary>The show-root name of a season's poster: <c>season01-poster</c>, <c>season-specials-poster</c>.</summary>
    public static string SeasonPosterName(int season)
        => season == 0 ? "season-specials-poster" : "season" + season.ToString("00", CultureInfo.InvariantCulture) + "-poster";

    /// <summary>Plex's name for a season's poster in that season's own folder: <c>Season01</c>.</summary>
    public static string PlexSeasonName(int season) => "Season" + season.ToString("00", CultureInfo.InvariantCulture);

    /// <summary>The extension an image is written with.</summary>
    public static string Extension(ImageInfo image) => image.Format switch
    {
        ImageFormat.Jpeg => ".jpg",
        ImageFormat.Png => ".png",
        _ => throw new ArgumentException($"Image {image.ImageId} is not JPEG or PNG and is never written.", nameof(image)),
    };

    private sealed class Builder(string showKey, ShowArtwork initial, ArtworkOptions options, PathRules rules)
    {
        private ShowArtwork artwork = initial;

        private static readonly ArtSlot[] ShowSlots = [ArtSlot.ShowPoster, ArtSlot.ShowBackdrop, ArtSlot.ShowLogo, ArtSlot.ShowBanner];
        private static readonly ArtSlot[] MovieSlots = [ArtSlot.MoviePoster, ArtSlot.MovieBackdrop, ArtSlot.MovieLogo];

        private readonly Dictionary<string, DesiredImage> _images = new(rules.Comparer);
        private readonly List<SlotReport> _reports = [];
        private readonly List<string> _warnings = [];
        private readonly List<string> _keepStems = [];
        private readonly Dictionary<ArtSlot, SlotChoice> _showChoices = [];
        private readonly Dictionary<int, SlotChoice> _seasonChoices = [];
        private bool _deferred;

        private bool PlexAliases => options.Targets.HasFlag(ArtworkTargets.Plex) && options.PlexAgent == PlexAgent.Series;

        private bool ThumbAlias => options.Targets.HasFlag(ArtworkTargets.Jellyfin) || options.Targets.HasFlag(ArtworkTargets.Kodi);

        public ArtworkResult Deferred(FileIdentity pending)
        {
            _deferred = true;
            _warnings.Add($"{showKey}: artwork deferred, '{pending.VideoPath}' is pending.");
            return Result();
        }

        public ArtworkResult Result()
            => new(showKey, [.. _images.Values.OrderBy(image => image.Path, StringComparer.Ordinal)], _reports, _warnings)
            {
                IsDeferred = _deferred,
                KeepStems = [.. _keepStems.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            };

        // Switches to another show's candidates (an AniDB entry, or the TMDB show again); choices are made afresh.
        private void Use(ShowArtwork next)
        {
            artwork = next;
            _showChoices.Clear();
            _seasonChoices.Clear();
        }

        public void AddShow(ShowPlan plan, ShowArtwork art, bool plexSeasonAliases, string subjectPrefix = "")
        {
            Use(art);
            if (plan.Layout == LayoutKind.PerFolder)
                _warnings.Add($"{plan.ShowKey}: Layout B, so no show or season art; episode stills only.");

            foreach (var folder in plan.Folders)
            {
                // Layout A show root: show art and every season's poster, by number (Kodi reads season art only here).
                if (folder.IsShowRoot && !folder.IsPerFolder && !folder.IsShared)
                {
                    foreach (var slot in ShowSlots.Where(options.Slots.Contains))
                        Place(slot, subjectPrefix + "show", ShowChoice(slot), image => [Path.Combine(folder.Path, BaseName(slot) + Extension(image))]);

                    if (options.Slots.Contains(ArtSlot.SeasonPoster))
                        foreach (var season in folder.CoveredFiles.SelectMany(file => file.Episodes).Select(episode => episode.Season).Distinct().Order())
                            Place(ArtSlot.SeasonPoster, subjectPrefix + SeasonSubject(season), SeasonChoice(season), image => [Path.Combine(folder.Path, SeasonPosterName(season) + Extension(image))]);
                }

                // Plex's alias in an entry folder that is exactly one regular season, never a poster.jpg there.
                if (plexSeasonAliases)
                    AddPlexSeasonAlias(folder);

                // Stills beside every episode file, in any folder: they name only their own video.
                if (options.Slots.Contains(ArtSlot.EpisodeThumb))
                    foreach (var file in folder.Files)
                        AddThumb(file);
            }
        }

        /// <summary>Plex's season names from the layout Plex sees through .plexmatch, when the NFO layout differs.</summary>
        public void AddPlexSeasonAliases(ShowPlan plan, ShowArtwork art)
        {
            Use(art);
            foreach (var folder in plan.Folders)
                AddPlexSeasonAlias(folder);
        }

        private void AddPlexSeasonAlias(FolderPlan folder)
        {
            if (folder.IsSeasonFolder && folder.SingleSeason is > 0 and var single && PlexAliases && options.Slots.Contains(ArtSlot.SeasonPoster))
                Place(ArtSlot.SeasonPoster, SeasonSubject(single) + " (Plex)", SeasonChoice(single), image => [Path.Combine(folder.Path, PlexSeasonName(single) + Extension(image))]);
        }

        public void AddMovie(MovieFolderPlan folder)
        {
            var slots = MovieSlots.Where(options.Slots.Contains).ToList();
            if (slots.Count == 0)
                return;
            if (!folder.IsAlone)
            {
                _warnings.Add($"{showKey}: '{folder.Path}' holds other videos, so no film art is written there.");
                return;
            }

            foreach (var slot in slots)
                Place(slot, "movie", ShowChoice(slot), image => [Path.Combine(folder.Path, BaseName(slot) + Extension(image))]);
        }

        private void AddThumb(FileIdentity file)
        {
            var episode = file.Episodes[0];   // a multi-episode file takes its first episode's still
            var candidates = artwork.EpisodeThumbs.TryGetValue(episode.AnidbEpisodeId, out var list) ? list : [];
            var choice = ArtworkSelector.Choose(ArtSlot.EpisodeThumb, candidates, options, artwork.OriginalLanguage);
            var stem = Path.ChangeExtension(file.VideoPath, null);
            Place(ArtSlot.EpisodeThumb, file.VideoPath, choice, image =>
            {
                var names = new List<string>();
                if (ThumbAlias)
                    names.Add(stem + "-thumb" + Extension(image));
                if (PlexAliases)
                    names.Add(stem + Extension(image));
                return names;
            });
        }

        private SlotChoice ShowChoice(ArtSlot slot)
        {
            if (!_showChoices.TryGetValue(slot, out var choice))
                _showChoices[slot] = choice = ArtworkSelector.Choose(slot, artwork.For(slot), options, artwork.OriginalLanguage);
            return choice;
        }

        private SlotChoice SeasonChoice(int season)
        {
            if (!_seasonChoices.TryGetValue(season, out var choice))
            {
                var candidates = artwork.SeasonPosters.TryGetValue(season, out var list) ? list : [];
                _seasonChoices[season] = choice = ArtworkSelector.Choose(ArtSlot.SeasonPoster, candidates, options, artwork.OriginalLanguage);
            }

            return choice;
        }

        private static string SeasonSubject(int season) => season == 0 ? "specials" : "season " + season.ToString(CultureInfo.InvariantCulture);

        // Records the decision, and the files when an image was chosen. The second file of a slot links to the first.
        private void Place(ArtSlot slot, string subject, SlotChoice choice, Func<ImageInfo, IReadOnlyList<string>> paths)
        {
            if (choice.State != SlotState.Chosen || choice.Image is not { } image)
            {
                // Waiting on a download: whatever the plugin already wrote for this slot stays.
                if (choice.State == SlotState.NotLocal && choice.Missing is { } missing)
                    _keepStems.AddRange(paths(missing).Select(path => Path.ChangeExtension(path, null)));
                _reports.Add(new SlotReport(slot, subject, choice, []));
                return;
            }

            var written = new List<string>();
            string? first = null;
            foreach (var path in paths(image))
            {
                var linkTo = first is not null && options.DedupeWithHardlinks ? first : null;
                if (_images.TryGetValue(path, out var existing))
                {
                    // Two videos sharing a base name (a.mkv, a.mp4) share their still's path: the first by path wins.
                    if (existing.ImageId != image.ImageId)
                        _warnings.Add($"'{path}' would hold two different images; kept the first.");
                    continue;
                }

                _images[path] = new DesiredImage(path, image.ImageId, image.Size, linkTo, slot);
                written.Add(path);
                first ??= path;
            }

            _reports.Add(new SlotReport(slot, subject, choice, written));
        }
    }
}
