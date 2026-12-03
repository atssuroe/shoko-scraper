using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ShokoScraper.Core.Artwork;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Model;
using ShokoScraper.Core.Render;
using Xunit;

namespace ShokoScraper.Core.Tests;

public class ArtworkSelectorTests
{
    private static readonly ArtworkOptions Shoko = new();
    private static readonly ArtworkOptions Tmdb = new() { Source = ArtworkSourceMode.Tmdb };
    private static readonly ArtworkOptions Anidb = new() { Source = ArtworkSourceMode.Anidb };

    private static ImageInfo Poster(string id, ArtSource source = ArtSource.Tmdb, string? language = "en", double? rating = null, int? votes = null, int? width = null, int? height = null,
        bool preferred = false, bool isDefault = false, bool local = true, bool enabled = true, ImageFormat format = ImageFormat.Jpeg)
        => new(id, ImageKind.Poster, source, format, language, rating, votes, width, height, preferred, isDefault, local, enabled);

    private static string? Chosen(ArtSlot slot, ArtworkOptions options, params ImageInfo[] images)
        => ArtworkSelector.Choose(slot, images, options, "ja").Image?.ImageId;

    [Fact]
    public void Preferred_beats_default_and_ranking()
        => Assert.Equal("b", Chosen(ArtSlot.ShowPoster, Shoko, Poster("a", isDefault: true, rating: 9), Poster("b", preferred: true, rating: 1)));

    [Fact]
    public void Preferred_can_be_ignored_by_setting()
        => Assert.Equal("a", Chosen(ArtSlot.ShowPoster, Shoko with { RespectPreferred = false }, Poster("a", isDefault: true), Poster("b", preferred: true)));

    [Fact]
    public void Under_shoko_the_default_beats_ranking()
        => Assert.Equal("a", Chosen(ArtSlot.ShowPoster, Shoko, Poster("a", isDefault: true, rating: 1), Poster("b", rating: 9)));

    [Fact]
    public void Under_tmdb_the_default_does_not_count()
        => Assert.Equal("b", Chosen(ArtSlot.ShowPoster, Tmdb, Poster("a", isDefault: true, rating: 1), Poster("b", rating: 9)));

    [Fact]
    public void Language_order_goes_configured_then_original_then_any()
    {
        Assert.Equal("en", Chosen(ArtSlot.ShowPoster, Tmdb, Poster("de", language: "de", rating: 9), Poster("ja", language: "ja", rating: 8), Poster("en", language: "en-US", rating: 1)));
        Assert.Equal("ja", Chosen(ArtSlot.ShowPoster, Tmdb, Poster("de", language: "de", rating: 9), Poster("ja", language: "ja", rating: 1)));
        Assert.Equal("de", Chosen(ArtSlot.ShowPoster, Tmdb, Poster("de", language: "de", rating: 9), Poster("none", language: null, rating: 1)));
    }

    [Fact]
    public void Backdrops_and_stills_prefer_no_text_unless_turned_off()
    {
        ImageInfo Backdrop(string id, string? language, double rating) => Poster(id, language: language, rating: rating) with { Kind = ImageKind.Backdrop };
        Assert.Equal("clean", Chosen(ArtSlot.ShowBackdrop, Tmdb, Backdrop("titled", "en", 9), Backdrop("clean", null, 1)));
        Assert.Equal("clean", Chosen(ArtSlot.EpisodeThumb, Tmdb, Backdrop("titled", "en", 9), Backdrop("clean", null, 1)));
        Assert.Equal("titled", Chosen(ArtSlot.ShowBackdrop, Tmdb with { TextlessBackdrops = false }, Backdrop("titled", "en", 9), Backdrop("clean", null, 1)));
    }

    [Fact]
    public void Ties_break_on_rating_votes_size_then_id()
    {
        Assert.Equal("high", Chosen(ArtSlot.ShowPoster, Tmdb, Poster("low", rating: 5), Poster("high", rating: 7)));
        Assert.Equal("many", Chosen(ArtSlot.ShowPoster, Tmdb, Poster("few", rating: 5, votes: 1), Poster("many", rating: 5, votes: 9)));
        Assert.Equal("big", Chosen(ArtSlot.ShowPoster, Tmdb, Poster("small", width: 500, height: 750), Poster("big", width: 1000, height: 1500)));
        Assert.Equal("a", Chosen(ArtSlot.ShowPoster, Tmdb, Poster("b"), Poster("a")));
        Assert.Equal("a", Chosen(ArtSlot.ShowPoster, Tmdb, Poster("a"), Poster("b")));
    }

