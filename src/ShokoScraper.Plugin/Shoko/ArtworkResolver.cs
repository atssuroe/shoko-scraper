using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Image.Options;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using ShokoScraper.Core.Artwork;
using ShokoScraper.Core.Model;
using ShokoScraper.Core.Sync;
using ShokoScraper.Plugin.Fanart;

namespace ShokoScraper.Plugin.Shoko;

/// <summary>
///   Gathers the candidate images of one show or film from Shoko (artwork bible section 4, milestone A3). Reads
///   only Shoko's metadata and the sizes of its local files; never an image's bytes, never a remote site.
/// </summary>
/// <remarks>
///   <list type="bullet">
///     <item>The show is represented by its first AniDB entry: the lowest TMDB season it fills, then the earliest
///       air date, then the AniDB ID. A season by the entry filling it (the first by air date for a split cour).</item>
///     <item>Under the Shoko art source, each slot reads the Shoko series or episode with its linked entries' images,
///       so Shoko's own preferred and default images apply, exactly as its Web UI shows them.</item>
///     <item>Under TMDB or AniDB, a slot reads the TMDB entity (show, season of the ordering in use, episode, film)
///       and the AniDB entry's picture; the selector keeps the chosen source's. "Preferred" is still read through the
///       Shoko series or episode, which also sees a preference set on a linked entry.</item>
///   </list>
/// </remarks>
public sealed class ArtworkResolver(IMetadataService metadataService)
{
    private static readonly (ArtSlot Slot, ImageEntityType Type)[] ShowSlots =
    [
        (ArtSlot.ShowPoster, ImageEntityType.Primary),
        (ArtSlot.ShowBackdrop, ImageEntityType.Backdrop),
        (ArtSlot.ShowLogo, ImageEntityType.Logo),
        (ArtSlot.ShowBanner, ImageEntityType.Banner),
    ];

    private static readonly (ArtSlot Slot, ImageEntityType Type)[] MovieSlots =
    [
        (ArtSlot.MoviePoster, ImageEntityType.Primary),
        (ArtSlot.MovieBackdrop, ImageEntityType.Backdrop),
        (ArtSlot.MovieLogo, ImageEntityType.Logo),
    ];

    /// <summary>The candidate images of one render unit.</summary>
    /// <param name="files">The unit's files (as the collector gathered them).</param>
    /// <param name="options">The artwork settings (only the art source and the slots matter here).</param>
    /// <param name="respectPreferredOrdering">Season posters follow the show's preferred TMDB ordering, as v1's numbering does.</param>
    public ShowArtwork Resolve(IReadOnlyList<FileIdentity> files, ArtworkOptions options, bool respectPreferredOrdering)
    {
        var written = files.Where(file => file.Kind is MediaKind.Episode or MediaKind.Movie).ToList();
        if (written.Count == 0)
            return ShowArtwork.Empty;

        var entries = Entries(written);
        if (entries.Count == 0)
            return ShowArtwork.Empty;
        var representative = entries[0];
        var shokoMode = options.Source == ArtworkSourceMode.Shoko;
        var slots = new Dictionary<ArtSlot, IReadOnlyList<ImageInfo>>();

        var episodes = written.Where(file => file.Kind == MediaKind.Episode && file.Episodes.Count > 0).ToList();
        var movies = written.Where(file => file.Kind == MediaKind.Movie).ToList();
        ISeries? tmdbShow = episodes.FirstOrDefault()?.Show.TmdbShowId is { } showId
            ? metadataService.GetSeries(Guid(MetadataEntityType.Series, showId))
            : null;
        IMovie? tmdbMovie = movies.FirstOrDefault()?.TmdbMovieId is { } movieId
            ? metadataService.GetMovie(Guid(MetadataEntityType.Movie, movieId))
            : null;

        if (episodes.Count > 0)
            foreach (var (slot, type) in ShowSlots.Where(pair => options.Slots.Contains(pair.Slot)))
                slots[slot] = ForSeriesSlot(representative.Series, tmdbShow, type, shokoMode);
        if (movies.Count > 0)
            foreach (var (slot, type) in MovieSlots.Where(pair => options.Slots.Contains(pair.Slot)))
                slots[slot] = ForSeriesSlot(representative.Series, tmdbMovie, type, shokoMode);

        var seasons = new Dictionary<int, IReadOnlyList<ImageInfo>>();
        if (options.Slots.Contains(ArtSlot.SeasonPoster))
        {
            var tmdbSeasons = SeasonsOf(tmdbShow, respectPreferredOrdering);
            foreach (var season in episodes.SelectMany(file => file.Episodes).Select(episode => episode.Season).Distinct().Order())
            {
                var filling = season == 0 ? representative : entries.FirstOrDefault(entry => entry.Seasons.Contains(season)) ?? representative;
                seasons[season] = ForSeason(filling.Series, tmdbSeasons.GetValueOrDefault(season), season, options.Source);
            }
        }

        var thumbs = new Dictionary<int, IReadOnlyList<ImageInfo>>();
        if (options.Slots.Contains(ArtSlot.EpisodeThumb))
        {
            foreach (var episode in episodes.Select(file => file.Episodes[0]).DistinctBy(episode => episode.AnidbEpisodeId))
                thumbs[episode.AnidbEpisodeId] = ForEpisode(episode, shokoMode);
        }

        var language = (IWithTitles?)tmdbShow ?? tmdbMovie;
        return new ShowArtwork(slots, seasons, thumbs, language?.OriginalLanguageCode ?? representative.Series.AnidbAnime?.OriginalLanguageCode);
    }

