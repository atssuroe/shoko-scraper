using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Moq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Anidb;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Image.Options;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using ShokoScraper.Core.Artwork;
using ShokoScraper.Core.Model;
using ShokoScraper.Plugin.Fanart;
using ShokoScraper.Plugin.Shoko;
using Xunit;

namespace ShokoScraper.Plugin.Tests;

public sealed class ArtworkResolverTests : IDisposable
{
    private readonly string _store = Directory.CreateTempSubdirectory("shoko-images-").FullName;
    private readonly Mock<IMetadataService> _metadata = new() { DefaultValue = DefaultValue.Empty };
    private readonly ArtworkResolver _resolver;
    private readonly Dictionary<string, string> _names = [];

    public ArtworkResolverTests() => _resolver = new ArtworkResolver(_metadata.Object);

    public void Dispose() => Directory.Delete(_store, recursive: true);

    // An image Shoko holds; with bytes it is "downloaded" to a real file, so its size is a real length.
    private IImage Image(string name, MetadataSource source, int bytes = 10, string contentType = "image/jpeg", string? language = null, bool enabled = true)
    {
        var image = new Mock<IImage>();
        var id = Guid.NewGuid();
        _names[id.ToString("D")] = name;
        image.Setup(i => i.ID).Returns(id);
        image.Setup(i => i.Source).Returns(source);
        image.Setup(i => i.ContentType).Returns(contentType);
        image.Setup(i => i.LanguageCode).Returns(language);
        image.Setup(i => i.IsEnabled).Returns(enabled);
        image.Setup(i => i.ResourceID).Returns(name);
        if (bytes > 0)
        {
            var path = Path.Combine(_store, name);
            System.IO.File.WriteAllBytes(path, new byte[bytes]);
            image.Setup(i => i.IsAvailable).Returns(true);
            image.Setup(i => i.LocalPath).Returns(path);
        }

        return image.Object;
    }

    private static void Has<T>(Mock<T> entity, ImageEntityType type, bool linked, params IImage[] images) where T : class, IWithImages
        => entity.Setup(e => e.GetImages(It.Is<ImageFilteringOptions>(o => o.ImageType == type && o.LinkedEntityImages == linked))).Returns(images);

    private Mock<IShokoSeries> Series(int anidbId, int year, Mock<IAnidbAnime>? anime = null)
    {
        var series = new Mock<IShokoSeries> { DefaultValue = DefaultValue.Empty };
        series.Setup(s => s.AnidbAnimeID).Returns(anidbId);
        series.Setup(s => s.AirDate).Returns(new PartialDateOnly(year, 1, 1));
        series.Setup(s => s.AnidbAnime).Returns((anime ?? new Mock<IAnidbAnime> { DefaultValue = DefaultValue.Empty }).Object);
        _metadata.Setup(m => m.GetShokoSeriesByAnidbID(anidbId)).Returns(series.Object);
        return series;
    }

    private static FileIdentity File(string path, int anidbId, params EpisodeRef[] episodes)
        => new(path, "/media/Anime", MediaKind.Episode, new ShowRef(500, null, null, "Show", 2023), new AnidbEntryRef(anidbId, "Entry " + anidbId), episodes);

    private static EpisodeRef Ep(int season, int number, int anidbEpisodeId, int? tmdbEpisodeId = null) => new(season, number, tmdbEpisodeId, anidbEpisodeId);

    private static ArtworkOptions Options(ArtworkSourceMode source) => new() { Source = source };

    private Mock<ISeries> TmdbShow(params ISeason[] seasons)
    {
        var show = new Mock<ISeries> { DefaultValue = DefaultValue.Empty };
        show.Setup(s => s.Seasons).Returns(seasons);
        show.Setup(s => s.Orderings).Returns([Ordering(true, seasons)]);
        _metadata.Setup(m => m.GetSeries(It.Is<MetadataGuid>(g => g.ID == "500"))).Returns(show.Object);
        return show;
    }

