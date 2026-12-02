// M0 API spike: every Shoko 6.0 member the design relies on, exercised once.
// Nothing here runs. It exists so the compiler confirms the names and types
// recorded in docs/shoko-api-notes.md against Shoko.Abstractions 6.0.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.CrossReferences;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Events;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Image.Options;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.ScheduledActions;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Enums;
using Shoko.Abstractions.Video.Events;
using Shoko.Abstractions.Video.Services;

namespace ApiSpike;

// ---- Plugin shape (notes section 1) ----------------------------------------

public class SpikePlugin : IPlugin<SpikeConfig>, IPluginServiceRegistration
{
    public Guid ID { get; } = new("00000000-0000-0000-0000-000000000000");

    public string Name => "Spike";

    public static void RegisterServices(IServiceCollection services, IApplicationPaths applicationPaths)
    {
        services.AddSingleton<SpikeEventBridge>();
        services.AddHostedService(sp => sp.GetRequiredService<SpikeEventBridge>());
    }
}

public class SpikeConfig : IPluginConfiguration
{
    public bool Enabled { get; set; } = true;
}

// ---- Events (notes section 3) ----------------------------------------------

public sealed class SpikeEventBridge(
    ISystemService system,
    IVideoService videos,
    IVideoReleaseService releases,
    IMetadataService metadata,
    IMetadataLinkingService linking,
    IMetadataOrderingService ordering,
    ConfigurationProvider<SpikeConfig> config,
    PluginPaths<SpikePlugin> paths
) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = system.IsStarted;
        system.Started += (_, _) => { };
        releases.ReleaseSaved += OnReleaseSaved;
        releases.ReleaseDeleted += OnReleaseDeleted;
        releases.SearchCompleted += OnSearchCompleted;
        videos.VideoFileRelocated += OnRelocated;
        videos.VideoFileDeleted += OnDeleted;
        videos.VideoUpdated += OnVideoUpdated;
        metadata.SeriesAdded += OnSeries;
        metadata.SeriesUpdated += OnSeries;
        metadata.SeriesRemoved += OnSeries;
        metadata.EpisodeUpdated += OnEpisode;
        metadata.MovieUpdated += OnMovie;
        linking.LinksChanged += OnLinksChanged;
        ordering.PreferredOrderingChanged += OnPreferredOrdering;
        ordering.EpisodeHiddenChanged += OnHidden;
        _ = config.Load().Enabled;
        _ = paths.GetDatabaseFile("ledger.json");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static void OnReleaseSaved(object? s, VideoReleaseSavedEventArgs e)
    {
        IVideo v = e.Video;
        _ = e.ReleaseInfo.CrossReferences;
        _ = v.Series.Select(x => x.AnidbAnimeID);
    }

    private static void OnReleaseDeleted(object? s, VideoReleaseDeletedEventArgs e)
    {
        IVideo? v = e.Video;
        _ = e.NewReleaseInfo;
        _ = e.ReleaseInfo.CrossReferences.SelectMany(x => x.IDs);
        _ = v;
    }

    private static void OnSearchCompleted(object? s, VideoReleaseSearchCompletedEventArgs e)
        => _ = (e.IsSuccessful, e.IsSaved, e.Video);

    private static void OnRelocated(object? s, VideoFileRelocatedEventArgs e)
        => _ = (e.PreviousPath, e.PreviousManagedFolder.ID, e.Path, e.Series, e.Moved, e.Renamed);

    private static void OnDeleted(object? s, VideoFileEventArgs e)
        => _ = (e.Path, e.RelativePath, e.ManagedFolder.Path, e.Series);

    private static void OnVideoUpdated(object? s, VideoUpdatedEventArgs e)
        => _ = (e.Changes.HasFlag(VideoChanges.Ignored), e.Video.IsIgnored, e.Video.IsVariation);

    private static void OnSeries(object? s, SeriesInfoUpdatedEventArgs e)
        => _ = (e.SeriesInfo is IShokoSeries, e.SeriesInfo.Source == MetadataSource.TMDB, e.Reason);

    private static void OnEpisode(object? s, EpisodeInfoUpdatedEventArgs e) => _ = (e.EpisodeInfo, e.SeriesInfo);

    private static void OnMovie(object? s, MovieInfoUpdatedEventArgs e) => _ = e.MovieInfo.ShokoSeries;

    private static void OnLinksChanged(object? s, MetadataLinksChangedEventArgs e)
        => _ = e.Changes.Where(c => c.Source == MetadataSource.TMDB).Select(c => (c.AnidbAnimeID, c.AnidbEpisodeID, c.ProviderID, c.PreviousProviderID));

    private static void OnPreferredOrdering(object? s, PreferredOrderingChangedEventArgs e)
        => _ = (e.SeriesID, e.OrderingID, e.PreviousOrderingID);

    private static void OnHidden(object? s, EpisodeHiddenChangedEventArgs e) => _ = (e.EpisodeID, e.IsHidden);
}

