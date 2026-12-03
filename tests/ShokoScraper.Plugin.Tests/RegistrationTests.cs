using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.ScheduledActions.Services;
using Shoko.Abstractions.Video.Services;
using ShokoScraper.Plugin.Actions;
using ShokoScraper.Plugin.Shoko;
using ShokoScraper.Plugin.Sync;
using ShokoScraper.Plugin.Web;
using Xunit;

namespace ShokoScraper.Plugin.Tests;

/// <summary>
///   Builds the plugin's services the way Shoko does, with stand-ins for Shoko's own, so a missing or circular
///   registration fails here instead of stopping a real server's start.
/// </summary>
public class RegistrationTests
{
    [Fact]
    public void Every_plugin_service_resolves()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        foreach (var shoko in new[] { typeof(ISystemService), typeof(IVideoService), typeof(IVideoReleaseService), typeof(IMetadataService), typeof(IMetadataLinkingService), typeof(IMetadataOrderingService), typeof(IScheduledActionService), typeof(IConfigurationService), typeof(IImageManager), typeof(IMetadataRefreshService), typeof(IApplicationPaths), typeof(IPluginManager) })
            services.AddSingleton(shoko, ((Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(shoko))!).Object);
        services.AddSingleton(typeof(ConfigurationProvider<>));
        services.AddSingleton(typeof(PluginPaths<>));

        ShokoScraperPlugin.RegisterServices(services, Mock.Of<IApplicationPaths>());
        services.AddTransient<DryRunAuditAction>();
        services.AddTransient<RebuildAllSidecarsAction>();
        services.AddTransient<AuditAllSidecarsAction>();
        services.AddTransient<PurgeAllSidecarsAction>();
        services.AddTransient<PurgeArtworkAction>();
        services.AddTransient<ShokoScraperApiController>();
        services.AddTransient<ShokoScraper.Plugin.Fanart.FetchFanartImagesAction>();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        Assert.Same(provider.GetRequiredService<SidecarWorker>(), Assert.Single(provider.GetServices<IHostedService>(), service => service is SidecarWorker));
        Assert.Contains(provider.GetServices<IHostedService>(), service => service is ShokoEventBridge);
        Assert.NotNull(provider.GetRequiredService<RebuildAllSidecarsAction>());
        Assert.NotNull(provider.GetRequiredService<PurgeAllSidecarsAction>());
        Assert.NotNull(provider.GetRequiredService<PurgeArtworkAction>());

        // Shoko takes the registered singleton as the contributor (GetServiceOrCreateInstance), so there is one client.
        var contributor = provider.GetRequiredService<ShokoScraper.Plugin.Fanart.FanartImageContributor>();
        Assert.Same(contributor, ActivatorUtilities.GetServiceOrCreateInstance(provider, typeof(ShokoScraper.Plugin.Fanart.FanartImageContributor)));
        Assert.NotNull(provider.GetRequiredService<ShokoScraper.Plugin.Fanart.FetchFanartImagesAction>());
        Assert.NotNull(provider.GetRequiredService<ArtworkResolver>());
        Assert.IsType<ShokoImageSource>(provider.GetRequiredService<ShokoScraper.Core.Sync.IImageSource>());

        // AuditService and the API controller take PluginPaths<T>, which only a running server can build;
        // ValidateOnBuild above has already checked that everything they need is registered.
    }
}
