using System.Collections.Generic;

namespace ShokoScraper.Core.Fanart;

/// <summary>What kind of entry is looked up on fanart.tv.</summary>
public enum FanartKind
{
    /// <summary>A TV show, looked up by its TMDB ID.</summary>
    Tv,

    /// <summary>A movie, looked up by its TMDB ID.</summary>
    Movie,
}

/// <summary>The role an image plays, in the terms Shoko's image types use (artwork bible section 15).</summary>
public enum FanartArt
{
    /// <summary>A wide banner (<c>tvbanner</c>, <c>moviebanner</c>).</summary>
    Banner,

    /// <summary>A transparent logo (<c>hdtvlogo</c>, <c>clearlogo</c>, <c>hdmovielogo</c>, <c>movielogo</c>).</summary>
    Logo,

    /// <summary>A background (<c>showbackground</c>, <c>show4kbackground</c>, <c>moviebackground</c>, <c>movie4kbackground</c>).</summary>
    Backdrop,

    /// <summary>A poster (<c>tvposter</c>, <c>movieposter</c>).</summary>
    Poster,
}

/// <summary>One image fanart.tv returned, mapped and checked.</summary>
/// <param name="Id">fanart.tv's image ID.</param>
/// <param name="FanartType">fanart.tv's type key, e.g. <c>tvbanner</c>.</param>
/// <param name="Art">The role it maps to.</param>
/// <param name="ResourceId">The image URL with <see cref="FanartParser.AssetPrefix"/> removed; at most 128 characters.</param>
/// <param name="Language">ISO 639-1 code of the text in the image, or null for none (<c>00</c>).</param>
/// <param name="Likes">fanart.tv likes, when given.</param>
/// <param name="Width">Width of the full-size image, when given.</param>
/// <param name="Height">Height of the full-size image, when given.</param>
public sealed record FanartImage(string Id, string FanartType, FanartArt Art, string ResourceId, string? Language, int? Likes, int? Width, int? Height);

/// <summary>The user's fanart.tv keys. Never logged, never put in a URL.</summary>
/// <param name="PersonalKey">The personal key, sent as <c>client-key</c>.</param>
/// <param name="ProjectKey">An optional project key, sent as <c>api-key</c>.</param>
public sealed record FanartKeys(string? PersonalKey, string? ProjectKey)
{
    /// <summary>Whether any key is set.</summary>
    public bool HasAny => !string.IsNullOrWhiteSpace(PersonalKey) || !string.IsNullOrWhiteSpace(ProjectKey);

    /// <inheritdoc />
    public override string ToString() => $"FanartKeys(personal: {(string.IsNullOrWhiteSpace(PersonalKey) ? "none" : "set")}, project: {(string.IsNullOrWhiteSpace(ProjectKey) ? "none" : "set")})";
}

/// <summary>How a lookup ended.</summary>
public enum FanartOutcome
{
    /// <summary>fanart.tv answered with images (possibly none of the wanted types).</summary>
    Found,

    /// <summary>fanart.tv has nothing for this ID (HTTP 404).</summary>
    NotFound,

    /// <summary>No key is set; no request was made.</summary>
    NoKey,

    /// <summary>fanart.tv refused the key (HTTP 401 or 403).</summary>
    Unauthorized,

    /// <summary>fanart.tv asked to slow down (HTTP 429), or the client is still waiting out an earlier 429.</summary>
    RateLimited,

    /// <summary>Anything else: a network error, a timeout, another status or a body that is not JSON.</summary>
    Failed,
}

/// <summary>The result of one lookup.</summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="Images">The images, for <see cref="FanartOutcome.Found"/>; empty otherwise.</param>
/// <param name="Detail">A short reason for a failure, safe to log (never holds a key).</param>
public sealed record FanartResult(FanartOutcome Outcome, IReadOnlyList<FanartImage> Images, string? Detail = null)
{
    internal static FanartResult Of(FanartOutcome outcome, string? detail = null) => new(outcome, [], detail);
}
