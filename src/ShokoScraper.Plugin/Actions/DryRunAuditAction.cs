using System.Threading;
using System.Threading.Tasks;
using Shoko.Abstractions.Actions;
using ShokoScraper.Plugin.Shoko;

namespace ShokoScraper.Plugin.Actions;

/// <summary>
///   The dry-run audit as a series action, for API clients and for Web UI versions that list plugin actions. The
///   Web UI current at 6.0 does not, so the plugin's own page (<c>/plugin/shoko-scraper/</c>) is the usual way in.
/// </summary>
public class DryRunAuditAction(AuditService audit) : SeriesAction
{
    /// <inheritdoc />
    public override string Name => "Shoko Scraper: Dry-Run Audit";

    /// <inheritdoc />
    public override string? Description => "Lists the .plexmatch and NFO files the plugin would write for this series and its TMDB show, without writing anything.";

    /// <inheritdoc />
    public override ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc />
    public override ActionPermission Permission => ActionPermission.Admin;

    /// <inheritdoc />
    public override Task Execute(CancellationToken token = default)
    {
        audit.Audit(Series, token);
        return Task.CompletedTask;
    }
}
