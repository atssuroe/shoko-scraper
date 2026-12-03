using System;
using System.Threading;
using System.Threading.Tasks;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;
using ShokoScraper.Plugin.Sync;

namespace ShokoScraper.Plugin.Actions;

/// <summary>Re-renders every series (design bible section 8, "Rebuild all sidecars"). Manual only by default.</summary>
public class RebuildAllSidecarsAction(SidecarSync sync, ISidecarSettings settings) : IScheduledAction
{
    /// <inheritdoc />
    public string Name => "Shoko Scraper: Rebuild All Sidecars";

    /// <inheritdoc />
    public string? Description => "Re-renders the .plexmatch and NFO files of every series and writes only the ones that changed.";

    /// <inheritdoc />
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc />
    public Task<ActionValidationResult?> Validate(CancellationToken token)
        => Task.FromResult(BulkRefusal.For(sync, settings, needsEnabled: true));

    /// <inheritdoc />
    public Task Execute(IProgress<decimal> progress, CancellationToken token) => sync.RebuildAllAsync(progress, token);
}

/// <summary>A dry run over the whole library: what would be written, deleted or is in conflict. Changes nothing.</summary>
public class AuditAllSidecarsAction(SidecarSync sync, ISidecarSettings settings) : IScheduledAction
{
    /// <inheritdoc />
    public string Name => "Shoko Scraper: Audit All Sidecars";

    /// <inheritdoc />
    public string? Description => "Compares what the plugin would write with what is on disk, for every series, without changing anything.";

    /// <inheritdoc />
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc />
    public Task<ActionValidationResult?> Validate(CancellationToken token)
        => Task.FromResult(BulkRefusal.For(sync, settings, needsEnabled: false));

    /// <inheritdoc />
    public Task Execute(IProgress<decimal> progress, CancellationToken token) => sync.AuditAllAsync(progress, token);
}

/// <summary>Deletes every file the plugin wrote that still carries its marker, and empties the ledger.</summary>
public class PurgeAllSidecarsAction(SidecarSync sync, ISidecarSettings settings) : IScheduledAction
{
    /// <inheritdoc />
    public string Name => "Shoko Scraper: Purge All Sidecars";

    /// <inheritdoc />
    public string? Description => "Deletes every .plexmatch and NFO file the plugin wrote. Files edited by hand (marker removed) and files it did not write are left alone.";

    /// <inheritdoc />
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc />
    public bool RequiresConfirmation => true;

    /// <inheritdoc />
    public string? ConfirmationMessage => "Delete every sidecar file Shoko Scraper wrote? Plex and Jellyfin fall back to matching by file name until they are written again.";

    /// <inheritdoc />
    public Task<ActionValidationResult?> Validate(CancellationToken token)
        => Task.FromResult(BulkRefusal.For(sync, settings, needsEnabled: false));

    /// <inheritdoc />
    public Task Execute(IProgress<decimal> progress, CancellationToken token) => sync.PurgeAllAsync(token);
}

/// <summary>Deletes every image the plugin copied that is still exactly as written; text files stay (artwork bible section 10).</summary>
public class PurgeArtworkAction(SidecarSync sync, ISidecarSettings settings) : IScheduledAction
{
    /// <inheritdoc />
    public string Name => "Shoko Scraper: Purge Artwork";

    /// <inheritdoc />
    public string? Description => "Deletes every poster, backdrop, logo, banner and still the plugin copied. Images you replaced by hand stay, and so do the .plexmatch and NFO files.";

    /// <inheritdoc />
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc />
    public bool RequiresConfirmation => true;

    /// <inheritdoc />
    public string? ConfirmationMessage => "Delete every image Shoko Scraper copied next to the media? Turn off 'Write artwork' first, or the next change to a show copies its images again.";

    /// <inheritdoc />
    public Task<ActionValidationResult?> Validate(CancellationToken token)
        => Task.FromResult(BulkRefusal.For(sync, settings, needsEnabled: false));

    /// <inheritdoc />
    public Task Execute(IProgress<decimal> progress, CancellationToken token) => sync.PurgeArtworkAsync(token);
}

internal static class BulkRefusal
{
    public static ActionValidationResult? For(SidecarSync sync, ISidecarSettings settings, bool needsEnabled)
    {
        if (sync.IsBulkRunning)
            return new ActionValidationResult("Another rebuild, audit or purge is already running.");
        if (needsEnabled && !settings.Current.Enabled)
            return new ActionValidationResult("Shoko Scraper is disabled in its settings.");
        return null;
    }
}
