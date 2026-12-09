using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Anidb;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.CrossReferences;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.Video;
using ShokoScraper.Core.Model;
using ShokoTitleLanguage = Shoko.Abstractions.Metadata.Enums.TitleLanguage;

namespace ShokoScraper.Plugin.Shoko;

/// <summary>The settings that change what the resolver decides.</summary>
/// <param name="AnidbFallback">Write AniDB numbering for series with no TMDB link at all.</param>
/// <param name="RespectPreferredOrdering">Use the TMDB show's preferred ordering (an episode group).</param>
/// <param name="ExtrasMode">What to do with credits, trailers, parodies and other extras.</param>
/// <param name="LinkGrace">How long after a release is saved to wait for Shoko to import and link it.</param>
/// <param name="TitleLanguage">Which title to write.</param>
public sealed record ResolverOptions(
    bool AnidbFallback,
    bool RespectPreferredOrdering,
    ExtrasMode ExtrasMode,
    TimeSpan LinkGrace,
    TitlePreference TitleLanguage)
{
    /// <summary>The defaults of <see cref="ShokoScraperConfig"/>.</summary>
    public static ResolverOptions Default { get; } = From(new ShokoScraperConfig());

    /// <summary>The resolver settings of a configuration.</summary>
    public static ResolverOptions From(ShokoScraperConfig config)
        => new(config.AnidbFallback, config.RespectPreferredOrdering, config.ExtrasMode, TimeSpan.FromMinutes(config.LinkGraceMinutes), config.PreferredTitleLanguage);
}

/// <summary>One file's identity, and anything worth a log line about how it was reached.</summary>
/// <param name="Identity">What the file is.</param>
/// <param name="Notes">Decisions worth logging (crossovers, orderings, skipped episodes).</param>
public sealed record Resolution(FileIdentity Identity, IReadOnlyList<string> Notes);

/// <summary>
///   Turns one video file into a <see cref="FileIdentity"/> using only data Shoko already holds (design bible
///   section 5). It never calls TMDB or AniDB, and it is the only class that reads Shoko's metadata; everything after
///   it takes plain records.
/// </summary>
public sealed class IdentityResolver(IMetadataService metadataService, TimeProvider clock)
{
    private static readonly ShowRef NoShow = new(null, null, null, "", null);

    /// <summary>Resolves one location of a video.</summary>
    public Resolution Resolve(IVideoFile file, ResolverOptions options)
    {
        var context = new Context(file, options, []);
        return new Resolution(ResolveCore(context), context.Notes);
    }