    [Fact]
    public void Images_not_downloaded_or_disabled_are_never_written()
    {
        var choice = ArtworkSelector.Choose(ArtSlot.ShowPoster, [Poster("remote", rating: 9, local: false), Poster("off", enabled: false), Poster("here", rating: 1)], Tmdb);
        Assert.Equal("here", choice.Image?.ImageId);

        var waiting = ArtworkSelector.Choose(ArtSlot.ShowPoster, [Poster("remote", local: false)], Tmdb);
        Assert.Equal(SlotState.NotLocal, waiting.State);
        Assert.Null(waiting.Image);
        Assert.Equal("remote", waiting.Missing?.ImageId);
    }

    [Fact]
    public void A_preferred_image_not_downloaded_is_named_to_fetch_while_the_best_local_one_is_used()
    {
        var choice = ArtworkSelector.Choose(ArtSlot.ShowPoster, [Poster("wanted", preferred: true, local: false), Poster("meanwhile")], Shoko);
        Assert.Equal(SlotState.Chosen, choice.State);
        Assert.Equal("meanwhile", choice.Image?.ImageId);
        Assert.Equal("wanted", choice.Missing?.ImageId);
    }

    [Fact]
    public void Only_jpeg_and_png_are_written_and_a_logo_must_be_png()
    {
        Assert.Equal("png", Chosen(ArtSlot.ShowPoster, Tmdb, Poster("webp", rating: 9, format: ImageFormat.Other), Poster("png", rating: 1, format: ImageFormat.Png)));
        ImageInfo Logo(string id, ImageFormat format) => Poster(id, format: format) with { Kind = ImageKind.Logo };
        Assert.Null(Chosen(ArtSlot.ShowLogo, Tmdb, Logo("jpeg", ImageFormat.Jpeg), Logo("svg", ImageFormat.Other)));
        Assert.Equal("png", Chosen(ArtSlot.MovieLogo, Tmdb, Logo("jpeg", ImageFormat.Jpeg), Logo("png", ImageFormat.Png)));
    }

    [Fact]
    public void Tmdb_drops_other_sources_but_falls_back_to_anidb_then_fanart()
    {
        Assert.Equal("tmdb", Chosen(ArtSlot.ShowPoster, Tmdb, Poster("anidb", ArtSource.Anidb, rating: 9), Poster("tmdb", rating: 1), Poster("upload", ArtSource.Other, rating: 10)));
        Assert.Equal("anidb", Chosen(ArtSlot.ShowPoster, Tmdb, Poster("anidb", ArtSource.Anidb), Poster("fanart", ArtSource.Fanart)));
        Assert.Equal("fanart", Chosen(ArtSlot.ShowPoster, Tmdb with { SourceFallback = false }, Poster("anidb", ArtSource.Anidb), Poster("fanart", ArtSource.Fanart)));
        Assert.Null(Chosen(ArtSlot.ShowPoster, Tmdb, Poster("upload", ArtSource.Other)));
    }

    [Fact]
    public void Anidb_takes_its_poster_and_falls_back_to_tmdb_for_the_rest()
    {
        Assert.Equal("anidb", Chosen(ArtSlot.ShowPoster, Anidb, Poster("tmdb", rating: 9), Poster("anidb", ArtSource.Anidb)));
        ImageInfo Backdrop(string id, ArtSource source) => Poster(id, source) with { Kind = ImageKind.Backdrop };
        Assert.Equal("tmdb", Chosen(ArtSlot.ShowBackdrop, Anidb, Backdrop("tmdb", ArtSource.Tmdb)));
        Assert.Null(Chosen(ArtSlot.ShowBackdrop, Anidb with { SourceFallback = false }, Backdrop("tmdb", ArtSource.Tmdb)));
    }

    [Fact]
    public void Shoko_draws_from_every_source()
        => Assert.Equal("upload", Chosen(ArtSlot.ShowPoster, Shoko, Poster("tmdb", rating: 1), Poster("upload", ArtSource.Other, rating: 9)));

    [Fact]
    public void A_preferred_image_counts_only_from_the_chosen_source_or_fanart()
    {
        // TMDB chosen: a preferred AniDB poster loses to TMDB's own ranking, a preferred fanart.tv one wins.
        Assert.Equal("tmdb", Chosen(ArtSlot.ShowPoster, Tmdb, Poster("tmdb"), Poster("anidb", ArtSource.Anidb, preferred: true)));
        Assert.Equal("fanart", Chosen(ArtSlot.ShowPoster, Tmdb, Poster("tmdb"), Poster("fanart", ArtSource.Fanart, preferred: true)));

        // Within a fallback tier the choice made among its own images still counts.
        Assert.Equal("b", Chosen(ArtSlot.ShowPoster, Tmdb, Poster("a", ArtSource.Anidb, rating: 9), Poster("b", ArtSource.Anidb, preferred: true)));
    }