    [Fact]
    public void Show_art_is_the_tmdb_shows_never_an_anidb_entrys_picture()
    {
        // Shoko's default for the series is the AniDB picture: that is the cour's key visual, a season poster.
        var cour1 = Series(1, 2023);
        var cour2 = Series(2, 2024);
        var anidbPicture = Image("cour1.jpg", MetadataSource.AniDB);
        Has(cour1, ImageEntityType.Primary, linked: true, anidbPicture, Image("cour1-linked-tmdb.jpg", MetadataSource.TMDB));
        cour1.Setup(s => s.GetDefaultImageForType(ImageEntityType.Primary, false)).Returns(anidbPicture);
        Has(cour2, ImageEntityType.Primary, linked: true, Image("cour2.jpg", MetadataSource.AniDB));

        var show = TmdbShow();
        var showPoster = Image("show.jpg", MetadataSource.TMDB, bytes: 1234, language: "en");
        var otherPoster = Image("show-ja.jpg", MetadataSource.TMDB, language: "ja");
        var fanartBanner = Image("fanart-banner.jpg", FanartSource.Source);
        Has(show, ImageEntityType.Primary, linked: false, showPoster, otherPoster);
        Has(show, ImageEntityType.Banner, linked: false, fanartBanner);
        show.Setup(s => s.GetDefaultImageForType(ImageEntityType.Primary, false)).Returns(showPoster);

        var artwork = _resolver.Resolve([File("/a/2.mkv", 2, Ep(2, 1, 21)), File("/a/1.mkv", 1, Ep(1, 1, 11))], Options(ArtworkSourceMode.Shoko), true);

        var posters = artwork.For(ArtSlot.ShowPoster);
        Assert.Equal(["show.jpg", "show-ja.jpg"], Names(posters));
        Assert.True(posters[0].IsDefault);
        Assert.Equal(1234, posters[0].Size);
        Assert.Equal("en", posters[0].Language);
        Assert.Equal(["fanart-banner.jpg"], Names(artwork.For(ArtSlot.ShowBanner)));
        Assert.Equal(ArtSource.Fanart, artwork.For(ArtSlot.ShowBanner)[0].Source);

        // Each cour's picture is its own season's poster instead, Shoko's default for it.
        Assert.Equal(["cour1.jpg", "cour1-linked-tmdb.jpg"], Names(artwork.SeasonPosters[1]));
        Assert.True(artwork.SeasonPosters[1][0].IsDefault);
        Assert.Equal(["cour2.jpg"], Names(artwork.SeasonPosters[2]));
    }

    [Fact]
    public void A_poster_set_as_preferred_on_a_shoko_series_counts_for_the_show_only_when_it_is_the_shows()
    {
        var cour = Series(1, 2023);
        var show = TmdbShow();
        var chosen = Image("chosen.jpg", MetadataSource.TMDB);
        Has(show, ImageEntityType.Primary, linked: false, Image("first.jpg", MetadataSource.TMDB), chosen);
        cour.Setup(s => s.GetPreferredImageForType(ImageEntityType.Primary)).Returns(chosen);

        var artwork = _resolver.Resolve([File("/a/1.mkv", 1, Ep(1, 1, 11))], Options(ArtworkSourceMode.Tmdb), true);
        Assert.True(artwork.For(ArtSlot.ShowPoster).Single(image => image.ImageId == chosen.ID.ToString("D")).IsPreferred);

        cour.Setup(s => s.GetPreferredImageForType(ImageEntityType.Primary)).Returns(Image("cour-picture.jpg", MetadataSource.AniDB));
        artwork = _resolver.Resolve([File("/a/1.mkv", 1, Ep(1, 1, 11))], Options(ArtworkSourceMode.Tmdb), true);
        Assert.DoesNotContain(artwork.For(ArtSlot.ShowPoster), image => image.IsPreferred);
    }

    [Fact]
    public void A_show_with_no_tmdb_link_is_its_anidb_entry_and_takes_its_picture()
    {
        var series = Series(1, 2023);
        var picture = Image("anidb.jpg", MetadataSource.AniDB);
        Has(series, ImageEntityType.Primary, linked: true, picture);
        series.Setup(s => s.GetDefaultImageForType(ImageEntityType.Primary, false)).Returns(picture);
        var file = File("/a/1.mkv", 1, Ep(1, 1, 11)) with { Show = new ShowRef(null, null, null, "Obscure", 1994), Source = IdentitySource.AnidbFallback };

        var artwork = _resolver.Resolve([file], Options(ArtworkSourceMode.Shoko), true);

        Assert.Equal(["anidb.jpg"], Names(artwork.For(ArtSlot.ShowPoster)));
        Assert.True(artwork.For(ArtSlot.ShowPoster)[0].IsDefault);
    }

