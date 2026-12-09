using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Events;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Events;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Events;
using Shoko.Abstractions.Video.Services;
using ShokoScraper.Plugin.Sync;

namespace ShokoScraper.Plugin.Shoko;

/// <summary>
///   What one event makes dirty: the AniDB entries and TMDB shows to re-render, and folders a file left (so their
///   sidecars are re-checked even when no file of the show remains there).
/// </summary>
/// <param name="AnidbAnimeIds">AniDB anime IDs.</param>
/// <param name="TmdbShowIds">TMDB show IDs, for events about a TMDB show rather than an AniDB entry.</param>
/// <param name="Folders">Absolute folder paths.</param>
public sealed record DirtyKeys(IReadOnlySet<int> AnidbAnimeIds, IReadOnlySet<string> TmdbShowIds, IReadOnlySet<string> Folders)
{
    /// <summary>Nothing to do.</summary>
    public static DirtyKeys None { get; } = new(new HashSet<int>(), new HashSet<string>(), new HashSet<string>());

    /// <summary>Whether there is nothing to do.</summary>
    public bool IsEmpty => AnidbAnimeIds.Count == 0 && TmdbShowIds.Count == 0 && Folders.Count == 0;

    /// <summary>The keys as the worker's queue takes them.</summary>
    public IEnumerable<string> ToQueueKeys()
        => AnidbAnimeIds.Select(id => "anidb:" + id.ToString(CultureInfo.InvariantCulture))
            .Concat(TmdbShowIds.Select(id => "show:tmdb:" + id))
            .Concat(Folders.Select(folder => "folder:" + folder));

    /// <inheritdoc />
    public override string ToString()
    {
        var parts = new List<string>();
        if (AnidbAnimeIds.Count > 0)
            parts.Add("anidb " + string.Join(',', AnidbAnimeIds.Order().Select(id => id.ToString(CultureInfo.InvariantCulture))));
        if (TmdbShowIds.Count > 0)
            parts.Add("tmdb " + string.Join(',', TmdbShowIds.Order(StringComparer.Ordinal)));
        if (Folders.Count > 0)
            parts.Add("folders " + string.Join(" | ", Folders.Order(StringComparer.Ordinal)));
        return parts.Count == 0 ? "nothing" : string.Join("; ", parts);
    }
}