    [Theory]
    [InlineData(0, "season-specials-poster", "Season00")]
    [InlineData(1, "season01-poster", "Season01")]
    [InlineData(12, "season12-poster", "Season12")]
    [InlineData(100, "season100-poster", "Season100")]
    public void Season_names_have_two_digits_at_least(int season, string root, string plex)
    {
        Assert.Equal(root, ArtworkPlanner.SeasonPosterName(season));
        Assert.Equal(plex, ArtworkPlanner.PlexSeasonName(season));
    }
}

/// <summary>The v1 contract (artwork bible section 1): artwork never touches what v1 writes, or where it may not.</summary>
public class ArtworkContractTests
{
    public static TheoryData<string> V1Cases()
    {
        var data = new TheoryData<string>();
        foreach (var folder in Directory.GetDirectories(V1Root()).Order(StringComparer.Ordinal))
            data.Add(Path.GetFileName(folder));
        return data;
    }

    [Theory]
    [MemberData(nameof(V1Cases))]
    public void Artwork_never_collides_with_sidecars_or_lands_in_a_root_or_shared_folder(string caseName)
    {
        var input = JsonSerializer.Deserialize<GoldenTests.GoldenInput>(File.ReadAllBytes(Path.Combine(V1Root(), caseName, "input.json")), ArtworkGoldenTests.Json)!;
        // Artwork does not depend on which text files are on, so compare with both of v1's outputs on, in the case's
        // own numbering: art must follow the NFO layout of every mode (numbering-modes design, milestone N3).
        var (text, _) = GoldenTests.RenderAll(input with { Options = input.Options with { WriteNfo = true, WritePlexmatch = true } });
        var claimed = input.Files.Where(file => file.Kind is MediaKind.Episode or MediaKind.Movie).ToList();
        var managedRoots = input.Files.Select(file => PathRules.Normalize(file.ManagedFolderRoot)).ToHashSet(StringComparer.Ordinal);

        foreach (var showKey in input.Files.Select(file => file.ShowKey).Distinct())
        {
            var files = input.Files.Where(file => file.ShowKey == showKey).ToList();
            var foreign = claimed.Where(file => file.ShowKey != showKey).Select(file => file.VideoPath).Concat(input.OtherVideos).ToList();
            var result = ArtworkPlanner.Plan(showKey, files, foreign, Everything(files), new ArtworkOptions(), PathRules.Ordinal, input.Options.Numbering, input.Options.PlexmatchFollowsAbsolute);

            foreach (var image in result.Images)
            {
                Assert.DoesNotContain(image.Path, text.Keys);
                Assert.True(image.Path.EndsWith(".jpg", StringComparison.Ordinal) || image.Path.EndsWith(".png", StringComparison.Ordinal), image.Path);
                if (image.Slot is not ArtSlot.EpisodeThumb)
                {
                    // Folder art only where v1 writes tvshow.nfo, season.nfo or movie.nfo: never a library root, never a shared folder.
                    var folder = PathRules.FolderOf(image.Path);
                    Assert.DoesNotContain(folder, managedRoots);
                    Assert.True(text.Keys.Any(path => PathRules.FolderOf(path) == folder && Path.GetFileName(path) is "tvshow.nfo" or "season.nfo" or "movie.nfo"),
                        $"{image.Path}: folder art where v1 writes no folder-level NFO.");
                }
            }
        }
    }

    // Every slot, season and episode has a local image, so the planner places everything it may.
    private static ShowArtwork Everything(IReadOnlyList<FileIdentity> files)
    {
        ImageInfo Image(string id, ImageKind kind, ImageFormat format = ImageFormat.Jpeg) => new(id, kind, ArtSource.Tmdb, format);
        var slots = new Dictionary<ArtSlot, IReadOnlyList<ImageInfo>>();
        foreach (var slot in Enum.GetValues<ArtSlot>().Where(slot => slot is not ArtSlot.SeasonPoster and not ArtSlot.EpisodeThumb))
            slots[slot] = [Image(slot.ToString(), ArtworkSelector.KindOf(slot), ArtworkSelector.IsLogo(slot) ? ImageFormat.Png : ImageFormat.Jpeg)];
        var episodes = files.SelectMany(file => file.Episodes).ToList();
        return new ShowArtwork(
            slots,
            episodes.Select(episode => episode.Season).Distinct().ToDictionary(season => season, season => (IReadOnlyList<ImageInfo>)[Image("s" + season, ImageKind.Poster)]),
            episodes.Select(episode => episode.AnidbEpisodeId).Distinct().ToDictionary(id => id, id => (IReadOnlyList<ImageInfo>)[Image("e" + id, ImageKind.Backdrop)]),
            EntryPosters: files.Select(file => file.AnidbEntry.AnimeId).Distinct().ToDictionary(id => id, id => (IReadOnlyList<ImageInfo>)[Image("anidb" + id, ImageKind.Poster)]));
    }

    private static string V1Root([CallerFilePath] string thisFile = "")
        => Path.Combine(Path.GetDirectoryName(thisFile)!, "Golden");
}
