using Shoko.Abstractions.Metadata;

namespace ShokoScraper.Plugin.Fanart;

/// <summary>
///   The metadata source fanart.tv's images are kept under in Shoko. Shoko closes source registration once every
///   plugin is set up, so the static constructor must run during <c>RegisterServices</c>, which touches
///   <see cref="Source"/>.
/// </summary>
public static class FanartSource
{
    /// <summary>The source's value, as it shows in Shoko's settings and image lists.</summary>
    public const string Value = "fanart-tv";

    /// <summary>The registered source.</summary>
    public static MetadataSource Source { get; } = MetadataSource.Register(
        "fanart.tv",
        Value,
        ["fanart", "fanarttv"],
        false,
        "Artwork from fanart.tv, added by the Shoko Scraper plugin with your own API key.");
}
