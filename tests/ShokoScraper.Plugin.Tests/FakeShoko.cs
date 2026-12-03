using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Moq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Anidb;
using Shoko.Abstractions.Metadata.CrossReferences;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Release;
using TitleLanguage = Shoko.Abstractions.Metadata.Enums.TitleLanguage;

namespace ShokoScraper.Plugin.Tests;

/// <summary>A fixed clock.</summary>
internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

/// <summary>
///   Builds the slice of Shoko's object graph the resolver reads, with Moq. Only what a test sets up exists; every
///   other list is empty.
/// </summary>
internal sealed class FakeShoko
{
    public static readonly DateTime Now = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
    public const string Root = "/media/Anime";

    private int _nextId = 1;

    public FakeShoko()
    {
        // Moq's empty default does not cover IReadOnlyList<T>; the real service returns empty lists.
        Metadata.Setup(m => m.GetSeriesCrossReferences(It.IsAny<int>(), It.IsAny<MetadataSource?>())).Returns([]);
        Metadata.Setup(m => m.GetEpisodeCrossReferencesForSeries(It.IsAny<int>(), It.IsAny<MetadataSource?>())).Returns([]);
        Metadata.Setup(m => m.GetMovieCrossReferencesForSeries(It.IsAny<int>(), It.IsAny<MetadataSource?>())).Returns([]);
    }

    public Mock<IMetadataService> Metadata { get; } = new() { DefaultValue = DefaultValue.Empty };

    public TimeProvider Clock { get; } = new FixedClock(new DateTimeOffset(Now));

    public static ITitle Title(string value, TitleLanguage language = TitleLanguage.English, TitleType type = TitleType.Main, bool synthesized = false)
    {
        var title = new Mock<ITitle>();
        title.Setup(t => t.Value).Returns(value);
        title.Setup(t => t.Language).Returns(language);
        title.Setup(t => t.Type).Returns(type);
        title.Setup(t => t.IsSynthesized).Returns(synthesized);
        return title.Object;
    }

    public Mock<IShokoSeries> Series(int anidbId, string title = "Show", int year = 2020, bool autoLinkDisabled = false, AnimeType type = AnimeType.TV, params IAnidbEpisode[] anidbEpisodes)
    {
        var anime = new Mock<IAnidbAnime> { DefaultValue = DefaultValue.Empty };
        anime.Setup(a => a.AnidbID).Returns(anidbId);
        anime.Setup(a => a.Title).Returns(title);
        anime.Setup(a => a.PreferredTitle).Returns(Title(title, TitleLanguage.Romaji));
        anime.Setup(a => a.Titles).Returns([Title(title, TitleLanguage.Romaji), Title(title + " (EN)", TitleLanguage.English, TitleType.Official)]);
        anime.Setup(a => a.Type).Returns(type);
        anime.Setup(a => a.AirDate).Returns(new PartialDateOnly(year));
        anime.Setup(a => a.Episodes).Returns(anidbEpisodes);

        var series = new Mock<IShokoSeries> { DefaultValue = DefaultValue.Empty };
        series.Setup(s => s.AnidbAnimeID).Returns(anidbId);
        series.Setup(s => s.LocalID).Returns(anidbId);
        series.Setup(s => s.AnidbAnime).Returns(anime.Object);
        series.Setup(s => s.Title).Returns(title);
        series.Setup(s => s.PreferredTitle).Returns(Title(title, TitleLanguage.Romaji));
        series.Setup(s => s.AirDate).Returns(new PartialDateOnly(year));
        series.Setup(s => s.IsAutoLinkingDisabled(It.IsAny<MetadataSource>())).Returns(autoLinkDisabled);
        Metadata.Setup(m => m.GetShokoSeriesByAnidbID(anidbId)).Returns(series.Object);
        return series;
    }

    public static IAnidbEpisode AnidbEpisode(int anidbId, EpisodeType type, int number)
    {
        var episode = new Mock<IAnidbEpisode> { DefaultValue = DefaultValue.Empty };
        episode.Setup(e => e.AnidbID).Returns(anidbId);
        episode.Setup(e => e.Type).Returns(type);
        episode.Setup(e => e.EpisodeNumber).Returns(number);
        return episode.Object;
    }

