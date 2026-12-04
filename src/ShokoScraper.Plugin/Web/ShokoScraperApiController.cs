using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Video.Services;
using Shoko.Abstractions.ScheduledActions.Services;
using ShokoScraper.Plugin.Actions;
using ShokoScraper.Plugin.Fanart;
using ShokoScraper.Plugin.Shoko;
using ShokoScraper.Plugin.Sync;

namespace ShokoScraper.Plugin.Web;

/// <summary>
///   The API behind the plugin's own page: settings, a series search and the dry-run audit. Administrators only.
///   Answers are serialised with System.Text.Json (camelCase, enums as names), so the page sees one stable shape.
/// </summary>
[ApiController]
[Authorize("admin")]
[Route("api/plugin/shoko-scraper")]
[TypeFilter(typeof(ApiExceptionFilter))]
public class ShokoScraperApiController(
    ConfigurationProvider<ShokoScraperConfig> configurationProvider,
    IMetadataService metadataService,
    IVideoService videoService,
    AuditService auditService,
    SidecarSync sync,
    SidecarWorker worker,
    LedgerStore ledgerStore,
    ImageBrowser imageBrowser,
    IScheduledActionService scheduledActions) : ControllerBase
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = false,
    };

    /// <summary>The current settings and the managed folders to choose from.</summary>
    [HttpGet("settings")]
    public IActionResult GetSettings()
        => JsonContent(new
        {
            Settings = MaskSecrets(configurationProvider.Load(copy: true)),
            ManagedFolders = videoService.GetAllManagedFolders()
                .OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase)
                .Select(folder => new { folder.ID, folder.Name, folder.Path }),
        });

    /// <summary>Validates and saves the settings.</summary>
    [HttpPut("settings")]
    public async Task<IActionResult> SaveSettings(CancellationToken token)
    {
        ShokoScraperConfig? settings;
        try
        {
            settings = await JsonSerializer.DeserializeAsync<ShokoScraperConfig>(Request.Body, Json, token);
        }
        catch (JsonException exception)
        {
            return JsonContent(new { Errors = new { Body = new[] { exception.Message } } }, 400);
        }

        if (settings is null)
            return JsonContent(new { Errors = new { Body = new[] { "No settings were sent." } } }, 400);

        RestoreSecrets(settings, configurationProvider.Load());
        var errors = configurationProvider.Validate(settings);
        if (errors.Count > 0)
            return JsonContent(new { Errors = errors }, 400);

        var changed = configurationProvider.Save(settings);
        return JsonContent(new { Saved = true, Changed = changed });
    }

    /// <summary>Series whose title or AniDB ID matches the search, for the audit picker.</summary>
    [HttpGet("series")]
    public IActionResult SearchSeries([FromQuery] string? search, [FromQuery] int limit = 30)
    {
        var config = configurationProvider.Load();
        var text = search?.Trim() ?? "";
        var matches = metadataService.GetAllShokoSeries()
            .Select(series => (Series: series, Title: IdentityResolver.ChooseTitle(series, config.PreferredTitleLanguage)))
            .Where(entry => text.Length == 0
                || entry.Title.Contains(text, StringComparison.OrdinalIgnoreCase)
                || entry.Series.AnidbAnimeID.ToString(System.Globalization.CultureInfo.InvariantCulture) == text)
            .OrderBy(entry => entry.Title, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Clamp(limit, 1, 200))
            .Select(entry => new { AnidbId = entry.Series.AnidbAnimeID, entry.Title, Year = entry.Series.AirDate?.Year, Files = entry.Series.Videos.Count });
        return JsonContent(matches);
    }

    /// <summary>Runs the dry-run audit for one series and returns the report.</summary>
    [HttpPost("audit/{anidbId:int}")]
    public IActionResult Audit(int anidbId, CancellationToken token)
    {
        if (metadataService.GetShokoSeriesByAnidbID(anidbId) is not { } series)
            return JsonContent(new { Errors = new { AnidbId = new[] { $"No series with AniDB ID {anidbId} in Shoko." } } }, 404);
        return JsonContent(auditService.Audit(series, token));
    }

    /// <summary>The series' images by type, for the page's Images view (Shoko 6.0's own tab has no Banners).</summary>
    [HttpGet("images/{anidbId:int}")]
    public IActionResult Images(int anidbId)
    {
        if (metadataService.GetShokoSeriesByAnidbID(anidbId) is not { } series)
            return NoSeries(anidbId);
        var title = IdentityResolver.ChooseTitle(series, configurationProvider.Load().PreferredTitleLanguage);
        return JsonContent(imageBrowser.List(series, title));
    }

    /// <summary>An image's bytes from Shoko's local copy, for the page's thumbnails.</summary>
    [HttpGet("image/{imageId:guid}")]
    public IActionResult Image(Guid imageId)
    {
        if (imageBrowser.Open(imageId) is not { } image)
            return JsonContent(new { Errors = new { Image = new[] { "Shoko has no local copy of this image." } } }, 404);
        Response.Headers.CacheControl = "private, max-age=3600";
        // The browser must not guess a type from the bytes (an SVG sent as a download must stay a download).
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(image.Stream, image.ContentType);
    }

    /// <summary>Makes an image the series' preferred one of its type.</summary>
    [HttpPut("images/{anidbId:int}/preferred/{type}")]
    public IActionResult SetPreferredImage(int anidbId, string type, [FromBody] PreferredImageBody body)
    {
        if (metadataService.GetShokoSeriesByAnidbID(anidbId) is not { } series)
            return NoSeries(anidbId);
        if (ImageBrowser.ParseType(type) is not { } imageType)
            return JsonContent(new { Errors = new { Type = new[] { $"Unknown image type '{type}'." } } }, 400);
        return imageBrowser.SetPreferred(series, imageType, body.ImageId) switch
        {
            ImageRefusal.None => JsonContent(new { Saved = true }),
            ImageRefusal.UnknownImage => JsonContent(new { Errors = new { Image = new[] { "No such image in Shoko." } } }, 404),
            ImageRefusal.NotAvailable => JsonContent(new { Errors = new { Image = new[] { "That image is not downloaded yet; download it first." } } }, 409),
            _ => JsonContent(new { Errors = new { Image = new[] { "That image is not one of this series' images of that type." } } }, 400),
        };
    }

    /// <summary>Clears the series' preferred image of a type.</summary>
    [HttpDelete("images/{anidbId:int}/preferred/{type}")]
    public IActionResult ClearPreferredImage(int anidbId, string type)
    {
        if (metadataService.GetShokoSeriesByAnidbID(anidbId) is not { } series)
            return NoSeries(anidbId);
        if (ImageBrowser.ParseType(type) is not { } imageType)
            return JsonContent(new { Errors = new { Type = new[] { $"Unknown image type '{type}'." } } }, 400);
        return JsonContent(new { Cleared = imageBrowser.ClearPreferred(series, imageType) });
    }

    /// <summary>Asks Shoko to download an image it has not downloaded yet.</summary>
    [HttpPost("image/{imageId:guid}/download")]
    public IActionResult DownloadImage(Guid imageId)
        => imageBrowser.RequestDownload(imageId) == ImageRefusal.None
            ? JsonContent(new { Queued = true })
            : JsonContent(new { Errors = new { Image = new[] { "No such image in Shoko." } } }, 404);

    /// <summary>What the plugin is doing: owned files, queue, bulk run, and the latest show syncs.</summary>
    [HttpGet("status")]
    public IActionResult Status()
    {
        var config = configurationProvider.Load();
        return JsonContent(new
        {
            config.Enabled,
            config.DryRun,
            OwnedFiles = ledgerStore.Ledger.Count,
            Fanart = new { config.FanartEnabled, KeySet = config.ToFanartKeys().HasAny },
            config.Numbering,
            NumberingAdvice = config.NumberingAdvice(),
            Artwork = ArtworkStatus(config),
            Queued = worker.QueueLength,
            BulkRunning = sync.IsBulkRunning,
            LastLibraryAudit = sync.LastLibraryAudit?.At,
            Library = sync.LastLibrary is { } library
                ? new
                {
                    library.At,
                    library.FromAudit,
                    library.Shows,
                    library.OwnedFiles,
                    library.Deferred,
                    Skipped = library.Skipped.Count,
                    PerFolderShows = library.PerFolderShows.Count,
                    Conflicts = library.Conflicts.Count,
                    Failures = library.Failures.Count,
                }
                : null,
            Recent = sync.Recent.Take(50),
        });
    }

    /// <summary>The full lists behind the dashboard counters, from the last rebuild or audit.</summary>
    [HttpGet("library")]
    public IActionResult Library()
        => sync.LastLibrary is { } library
            ? JsonContent(library)
            : JsonContent(new { Errors = new { Library = new[] { "Run Rebuild all or Audit library first." } } }, 404);

    /// <summary>The report of the last library audit.</summary>
    [HttpGet("audit/library")]
    public IActionResult LastLibraryAudit()
        => sync.LastLibraryAudit is { } audit
            ? JsonContent(new { audit.At, Report = audit.Text })
            : JsonContent(new { Errors = new { Audit = new[] { "No library audit has run since Shoko started." } } }, 404);

    /// <summary>
    ///   Starts a bulk action (rebuild, audit, purge or fanart) on Shoko's queue, where its progress shows. The route
    ///   parameter must not be called <c>action</c>: ASP.NET reserves it, and the bad template broke Shoko's whole
    ///   route table in v1.1.0 (RouteTests guards this).
    /// </summary>
    [HttpPost("run/{name}")]
    public async Task<IActionResult> Run(string name, CancellationToken token)
    {
        var info = name.ToLowerInvariant() switch
        {
            "rebuild" => scheduledActions.GetScheduledAction<RebuildAllSidecarsAction>(),
            "audit" => scheduledActions.GetScheduledAction<AuditAllSidecarsAction>(),
            "purge" => scheduledActions.GetScheduledAction<PurgeAllSidecarsAction>(),
            "fanart" => scheduledActions.GetScheduledAction<FetchFanartImagesAction>(),
            "purge-artwork" => scheduledActions.GetScheduledAction<PurgeArtworkAction>(),
            _ => null,
        };
        if (info is null)
            return JsonContent(new { Errors = new { Action = new[] { $"Unknown action '{name}'." } } }, 404);

        var refusal = await scheduledActions.InvokeAsync(info.ID, token);
        return refusal is null
            ? JsonContent(new { Queued = true })
            : JsonContent(new { Errors = new { Action = new[] { refusal.Reason } } }, 409);
    }

    // Owned artwork from the ledger (no disk reads), and the slot counts of the last full rebuild or audit.
    private object ArtworkStatus(ShokoScraperConfig config)
    {
        var images = ledgerStore.Ledger.All().Where(entry => entry.IsImage).ToList();
        return new
        {
            config.ArtworkEnabled,
            Files = images.Count,
            // A hard link takes no extra space.
            Megabytes = Math.Round(images.Where(entry => entry.Kind != ShokoScraper.Core.Sync.LedgerEntryKind.Link).Sum(entry => entry.Size ?? 0) / 1048576.0, 1),
            Empty = sync.LastLibrary?.ArtworkEmpty,
            Waiting = sync.LastLibrary?.ArtworkWaiting,
            LinkFallbackFolders = sync.LinkFallbackFolders,
        };
    }

    /// <summary>
    ///   Replaces every set key with Shoko's masked placeholder, so a key never leaves the server. Shoko's own
    ///   configuration API masks the same properties (they carry <c>[PasswordPropertyText]</c>).
    /// </summary>
    internal static ShokoScraperConfig MaskSecrets(ShokoScraperConfig settings)
    {
        if (!string.IsNullOrEmpty(settings.FanartPersonalKey))
            settings.FanartPersonalKey = ConfigurationSecrets.Sentinel;
        if (!string.IsNullOrEmpty(settings.FanartProjectKey))
            settings.FanartProjectKey = ConfigurationSecrets.Sentinel;
        return settings;
    }

    /// <summary>
    ///   Puts the stored keys back where the page sent the placeholder (or nothing), so saving other settings keeps
    ///   them. An empty string removes a key; anything else replaces it.
    /// </summary>
    internal static void RestoreSecrets(ShokoScraperConfig incoming, ShokoScraperConfig stored)
    {
        incoming.FanartPersonalKey = Restore(incoming.FanartPersonalKey, stored.FanartPersonalKey);
        incoming.FanartProjectKey = Restore(incoming.FanartProjectKey, stored.FanartProjectKey);

        static string Restore(string? sent, string storedValue)
            => sent is null || ConfigurationSecrets.IsMasked(sent) ? storedValue : sent.Trim();
    }

    private ContentResult NoSeries(int anidbId)
        => JsonContent(new { Errors = new { AnidbId = new[] { $"No series with AniDB ID {anidbId} in Shoko." } } }, 404);

    private ContentResult JsonContent(object value, int status = 200)
        => new() { Content = JsonSerializer.Serialize(value, Json), ContentType = "application/json; charset=utf-8", StatusCode = status };
}

/// <summary>Serves the plugin's page. The page holds no data; everything it shows comes from the admin API above.</summary>
[AllowAnonymous]
[Route("plugin/shoko-scraper")]
public class ShokoScraperPageController : ControllerBase
{
    private static readonly Lazy<string> Page = new(() =>
    {
        using var stream = typeof(ShokoScraperPageController).Assembly.GetManifestResourceStream("ShokoScraper.Plugin.Web.index.html")
            ?? throw new InvalidOperationException("The page is missing from the plugin assembly.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    /// <summary>The page.</summary>
    [HttpGet("")]
    public ContentResult Index() => new() { Content = Page.Value, ContentType = "text/html; charset=utf-8" };
}

/// <summary>The body of a "set preferred image" request.</summary>
/// <param name="ImageId">The image's Shoko ID.</param>
public sealed record PreferredImageBody(Guid ImageId);