    [Fact]
    public void A_tmdb_show_missing_from_shoko_gets_no_show_art_rather_than_a_season_poster()
    {
        var cour = Series(1, 2023);
        Has(cour, ImageEntityType.Primary, linked: true, Image("cour.jpg", MetadataSource.AniDB));

        var artwork = _resolver.Resolve([File("/a/1.mkv", 1, Ep(1, 1, 11))], Options(ArtworkSourceMode.Shoko), true);

        Assert.Empty(artwork.For(ArtSlot.ShowPoster));
        Assert.Equal(["cour.jpg"], Names(artwork.SeasonPosters[1]));
    }

    [Fact]
    public void An_entry_spanning_seasons_is_no_seasons_poster_so_each_season_takes_tmdbs()
    {
        var longRunner = Series(1, 1999);
        Has(longRunner, ImageEntityType.Primary, linked: true, Image("long-runner.jpg", MetadataSource.AniDB));
        var season1 = Season(1, Image("tmdb-s1.jpg", MetadataSource.TMDB));
        var season2 = Season(2, Image("tmdb-s2.jpg", MetadataSource.TMDB));
        TmdbShow(season1.Object, season2.Object);

        var artwork = _resolver.Resolve([File("/a/1.mkv", 1, Ep(1, 1, 11)), File("/a/62.mkv", 1, Ep(2, 1, 72))], Options(ArtworkSourceMode.Shoko), true);

        Assert.Equal(["tmdb-s1.jpg"], Names(artwork.SeasonPosters[1]));
        Assert.Equal(["tmdb-s2.jpg"], Names(artwork.SeasonPosters[2]));
    }

    [Fact]
    public void An_ova_entry_holding_only_specials_is_the_specials_poster()
    {
        Series(1, 2023);
        var ova = Series(9, 2024);
        Has(ova, ImageEntityType.Primary, linked: true, Image("ova.jpg", MetadataSource.AniDB));
        TmdbShow(Season(0, Image("tmdb-s0.jpg", MetadataSource.TMDB)).Object);

        var artwork = _resolver.Resolve([File("/a/1.mkv", 1, Ep(1, 1, 11)), File("/b/ova.mkv", 9, Ep(0, 5, 91))], Options(ArtworkSourceMode.Shoko), true);

        Assert.Equal(["ova.jpg"], Names(artwork.SeasonPosters[0]));
    }

    [Fact]
    public void Sources_formats_and_local_copies_are_read_from_each_image()
    {
        var notDownloaded = Image("remote.jpg", MetadataSource.TMDB, bytes: 0);
        var info = ArtworkResolver.ToInfo(notDownloaded, ImageEntityType.Primary, false, false);
        Assert.False(info.IsLocal);
        Assert.Null(info.Size);

        Assert.Equal(ArtSource.Fanart, ArtworkResolver.SourceOf(FanartSource.Source));
        Assert.Equal(ArtSource.Anidb, ArtworkResolver.SourceOf(MetadataSource.AniDB));
        Assert.Equal(ArtSource.Tmdb, ArtworkResolver.SourceOf(MetadataSource.TMDB));
        Assert.Equal(ArtSource.Other, ArtworkResolver.SourceOf(MetadataSource.User));

        Assert.Equal(ImageFormat.Png, ArtworkResolver.FormatOf("image/png", "x.jpg"));
        Assert.Equal(ImageFormat.Jpeg, ArtworkResolver.FormatOf("image/jpeg; charset=binary", null));
        Assert.Equal(ImageFormat.Other, ArtworkResolver.FormatOf("image/webp", "x.jpg"));
        Assert.Equal(ImageFormat.Other, ArtworkResolver.FormatOf("image/svg+xml", null));
        Assert.Equal(ImageFormat.Jpeg, ArtworkResolver.FormatOf(null, "/images/t/abc.JPEG"));
        Assert.Equal(ImageFormat.Png, ArtworkResolver.FormatOf("", "tv/1/hdtvlogo/x.png"));
        Assert.Equal(ImageFormat.Other, ArtworkResolver.FormatOf(null, "noextension"));
    }

