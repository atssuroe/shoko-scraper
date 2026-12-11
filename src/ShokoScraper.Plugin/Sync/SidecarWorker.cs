using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Metadata.Services;
using ShokoScraper.Core.Sync;

namespace ShokoScraper.Plugin.Sync;

/// <summary>
///   The background loop (design bible section 8): takes dirty keys from the event bridge, waits for each show to go
///   quiet, and hands them to <see cref="SidecarSync"/>. Starts only once Shoko has opened its database; no timers run
///   while nothing is queued.
/// </summary>
public sealed class SidecarWorker(
    DebounceQueue queue,
    SidecarSync sync,
    LedgerStore ledgerStore,
    ISystemService systemService,
    IMetadataService metadataService,
    ISidecarSettings settings,
    TimeProvider clock,
    ILogger<SidecarWorker> logger,
    global::Shoko.Abstractions.Config.ConfigurationProvider<ShokoScraperConfig> configurationProvider) : BackgroundService
{
    private static readonly TimeSpan RetryAfterError = TimeSpan.FromMinutes(1);
    private readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>Keys waiting.</summary>
    public int QueueLength => queue.Count;

    /// <summary>Marks keys dirty. Never blocks.</summary>
    public void Enqueue(IEnumerable<string> keys)
    {
        queue.Touch(keys);
        Wake();
    }

    /// <summary>Queues every series Shoko has.</summary>
    public void EnqueueEverything()
        => Enqueue(metadataService.GetAllShokoSeries().Select(series => "anidb:" + series.AnidbAnimeID.ToString(CultureInfo.InvariantCulture)));

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await WaitForServerStart(stoppingToken).ConfigureAwait(false);
        ApplyArtworkDefault();

        // Rebuilds and audits run outside this loop; their re-checks come back here.
        sync.RecheckSink = rechecks =>
        {
            foreach (var (key, after) in rechecks)
                queue.Schedule(key, clock.GetUtcNow() + after);
            Wake();
        };
        _ = ledgerStore.Ledger;
        if (settings.Current is { Enabled: true, RebuildOnStartup: true })
        {
            logger.LogInformation("Shoko Scraper: rebuilding every series at startup (setting).");
            EnqueueEverything();
        }

        logger.LogInformation("Shoko Scraper: worker started.");
        while (!stoppingToken.IsCancellationRequested)
        {
            var config = settings.Current;
            var debounce = TimeSpan.FromSeconds(Math.Max(0, config.DebounceSeconds));
            var maxDelay = TimeSpan.FromSeconds(Math.Max(1, config.MaxDelaySeconds));
            var ready = queue.TakeReady(debounce, maxDelay);
            if (ready.Count > 0)
            {
                if (config.Enabled)
                    await Process(ready, config.LinkGraceMinutes, stoppingToken).ConfigureAwait(false);
                else
                    logger.LogDebug("Shoko Scraper: disabled; dropped {Count} queued key(s).", ready.Count);
                continue;
            }

            var wait = queue.NextDue(debounce, maxDelay) is { } due ? due - clock.GetUtcNow() : Timeout.InfiniteTimeSpan;
            if (wait != Timeout.InfiniteTimeSpan && wait < TimeSpan.Zero)
                wait = TimeSpan.Zero;
            try
            {
                await _wake.WaitAsync(wait, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    // A burst (a settings change, a rebuild at startup, many re-checks falling due) goes in batches like a rebuild:
    // events slip in between, the ledger is saved after each, and a failure retries only its own batch.
    internal async Task Process(IReadOnlyList<string> keys, int graceMinutes, CancellationToken token)
    {
        // One wake-up shares one copy budget across its batches; what it leaves is re-checked in a later wake-up.
        var burst = sync.StartBurst();
        foreach (var batch in keys.Chunk(SidecarSync.BatchSize))
        {
            if (token.IsCancellationRequested)
                return;
            await ProcessBatch(burst, batch, graceMinutes, token).ConfigureAwait(false);
        }
    }

    private async Task ProcessBatch(SidecarSync.Burst burst, IReadOnlyList<string> keys, int graceMinutes, CancellationToken token)
    {
        try
        {
            var outcome = await burst.SyncAsync(keys, token).ConfigureAwait(false);

            // Shows held back by pending files are looked at again; the link event usually comes first.
            var recheck = TimeSpan.FromSeconds(Math.Clamp(graceMinutes * 60, 5, 60));
            foreach (var anime in outcome.DeferredAnime)
                queue.Schedule("anidb:" + anime.ToString(CultureInfo.InvariantCulture), clock.GetUtcNow() + recheck);

            // Artwork left by the byte budget, or waiting on Shoko's downloads (the image event usually comes first).
            foreach (var (key, after) in outcome.Rechecks ?? [])
                queue.Schedule(key, clock.GetUtcNow() + after);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Shoko Scraper: sync of {Keys} failed; retrying in a minute.", string.Join(", ", keys));
            foreach (var key in keys)
                queue.Schedule(key, clock.GetUtcNow() + RetryAfterError);
        }
    }

    /// <summary>
    ///   Once, at the first start of a build with artwork: on for a new install (nothing ever written here), off after
    ///   an upgrade (artwork bible section 9).
    /// </summary>
    internal void ApplyArtworkDefault()
    {
        try
        {
            var config = configurationProvider.Load(copy: true);
            if (!ApplyArtworkDefault(config, ledgerStore.HasFile))
                return;
            if (config.ArtworkEnabled)
            {
                logger.LogInformation("Shoko Scraper: new install, so artwork is on: posters, backdrops and episode stills Shoko has downloaded are copied next to the media. Turn it off on the plugin page if you do not want it.");
            }
            else
            {
                logger.LogInformation("Shoko Scraper: artwork is available and stays off after the upgrade; turn on 'Write artwork' on the plugin page to copy Shoko's images next to the media.");
            }

            configurationProvider.Save(config);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Shoko Scraper: could not apply the artwork default; artwork keeps its current setting.");
        }
    }

    /// <summary>
    ///   The once-only artwork default: on when nothing was ever written on this server (a new install), off otherwise.
    ///   Returns whether the settings changed and need saving.
    /// </summary>
    internal static bool ApplyArtworkDefault(ShokoScraperConfig config, bool hasLedgerFile)
    {
        if (config.ArtworkDefaultApplied)
            return false;
        config.ArtworkDefaultApplied = true;
        if (!hasLedgerFile)
            config.ArtworkEnabled = true;
        return true;
    }

    private void Wake()
    {
        try
        {
            if (_wake.CurrentCount == 0)
                _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already awake.
        }
    }

    private async Task WaitForServerStart(CancellationToken token)
    {
        if (systemService.IsStarted)
            return;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStarted(object? sender, EventArgs e) => started.TrySetResult();
        systemService.Started += OnStarted;
        try
        {
            if (systemService.IsStarted)
                return;
            await started.Task.WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            systemService.Started -= OnStarted;
        }
    }
}