    private sealed record Entry(IShokoSeries Series, IReadOnlySet<int> Seasons);

    // The show's AniDB entries in representative order.
    private List<Entry> Entries(IReadOnlyList<FileIdentity> files)
        => [.. files
            .GroupBy(file => file.AnidbEntry.AnimeId)
            .Select(group => (Series: metadataService.GetShokoSeriesByAnidbID(group.Key), Seasons: (IReadOnlySet<int>)group.SelectMany(file => file.Episodes).Select(episode => episode.Season).ToHashSet()))
            .Where(pair => pair.Series is not null)
            .Select(pair => new Entry(pair.Series!, pair.Seasons))
            .OrderBy(entry => entry.Seasons.Where(season => season > 0).DefaultIfEmpty(int.MaxValue).Min())
            .ThenBy(entry => entry.Series.AirDate is { } aired ? (aired.Year, aired.Month ?? 0, aired.Day ?? 0) : (int.MaxValue, 0, 0))
            .ThenBy(entry => entry.Series.AnidbAnimeID)];

    // Show or film slot: the Shoko series with its linked entries (TMDB, AniDB, fanart.tv), plus the TMDB entity itself.
    private static IReadOnlyList<ImageInfo> ForSeriesSlot(IShokoSeries series, IWithImages? tmdb, ImageEntityType type, bool shokoMode)
    {
        var preferred = series.GetPreferredImageForType(type)?.ID;
        var fallback = shokoMode ? series.GetDefaultImageForType(type, false)?.ID : null;
        var images = Images(series, type, linked: true).Concat(tmdb is null ? [] : Images(tmdb, type, linked: false));
        return Infos(images, type, preferred, fallback);
    }

    // Season poster: Shoko mode reads the entry's Shoko series; otherwise the TMDB season and the entry's AniDB picture.
    private static IReadOnlyList<ImageInfo> ForSeason(IShokoSeries entry, ISeason? tmdbSeason, int season, ArtworkSourceMode source)
    {
        if (source == ArtworkSourceMode.Shoko)
            return Infos(Images(entry, ImageEntityType.Primary, linked: true), ImageEntityType.Primary, entry.GetPreferredImageForType(ImageEntityType.Primary)?.ID, entry.GetDefaultImageForType(ImageEntityType.Primary, false)?.ID);

        var preferred = tmdbSeason?.GetPreferredImageForType(ImageEntityType.Primary)?.ID ?? entry.GetPreferredImageForType(ImageEntityType.Primary)?.ID;
        var images = tmdbSeason is null ? [] : Images(tmdbSeason, ImageEntityType.Primary, linked: false);

        // Specials take the TMDB season-0 poster only under TMDB (section 4); an AniDB entry's poster stands for a cour.
        if (!(season == 0 && source == ArtworkSourceMode.Tmdb) && entry.AnidbAnime is { } anime)
            images = images.Concat(Images(anime, ImageEntityType.Primary, linked: false));
        return Infos(images, ImageEntityType.Primary, preferred, null);
    }