    [Fact]
    public void Tmdb_mode_takes_season_posters_from_the_preferred_ordering_and_each_entrys_anidb_picture()
    {
        var anime = new Mock<IAnidbAnime> { DefaultValue = DefaultValue.Empty };
        var anidbPoster = Image("cour.jpg", MetadataSource.AniDB);
        Has(anime, ImageEntityType.Primary, linked: false, anidbPoster);
        Series(1, 2023, anime);

        var defaultSeason1 = Season(1, Image("default-s1.jpg", MetadataSource.TMDB));
        var groupSeason1 = Season(1, Image("group-s1.jpg", MetadataSource.TMDB));
        var groupSeason0 = Season(0, Image("group-s0.jpg", MetadataSource.TMDB));
        var show = new Mock<ISeries> { DefaultValue = DefaultValue.Empty };
        show.Setup(s => s.Seasons).Returns([defaultSeason1.Object]);
        show.Setup(s => s.Orderings).Returns([Ordering(true, defaultSeason1.Object)]);
        show.Setup(s => s.PreferredOrdering).Returns(Ordering(false, groupSeason0.Object, groupSeason1.Object));
        _metadata.Setup(m => m.GetSeries(It.Is<MetadataGuid>(g => g.ID == "500"))).Returns(show.Object);

        var files = new[] { File("/a/1.mkv", 1, Ep(1, 1, 11)), File("/a/s.mkv", 1, Ep(0, 1, 12)) };
        var tmdb = _resolver.Resolve(files, Options(ArtworkSourceMode.Tmdb), respectPreferredOrdering: true);
        var anidb = _resolver.Resolve(files, Options(ArtworkSourceMode.Anidb), respectPreferredOrdering: true);
        var defaultOrder = _resolver.Resolve(files, Options(ArtworkSourceMode.Tmdb), respectPreferredOrdering: false);

        Assert.Equal(["group-s1.jpg", "cour.jpg"], Names(tmdb.SeasonPosters[1]));
        // The entry holds season 1 and specials, so it is season 1's: specials take TMDB's season 0 in every mode.
        Assert.Equal(["group-s0.jpg"], Names(tmdb.SeasonPosters[0]));
        Assert.Equal(["group-s0.jpg"], Names(anidb.SeasonPosters[0]));
        Assert.Equal(["group-s1.jpg", "cour.jpg"], Names(anidb.SeasonPosters[1]));
        Assert.Equal(["default-s1.jpg", "cour.jpg"], Names(defaultOrder.SeasonPosters[1]));
    }

    [Fact]
    public void A_split_cours_season_is_the_earlier_entrys_in_shoko_mode()
    {
        var later = Series(2, 2024);
        var earlier = Series(1, 2023);
        Has(earlier, ImageEntityType.Primary, linked: true, Image("earlier.jpg", MetadataSource.AniDB));
        Has(later, ImageEntityType.Primary, linked: true, Image("later.jpg", MetadataSource.AniDB));

        var artwork = _resolver.Resolve([File("/a/b.mkv", 2, Ep(1, 13, 21)), File("/a/a.mkv", 1, Ep(1, 1, 11))], Options(ArtworkSourceMode.Shoko), true);

        Assert.Equal(["earlier.jpg"], Names(artwork.SeasonPosters[1]));
    }