    private FileIdentity ResolveCore(Context context)
    {
        var video = context.File.Video;
        if (video.IsIgnored)
            return context.Unresolved(0, "video is ignored");
        if (video.ReleaseInfo is not { } release)
            return context.Unresolved(0, "no release");

        var crossReferences = video.CrossReferences;
        if (crossReferences.Count == 0)
            return context.Unresolved(0, "release names no AniDB episode");

        // Crossover: the series of the file's first episode link wins (owner decision, 2026-12-02).
        var primaryAnime = crossReferences[0].AnidbAnimeID;
        var others = crossReferences.Select(xref => xref.AnidbAnimeID).Where(id => id != primaryAnime).Distinct().ToList();
        if (others.Count > 0)
            context.Note($"crossover: also linked to AniDB {string.Join(", ", others)}; using AniDB {primaryAnime}, the first link");
        var ownReferences = crossReferences.Where(xref => xref.AnidbAnimeID == primaryAnime).ToList();

        // The grace clock starts when the release was saved: for a new anime the series does not exist yet.
        var inGrace = Age(release.CreatedAt) < context.Options.LinkGrace;
        if (ownReferences.Any(xref => xref.ShokoEpisode is null))
        {
            return inGrace
                ? context.Pending(primaryAnime, "AniDB metadata not imported yet")
                : context.Unresolved(primaryAnime, "AniDB metadata not imported yet");
        }

        var allEpisodes = ownReferences.Select(xref => xref.ShokoEpisode!).DistinctBy(episode => episode.LocalID).ToList();
        var series = allEpisodes[0].Series;
        var entry = new AnidbEntryRef(series.AnidbAnimeID, ChooseTitle(series.AnidbAnime, context.Options.TitleLanguage));
        context.Entry = entry;

        var visible = allEpisodes.Where(episode => !episode.IsHidden).ToList();
        if (visible.Count == 0)
            return context.Unresolved(entry.AnimeId, "every episode in the file is hidden");

        var regular = visible.Where(episode => episode.Type is EpisodeType.Episode or EpisodeType.Special).ToList();
        var extras = visible.Except(regular).ToList();
        if (regular.Count == 0 && context.Options.ExtrasMode == ExtrasMode.Skip)
            return context.Identity(MediaKind.Extra, NoShow, [], skipReason: "extra (credits, trailer, parody or other), skipped by setting");
        if (regular.Count > 0 && extras.Count > 0 && context.Options.ExtrasMode == ExtrasMode.Skip)
            context.Note($"left out {extras.Count} extra episode(s) in the same file");

        var candidates = context.Options.ExtrasMode == ExtrasMode.Specials ? visible : regular;
        var linked = candidates.Select(episode => (Episode: episode, Links: EpisodeLinks(episode))).ToList();

        if (linked.Any(pair => pair.Links.Count > 0))
        {
            var identity = FromTmdbEpisodes(context, series, linked, inGrace);
            return identity.Kind == MediaKind.Episode ? identity with { Anidb = AnidbViewOf(context, series, linked) } : identity;
        }

        var movieLink = candidates
            .SelectMany(episode => episode.GetMetadataMovieCrossReferences(MetadataSource.TMDB))
            .Where(link => link.ProviderID is not null)
            .OrderBy(link => link.Ordering)
            .FirstOrDefault();
        if (movieLink is not null)
            return FromTmdbMovie(context, series, movieLink);

        // No TMDB link for this file.
        var autoLinking = !series.IsAutoLinkingDisabled(MetadataSource.TMDB);
        if (autoLinking && inGrace)
            return context.Pending(entry.AnimeId, "waiting for TMDB auto-linking");
        if (HasAnyTmdbLink(series.AnidbAnimeID))
        {
            // Never AniDB numbering inside a TMDB show: AniDB part 2 episode 1 is not TMDB S01E01.
            return context.Unresolved(entry.AnimeId, "episode has no TMDB link, though its series has; link it in Shoko");
        }

        return context.Options.AnidbFallback
            ? FromAnidb(context, series, candidates)
            : context.Unresolved(entry.AnimeId, "no TMDB link");
    }

    private FileIdentity FromTmdbEpisodes(Context context, IShokoSeries series, List<(IShokoEpisode Episode, List<IMetadataEpisodeCrossReference> Links)> linked, bool inGrace)
    {
        var unlinked = linked.Where(pair => pair.Links.Count == 0).Select(pair => pair.Episode).ToList();
        if (unlinked.Count > 0)
        {
            if (inGrace && !series.IsAutoLinkingDisabled(MetadataSource.TMDB))
                return context.Pending(series.AnidbAnimeID, "some episodes in the file are not linked to TMDB yet");
            context.Note($"AniDB episode(s) {string.Join(", ", unlinked.Select(episode => episode.AnidbEpisodeID))} have no TMDB link; written without them");
        }

        var episodes = new List<EpisodeRef>();
        var shows = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (episode, links) in linked)
        {
            foreach (var link in links)
            {
                if (Number(context, episode, link) is not { } reference)
                    continue;
                episodes.Add(reference);
                shows.Add(link.ProviderParentID!.ID);
            }
        }

        if (episodes.Count == 0)
            return context.Unresolved(series.AnidbAnimeID, "TMDB links carry no season or episode number");
        if (shows.Count > 1)
            return context.Unresolved(series.AnidbAnimeID, $"episodes in the file belong to different TMDB shows ({string.Join(", ", shows.Order(StringComparer.Ordinal))})");

