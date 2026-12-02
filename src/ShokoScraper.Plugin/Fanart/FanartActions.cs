using System;
using System.Threading;
using System.Threading.Tasks;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.ScheduledActions;
using ShokoScraper.Plugin.Sync;

namespace ShokoScraper.Plugin.Fanart;

/// <summary>
///   Asks Shoko to fetch the images of every TMDB show and movie, which runs the fanart.tv contributor for each of
///   them after TMDB's own image job. Images already downloaded are not downloaded again. Use it once after entering a
///   key; afterwards Shoko's normal refreshes keep fanart.tv images current.
/// </summary>
public class FetchFanartImagesAction(IMetadataRefreshService refreshService, ISidecarSettings settings) : IScheduledAction
{
    /// <inheritdoc />
    public string Name => "Shoko Scraper: Fetch fanart.tv Images";

    /// <inheritdoc />
    public string? Description => "Queues Shoko's image jobs for every TMDB show and movie, so fanart.tv images are added for the whole library. Images already downloaded are kept.";

    /// <inheritdoc />
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc />
    public Task<ActionValidationResult?> Validate(CancellationToken token)
    {
        var config = settings.Current;
        if (!config.FanartEnabled)
            return Task.FromResult<ActionValidationResult?>(new("fanart.tv is turned off in Shoko Scraper's settings."));
        if (!config.ToFanartKeys().HasAny)
            return Task.FromResult<ActionValidationResult?>(new("Enter a fanart.tv API key in Shoko Scraper's settings first."));
        return Task.FromResult<ActionValidationResult?>(null);
    }

    /// <inheritdoc />
    public Task Execute(IProgress<decimal> progress, CancellationToken token)
        => refreshService.DownloadAllImages(MetadataSource.TMDB, false, progress, token);
}
