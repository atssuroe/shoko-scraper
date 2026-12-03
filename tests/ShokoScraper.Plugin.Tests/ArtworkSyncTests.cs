using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Image.Options;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Sync;
using ShokoScraper.Plugin.Shoko;
using ShokoScraper.Plugin.Sync;
using Xunit;

namespace ShokoScraper.Plugin.Tests;

/// <summary>Shoko's local image copies, for the sync tests. Counts every image opened.</summary>
internal sealed class FakeImages : IImageSource
{
    public Dictionary<string, byte[]> Bytes { get; } = [];

    public int Opens { get; private set; }

    public Stream? Open(string imageId)
    {
        Opens++;
        return Bytes.TryGetValue(imageId, out var bytes) ? new MemoryStream(bytes, writable: false) : null;
    }
}

/// <summary>Milestone A4: artwork in the sync pass, on fake Shoko data and an in-memory disk.</summary>
public partial class SidecarSyncTests : IDisposable
{
    private readonly string _store = Directory.CreateTempSubdirectory("shoko-store-").FullName;

    public void Dispose() => Directory.Delete(_store, recursive: true);

    // An image Shoko holds; a downloaded one has a real local file, so its size is the file's length.
    private IImage ShokoImage(string name, int bytes, bool downloaded = true, string contentType = "image/jpeg")
    {
        var id = Guid.NewGuid();
        var image = new Mock<IImage>();
        image.Setup(i => i.ID).Returns(id);
        image.Setup(i => i.Source).Returns(MetadataSource.TMDB);
        image.Setup(i => i.ContentType).Returns(contentType);
        image.Setup(i => i.IsEnabled).Returns(true);
        if (downloaded)
        {
            var path = Path.Combine(_store, name);
            System.IO.File.WriteAllBytes(path, new byte[bytes]);
            image.Setup(i => i.IsAvailable).Returns(true);
            image.Setup(i => i.LocalPath).Returns(path);
            _images.Bytes[id.ToString("D")] = new byte[bytes];
        }

        _imageManager.Setup(m => m.GetImageByID(id, false)).Returns(image.Object);
        return image.Object;
    }

    private void ShowPosters(params IImage[] posters)
    {
        _tmdbShow.Setup(s => s.GetImages(It.Is<ImageFilteringOptions>(o => o.ImageType == ImageEntityType.Primary && o.LinkedEntityImages == false))).Returns(posters);
        if (posters.Length > 0)
            _tmdbShow.Setup(s => s.GetDefaultImageForType(ImageEntityType.Primary, false)).Returns(posters[0]);
    }

    private static ShokoScraperConfig ArtworkOn(int megabytes = 200)
        => new() { ArtworkEnabled = true, ArtSeasonPosters = false, ArtEpisodeThumbs = false, ArtworkMaxMbPerPass = megabytes };

    [Fact]
    public async Task With_artwork_off_nothing_is_copied()
    {
        ShowPosters(ShokoImage("poster.jpg", 100));

        await Sync();

        Assert.False(_fs.FileExists($"{ShowFolder}/poster.jpg"));
        Assert.DoesNotContain(_ledger.Ledger.All(), entry => entry.IsImage);
        Assert.Equal(0, _images.Opens);
    }

    [Fact]
    public async Task With_artwork_on_the_poster_is_copied_after_the_sidecars_and_a_second_pass_reads_nothing()
    {
        ShowPosters(ShokoImage("poster.jpg", 100));
        _settings.Current = ArtworkOn();

        var first = Assert.Single((await Sync()).Shows);
        var opens = _images.Opens;
        var second = Assert.Single((await Sync()).Shows);

        Assert.True(_fs.FileExists($"{ShowFolder}/tvshow.nfo"));
        Assert.Equal(100, _fs.Files[$"{ShowFolder}/poster.jpg"].Length);
        Assert.Equal(1, first.Artwork!.Copied);
        Assert.Equal(1, second.Artwork!.Unchanged);
        Assert.Equal(opens, _images.Opens);
        Assert.Contains(_ledger.Ledger.All(), entry => entry.IsImage && entry.Path == $"{ShowFolder}/poster.jpg");
    }

