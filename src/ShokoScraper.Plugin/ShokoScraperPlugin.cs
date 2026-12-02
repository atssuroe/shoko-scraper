using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Plugin.Models;
using ShokoScraper.Plugin.Fanart;
using ShokoScraper.Plugin.Shoko;
using ShokoScraper.Plugin.Sync;

namespace ShokoScraper.Plugin;

/// <summary>
///   The plugin. Its identity (ID, name, description) is generated from the project's <c>Plugin*</c> properties by
///   <c>Shoko.BuildTools.Targets</c>; this half only registers services. No constructor parameters, ever: Shoko builds
///   this class with <c>Activator.CreateInstance</c> during discovery.
/// </summary>
public partial class ShokoScraperPlugin : IPlugin<ShokoScraperConfig>, IPluginServiceRegistration
{
    /// <summary>
    ///   The plugin's own page, listed in the Web UI under Settings, Plugins. The Web UI of Shoko 6.0 renders no
    ///   settings page for a plugin's configuration class, so the page carries the settings and the dry-run audit.
    /// </summary>
    public IReadOnlyList<PluginPage> GetPages() => [new() { Name = "Shoko Scraper", Url = "/plugin/shoko-scraper" }];

    /// <inheritdoc />
    public static void RegisterServices(IServiceCollection serviceCollection, IApplicationPaths applicationPaths)
    {
        serviceCollection.TryAddSingleton(TimeProvider.System);

        // fanart.tv: the source must be registered now, before Shoko closes registration (artwork bible section 15).
        _ = FanartSource.Source;
        serviceCollection.AddSingleton(provider => new ShokoScraper.Core.Fanart.FanartClient(
            ShokoScraper.Core.Fanart.FanartClient.CreateHttpClient(), provider.GetRequiredService<TimeProvider>()));
        serviceCollection.AddSingleton<FanartImageContributor>();
        serviceCollection.AddSingleton<IdentityResolver>();
        serviceCollection.AddSingleton<ShowCollector>();
        serviceCollection.AddSingleton<ArtworkResolver>();
        serviceCollection.AddSingleton<ShokoScraper.Core.Sync.IImageSource, ShokoImageSource>();
        serviceCollection.AddSingleton<AuditService>();
        serviceCollection.AddSingleton<ShokoScraper.Plugin.Web.ImageBrowser>();

        serviceCollection.AddSingleton<ISidecarSettings, ProviderSettings>();
        serviceCollection.AddSingleton<ShokoScraper.Core.Sync.IFileSystem, ShokoScraper.Core.Sync.PhysicalFileSystem>();
        serviceCollection.AddSingleton(provider => new LedgerStore(
            () => provider.GetRequiredService<PluginPaths<ShokoScraperPlugin>>().GetDatabaseFile("ledger.json"),
            provider.GetRequiredService<ShokoScraper.Core.Sync.IFileSystem>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<LedgerStore>>()));
        serviceCollection.AddSingleton(provider => new ShokoScraper.Core.Sync.DebounceQueue(provider.GetRequiredService<TimeProvider>()));
        serviceCollection.AddSingleton<SidecarSync>();

        // One object serves as both the singleton and the hosted service.
        serviceCollection.AddSingleton<SidecarWorker>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<SidecarWorker>());
        serviceCollection.AddSingleton<ShokoEventBridge>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<ShokoEventBridge>());
    }
}