// ---- Resolver reads (notes section 4) --------------------------------------

public static class ResolverReads
{
    public static IEnumerable<string> Paths(IVideoService videos)
    {
        foreach (var folder in videos.GetAllManagedFolders())
            foreach (var file in videos.GetVideoFilesInManagedFolder(folder, null))
                yield return file.Path;
    }

    public static void ReadOneFile(IVideoFile file, IMetadataService metadata)
    {
        IVideo video = file.Video;
        if (video.IsIgnored || video.ReleaseInfo is null)
            return;

        _ = (file.Path, file.RelativePath, file.FileName, file.ManagedFolder.ID, file.ManagedFolder.Path, video.IsVariation);

        foreach (var xref in video.CrossReferences)
        {
            _ = (xref.AnidbAnimeID, xref.AnidbEpisodeID, xref.PercentageStart, xref.PercentageEnd);
            IShokoEpisode? episode = xref.ShokoEpisode;
            if (episode is null)
                continue;

            _ = (episode.AnidbEpisodeID, episode.Type == EpisodeType.Special, episode.EpisodeNumber, episode.IsHidden);
            _ = (episode.AnidbEpisode.Type, episode.AirDate, episode.PreferredTitle?.Value, episode.PreferredOverview?.Value);

            // Episode links: show id, season and number are on the link itself.
            foreach (IMetadataEpisodeCrossReference link in episode.GetMetadataEpisodeCrossReferences(MetadataSource.TMDB))
            {
                MetadataGuid? tmdbEpisode = link.ProviderID;   // null = deliberately linked to nothing
                MetadataGuid? tmdbShow = link.ProviderParentID;
                int? season = link.SeasonNumber;
                int? number = link.EpisodeNumber;
                _ = (tmdbEpisode?.ID, tmdbShow?.ID, season, number, link.Ordering, link.MatchRating);

                // Preferred ordering: read the place off the TMDB episode itself.
                if (link.Provider is IEpisode tmdb && tmdb.PreferredOrdering is { IsDefault: false } place)
                    _ = (place.SeasonNumber, place.EpisodeNumber, place.OrderingID, place.AirsBeforeSeasonNumber, place.AirsBeforeEpisodeNumber);
            }

            // Same data through the extension, as ShokoRelay reads it.
            IReadOnlyList<IEpisode> linkedTmdb = episode.GetLinkedEpisodes(MetadataSource.TMDB);
            _ = linkedTmdb.Select(e => (e.SeriesID, e.SeasonNumber, e.EpisodeNumber, e.PreferredOrdering));

            // Movies.
            foreach (IMetadataMovieCrossReference movie in episode.GetMetadataMovieCrossReferences(MetadataSource.TMDB))
                _ = movie.ProviderID?.ID;

            // Show-level IDs, from the TMDB show entity.
            IShokoSeries series = episode.Series;
            // Link grace period (bible section 5, step 7).
            _ = (series.CreatedAt, series.IsAutoLinkingDisabled(MetadataSource.TMDB), video.CrossReferences.FirstOrDefault()?.ShokoSeries);
            _ = (series.AnidbAnimeID, series.LocalID, series.AnidbAnime.Type == AnimeType.Movie, series.AirDate?.Year, series.PreferredTitle?.Value);
            foreach (ISeries show in series.GetLinkedSeries(MetadataSource.TMDB))
            {
                var tvdb = show.GetCrossSourceIDs(MetadataSource.Parse("tvdb", null)).FirstOrDefault(id => id.EntityType == MetadataEntityType.Series);
                var imdb = show.GetCrossSourceIDs(MetadataSource.Parse("imdb", null)).FirstOrDefault();
                _ = (tvdb?.ID, imdb?.ID, show.PreferredOrdering.IsDefault);
            }

            // Lookups by id used by the event bridge.
            _ = metadata.GetSeries(new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Series, "1"));
            _ = metadata.GetShokoSeriesByAnidbID(1);
            _ = metadata.GetShokoEpisodeByAnidbID(1);
            _ = metadata.GetEpisodeCrossReferencesForSeries(1, MetadataSource.TMDB);
            _ = metadata.GetEntry(new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Episode, "1"));
        }
    }
}

