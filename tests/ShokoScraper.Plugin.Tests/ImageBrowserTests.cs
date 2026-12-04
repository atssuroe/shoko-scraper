using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Moq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Image.CrossReferences;
using Shoko.Abstractions.Metadata.Image.Options;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using ShokoScraper.Plugin.Fanart;
using ShokoScraper.Plugin.Web;
using Xunit;

namespace ShokoScraper.Plugin.Tests;

public class ImageBrowserTests
{
    private readonly Mock<IShokoSeries> _series = new();
    private readonly Mock<IImageManager> _manager = new();
    private readonly Dictionary<ImageEntityType, List<IImage>> _images = [];
    private readonly ImageBrowser _browser;

    public ImageBrowserTests()
    {
        _series.Setup(s => s.AnidbAnimeID).Returns(18996);
        _series.Setup(s => s.GetImages(It.IsAny<ImageFilteringOptions>()))
            .Returns((ImageFilteringOptions options) => _images.TryGetValue(options.ImageType!.Value, out var list) ? list : []);
        _manager.Setup(m => m.GetImageByID(It.IsAny<Guid>(), false))
            .Returns((Guid id, bool _) => _images.Values.SelectMany(list => list).FirstOrDefault(image => image.ID == id));
        _browser = new ImageBrowser(_manager.Object);
    }

    private IImage Add(ImageEntityType type, MetadataSource source, bool available = true, string? language = null, Stream? stream = null)
    {
        var image = new Mock<IImage>();
        var id = Guid.NewGuid();
        image.Setup(i => i.ID).Returns(id);
        image.Setup(i => i.Source).Returns(source);
        image.Setup(i => i.IsAvailable).Returns(available);
        image.Setup(i => i.IsEnabled).Returns(true);
        image.Setup(i => i.LanguageCode).Returns(language);
        image.Setup(i => i.Width).Returns(1000);
        image.Setup(i => i.Height).Returns(185);
        image.Setup(i => i.ContentType).Returns("image/jpeg");
        image.Setup(i => i.GetStream()).Returns(stream);
        if (!_images.TryGetValue(type, out var list))
            _images[type] = list = [];
        list.Add(image.Object);
        return image.Object;
    }

    [Fact]
    public void Lists_every_type_with_banners_first_and_reads_linked_images()
    {
        var banner = Add(ImageEntityType.Banner, FanartSource.Source, language: null);
        Add(ImageEntityType.Primary, MetadataSource.TMDB);
        _series.Setup(s => s.GetDefaultImageForType(ImageEntityType.Banner, false)).Returns(banner);

        var result = _browser.List(_series.Object, "Busamen Gachi Fighter");

        Assert.Equal(["banner", "poster", "backdrop", "logo", "disc"], result.Groups.Select(group => group.Type));
        var view = Assert.Single(result.Groups[0].Images);
        Assert.Equal(banner.ID, view.Id);
        Assert.Equal("fanart-tv", view.Source);
        Assert.True(view.IsDefault);
        Assert.False(view.IsPreferred);
        Assert.Null(view.Language);
        _series.Verify(s => s.GetImages(It.Is<ImageFilteringOptions>(o => o.LinkedEntityImages == true)), Times.AtLeastOnce);
    }

    [Fact]
    public void The_preferred_image_comes_first_even_when_it_is_inherited()
    {
        Add(ImageEntityType.Banner, MetadataSource.TMDB);
        var chosen = Add(ImageEntityType.Banner, FanartSource.Source);
        _series.Setup(s => s.GetPreferredImageForType(ImageEntityType.Banner)).Returns(chosen);

        var banners = _browser.List(_series.Object, "x").Groups[0].Images;

        Assert.Equal(chosen.ID, banners[0].Id);
        Assert.True(banners[0].IsPreferred);
        Assert.False(banners[1].IsPreferred);
    }

    [Fact]
    public void Setting_preferred_stores_it_on_the_shoko_series()
    {
        var banner = Add(ImageEntityType.Banner, FanartSource.Source);

        Assert.Equal(ImageRefusal.None, _browser.SetPreferred(_series.Object, ImageEntityType.Banner, banner.ID));

        _manager.Verify(m => m.SetPreferredImageForEntity(_series.Object, ImageEntityType.Banner, banner), Times.Once);
    }

