using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace ShokoScraper.Core.Fanart;

/// <summary>
///   Reads a fanart.tv v3.2 TV or movie response (artwork bible section 15; API notes section 8). Pure: no network.
/// </summary>
public static class FanartParser
{
    /// <summary>The URL prefix of full-size images; what follows it is the image's Shoko resource ID.</summary>
    public const string AssetPrefix = "https://assets.fanart.tv/fanart/";

    /// <summary>The template URL Shoko completes a resource ID with.</summary>
    public const string TemplateUrl = AssetPrefix + "{0}";

    /// <summary>Shoko stores a resource ID in 128 characters and refuses longer ones.</summary>
    public const int MaxResourceIdLength = 128;

    private const string LegacyAssetPrefix = "http://assets.fanart.tv/fanart/";

    /// <summary>The fanart.tv types read, per kind, and the role each maps to. Season, clear art and thumb types are left out.</summary>
    public static readonly IReadOnlyDictionary<string, FanartArt> TvTypes = new Dictionary<string, FanartArt>(StringComparer.Ordinal)
    {
        ["tvbanner"] = FanartArt.Banner,
        ["hdtvlogo"] = FanartArt.Logo,
        ["clearlogo"] = FanartArt.Logo,
        ["showbackground"] = FanartArt.Backdrop,
        ["show4kbackground"] = FanartArt.Backdrop,
        ["tvposter"] = FanartArt.Poster,
    };

    /// <inheritdoc cref="TvTypes"/>
    public static readonly IReadOnlyDictionary<string, FanartArt> MovieTypes = new Dictionary<string, FanartArt>(StringComparer.Ordinal)
    {
        ["moviebanner"] = FanartArt.Banner,
        ["hdmovielogo"] = FanartArt.Logo,
        ["movielogo"] = FanartArt.Logo,
        ["moviebackground"] = FanartArt.Backdrop,
        ["movie4kbackground"] = FanartArt.Backdrop,
        ["movieposter"] = FanartArt.Poster,
    };

    /// <summary>
    ///   The images in a response, in fanart.tv's order within each type. Images without an ID or with a URL that is
    ///   not a fanart.tv asset, or whose resource ID would be too long, are skipped; a resource ID seen twice is kept once.
    /// </summary>
    /// <exception cref="JsonException">The body is not a JSON object.</exception>
    public static IReadOnlyList<FanartImage> Parse(string json, FanartKind kind)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("The fanart.tv answer is not a JSON object.");

        var types = kind == FanartKind.Tv ? TvTypes : MovieTypes;
        var images = new List<FanartImage>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (!types.TryGetValue(property.Name, out var art) || property.Value.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var item in property.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || Text(item, "id") is not { Length: > 0 } id
                    || ResourceIdOf(Text(item, "url")) is not { } resourceId
                    || !seen.Add(resourceId))
                    continue;

                images.Add(new FanartImage(
                    id,
                    property.Name,
                    art,
                    resourceId,
                    LanguageOf(Text(item, "lang")),
                    Number(item, "likes"),
                    Number(item, "width") is > 0 and var width ? width : null,
                    Number(item, "height") is > 0 and var height ? height : null));
            }
        }

        return images;
    }

    /// <summary>The resource ID of an asset URL, or null when it is not a usable fanart.tv asset URL.</summary>
    public static string? ResourceIdOf(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        string? rest = null;
        if (url.StartsWith(AssetPrefix, StringComparison.OrdinalIgnoreCase))
            rest = url[AssetPrefix.Length..];
        else if (url.StartsWith(LegacyAssetPrefix, StringComparison.OrdinalIgnoreCase))
            rest = url[LegacyAssetPrefix.Length..];

        if (rest is null || rest.Length == 0 || rest.Length > MaxResourceIdLength || rest.Contains("..", StringComparison.Ordinal)
            || rest.IndexOfAny(['?', '#', '\\', ' ']) >= 0)
            return null;
        return rest;
    }

    private static string? LanguageOf(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang))
            return null;
        lang = lang.Trim().ToLowerInvariant();
        return lang == "00" ? null : lang;
    }

    private static string? Text(JsonElement item, string name)
        => item.TryGetProperty(name, out var value) ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        } : null;

    // fanart.tv sends numbers as strings; a real JSON number is accepted too.
    private static int? Number(JsonElement item, string name)
        => Text(item, name) is { } text && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
}