/// <summary>
///   Subscribes to the Shoko events listed in <c>docs/shoko-api-notes.md</c> section 3, turns each into
///   <see cref="DirtyKeys"/> and hands them to the worker's debounce queue. Handlers run on whatever
///   thread raised the event, often inside a queue job, so they only read the event and in-memory lookups, never
///   throw, and never block.
/// </summary>
public sealed class ShokoEventBridge(
    ILogger<ShokoEventBridge> logger,
    ISystemService systemService,
    IVideoService videoService,
    IVideoReleaseService releaseService,
    IMetadataService metadataService,
    IMetadataLinkingService linkingService,
    IMetadataOrderingService orderingService,
    ConfigurationProvider<ShokoScraperConfig> configurationProvider,
    SidecarWorker worker,
    IImageManager imageManager) : IHostedService
{
    private int _isSubscribed;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _isSubscribed, 1) == 1)
            return Task.CompletedTask;

        systemService.Started += OnStarted;
        releaseService.ReleaseSaved += OnReleaseSaved;
        releaseService.ReleaseDeleted += OnReleaseDeleted;
        releaseService.SearchCompleted += OnSearchCompleted;
        videoService.VideoFileRelocated += OnVideoFileRelocated;
        videoService.VideoFileDeleted += OnVideoFileDeleted;
        videoService.VideoUpdated += OnVideoUpdated;
        videoService.ManagedFolderRemoved += OnManagedFolderRemoved;
        metadataService.SeriesAdded += OnSeriesChanged;
        metadataService.SeriesUpdated += OnSeriesChanged;
        metadataService.SeriesRemoved += OnSeriesChanged;
        metadataService.MovieAdded += OnMovieChanged;
        metadataService.MovieUpdated += OnMovieChanged;
        metadataService.MovieRemoved += OnMovieChanged;
        linkingService.LinksChanged += OnLinksChanged;
        orderingService.PreferredOrderingChanged += OnPreferredOrderingChanged;
        orderingService.EpisodeHiddenChanged += OnEpisodeHiddenChanged;
        configurationProvider.Saved += OnConfigurationSaved;
        imageManager.ImageAdded += OnImage;
        imageManager.ImageUpdated += OnImage;
        imageManager.ImageDownloaded += OnImage;
        imageManager.ImageRemoved += OnImage;
        imageManager.ImageCrossReferenceAdded += OnImageCrossReference;
        imageManager.ImageCrossReferenceUpdated += OnImageCrossReference;
        imageManager.ImageCrossReferenceRemoved += OnImageCrossReference;

        logger.LogInformation("Shoko Scraper: listening for file, release, metadata, link, ordering and image events.");
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _isSubscribed, 0) == 0)
            return Task.CompletedTask;

        systemService.Started -= OnStarted;
        releaseService.ReleaseSaved -= OnReleaseSaved;
        releaseService.ReleaseDeleted -= OnReleaseDeleted;
        releaseService.SearchCompleted -= OnSearchCompleted;
        videoService.VideoFileRelocated -= OnVideoFileRelocated;
        videoService.VideoFileDeleted -= OnVideoFileDeleted;
        videoService.VideoUpdated -= OnVideoUpdated;
        videoService.ManagedFolderRemoved -= OnManagedFolderRemoved;
        metadataService.SeriesAdded -= OnSeriesChanged;
        metadataService.SeriesUpdated -= OnSeriesChanged;
        metadataService.SeriesRemoved -= OnSeriesChanged;
        metadataService.MovieAdded -= OnMovieChanged;
        metadataService.MovieUpdated -= OnMovieChanged;
        metadataService.MovieRemoved -= OnMovieChanged;
        linkingService.LinksChanged -= OnLinksChanged;
        orderingService.PreferredOrderingChanged -= OnPreferredOrderingChanged;
        orderingService.EpisodeHiddenChanged -= OnEpisodeHiddenChanged;
        configurationProvider.Saved -= OnConfigurationSaved;
        imageManager.ImageAdded -= OnImage;
        imageManager.ImageUpdated -= OnImage;
        imageManager.ImageDownloaded -= OnImage;
        imageManager.ImageRemoved -= OnImage;
        imageManager.ImageCrossReferenceAdded -= OnImageCrossReference;
        imageManager.ImageCrossReferenceUpdated -= OnImageCrossReference;
        imageManager.ImageCrossReferenceRemoved -= OnImageCrossReference;
        return Task.CompletedTask;
    }

    private void OnStarted(object? sender, EventArgs e)
        => Guard("Started", () =>
        {
            var config = configurationProvider.Load();
            logger.LogInformation(
                "Shoko Scraper: server started; enabled={Enabled}, dryRun={DryRun}, plexmatch={Plexmatch}, nfo={Nfo}, linkGrace={Grace}m.",
                config.Enabled, config.DryRun, config.WritePlexmatch, config.WriteNfo, config.LinkGraceMinutes);
            return DirtyKeys.None;
        }, log: false);

    private void OnReleaseSaved(object? sender, VideoReleaseSavedEventArgs e)
        => Guard("ReleaseSaved", () =>
        {
            var keys = ReleaseSavedKeys(e.Video);
            logger.LogDebug("Shoko Scraper: release saved for video {VideoID} ({Files}); series known: {SeriesCount}", e.Video.LocalID, FileNames(e.Video), e.Video.Series.Count);
            return keys;
        });

    /// <summary>
    ///   What a saved release dirties: its AniDB entries (for a brand-new anime the series may not exist yet; the cross
    ///   references still name the entry) and the video's folders, since a video newly matched there can make another
    ///   show's folder a shared one.
    /// </summary>
    internal static DirtyKeys ReleaseSavedKeys(IVideo video)
        => Keys(anime: video.CrossReferences.Select(xref => xref.AnidbAnimeID), folders: video.Files.Select(file => FolderOf(file.Path)));

    private void OnReleaseDeleted(object? sender, VideoReleaseDeletedEventArgs e)
        => Guard("ReleaseDeleted", () =>
        {
            var anime = e.Video?.Series.Select(series => series.AnidbAnimeID).ToList() ?? [];
            if (anime.Count == 0)
                anime.AddRange(AnidbAnimeIdsOf(e.ReleaseInfo.CrossReferences.SelectMany(xref => xref.IDs)));
            return Keys(anime: anime, folders: e.Video?.Files.Select(file => FolderOf(file.Path)));
        });

    private void OnSearchCompleted(object? sender, VideoReleaseSearchCompletedEventArgs e)
        => Guard("SearchCompleted", () =>
        {
            if (!e.IsSuccessful)
                logger.LogDebug("Shoko Scraper: no release found for video {VideoID} ({Files}); it stays without sidecars.", e.Video.LocalID, FileNames(e.Video));
            return DirtyKeys.None;
        }, log: false);

    private void OnVideoFileRelocated(object? sender, VideoFileRelocatedEventArgs e)
        => Guard("VideoFileRelocated", () => Keys(anime: e.Series.Select(series => series.AnidbAnimeID), folders: [FolderOf(e.PreviousPath), FolderOf(e.Path)]));

    private void OnVideoFileDeleted(object? sender, VideoFileEventArgs e)
        => Guard("VideoFileDeleted", () => Keys(anime: e.Series.Select(series => series.AnidbAnimeID), folders: [FolderOf(e.Path)]));

    private void OnVideoUpdated(object? sender, VideoUpdatedEventArgs e)
        => Guard("VideoUpdated", () => Keys(anime: e.Video.Series.Select(series => series.AnidbAnimeID)));

    private void OnManagedFolderRemoved(object? sender, ManagedFolderChangedEventArgs e)
        => Guard("ManagedFolderRemoved", () => Keys(folders: [e.Folder.Path]));

    private void OnSeriesChanged(object? sender, SeriesInfoUpdatedEventArgs e)
        => Guard("Series" + e.Reason, () => e.SeriesInfo switch
        {
            IShokoSeries series => Keys(anime: [series.AnidbAnimeID]),
            { } other when other.Source == MetadataSource.TMDB => Keys(tmdb: [other.ID.ID]),
            _ => DirtyKeys.None,
        });

    private void OnMovieChanged(object? sender, MovieInfoUpdatedEventArgs e)
        => Guard("Movie" + e.Reason, () => Keys(anime: e.MovieInfo.ShokoSeries.Select(series => series.AnidbAnimeID)));

    private void OnLinksChanged(object? sender, MetadataLinksChangedEventArgs e)
        => Guard("LinksChanged/" + e.Reason, () =>
        {
            var tmdb = e.Changes.Where(change => change.Source == MetadataSource.TMDB).ToList();

            // Both the show a link now points into and the one it left are re-rendered.
            var shows = tmdb
                .SelectMany(change => new[] { change.ProviderID, change.PreviousProviderID })
                .OfType<MetadataGuid>()
                .Select(ShowOf)
                .OfType<string>();
            return Keys(anime: tmdb.Select(change => change.AnidbAnimeID), tmdb: shows);
        });

    private void OnPreferredOrderingChanged(object? sender, PreferredOrderingChangedEventArgs e)
        => Guard("PreferredOrderingChanged", () => e.SeriesID.Source == MetadataSource.TMDB ? Keys(tmdb: [e.SeriesID.ID]) : DirtyKeys.None);

    private void OnEpisodeHiddenChanged(object? sender, EpisodeHiddenChangedEventArgs e)
        => Guard("EpisodeHiddenChanged", () => metadataService.GetEpisode(e.EpisodeID) switch
        {
            IShokoEpisode episode => Keys(anime: [episode.Series.AnidbAnimeID]),
            { } episode => Keys(anime: episode.ShokoEpisodes.Select(shokoEpisode => shokoEpisode.Series.AnidbAnimeID)),
            null => DirtyKeys.None,
        });

    private void OnConfigurationSaved(object? sender, ConfigurationSavedEventArgs<ShokoScraperConfig> e)
        => Guard("ConfigurationSaved", () =>
        {
            logger.LogInformation("Shoko Scraper: settings saved ({Changed}).", string.Join(", ", e.ChangedPaths));

            if (RerendersOnSave(e.ChangedPaths) && e.Configuration.Enabled)
            {
                logger.LogInformation("Shoko Scraper: the change affects what is written; re-rendering every series.");
                worker.EnqueueEverything();
            }

            return DirtyKeys.None;
        }, log: false);

    /// <summary>
    ///   Whether a settings save re-renders every series: a change to what is rendered, or where, does; timing and
    ///   fanart.tv changes do not. Nor does the plugin's own once-only save of the artwork default at first start
    ///   (<see cref="ShokoScraperConfig.ArtworkDefaultApplied"/>): on a new install it turns artwork on, and
    ///   re-rendering then would write the whole library before the user could turn on Dry run.
    /// </summary>
    internal static bool RerendersOnSave(IEnumerable<string> changedPaths)
    {
        var changed = changedPaths.ToList();
        if (changed.Any(path => IsSetting(path, nameof(ShokoScraperConfig.ArtworkDefaultApplied))))
            return false;
        return changed.Any(path => !ShokoScraperConfig.NoOutputEffect.Any(name => IsSetting(path, name)));
    }

    // A changed path names the setting, or an item or member of it: "ImageLanguages", "ImageLanguages[0]".
    internal static bool IsSetting(string path, string name)
        => path.StartsWith(name, StringComparison.OrdinalIgnoreCase)
            && (path.Length == name.Length || path[name.Length] is '[' or '.');

    /// <summary>
    ///   Runs a handler: skips it when the plugin is off, logs what it would queue, and swallows any exception so a
    ///   bug here can never break the Shoko job that raised the event.
    /// </summary>
    private void Guard(string eventName, Func<DirtyKeys> handler, bool log = true)
    {
        try
        {
            if (log && !configurationProvider.Load().Enabled)
                return;
            var keys = handler();
            if (!log || keys.IsEmpty)
                return;
            logger.LogDebug("Shoko Scraper: {Event} -> queued {Keys}", eventName, keys);
            worker.Enqueue(keys.ToQueueKeys());
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Shoko Scraper: failed to handle {Event}; the event is ignored.", eventName);
        }
    }

    private static DirtyKeys Keys(IEnumerable<int>? anime = null, IEnumerable<string>? tmdb = null, IEnumerable<string>? folders = null)
        => new(
            (anime ?? []).Where(id => id > 0).ToHashSet(),
            (tmdb ?? []).ToHashSet(StringComparer.Ordinal),
            (folders ?? []).ToHashSet(StringComparer.Ordinal));

    // An image was downloaded, changed or removed: every show using it is re-checked (artwork bible, milestone A4).
    private void OnImage(object? sender, ImageEventArgs e)
        => Guard("Image", () => ArtworkKeys(e.Image.GetCrossReferences().Select(xref => xref.EntityID)));

    // An image was linked, unlinked, or set as preferred for an entity.
    private void OnImageCrossReference(object? sender, ImageCrossReferenceEventArgs e)
        => Guard("ImageCrossReference", () => ArtworkKeys([e.ImageCrossReference.EntityID]));

    /// <summary>The shows behind the entities an image belongs to. Nothing while artwork is off.</summary>
    private DirtyKeys ArtworkKeys(IEnumerable<MetadataGuid> entities)
        => configurationProvider.Load().ArtworkEnabled ? ArtworkKeysOf(entities, metadataService) : DirtyKeys.None;

    /// <summary>The shows behind image entities: TMDB shows, seasons, episodes and films, AniDB entries, Shoko series and episodes.</summary>
    internal static DirtyKeys ArtworkKeysOf(IEnumerable<MetadataGuid> entities, IMetadataService metadataService)
    {
        var anime = new HashSet<int>();
        var shows = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in entities.Distinct())
        {
            if (id.Source == MetadataSource.TMDB)
            {
                if (id.EntityType == MetadataEntityType.Series)
                    shows.Add(id.ID);
                else if (id.EntityType == MetadataEntityType.Season && metadataService.GetSeason(id) is { } season)
                    shows.Add(season.SeriesID.ID);
                else if (id.EntityType == MetadataEntityType.Episode && metadataService.GetEpisode(id) is { } episode)
                    shows.Add(episode.SeriesID.ID);
                else if (id.EntityType == MetadataEntityType.Movie && metadataService.GetMovie(id) is { } movie)
                    anime.UnionWith(movie.ShokoSeries.Select(series => series.AnidbAnimeID));
            }
            else if (id.Source == MetadataSource.AniDB && id.EntityType == MetadataEntityType.Series)
            {
                anime.UnionWith(AnidbAnimeIdsOf([id]));
            }
            else if (id.Source == MetadataSource.Shoko)
            {
                switch (metadataService.GetEntry(id))
                {
                    case IShokoSeries series:
                        anime.Add(series.AnidbAnimeID);
                        break;
                    case IShokoEpisode episode:
                        anime.Add(episode.Series.AnidbAnimeID);
                        break;
                }
            }
        }

        return Keys(anime: anime, tmdb: shows);
    }

    /// <summary>A TMDB link names an episode, movie or show; the show of an episode is looked up in the store.</summary>
    private string? ShowOf(MetadataGuid id)
    {
        if (id.Source != MetadataSource.TMDB)
            return null;
        if (id.EntityType == MetadataEntityType.Series)
            return id.ID;
        if (id.EntityType == MetadataEntityType.Episode && metadataService.GetEpisode(id) is { } episode)
            return episode.SeriesID.ID;
        return null;
    }

    private static IEnumerable<int> AnidbAnimeIdsOf(IEnumerable<MetadataGuid> ids)
        => ids
            .Where(id => id.Source == MetadataSource.AniDB && id.EntityType == MetadataEntityType.Series)
            .Select(id => int.TryParse(id.ID, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0);

    private static string FolderOf(string path) => System.IO.Path.GetDirectoryName(path) ?? path;

    private static string FileNames(IVideo video) => string.Join(", ", video.Files.Select(file => file.FileName));
}