    [Fact]
    public void Stills_come_from_the_shoko_episode_and_the_tmdb_episode_for_every_episode_of_a_file()
    {
        Series(1, 2023);
        var shokoEpisode = new Mock<IShokoEpisode> { DefaultValue = DefaultValue.Empty };
        var shared = Image("still.jpg", MetadataSource.TMDB);
        Has(shokoEpisode, ImageEntityType.Backdrop, linked: true, shared);
        shokoEpisode.Setup(e => e.GetPreferredImageForType(ImageEntityType.Backdrop)).Returns(shared);
        _metadata.Setup(m => m.GetShokoEpisodeByAnidbID(11)).Returns(shokoEpisode.Object);
        var tmdbEpisode = new Mock<IEpisode> { DefaultValue = DefaultValue.Empty };
        Has(tmdbEpisode, ImageEntityType.Backdrop, linked: false, shared, Image("other.jpg", MetadataSource.TMDB));
        _metadata.Setup(m => m.GetEpisode(It.Is<MetadataGuid>(g => g.ID == "9001"))).Returns(tmdbEpisode.Object);

        var artwork = _resolver.Resolve([File("/a/1-2.mkv", 1, Ep(1, 1, 11, 9001), Ep(1, 2, 12, 9002))], Options(ArtworkSourceMode.Shoko), true);

        // Every episode of the file, not only the first: the numbering modes may put another one first (issue 5).
        Assert.Equal([11, 12], artwork.EpisodeThumbs.Keys.Order());
        var stills = artwork.EpisodeThumbs[11];
        Assert.Equal(["still.jpg", "other.jpg"], Names(stills));               // the shared image once
        Assert.True(stills[0].IsPreferred);
        Assert.All(stills, still => Assert.Equal(ImageKind.Backdrop, still.Kind));
    }

    [Fact]
    public void Turned_off_slots_are_not_read()
    {
        var series = Series(1, 2023);

        var artwork = _resolver.Resolve([File("/a/1.mkv", 1, Ep(1, 1, 11))], Options(ArtworkSourceMode.Shoko) with { Slots = new HashSet<ArtSlot> { ArtSlot.ShowBanner } }, true);

        Assert.Equal([ArtSlot.ShowBanner], artwork.Slots.Keys);
        Assert.Empty(artwork.SeasonPosters);
        Assert.Empty(artwork.EpisodeThumbs);
        _metadata.Verify(m => m.GetShokoEpisodeByAnidbID(It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public void Nothing_to_write_means_no_candidates()
    {
        var extra = File("/a/x.mkv", 1) with { Kind = MediaKind.Extra };

        Assert.Same(ShowArtwork.Empty, _resolver.Resolve([extra], Options(ArtworkSourceMode.Shoko), true));
    }

    [Fact]
    public void The_image_source_opens_shokos_local_copy_by_id()
    {
        var images = new Mock<IImageManager>();
        var id = Guid.NewGuid();
        var image = new Mock<IImage>();
        image.Setup(i => i.GetStream()).Returns(new MemoryStream([1, 2, 3]));
        images.Setup(m => m.GetImageByID(id, false)).Returns(image.Object);
        var source = new ShokoImageSource(images.Object);

        using var stream = source.Open(id.ToString("D"));
        Assert.Equal(3, stream!.Length);
        Assert.Null(source.Open(Guid.NewGuid().ToString("D")));
        Assert.Null(source.Open("not-a-guid"));
    }

    [Theory]
    [InlineData("ImageLanguages", "ImageLanguages", true)]
    [InlineData("ImageLanguages[0]", "ImageLanguages", true)]
    [InlineData("imagelanguages", "ImageLanguages", true)]
    [InlineData("ImageLanguagesExtra", "ImageLanguages", false)]
    [InlineData("WriteNfo", "ImageLanguages", false)]
    public void Changed_setting_paths_match_their_setting(string path, string name, bool expected)
        => Assert.Equal(expected, ShokoEventBridge.IsSetting(path, name));

    private static Mock<ISeason> Season(int number, params IImage[] posters)
    {
        var season = new Mock<ISeason> { DefaultValue = DefaultValue.Empty };
        season.Setup(s => s.SeasonNumber).Returns(number);
        Has(season, ImageEntityType.Primary, linked: false, posters);
        return season;
    }

    private static IOrdering Ordering(bool isDefault, params ISeason[] seasons)
    {
        var ordering = new Mock<IOrdering>();
        ordering.Setup(o => o.IsDefault).Returns(isDefault);
        ordering.Setup(o => o.Seasons).Returns(seasons);
        return ordering.Object;
    }

    private string[] Names(IReadOnlyList<ImageInfo> images) => [.. images.Select(image => _names[image.ImageId])];
}