    public Mock<IShokoEpisode> Episode(
        Mock<IShokoSeries> series,
        int anidbEpisodeId,
        int number,
        EpisodeType type = EpisodeType.Episode,
        bool hidden = false,
        string? title = null,
        IMetadataEpisodeCrossReference[]? links = null,
        IMetadataMovieCrossReference[]? movieLinks = null)
    {
        var episode = new Mock<IShokoEpisode> { DefaultValue = DefaultValue.Empty };
        episode.Setup(e => e.LocalID).Returns(_nextId++);
        episode.Setup(e => e.AnidbEpisodeID).Returns(anidbEpisodeId);
        episode.Setup(e => e.EpisodeNumber).Returns(number);
        episode.Setup(e => e.Type).Returns(type);
        episode.Setup(e => e.IsHidden).Returns(hidden);
        episode.Setup(e => e.Series).Returns(series.Object);
        episode.Setup(e => e.Title).Returns(title ?? $"Episode {number}");
        episode.Setup(e => e.PreferredTitle).Returns(title is null ? Title($"Episode {number}", synthesized: true) : Title(title));
        episode.Setup(e => e.Titles).Returns(title is null ? [Title($"Episode {number}", synthesized: true)] : [Title(title)]);
        episode.Setup(e => e.GetMetadataEpisodeCrossReferences(It.IsAny<MetadataSource?>())).Returns(links ?? []);
        episode.Setup(e => e.GetMetadataMovieCrossReferences(It.IsAny<MetadataSource?>())).Returns(movieLinks ?? []);
        return episode;
    }

    public static IEpisodeOrderingInformation Place(int? season, int episode, bool isDefault, string orderingSource = "tmdb", int? airsBeforeSeason = null, int? airsBeforeEpisode = null, int? absolute = null)
    {
        var place = new Mock<IEpisodeOrderingInformation> { DefaultValue = DefaultValue.Empty };
        place.Setup(p => p.SeasonNumber).Returns(season);
        place.Setup(p => p.EpisodeNumber).Returns(episode);
        place.Setup(p => p.IsDefault).Returns(isDefault);
        place.Setup(p => p.IsPreferred).Returns(true);
        place.Setup(p => p.OrderingID).Returns(new MetadataGuid(MetadataSource.Parse(orderingSource, null), MetadataEntityType.Ordering, "group-1"));
        place.Setup(p => p.AirsBeforeSeasonNumber).Returns(airsBeforeSeason);
        place.Setup(p => p.AirsBeforeEpisodeNumber).Returns(airsBeforeEpisode);
        place.Setup(p => p.AbsoluteEpisodeNumber).Returns(absolute);
        return place.Object;
    }

    /// <summary>A TMDB episode entity as the store holds it.</summary>
    public static IEpisode TmdbEpisode(int showId, int season, int number, string? title = null, IEpisodeOrderingInformation? preferred = null, bool preferredIsMissing = false, int? airsBeforeSeason = null, int? airsBeforeEpisode = null, int? absolute = null)
    {
        var defaultPlace = Place(season, number, isDefault: true, airsBeforeSeason: airsBeforeSeason, airsBeforeEpisode: airsBeforeEpisode);
        var episode = new Mock<IEpisode> { DefaultValue = DefaultValue.Empty };
        episode.Setup(e => e.SeriesID).Returns(Guid("series", showId));
        episode.Setup(e => e.SeasonNumber).Returns(season);
        episode.Setup(e => e.EpisodeNumber).Returns(number);
        episode.Setup(e => e.Title).Returns(title ?? "");
        episode.Setup(e => e.PreferredTitle).Returns(title is null ? null : Title(title));
        episode.Setup(e => e.Titles).Returns(title is null ? [] : [Title(title)]);
        episode.Setup(e => e.Orderings).Returns([defaultPlace]);
        episode.Setup(e => e.PreferredOrdering).Returns(preferredIsMissing ? null : preferred ?? defaultPlace);
        episode.Setup(e => e.AirDate).Returns(new DateOnly(2023, 9, 29));
        episode.Setup(e => e.AbsoluteEpisodeNumber).Returns(absolute);
        return episode.Object;
    }

    public static IMetadataEpisodeCrossReference Link(int showId, int tmdbEpisodeId, int? season, int? number, IEpisode? provider = null, int ordering = 0, bool linkedToNothing = false)
    {
        var link = new Mock<IMetadataEpisodeCrossReference> { DefaultValue = DefaultValue.Empty };
        link.Setup(l => l.Source).Returns(MetadataSource.TMDB);
        link.Setup(l => l.ProviderID).Returns(linkedToNothing ? null : Guid("episode", tmdbEpisodeId));
        link.Setup(l => l.ProviderParentID).Returns(linkedToNothing ? null : Guid("series", showId));
        link.Setup(l => l.SeasonNumber).Returns(season);
        link.Setup(l => l.EpisodeNumber).Returns(number);
        link.Setup(l => l.Provider).Returns(provider);
        link.Setup(l => l.Ordering).Returns(ordering);
        return link.Object;
    }

    public static IMetadataMovieCrossReference MovieLink(int movieId, IMovie? provider = null)
    {
        var link = new Mock<IMetadataMovieCrossReference> { DefaultValue = DefaultValue.Empty };
        link.Setup(l => l.Source).Returns(MetadataSource.TMDB);
        link.Setup(l => l.ProviderID).Returns(Guid("movie", movieId));
        link.Setup(l => l.Provider).Returns(provider);
        return link.Object;
    }

