using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Providers;
using Shoko.Abstractions.Metadata.Services;
using ShokoScraper.Core.Fanart;
using ShokoScraper.Plugin.Sync;

namespace ShokoScraper.Plugin.Fanart;

/// <summary>
///   Tells Shoko which fanart.tv images exist for a TMDB show or movie (artwork bible section 15). Shoko calls it from
///   its own image jobs and downloads the images itself, through the template URL registered here, under its image
///   settings for the fanart.tv source. Shoko builds the one instance at start-up through dependency injection.
/// </summary>
public sealed class FanartImageContributor : IMetadataImageContributor
{
    private static readonly TimeSpan KeyWarningInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan FailureWarningInterval = TimeSpan.FromHours(1);

    private readonly FanartClient _client;
    private readonly ISidecarSettings _settings;
    private readonly ILogger<FanartImageContributor> _logger;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private DateTimeOffset _lastKeyWarning = DateTimeOffset.MinValue;
    private DateTimeOffset _lastFailureWarning = DateTimeOffset.MinValue;

    /// <summary>Creates the contributor and registers fanart.tv's template URL with Shoko.</summary>
    public FanartImageContributor(FanartClient client, ISidecarSettings settings, IImageManager imageManager, ILogger<FanartImageContributor> logger, TimeProvider time)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
        _time = time;

        // Kept in memory by Shoko, so it is registered on every start; Shoko builds contributors before any image job runs.
        try
        {
            imageManager.RegisterTemplateUrl(Source, FanartParser.TemplateUrl);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Shoko Scraper: could not register fanart.tv's image address with Shoko; its images cannot be downloaded.");
        }
    }

    /// <inheritdoc />
    public string Name => "fanart.tv (Shoko Scraper)";

    /// <inheritdoc />
    public string Description => "Banners and, if chosen in Shoko Scraper's settings, logos, backgrounds and posters from fanart.tv for TMDB shows and movies. Needs your fanart.tv personal API key.";

    /// <inheritdoc />
    public MetadataSource Source => FanartSource.Source;

    /// <inheritdoc />
    public MetadataEntityScope Scope { get; } = MetadataEntityScope.FromPairs(
    [
        (MetadataSource.TMDB, MetadataEntityType.Series),
        (MetadataSource.TMDB, MetadataEntityType.Movie),
    ]);

    /// <inheritdoc />
    public int? MaxConcurrentJobs => 1;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ImageCandidate>?> GetImages(IMetadata entity, CancellationToken cancellationToken)
    {
        var config = _settings.Current;
        if (!config.FanartEnabled)
            return null;

        var id = entity.ID;
        if (id.Source != MetadataSource.TMDB)
            return null;
        FanartKind? kind = id.EntityType == MetadataEntityType.Series ? FanartKind.Tv
            : id.EntityType == MetadataEntityType.Movie ? FanartKind.Movie
            : null;
        if (kind is null)
            return null;

        var keys = config.ToFanartKeys();
        if (!keys.HasAny)
            return null;

        var result = await _client.GetAsync(kind.Value, id.ID, keys, cancellationToken).ConfigureAwait(false);
        switch (result.Outcome)
        {
            case FanartOutcome.Found:
                var candidates = result.Images
                    .Where(image => config.WantsFanart(image.Art))
                    .Select(ToCandidate)
                    .ToList();
                _logger.LogDebug("Shoko Scraper: fanart.tv has {Count} wanted images for {Entity} ({Total} in all).", candidates.Count, id, result.Images.Count);
                return candidates;

            case FanartOutcome.NotFound:
                _logger.LogDebug("Shoko Scraper: fanart.tv has nothing for {Entity}.", id);
                return [];

            case FanartOutcome.Unauthorized:
                if (Due(ref _lastKeyWarning, KeyWarningInterval))
                    _logger.LogWarning("Shoko Scraper: fanart.tv refused the API key ({Detail}). Check the key on the plugin page; fanart.tv images are skipped until then.", result.Detail);
                return null;

            case FanartOutcome.RateLimited:
                _logger.LogDebug("Shoko Scraper: fanart.tv asked to slow down; skipping {Entity} ({Detail}).", id, result.Detail);
                return null;

            case FanartOutcome.Failed:
                if (Due(ref _lastFailureWarning, FailureWarningInterval))
                    _logger.LogWarning("Shoko Scraper: fanart.tv lookup failed for {Entity} ({Detail}); its fanart.tv images are left as they are.", id, result.Detail);
                else
                    _logger.LogDebug("Shoko Scraper: fanart.tv lookup failed for {Entity} ({Detail}).", id, result.Detail);
                return null;

            default:
                return null;
        }
    }

    internal static ImageCandidate ToCandidate(FanartImage image) => new()
    {
        ResourceID = image.ResourceId,
        ImageType = image.Art switch
        {
            FanartArt.Banner => ImageEntityType.Banner,
            FanartArt.Logo => ImageEntityType.Logo,
            FanartArt.Backdrop => ImageEntityType.Backdrop,
            _ => ImageEntityType.Primary,
        },
        LanguageCode = image.Language,
        RatingVotes = image.Likes,
        Width = image.Width,
        Height = image.Height,
    };

    private bool Due(ref DateTimeOffset last, TimeSpan interval)
    {
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            if (now - last < interval)
                return false;
            last = now;
            return true;
        }
    }
}