    [Fact]
    public async Task A_dry_run_copies_nothing_but_counts_it()
    {
        ShowPosters(ShokoImage("poster.jpg", 100));
        _settings.Current = ArtworkOn();
        _settings.Current.DryRun = true;

        var show = Assert.Single((await Sync()).Shows);

        Assert.False(_fs.FileExists($"{ShowFolder}/poster.jpg"));
        Assert.Equal(1, show.Artwork!.Copied);
        Assert.Equal(0, _images.Opens);
    }

    [Fact]
    public async Task A_missing_image_is_requested_once_a_day_and_the_show_is_rechecked()
    {
        var waiting = ShokoImage("poster.jpg", 100, downloaded: false);
        ShowPosters(waiting);
        _settings.Current = ArtworkOn();

        var first = await Sync();
        var second = await Sync();

        _imageManager.Verify(m => m.ScheduleDownloadOfImage(waiting, false), Times.Once);
        Assert.Equal(1, first.Shows.Single().Artwork!.Requested);
        Assert.Equal(1, first.Shows.Single().Artwork!.Waiting);
        Assert.Equal(0, second.Shows.Single().Artwork!.Requested);
        Assert.Contains(first.Rechecks!, recheck => recheck.Key == "show:tmdb:209867" && recheck.After == TimeSpan.FromMinutes(15));
        Assert.False(_fs.FileExists($"{ShowFolder}/poster.jpg"));
    }

    [Fact]
    public async Task Copies_beyond_the_pass_budget_wait_for_a_recheck()
    {
        var banner = ShokoImage("banner.jpg", 700 * 1024);
        ShowPosters(ShokoImage("poster.jpg", 700 * 1024));
        _tmdbShow.Setup(s => s.GetImages(It.Is<ImageFilteringOptions>(o => o.ImageType == ImageEntityType.Banner && o.LinkedEntityImages == false))).Returns([banner]);
        _settings.Current = ArtworkOn(megabytes: 1);

        var first = await Sync();
        var second = await Sync();

        Assert.Equal((1, 1), (first.Shows.Single().Artwork!.Copied, first.Shows.Single().Artwork!.Deferred));
        Assert.Contains(first.Rechecks!, recheck => recheck.Key == "show:tmdb:209867" && recheck.After == TimeSpan.FromSeconds(30));
        Assert.Equal(1, second.Shows.Single().Artwork!.Copied);
        Assert.True(_fs.FileExists($"{ShowFolder}/banner.jpg") && _fs.FileExists($"{ShowFolder}/poster.jpg"));
    }