    public static IMovie Movie(string title, int year, string? imdb)
    {
        var movie = new Mock<IMovie> { DefaultValue = DefaultValue.Empty };
        movie.Setup(m => m.Title).Returns(title);
        movie.Setup(m => m.PreferredTitle).Returns(Title(title));
        movie.Setup(m => m.ReleaseDate).Returns(new DateTime(year, 1, 1));
        movie.Setup(m => m.CrossSourceIDs).Returns(imdb is null ? [] : [new MetadataGuid(MetadataSource.Parse("imdb", null), MetadataEntityType.Movie, imdb)]);
        return movie.Object;
    }

    public Mock<ISeries> TmdbShow(int showId, string title, int year, int? tvdb = null, string? imdb = null, params Mock<IShokoSeries>[] linkedSeries)
    {
        var ids = new List<MetadataGuid>();
        if (tvdb is { } tvdbId)
            ids.Add(new MetadataGuid(MetadataSource.Parse("tvdb", null), MetadataEntityType.Series, tvdbId.ToString(CultureInfo.InvariantCulture)));
        if (imdb is not null)
            ids.Add(new MetadataGuid(MetadataSource.Parse("imdb", null), MetadataEntityType.Series, imdb));

        var show = new Mock<ISeries> { DefaultValue = DefaultValue.Empty };
        show.Setup(s => s.ID).Returns(Guid("series", showId));
        show.Setup(s => s.Title).Returns(title);
        show.Setup(s => s.PreferredTitle).Returns(Title(title));
        show.Setup(s => s.AirDate).Returns(new PartialDateOnly(year));
        show.Setup(s => s.CrossSourceIDs).Returns(ids);
        show.Setup(s => s.ShokoSeries).Returns([.. linkedSeries.Select(series => series.Object)]);
        show.Setup(s => s.MetadataSeriesCrossReferences).Returns([]);
        show.Setup(s => s.MetadataEpisodeCrossReferences).Returns([]);
        Metadata.Setup(m => m.GetSeries(Guid("series", showId))).Returns(show.Object);
        return show;
    }

    /// <summary>Makes the AniDB entry count as linked to TMDB somewhere.</summary>
    public void SeriesHasTmdbLinks(int anidbId)
        => Metadata.Setup(m => m.GetEpisodeCrossReferencesForSeries(anidbId, It.IsAny<MetadataSource?>()))
            .Returns([Link(1, 1, 1, 1)]);

    public IVideoFile File(string relativePath, IEnumerable<Mock<IShokoEpisode>?> episodes, TimeSpan? releaseAge = null, bool ignored = false, bool hasRelease = true, params int[] anidbAnimeIds)
    {
        var references = episodes.Select((episode, index) =>
        {
            var reference = new Mock<IVideoCrossReference> { DefaultValue = DefaultValue.Empty };
            reference.Setup(r => r.ShokoEpisode).Returns(episode?.Object);
            reference.Setup(r => r.AnidbAnimeID).Returns(episode?.Object.Series.AnidbAnimeID ?? anidbAnimeIds[index]);
            reference.Setup(r => r.AnidbEpisodeID).Returns(episode?.Object.AnidbEpisodeID ?? 0);
            return reference.Object;
        }).ToList();

        var release = new Mock<IReleaseInfo> { DefaultValue = DefaultValue.Empty };
        release.Setup(r => r.CreatedAt).Returns(Now - (releaseAge ?? TimeSpan.FromDays(1)));

        var video = new Mock<IVideo> { DefaultValue = DefaultValue.Empty };
        video.Setup(v => v.IsIgnored).Returns(ignored);
        video.Setup(v => v.ReleaseInfo).Returns(hasRelease ? release.Object : null);
        video.Setup(v => v.CrossReferences).Returns(references);

        var folder = new Mock<IManagedFolder>();
        folder.Setup(f => f.Path).Returns(Root);

        var file = new Mock<IVideoFile>();
        file.Setup(f => f.ID).Returns(_nextId++);
        file.Setup(f => f.Path).Returns($"{Root}/{relativePath}");
        video.Setup(v => v.Files).Returns([file.Object]);
        video.Setup(v => v.IsRecognized).Returns(hasRelease);
        video.Setup(v => v.Series).Returns([.. episodes.OfType<Mock<IShokoEpisode>>().Select(episode => episode.Object.Series).Distinct()]);
        file.Setup(f => f.ManagedFolder).Returns(folder.Object);
        file.Setup(f => f.Video).Returns(video.Object);
        return file.Object;
    }

    /// <summary>Makes the files the series' videos.</summary>
    public static void Attach(Mock<IShokoSeries> series, params IVideoFile[] files)
        => series.Setup(s => s.Videos).Returns([.. files.Select(file => file.Video)]);

    public static MetadataGuid Guid(string kind, int id)
        => new(MetadataSource.TMDB, MetadataEntityType.Parse(kind, null), id.ToString(CultureInfo.InvariantCulture));
}
