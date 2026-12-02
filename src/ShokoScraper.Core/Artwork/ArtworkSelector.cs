using System;
using System.Collections.Generic;
using System.Linq;

namespace ShokoScraper.Core.Artwork;

/// <summary>
///   Chooses at most one image per slot (artwork bible section 4). Pure and deterministic: the same candidates and
///   options always give the same image, so output never flips between passes.
/// </summary>
public static class ArtworkSelector
{
    /// <summary>Chooses the image for one slot.</summary>
    /// <param name="slot">The slot.</param>
    /// <param name="candidates">Every image Shoko holds for the slot's entity and type, from any source.</param>
    /// <param name="options">The artwork settings.</param>
    /// <param name="originalLanguage">The show's original language, for the <c>original</c> token.</param>
    public static SlotChoice Choose(ArtSlot slot, IReadOnlyList<ImageInfo> candidates, ArtworkOptions options, string? originalLanguage = null)
    {
        var kind = KindOf(slot);
        var disabled = candidates.Count(image => image.Kind == kind && !image.IsEnabled);
        var ofKind = candidates.Where(image => image.Kind == kind && image.IsEnabled).ToList();
        var writable = ofKind.Where(image => IsWritable(slot, image)).ToList();
        var skipped = ofKind.Count - writable.Count;
        var skippedNote = skipped > 0 ? $"; {skipped} skipped for format ({(IsLogo(slot) ? "a logo must be PNG" : "only JPEG and PNG")})" : "";

        if (writable.Count == 0)
            return new SlotChoice(SlotState.Empty, null, null, (ofKind.Count > 0 ? "no image in a writable format" : disabled > 0 ? "only images disabled in Shoko" : "no image of this type") + skippedNote);

        var tiers = Tiers(options);
        var allowed = writable.Where(image => tiers.Any(tier => tier.Sources.Contains(image.Source))).ToList();
        if (allowed.Count == 0)
            return new SlotChoice(SlotState.Empty, null, null, $"no image from {Describe(options)}" + skippedNote);

        var local = Pick(slot, allowed.Where(image => image.IsLocal).ToList(), tiers, options, originalLanguage);
        if (local is { } chosen)
        {
            // The user's choice is not downloaded yet: write the best local image meanwhile and name the one to fetch.
            var waiting = options.RespectPreferred && !chosen.Image.IsPreferred
                ? allowed.Where(image => image.IsPreferred && !image.IsLocal && PreferredCounts(image, tiers)).OrderBy(image => image.ImageId, StringComparer.Ordinal).FirstOrDefault()
                : null;
            return new SlotChoice(SlotState.Chosen, chosen.Image, waiting, chosen.Reason + (waiting is null ? "" : "; the preferred image is not downloaded yet") + skippedNote);
        }

        // Nothing on disk: say what would be chosen, so it can be requested and an owned file kept meanwhile.
        var missing = Pick(slot, allowed, tiers, options, originalLanguage);
        return new SlotChoice(SlotState.NotLocal, null, missing?.Image, "not downloaded in Shoko yet" + (missing is { } m ? $" ({m.Reason})" : "") + skippedNote);
    }

    /// <summary>The image kind a slot takes.</summary>
    public static ImageKind KindOf(ArtSlot slot) => slot switch
    {
        ArtSlot.ShowPoster or ArtSlot.SeasonPoster or ArtSlot.MoviePoster => ImageKind.Poster,
        ArtSlot.ShowBackdrop or ArtSlot.MovieBackdrop or ArtSlot.EpisodeThumb => ImageKind.Backdrop,
        ArtSlot.ShowLogo or ArtSlot.MovieLogo => ImageKind.Logo,
        ArtSlot.ShowBanner => ImageKind.Banner,
        _ => throw new ArgumentOutOfRangeException(nameof(slot), slot, null),
    };

    /// <summary>Whether the slot is written as <c>clearlogo.png</c> and so needs a PNG.</summary>
    public static bool IsLogo(ArtSlot slot) => slot is ArtSlot.ShowLogo or ArtSlot.MovieLogo;

    private static bool IsWritable(ArtSlot slot, ImageInfo image)
        => IsLogo(slot) ? image.Format == ImageFormat.Png : image.Format is ImageFormat.Jpeg or ImageFormat.Png;

    private sealed record Tier(string Name, IReadOnlySet<ArtSource> Sources);