    // Episode still: the Shoko episode with its linked entries, plus the TMDB episode itself.
    private IReadOnlyList<ImageInfo> ForEpisode(EpisodeRef episode, bool shokoMode)
    {
        var shoko = metadataService.GetShokoEpisodeByAnidbID(episode.AnidbEpisodeId);
        var tmdb = episode.TmdbEpisodeId is { } id ? metadataService.GetEpisode(Guid(MetadataEntityType.Episode, id)) : null;
        var images = (shoko is null ? [] : Images(shoko, ImageEntityType.Backdrop, linked: true))
            .Concat(tmdb is null ? [] : Images(tmdb, ImageEntityType.Backdrop, linked: false));
        var preferred = shoko?.GetPreferredImageForType(ImageEntityType.Backdrop)?.ID;
        var fallback = shokoMode ? shoko?.GetDefaultImageForType(ImageEntityType.Backdrop, false)?.ID : null;
        return Infos(images, ImageEntityType.Backdrop, preferred, fallback);
    }

    // The TMDB seasons of the ordering v1 numbers episodes with.
    private static Dictionary<int, ISeason> SeasonsOf(ISeries? show, bool respectPreferredOrdering)
    {
        if (show is null)
            return [];
        var ordering = respectPreferredOrdering && show.PreferredOrdering is { IsDefault: false } preferred
            ? preferred
            : (show.Orderings ?? []).FirstOrDefault(ordering => ordering.IsDefault);
        var seasons = ordering?.Seasons is { Count: > 0 } ordered ? ordered : show.Seasons ?? [];
        return seasons.GroupBy(season => season.SeasonNumber).ToDictionary(group => group.Key, group => group.First());
    }

    private static IEnumerable<IImage> Images(IWithImages entity, ImageEntityType type, bool linked)
        => entity.GetImages(new ImageFilteringOptions { ImageType = type, LinkedEntityImages = linked }) ?? [];

    private static IReadOnlyList<ImageInfo> Infos(IEnumerable<IImage> images, ImageEntityType type, Guid? preferred, Guid? fallback)
        => [.. images
            .DistinctBy(image => image.ID)
            .Select(image => ToInfo(image, type, image.ID == preferred, image.ID == fallback))];

    /// <summary>One Shoko image as the core sees it. Its size is the length of Shoko's local file, exactly.</summary>
    internal static ImageInfo ToInfo(IImage image, ImageEntityType type, bool isPreferred, bool isDefault)
    {
        long? size = null;
        if (image.IsAvailable && image.LocalPath is { Length: > 0 } local)
        {
            try
            {
                var info = new FileInfo(local);
                size = info.Exists ? info.Length : null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                size = null;
            }
        }

        return new ImageInfo(
            image.ID.ToString("D"),
            KindOf(type),
            SourceOf(image.Source),
            FormatOf(image.ContentType, image.LocalPath ?? image.ResourceID),
            image.LanguageCode,
            image.Rating,
            image.RatingVotes,
            image.Width,
            image.Height,
            isPreferred,
            isDefault,
            IsLocal: size is not null,
            image.IsEnabled,
            size);
    }

    internal static ArtSource SourceOf(MetadataSource source)
        => source.Value switch
        {
            "tmdb" => ArtSource.Tmdb,
            "anidb" => ArtSource.Anidb,
            FanartSource.Value => ArtSource.Fanart,
            _ => ArtSource.Other,
        };

    internal static ImageFormat FormatOf(string? contentType, string? name)
    {
        switch (contentType?.Split(';')[0].Trim().ToLowerInvariant())
        {
            case "image/jpeg" or "image/jpg" or "image/pjpeg":
                return ImageFormat.Jpeg;
            case "image/png":
                return ImageFormat.Png;
            case { Length: > 0 }:
                return ImageFormat.Other;
        }

        return Path.GetExtension(name ?? "").ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => ImageFormat.Jpeg,
            ".png" => ImageFormat.Png,
            _ => ImageFormat.Other,
        };
    }

    private static ImageKind KindOf(ImageEntityType type) => type switch
    {
        ImageEntityType.Backdrop => ImageKind.Backdrop,
        ImageEntityType.Logo => ImageKind.Logo,
        ImageEntityType.Banner => ImageKind.Banner,
        _ => ImageKind.Poster,
    };

    private static MetadataGuid Guid(MetadataEntityType type, int id)
        => new(MetadataSource.TMDB, type, id.ToString(CultureInfo.InvariantCulture));
}

/// <summary>Shoko's local image copies, for the image sync (never fetched remotely: Shoko 6 streams local data only).</summary>
public sealed class ShokoImageSource(IImageManager imageManager) : IImageSource
{
    /// <inheritdoc />
    public Stream? Open(string imageId)
        => System.Guid.TryParse(imageId, out var id) ? imageManager.GetImageByID(id, false)?.GetStream() : null;
}
