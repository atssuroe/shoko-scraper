using System;
using System.IO;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Sync;
using ShokoScraper.Plugin.Shoko;

namespace ShokoScraper.Plugin.Sync;

/// <summary>Where the plugin's settings come from; an interface so the sync engine can be tested without Shoko.</summary>
public interface ISidecarSettings
{
    /// <summary>The current settings. Read at the point of use, never cached.</summary>
    ShokoScraperConfig Current { get; }
}

/// <summary>The settings as Shoko stores them.</summary>
public sealed class ProviderSettings(ConfigurationProvider<ShokoScraperConfig> provider) : ISidecarSettings
{
    /// <inheritdoc />
    public ShokoScraperConfig Current => provider.Load();
}

/// <summary>
///   Holds the ownership ledger (design bible section 8) and its file, <c>ledger.json</c> in the plugin's data folder.
///   Loaded on first use. A ledger that cannot be read is set aside and replaced by an empty one: with an empty ledger
///   the plugin overwrites nothing (files on disk count as foreign) and only adopts files byte-identical to what it
///   would write, so losing it is safe.
/// </summary>
public sealed class LedgerStore(Func<string> pathFactory, IFileSystem fileSystem, ILogger<LedgerStore> logger)
{
    private readonly object _lock = new();
    private Ledger? _ledger;

    /// <summary>The ledger.</summary>
    public Ledger Ledger
    {
        get
        {
            lock (_lock)
                return _ledger ??= Load();
        }
    }

    /// <summary>Whether the ledger file exists, i.e. the plugin has written something on this server before.</summary>
    public bool HasFile => fileSystem.FileExists(pathFactory());

    /// <summary>Saves the ledger.</summary>
    public void Save()
    {
        lock (_lock)
        {
            if (_ledger is null)
                return;
            try
            {
                _ledger.Save(fileSystem, pathFactory());
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogError(exception, "Shoko Scraper: could not save the ledger; it is kept in memory and saved again after the next change.");
            }
        }
    }

    private Ledger Load()
    {
        var path = pathFactory();
        try
        {
            var ledger = Ledger.Load(fileSystem, path, LibraryPaths.Rules);
            logger.LogInformation("Shoko Scraper: ledger loaded, {Count} owned file(s).", ledger.Count);
            return ledger;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
        {
            var aside = path + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                fileSystem.Replace(path, aside);
            }
            catch (Exception moveException) when (moveException is IOException or UnauthorizedAccessException)
            {
                aside = "(could not be moved)";
            }

            logger.LogError(exception, "Shoko Scraper: the ledger could not be read and was set aside as {Aside}. Starting empty: existing files are left alone, and identical ones are adopted again.", aside);
            return new Ledger(LibraryPaths.Rules);
        }
    }
}