    // The sources an art-source setting draws from, in order; the first tier with a local image wins.
    private static IReadOnlyList<Tier> Tiers(ArtworkOptions options)
    {
        var all = new HashSet<ArtSource>(Enum.GetValues<ArtSource>());
        var tmdb = new HashSet<ArtSource> { ArtSource.Tmdb };
        var anidb = new HashSet<ArtSource> { ArtSource.Anidb };
        var fanart = new HashSet<ArtSource> { ArtSource.Fanart };
        return options.Source switch
        {
            ArtworkSourceMode.Shoko => [new("Shoko", all)],
            ArtworkSourceMode.Tmdb => options.SourceFallback
                ? [new("TMDB", tmdb), new("AniDB fallback", anidb), new("fanart.tv fallback", fanart)]
                : [new("TMDB", tmdb), new("fanart.tv fallback", fanart)],
            _ => options.SourceFallback
                ? [new("AniDB", anidb), new("TMDB fallback", tmdb), new("fanart.tv fallback", fanart)]
                : [new("AniDB", anidb), new("fanart.tv fallback", fanart)],
        };
    }

    // A preferred image overrides the order when it is from the chosen source (the first tier) or fanart.tv.
    private static bool PreferredCounts(ImageInfo image, IReadOnlyList<Tier> tiers)
        => tiers[0].Sources.Contains(image.Source) || image.Source == ArtSource.Fanart;

    private static string Describe(ArtworkOptions options) => options.Source switch
    {
        ArtworkSourceMode.Shoko => "Shoko",
        ArtworkSourceMode.Tmdb => options.SourceFallback ? "TMDB, AniDB or fanart.tv" : "TMDB or fanart.tv",
        _ => options.SourceFallback ? "AniDB, TMDB or fanart.tv" : "AniDB or fanart.tv",
    };

    private static (ImageInfo Image, string Reason)? Pick(ArtSlot slot, IReadOnlyList<ImageInfo> images, IReadOnlyList<Tier> tiers, ArtworkOptions options, string? originalLanguage)
    {
        if (images.Count == 0)
            return null;

        // 1. The user's choice in Shoko wins when it comes from the chosen source, or from fanart.tv (section 15).
        if (options.RespectPreferred && images.Where(image => image.IsPreferred && PreferredCounts(image, tiers)).OrderBy(image => image.ImageId, StringComparer.Ordinal).FirstOrDefault() is { } preferred)
            return (preferred, $"preferred in Shoko ({Name(preferred.Source)})");

        foreach (var tier in tiers)
        {
            var inTier = images.Where(image => tier.Sources.Contains(image.Source)).ToList();
            if (inTier.Count == 0)
                continue;

            // A fallback tier still honours a choice made among its own images.
            if (options.RespectPreferred && inTier.Where(image => image.IsPreferred).OrderBy(image => image.ImageId, StringComparer.Ordinal).FirstOrDefault() is { } tierPreferred)
                return (tierPreferred, $"preferred in Shoko, {tier.Name}");

            // 2. Under the Shoko setting, Shoko's own default image is what its Web UI shows.
            if (options.Source == ArtworkSourceMode.Shoko && inTier.Where(image => image.IsDefault).OrderBy(image => image.ImageId, StringComparer.Ordinal).FirstOrDefault() is { } fallback)
                return (fallback, $"Shoko's default ({Name(fallback.Source)})");

            // 3. Ranked: language, then rating, votes, size, and the ID last so the order never flips.
            var ranked = inTier
                .OrderBy(image => LanguageRank(slot, image.Language, options, originalLanguage))
                .ThenByDescending(image => image.Rating ?? double.MinValue)
                .ThenByDescending(image => image.Votes ?? int.MinValue)
                .ThenByDescending(image => (long)(image.Width ?? 0) * (image.Height ?? 0))
                .ThenBy(image => image.ImageId, StringComparer.Ordinal)
                .First();
            return (ranked, options.Source == ArtworkSourceMode.Shoko ? $"ranked ({Name(ranked.Source)})" : $"ranked, {tier.Name}");
        }

        return null;
    }

    /// <summary>Lower is better. Text-less stills and backdrops first when asked, then the language order.</summary>
    internal static int LanguageRank(ArtSlot slot, string? language, ArtworkOptions options, string? originalLanguage)
    {
        if (language is null && options.TextlessBackdrops && KindOf(slot) == ImageKind.Backdrop)
            return -1;

        for (var index = 0; index < options.Languages.Count; index++)
        {
            var token = options.Languages[index].Trim();
            if (token.Equals("any", StringComparison.OrdinalIgnoreCase))
                return index;
            if (language is null)
                continue;
            var wanted = token.Equals("original", StringComparison.OrdinalIgnoreCase) ? originalLanguage : token;
            if (wanted is not null && SameLanguage(language, wanted))
                return index;
        }

        return options.Languages.Count;
    }

    private static bool SameLanguage(string a, string b)
        => string.Equals(Primary(a), Primary(b), StringComparison.OrdinalIgnoreCase);

    private static string Primary(string code) => code.Split('-', '_')[0];

    private static string Name(ArtSource source) => source switch
    {
        ArtSource.Tmdb => "TMDB",
        ArtSource.Anidb => "AniDB",
        ArtSource.Fanart => "fanart.tv",
        _ => "other",
    };
}