    [Fact]
    public void Setting_preferred_refuses_foreign_missing_and_undownloaded_images()
    {
        var poster = Add(ImageEntityType.Primary, MetadataSource.TMDB);
        var pending = Add(ImageEntityType.Banner, FanartSource.Source, available: false);

        Assert.Equal(ImageRefusal.UnknownImage, _browser.SetPreferred(_series.Object, ImageEntityType.Banner, Guid.NewGuid()));
        Assert.Equal(ImageRefusal.NotOfSeries, _browser.SetPreferred(_series.Object, ImageEntityType.Banner, poster.ID));
        Assert.Equal(ImageRefusal.NotAvailable, _browser.SetPreferred(_series.Object, ImageEntityType.Banner, pending.ID));
        _manager.Verify(m => m.SetPreferredImageForEntity(It.IsAny<global::Shoko.Abstractions.Metadata.Containers.IWithImages>(), It.IsAny<ImageEntityType>(), It.IsAny<IImage>()), Times.Never);
    }

    [Fact]
    public void Clearing_removes_the_preferred_cross_reference_and_reports_when_there_is_none()
    {
        var xref = Mock.Of<IImageCrossReference>();
        _manager.Setup(m => m.UnsetPreferredImageForEntity(xref)).Returns(true);

        Assert.False(_browser.ClearPreferred(_series.Object, ImageEntityType.Banner));
        _series.Setup(s => s.GetPreferredImageCrossReferenceForType(ImageEntityType.Banner)).Returns(xref);
        Assert.True(_browser.ClearPreferred(_series.Object, ImageEntityType.Banner));
    }

    [Fact]
    public void Download_is_asked_only_for_images_not_on_disk()
    {
        var pending = Add(ImageEntityType.Banner, FanartSource.Source, available: false);
        var local = Add(ImageEntityType.Banner, FanartSource.Source);

        Assert.Equal(ImageRefusal.None, _browser.RequestDownload(pending.ID));
        Assert.Equal(ImageRefusal.None, _browser.RequestDownload(local.ID));
        Assert.Equal(ImageRefusal.UnknownImage, _browser.RequestDownload(Guid.NewGuid()));
        _manager.Verify(m => m.ScheduleDownloadOfImage(pending, false), Times.Once);
        _manager.Verify(m => m.ScheduleDownloadOfImage(local, It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public void Open_serves_local_bytes_only()
    {
        var local = Add(ImageEntityType.Banner, FanartSource.Source, stream: new MemoryStream([0xFF, 0xD8, 0xFF]));
        var pending = Add(ImageEntityType.Banner, FanartSource.Source, available: false);

        var opened = _browser.Open(local.ID);
        Assert.NotNull(opened);
        Assert.Equal("image/jpeg", opened.Value.ContentType);
        Assert.Null(_browser.Open(pending.ID));
        Assert.Null(_browser.Open(Guid.NewGuid()));
    }

    [Theory]
    [InlineData("banner", ImageEntityType.Banner)]
    [InlineData("Poster", ImageEntityType.Primary)]
    [InlineData("disc", ImageEntityType.Disc)]
    public void Tab_keys_map_to_shoko_types(string key, ImageEntityType expected)
        => Assert.Equal(expected, ImageBrowser.ParseType(key));

    [Fact]
    public void Unknown_tab_keys_are_refused()
        => Assert.Null(ImageBrowser.ParseType("clearart"));

    [Theory]
    [InlineData("image/jpeg", "image/jpeg")]
    [InlineData("image/PNG", "image/png")]
    [InlineData("image/webp; charset=binary", "image/webp")]
    [InlineData("image/svg+xml", "application/octet-stream")]
    [InlineData("text/html", "application/octet-stream")]
    [InlineData(null, "application/octet-stream")]
    public void Only_raster_types_are_served_as_images(string? stored, string served)
        => Assert.Equal(served, ImageBrowser.SafeContentType(stored));
}