        var ordered = episodes
            .DistinctBy(episode => (episode.Season, episode.Episode))
            .OrderBy(episode => episode.Season)
            .ThenBy(episode => episode.Episode)
            .ToList();
        return context.Identity(MediaKind.Episode, TmdbShow(context, series, shows.Single()), ordered);
    }

    /// <summary>The TMDB season and episode for one link, honouring the preferred ordering when asked to.</summary>
    private EpisodeRef? Number(Context context, IShokoEpisode episode, IMetadataEpisodeCrossReference link)
    {
        var tmdbEpisode = link.Provider as IEpisode;
        int? season = link.SeasonNumber ?? tmdbEpisode?.SeasonNumber;
        int? number = link.EpisodeNumber ?? tmdbEpisode?.EpisodeNumber;
        var place = tmdbEpisode?.Orderings.FirstOrDefault(ordering => ordering.IsDefault);

        if (context.Options.RespectPreferredOrdering && tmdbEpisode is not null)
        {
            var preferred = tmdbEpisode.PreferredOrdering;
            if (preferred is null)
            {
                // Owner decision (2026-12-02): fall back to the default TMDB numbering.
                context.Note($"TMDB episode {link.ProviderID!.ID} is left out of its show's preferred ordering; using default TMDB numbering");
            }
            else if (!preferred.IsDefault && preferred.OrderingID.Source != MetadataSource.TMDB)
            {
                context.Note($"the preferred ordering of TMDB show {link.ProviderParentID!.ID} is a local {preferred.OrderingID.Source.Value} ordering the media servers cannot follow; using default TMDB numbering");
            }
            else if (!preferred.IsDefault)
            {
                season = preferred.SeasonNumber;
                number = preferred.EpisodeNumber;
                place = preferred;
            }
        }

        if (season is not { } seasonNumber || number is not { } episodeNumber)
        {
            context.Note($"TMDB link {link.ProviderID!.ID} of AniDB episode {episode.AnidbEpisodeID} has no season or episode number; skipped");
            return null;
        }

        var details = (IEpisode?)tmdbEpisode ?? episode;
        var absolute = seasonNumber == 0 ? null : AbsoluteNumber(context, link, tmdbEpisode, place);
        return new EpisodeRef(
            seasonNumber,
            episodeNumber,
            ParseId(link.ProviderID!),
            episode.AnidbEpisodeID,
            EpisodeTitle(details, context.Options.TitleLanguage) ?? EpisodeTitle(episode, context.Options.TitleLanguage),
            details.AirDate ?? episode.AirDate,
            details.PreferredOverview?.Value ?? episode.PreferredOverview?.Value,
            seasonNumber == 0 ? place?.AirsBeforeSeasonNumber : null,
            seasonNumber == 0 ? place?.AirsBeforeEpisodeNumber : null,
            absolute);
    }

    /// <summary>
    ///   The episode's number across the run, in the ordering it is numbered with (numbering-modes design, section 3):
    ///   Shoko's own for that place, else the episode's (the default ordering's source number), else counted from the
    ///   ordering's regular episodes in season and episode order. TMDB rarely numbers absolutely, so counting is
    ///   common for the default ordering; an episode group (Continuous) has Shoko's numbers.
    /// </summary>
    private int? AbsoluteNumber(Context context, IMetadataEpisodeCrossReference link, IEpisode? tmdbEpisode, IEpisodeOrderingInformation? place)
    {
        if (place?.AbsoluteEpisodeNumber is { } fromPlace)
            return fromPlace;
        if ((place is null || place.IsDefault) && tmdbEpisode?.AbsoluteEpisodeNumber is { } fromEpisode)
            return fromEpisode;

        var show = place?.Series ?? metadataService.GetSeries(link.ProviderParentID!);
        var ordering = show is null ? null
            : place is null || place.IsDefault ? show.Orderings?.FirstOrDefault(candidate => candidate.IsDefault)
            : show.Orderings?.FirstOrDefault(candidate => candidate.ID == place.OrderingID);
        // A count cached before this episode was added lacks it: count again once before giving up on the file.
        if (ordering is null || !TryCounted(ordering, link.ProviderID!.ID, refresh: false, out var counted) && !TryCounted(ordering, link.ProviderID!.ID, refresh: true, out counted))
        {
            context.Note($"TMDB episode {link.ProviderID!.ID} has no absolute number and its ordering cannot be counted; absolute numbering skips the file");
            return null;
        }

        context.Note($"absolute number {counted} counted from the ordering's episodes (TMDB gives none for TMDB episode {link.ProviderID.ID})");
        return counted;
    }

    internal int CachedCounts
    {
        get
        {
            lock (_countLock)
                return _counted.Count;
        }
    }

    private static readonly TimeSpan CountCacheTime = TimeSpan.FromMinutes(10);
    private readonly System.Threading.Lock _countLock = new();
    private readonly Dictionary<string, (DateTimeOffset At, IReadOnlyDictionary<string, int> Numbers)> _counted = new(StringComparer.Ordinal);

    private bool TryCounted(IOrdering ordering, string episodeId, bool refresh, out int counted)
    {
        counted = 0;
        return CountedNumbers(ordering, refresh) is { } numbers && numbers.TryGetValue(episodeId, out counted);
    }

    // Regular episodes of the ordering in season and episode order, numbered from 1; cached so a long run is counted
    // once per pass, not once per file. A refresh counts again whatever the cache holds.
    private IReadOnlyDictionary<string, int>? CountedNumbers(IOrdering ordering, bool refresh = false)
    {
        var key = ordering.ID.ToString();
        var now = clock.GetUtcNow();
        lock (_countLock)
        {
            if (!refresh && _counted.TryGetValue(key, out var cached) && now - cached.At < CountCacheTime)
                return cached.Numbers;
        }

        var places = (ordering.Episodes ?? [])
            .Select(episode => (Episode: episode, Place: episode.Orderings?.FirstOrDefault(info => info.OrderingID == ordering.ID)))
            .Select(pair => (Id: pair.Episode.ID.ID, Season: pair.Place?.SeasonNumber ?? (ordering.IsDefault ? pair.Episode.SeasonNumber : null), Number: pair.Place?.EpisodeNumber ?? (ordering.IsDefault ? pair.Episode.EpisodeNumber : 0)))
            .Where(place => place.Season is > 0)
            .OrderBy(place => place.Season)
            .ThenBy(place => place.Number)
            .ToList();
        if (places.Count == 0)
            return null;

        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < places.Count; index++)
            numbers.TryAdd(places[index].Id, index + 1);
        lock (_countLock)
        {
            // Orderings not counted for a while are dropped, so the cache holds only what recent passes used.
            foreach (var stale in _counted.Where(pair => now - pair.Value.At >= CountCacheTime).Select(pair => pair.Key).ToList())
                _counted.Remove(stale);
            _counted[key] = (now, numbers);
        }

        return numbers;
    }

    private ShowRef TmdbShow(Context context, IShokoSeries series, string showId)
    {
        var id = int.Parse(showId, NumberStyles.None, CultureInfo.InvariantCulture);
        var show = metadataService.GetSeries(new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Series, showId));
        if (show is null)
        {
            context.Note($"TMDB show {showId} is not in Shoko's store yet; using the Shoko series title");
            return new ShowRef(id, null, null, ChooseTitle(series, context.Options.TitleLanguage), series.AirDate?.Year, series.PreferredOverview?.Value);
        }

        return new ShowRef(
            id,
            CrossSourceId(show, "tvdb", MetadataEntityType.Series) is { } tvdb && int.TryParse(tvdb, NumberStyles.None, CultureInfo.InvariantCulture, out var tvdbId) ? tvdbId : null,
            CrossSourceId(show, "imdb", entityType: null),
            ChooseTitle(show, context.Options.TitleLanguage),
            show.AirDate?.Year,
            show.PreferredOverview?.Value);
    }

    private FileIdentity FromTmdbMovie(Context context, IShokoSeries series, IMetadataMovieCrossReference link)
    {
        var movie = link.Provider as IMovie ?? metadataService.GetMovie(link.ProviderID!);
        var show = movie is null
            ? new ShowRef(null, null, null, ChooseTitle(series, context.Options.TitleLanguage), series.AirDate?.Year, series.PreferredOverview?.Value)
            : new ShowRef(null, null, CrossSourceId(movie, "imdb", entityType: null), ChooseTitle(movie, context.Options.TitleLanguage), movie.ReleaseDate?.Year, movie.PreferredOverview?.Value);
        return context.Identity(MediaKind.Movie, show, [], tmdbMovieId: ParseId(link.ProviderID!));
    }

    private static FileIdentity FromAnidb(Context context, IShokoSeries series, IReadOnlyList<IShokoEpisode> episodes)
    {
        var anime = series.AnidbAnime;
        var show = new ShowRef(null, null, null, ChooseTitle(anime, context.Options.TitleLanguage), anime.AirDate?.Year, anime.PreferredOverview?.Value);
        if (anime.Type == AnimeType.Movie)
            return context.Identity(MediaKind.Movie, show, [], source: IdentitySource.AnidbFallback);

        var references = AnidbNumbers(context, anime, episodes, tmdbEpisodeId: null, note: true);
        return references.Count == 0
            ? context.Unresolved(series.AnidbAnimeID, "no episode left to write")
            : context.Identity(MediaKind.Episode, show, [.. references.OrderBy(e => e.Season).ThenBy(e => e.Episode)], source: IdentitySource.AnidbFallback);
    }

    /// <summary>
    ///   The file in AniDB numbering (numbering-modes design, section 4): the entry as its own show, AniDB's numbers,
    ///   and each episode's first TMDB episode ID kept as a second ID. Null when no episode can be numbered.
    /// </summary>
    private static AnidbView? AnidbViewOf(Context context, IShokoSeries series, List<(IShokoEpisode Episode, List<IMetadataEpisodeCrossReference> Links)> linked)
    {
        var anime = series.AnidbAnime;
        var firstLinks = linked.ToDictionary(pair => pair.Episode.AnidbEpisodeID, pair => pair.Links.Select(link => ParseId(link.ProviderID!)).FirstOrDefault(id => id is not null));
        var episodes = AnidbNumbers(context, anime, [.. linked.Select(pair => pair.Episode)], id => firstLinks.GetValueOrDefault(id), note: false);
        return episodes.Count == 0
            ? null
            : new AnidbView(new ShowRef(null, null, null, ChooseTitle(anime, context.Options.TitleLanguage), anime.AirDate?.Year, anime.PreferredOverview?.Value), episodes);
    }

    /// <summary>
    ///   AniDB's numbering of some episodes of one entry: regular episodes in season 1, specials in season 0, and
    ///   extras (with <c>extrasMode = specials</c>) in season 0 after the last real special.
    /// </summary>
    private static List<EpisodeRef> AnidbNumbers(Context context, IAnidbAnime anime, IReadOnlyList<IShokoEpisode> episodes, Func<int, int?>? tmdbEpisodeId, bool note)
    {
        var lastSpecial = anime.Episodes.Where(episode => episode.Type == EpisodeType.Special).Select(episode => episode.EpisodeNumber).DefaultIfEmpty(0).Max();
        var extraOrder = anime.Episodes
            .Where(episode => episode.Type is not (EpisodeType.Episode or EpisodeType.Special))
            .OrderBy(episode => episode.Type)
            .ThenBy(episode => episode.EpisodeNumber)
            .Select((episode, index) => (episode.AnidbID, Number: lastSpecial + index + 1))
            .ToDictionary(pair => pair.AnidbID, pair => pair.Number);

        var references = new List<EpisodeRef>();
        foreach (var episode in episodes)
        {
            var (season, number) = episode.Type switch
            {
                EpisodeType.Episode => (1, episode.EpisodeNumber),
                EpisodeType.Special => (0, episode.EpisodeNumber),
                _ when extraOrder.TryGetValue(episode.AnidbEpisodeID, out var extraNumber) => (0, extraNumber),
                _ => (-1, 0),
            };
            if (season < 0)
            {
                if (note)
                    context.Note($"AniDB extra {episode.AnidbEpisodeID} is not in the anime's episode list; skipped");
                continue;
            }

            references.Add(new EpisodeRef(season, number, tmdbEpisodeId?.Invoke(episode.AnidbEpisodeID), episode.AnidbEpisodeID, EpisodeTitle(episode, context.Options.TitleLanguage), episode.AirDate, episode.PreferredOverview?.Value));
        }

        return [.. references.OrderBy(e => e.Season == 0 ? 1 : 0).ThenBy(e => e.Episode)];
    }

    private static List<IMetadataEpisodeCrossReference> EpisodeLinks(IShokoEpisode episode)
        => [.. episode.GetMetadataEpisodeCrossReferences(MetadataSource.TMDB)
            .Where(link => link.ProviderID is not null && link.ProviderParentID is not null)
            .OrderBy(link => link.Ordering)];

    private bool HasAnyTmdbLink(int anidbAnimeId)
        => metadataService.GetSeriesCrossReferences(anidbAnimeId, MetadataSource.TMDB).Any(link => link.ProviderID is not null)
            || metadataService.GetEpisodeCrossReferencesForSeries(anidbAnimeId, MetadataSource.TMDB).Any(link => link.ProviderID is not null)
            || metadataService.GetMovieCrossReferencesForSeries(anidbAnimeId, MetadataSource.TMDB).Any(link => link.ProviderID is not null);

    /// <summary>Reads an ID another site gives the entry (TVDB, IMDb) without needing that source registered.</summary>
    private static string? CrossSourceId(IWithCrossSources entry, string source, MetadataEntityType? entityType)
        => entry.CrossSourceIDs
            .FirstOrDefault(id => string.Equals(id.Source.Value, source, StringComparison.OrdinalIgnoreCase) && (entityType is null || id.EntityType == entityType))
            ?.ID;

    private static int? ParseId(MetadataGuid id)
        => int.TryParse(id.ID, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>An episode title, or null when the only one is generic ("Episode 5"): the server then uses TMDB's.</summary>
    private static string? EpisodeTitle(IWithTitles entry, TitlePreference language)
    {
        if (entry.Titles.All(title => title.IsSynthesized) && entry.PreferredTitle is null or { IsSynthesized: true })
            return null;
        var chosen = ChooseTitle(entry, language);
        return string.IsNullOrWhiteSpace(chosen) || IsPlaceholderTitle(chosen) ? null : chosen;
    }

    private static readonly System.Text.RegularExpressions.Regex PlaceholderTitle = new(
        @"^\s*(?:(?:episode|ep\.?|folge|épisode|episodio)\s*#?\s*\d+|第\s*\d+\s*[話话集])\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    ///   TMDB stores "Episode 10" as a real title until someone enters one. Written to an NFO it would stick, since
    ///   Jellyfin prefers NFO data, so such titles are dropped (found in the M3 audits).
    /// </summary>
    internal static bool IsPlaceholderTitle(string title) => PlaceholderTitle.IsMatch(title);

    /// <summary>Picks the title the setting asks for, falling back to Shoko's own choice.</summary>
    internal static string ChooseTitle(IWithTitles entry, TitlePreference language)
    {
        ShokoTitleLanguage? wanted = language switch
        {
            TitlePreference.Romaji => ShokoTitleLanguage.Romaji,
            TitlePreference.English => ShokoTitleLanguage.English,
            TitlePreference.Japanese => ShokoTitleLanguage.Japanese,
            _ => null,
        };
        if (wanted is { } target && entry.Titles
                .Where(title => !title.IsSynthesized && title.Language == target)
                .OrderBy(title => title.Type switch { TitleType.Main => 0, TitleType.Official => 1, _ => 2 })
                .FirstOrDefault() is { } match)
            return match.Value;
        return entry.PreferredTitle?.Value ?? entry.Title;
    }

    private TimeSpan Age(DateTime moment)
        => moment.Kind == DateTimeKind.Utc
            ? clock.GetUtcNow().UtcDateTime - moment
            : clock.GetLocalNow().DateTime - moment;

    /// <summary>Everything one resolution carries along.</summary>
    private sealed class Context(IVideoFile file, ResolverOptions options, List<string> notes)
    {
        public IVideoFile File { get; } = file;

        public ResolverOptions Options { get; } = options;

        public List<string> Notes { get; } = notes;

        public AnidbEntryRef? Entry { get; set; }

        public void Note(string note) => Notes.Add(note);

        public FileIdentity Pending(int anidbAnimeId, string reason)
            => Make(MediaKind.Pending, NoShow, [], null, IdentitySource.Tmdb, reason, anidbAnimeId);

        public FileIdentity Unresolved(int anidbAnimeId, string reason)
            => Make(MediaKind.Unresolved, NoShow, [], null, IdentitySource.Tmdb, reason, anidbAnimeId);

        public FileIdentity Identity(MediaKind kind, ShowRef show, IReadOnlyList<EpisodeRef> episodes, int? tmdbMovieId = null, IdentitySource source = IdentitySource.Tmdb, string? skipReason = null)
            => Make(kind, show, episodes, tmdbMovieId, source, skipReason, Entry?.AnimeId ?? 0);

        private FileIdentity Make(MediaKind kind, ShowRef show, IReadOnlyList<EpisodeRef> episodes, int? tmdbMovieId, IdentitySource source, string? reason, int anidbAnimeId)
            => new(File.Path, File.ManagedFolder.Path, kind, show, Entry ?? new AnidbEntryRef(anidbAnimeId, ""), episodes, tmdbMovieId, source, reason);
    }
}