    [Fact]
    public async Task Rebuild_all_hands_copies_left_by_the_budget_to_the_worker()
    {
        var banner = ShokoImage("banner.jpg", 700 * 1024);
        ShowPosters(ShokoImage("poster.jpg", 700 * 1024));
        _tmdbShow.Setup(s => s.GetImages(It.Is<ImageFilteringOptions>(o => o.ImageType == ImageEntityType.Banner && o.LinkedEntityImages == false))).Returns([banner]);
        _shoko.Metadata.Setup(m => m.GetAllShokoSeries()).Returns([_series.Object]);
        _settings.Current = ArtworkOn(megabytes: 1);
        var handed = new List<(string Key, TimeSpan After)>();
        _sync.RecheckSink = handed.AddRange;

        await _sync.RebuildAllAsync(null, default);

        Assert.Contains(handed, recheck => recheck.Key == "show:tmdb:209867" && recheck.After == TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Purge_artwork_deletes_the_images_and_keeps_the_sidecars()
    {
        ShowPosters(ShokoImage("poster.jpg", 100));
        _settings.Current = ArtworkOn();
        await Sync();

        var summary = await _sync.PurgeArtworkAsync(default);

        Assert.Equal(1, summary.Deleted);
        Assert.False(_fs.FileExists($"{ShowFolder}/poster.jpg"));
        Assert.True(_fs.FileExists($"{ShowFolder}/tvshow.nfo"));
        Assert.DoesNotContain(_ledger.Ledger.All(), entry => entry.IsImage);
    }

    [Fact]
    public async Task Purge_all_deletes_images_too()
    {
        ShowPosters(ShokoImage("poster.jpg", 100));
        _settings.Current = ArtworkOn();
        await Sync();

        await _sync.PurgeAllAsync(default);

        Assert.Empty(Sidecars());
    }

    [Fact]
    public async Task Turning_artwork_off_leaves_copied_images_in_place()
    {
        ShowPosters(ShokoImage("poster.jpg", 100));
        _settings.Current = ArtworkOn();
        await Sync();
        _settings.Current = new ShokoScraperConfig();

        await Sync();

        Assert.True(_fs.FileExists($"{ShowFolder}/poster.jpg"));
    }
}

/// <summary>Image events and the one-time artwork default (milestone A4).</summary>
public class ArtworkEventTests
{
    private readonly FakeShoko _shoko = new();

    [Fact]
    public void Image_entities_map_to_the_shows_using_them()
    {
        var season = new Mock<ISeason>();
        season.Setup(s => s.SeriesID).Returns(FakeShoko.Guid("series", 7));
        _shoko.Metadata.Setup(m => m.GetSeason(It.IsAny<MetadataGuid>())).Returns(season.Object);
        var episode = new Mock<IEpisode>();
        episode.Setup(e => e.SeriesID).Returns(FakeShoko.Guid("series", 8));
        _shoko.Metadata.Setup(m => m.GetEpisode(It.IsAny<MetadataGuid>())).Returns(episode.Object);
        var series = new Mock<IShokoSeries>();
        series.Setup(s => s.AnidbAnimeID).Returns(17617);
        var shokoId = new MetadataGuid(MetadataSource.Shoko, MetadataEntityType.Series, "12");
        _shoko.Metadata.Setup(m => m.GetEntry(shokoId)).Returns(series.Object);

        var keys = ShokoEventBridge.ArtworkKeysOf([
            FakeShoko.Guid("series", 5),
            new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Season, "70"),
            new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Episode, "71"),
            new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "18897"),
            shokoId], _shoko.Metadata.Object);

        Assert.Equal(["5", "7", "8"], keys.TmdbShowIds.Order(StringComparer.Ordinal));
        Assert.Equal([17617, 18897], keys.AnidbAnimeIds.Order());
    }

    [Fact]
    public void An_entity_nothing_knows_queues_nothing()
        => Assert.True(ShokoEventBridge.ArtworkKeysOf([new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Movie, "1")], _shoko.Metadata.Object).IsEmpty);
}

public class ArtworkDefaultTests
{
    [Fact]
    public void A_new_install_gets_artwork_on_once()
    {
        var config = new ShokoScraperConfig();

        Assert.True(SidecarWorker.ApplyArtworkDefault(config, hasLedgerFile: false));
        Assert.True(config.ArtworkEnabled);
        Assert.True(config.ArtworkDefaultApplied);

        config.ArtworkEnabled = false;      // the user turns it off: it is never turned on again
        Assert.False(SidecarWorker.ApplyArtworkDefault(config, hasLedgerFile: false));
        Assert.False(config.ArtworkEnabled);
    }

    [Fact]
    public void An_upgrade_keeps_artwork_off()
    {
        var config = new ShokoScraperConfig();

        Assert.True(SidecarWorker.ApplyArtworkDefault(config, hasLedgerFile: true));
        Assert.False(config.ArtworkEnabled);
        Assert.True(config.ArtworkDefaultApplied);
    }

    [Fact]
    public void The_hidden_flag_and_the_speed_settings_do_not_re_render_but_artwork_settings_do()
    {
        Assert.Contains(nameof(ShokoScraperConfig.ArtworkDefaultApplied), ShokoScraperConfig.NoOutputEffect);
        Assert.Contains(nameof(ShokoScraperConfig.ArtworkMaxMbPerPass), ShokoScraperConfig.NoOutputEffect);
        Assert.DoesNotContain(nameof(ShokoScraperConfig.ArtworkEnabled), ShokoScraperConfig.NoOutputEffect);
        Assert.DoesNotContain(nameof(ShokoScraperConfig.ArtworkSource), ShokoScraperConfig.NoOutputEffect);
    }
}