// ---- Images (notes section 7, v2 milestone A0) ----------------------------

public static class ImageReads
{
    public static void Read(ISeries show, IShokoSeries entry, IEpisode tmdbEpisode, IMovie movie, IImageManager images, IMetadataRefreshService refresh)
    {
        var options = new ImageFilteringOptions { ImageType = ImageEntityType.Primary, IsAvailable = true, LinkedEntityImages = false };
        foreach (IImage image in show.GetImages(options))
        {
            _ = (image.ID, image.PrimaryID, image.Source, image.Type, image.ContentType, image.IsAvailable, image.IsEnabled, image.IsPreferred);
            _ = (image.LanguageCode, image.Rating, image.RatingVotes, image.Width, image.Height, image.LocalPath);
            using Stream? bytes = image.GetStream();   // local copy only; null when not downloaded
            _ = images.ScheduleDownloadOfImage(image, false);
        }

        _ = show.GetPreferredImageForType(ImageEntityType.Backdrop);
        _ = show.GetPreferredImageCrossReferenceForType(ImageEntityType.Primary)?.EntityID;
        _ = show.GetDefaultImageForType(ImageEntityType.Logo, false);
        _ = show.GetBestImageForType(ImageEntityType.Banner, false);
        _ = show.Seasons.Select(s => (s.SeasonNumber, s.IsSpecial, s.GetPreferredImageForType(ImageEntityType.Primary)));
        _ = entry.GetPreferredImageForType(ImageEntityType.Primary);
        _ = entry.GetImages(new ImageFilteringOptions { ImageType = ImageEntityType.Primary, LinkedEntityImages = false });
        _ = tmdbEpisode.GetImages(new ImageFilteringOptions { ImageType = ImageEntityType.Backdrop });   // stills
        _ = movie.GetImages(new ImageFilteringOptions { ImageType = ImageEntityType.Logo });
        _ = refresh.DownloadImages(show.ID, false, false, false, CancellationToken.None);

        images.ImageDownloaded += (_, e) => _ = e.Image.ID;
        images.ImageUpdated += (_, e) => _ = e.Image.ID;
        images.ImageRemoved += (_, e) => _ = e.Image.ID;
        images.ImageCrossReferenceUpdated += (_, e) => _ = (e.ImageCrossReference.EntityID, e.ImageCrossReference.ImageType, e.ImageCrossReference.IsPreferred, e.ImageCrossReference.IsEnabled);
        _ = UpdateReason.ImageUpdated;
    }
}

// ---- Bulk actions (notes section 5) ----------------------------------------

public class SpikeRebuildAll : IScheduledAction
{
    public string Name => "Rebuild all sidecars";

    public ActionCategory Category => ActionCategory.PluginInferred;

    public Task Execute(IProgress<decimal> progress, CancellationToken token) => Task.CompletedTask;
}

public class SpikeAudit : IExecutableAction
{
    public string Name => "Audit sidecars";

    public ActionPermission Permission => ActionPermission.Admin;

    public Task Execute(CancellationToken token = default) => Task.CompletedTask;
}
