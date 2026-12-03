using System;
using System.Linq;
using Moq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Image.Options;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using ShokoScraper.Core.Artwork;
using ShokoScraper.Core.Model;
using ShokoScraper.Core.Render;
using ShokoScraper.Plugin.Shoko;
using Xunit;

namespace ShokoScraper.Plugin.Tests;

/// <summary>Milestone N3 of the numbering-modes design: the setting, its advice, and per-entry posters.</summary>
public class NumberingSettingTests
{
    [Theory]
    [InlineData(NumberingChoice.Tmdb, NumberingMode.Tmdb)]
    [InlineData(NumberingChoice.Absolute, NumberingMode.Absolute)]
    [InlineData(NumberingChoice.Anidb, NumberingMode.Anidb)]
    public void The_setting_reaches_the_renderer(NumberingChoice choice, NumberingMode mode)
    {
        var options = new ShokoScraperConfig { Numbering = choice, PlexmatchFollowsAbsolute = false }.ToRenderOptions();

        Assert.Equal(mode, options.Numbering);
        Assert.False(options.PlexmatchFollowsAbsolute);
        Assert.Equal(NumberingMode.Tmdb, new ShokoScraperConfig().ToRenderOptions().Numbering);
    }

    [Fact]
    public void Changing_the_numbering_re_renders_every_show()
    {
        Assert.DoesNotContain(ShokoScraperConfig.NoOutputEffect, name => ShokoEventBridge.IsSetting(nameof(ShokoScraperConfig.Numbering), name));
        Assert.DoesNotContain(ShokoScraperConfig.NoOutputEffect, name => ShokoEventBridge.IsSetting(nameof(ShokoScraperConfig.PlexmatchFollowsAbsolute), name));
    }

    [Fact]
    public void Tmdb_numbering_needs_no_advice()
        => Assert.Empty(new ShokoScraperConfig().NumberingAdvice());

    [Fact]
    public void Anidb_numbering_warns_when_jellyfin_would_get_no_titles()
    {
        var identity = new ShokoScraperConfig { Numbering = NumberingChoice.Anidb }.NumberingAdvice();
        var full = new ShokoScraperConfig { Numbering = NumberingChoice.Anidb, NfoMode = NfoContentMode.Full }.NumberingAdvice();

        Assert.Contains(identity, line => line.Contains("AniDB plugin", StringComparison.Ordinal));
        Assert.DoesNotContain(full, line => line.Contains("AniDB plugin", StringComparison.Ordinal));
        Assert.Contains(full, line => line.Contains("directly in the library folder", StringComparison.Ordinal));
        Assert.Contains(full, line => line.Contains("Plex keeps TMDB", StringComparison.Ordinal));
        Assert.Contains(full, line => line.Contains("Replace all metadata", StringComparison.Ordinal));
    }

    [Fact]
    public void Absolute_numbering_names_the_orderings_to_set()
    {
        var advice = new ShokoScraperConfig { Numbering = NumberingChoice.Absolute }.NumberingAdvice();
        var tmdbPlex = new ShokoScraperConfig { Numbering = NumberingChoice.Absolute, PlexmatchFollowsAbsolute = false }.NumberingAdvice();

        Assert.Contains(advice, line => line.Contains("Display order to Absolute", StringComparison.Ordinal));
        Assert.Contains(advice, line => line.Contains("TheTVDB (Absolute)", StringComparison.Ordinal));
        Assert.Contains(tmdbPlex, line => line.Contains("Plex keeps TMDB seasons", StringComparison.Ordinal));
    }

    [Fact]
    public void Each_entry_gets_its_own_poster_candidates_as_shoko_shows_the_series()
    {
        var metadata = new Mock<IMetadataService> { DefaultValue = DefaultValue.Empty };
        var picture = Picture();
        var series = new Mock<IShokoSeries> { DefaultValue = DefaultValue.Empty };
        series.Setup(s => s.AnidbAnimeID).Returns(18897);
        series.Setup(s => s.GetImages(It.Is<ImageFilteringOptions>(o => o.ImageType == ImageEntityType.Primary && o.LinkedEntityImages == true))).Returns([picture]);
        series.Setup(s => s.GetDefaultImageForType(ImageEntityType.Primary, false)).Returns(picture);
        metadata.Setup(m => m.GetShokoSeriesByAnidbID(18897)).Returns(series.Object);
        var file = new FileIdentity("/m/Show/1.mkv", "/m", MediaKind.Episode, new ShowRef(500, null, null, "Show", 2023), new AnidbEntryRef(18897, "Entry"), [new EpisodeRef(2, 1, 1, 310001)]);

        var artwork = new ArtworkResolver(metadata.Object).Resolve([file], new ArtworkOptions(), true);

        var poster = Assert.Single(artwork.EntryPosters![18897]);
        Assert.Equal(ArtSource.Anidb, poster.Source);
        Assert.True(poster.IsDefault);
    }

    private static IImage Picture()
    {
        var image = new Mock<IImage>();
        image.Setup(i => i.ID).Returns(Guid.NewGuid());
        image.Setup(i => i.Source).Returns(MetadataSource.AniDB);
        image.Setup(i => i.ContentType).Returns("image/jpeg");
        image.Setup(i => i.IsEnabled).Returns(true);
        return image.Object;
    }
}
