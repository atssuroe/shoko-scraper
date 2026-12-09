using System;
using System.Linq;
using Moq;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Services;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Model;
using ShokoScraper.Plugin.Shoko;
using Xunit;

namespace ShokoScraper.Plugin.Tests;

public class ShowCollectorTests
{
    private const int Show = 209867;
    private readonly FakeShoko _shoko = new();
    private readonly Mock<IVideoService> _videos = new() { DefaultValue = DefaultValue.Empty };
    private readonly ShowCollector _collector;

    public ShowCollectorTests()
    {
        _collector = new ShowCollector(_shoko.Metadata.Object, _videos.Object, new IdentityResolver(_shoko.Metadata.Object, _shoko.Clock));
        _videos.Setup(v => v.GetManagedFolderByPath(It.IsAny<string>())).Returns((IManagedFolder?)null);
    }

    [Fact]
    public void One_entry_pulls_in_every_entry_of_its_tmdb_show()
    {
        var first = _shoko.Series(17617);
        var second = _shoko.Series(18897);
        _shoko.TmdbShow(Show, "Frieren", 2023, linkedSeries: [first, second]);
        FakeShoko.Attach(first, _shoko.File("Frieren/S1/01.mkv", [_shoko.Episode(first, 1, 1, links: [FakeShoko.Link(Show, 11, 1, 1)])]));
        FakeShoko.Attach(second, _shoko.File("Frieren/S2/01.mkv", [_shoko.Episode(second, 2, 1, links: [FakeShoko.Link(Show, 21, 2, 1)])]));

        var set = Assert.Single(_collector.CollectForAnime(18897, ResolverOptions.Default, PathRules.Ordinal).Sets);

        Assert.Equal("tmdb:209867", set.ShowKey);
        Assert.Equal([$"{FakeShoko.Root}/Frieren/S1/01.mkv", $"{FakeShoko.Root}/Frieren/S2/01.mkv"], set.Files.Select(file => file.VideoPath).Order());
    }

    [Fact]
    public void A_pending_file_of_an_entry_defers_the_show_it_belongs_to()
    {
        var series = _shoko.Series(17617);
        _shoko.TmdbShow(Show, "Frieren", 2023, linkedSeries: [series]);
        var linked = _shoko.File("Frieren/01.mkv", [_shoko.Episode(series, 1, 1, links: [FakeShoko.Link(Show, 11, 1, 1)])]);
        var waiting = _shoko.File("Frieren/02.mkv", [_shoko.Episode(series, 2, 2)], releaseAge: TimeSpan.FromSeconds(5));
        FakeShoko.Attach(series, linked, waiting);

        var set = Assert.Single(_collector.CollectForAnime(17617, ResolverOptions.Default, PathRules.Ordinal).Sets);

        Assert.Contains(set.Files, file => file.Kind == MediaKind.Pending);
        Assert.True(ShokoScraper.Core.Render.ShowRenderer.Render(set.ShowKey, set.Files, set.ForeignVideoPaths, new(), PathRules.Ordinal).IsDeferred);
    }

    [Fact]
    public void An_entry_with_only_pending_files_gets_a_deferred_set()
    {
        var series = _shoko.Series(40001);
        FakeShoko.Attach(series, _shoko.File("NewShow/04.mkv", [_shoko.Episode(series, 4, 4)], releaseAge: TimeSpan.FromSeconds(5)));

        var set = Assert.Single(_collector.CollectForAnime(40001, ResolverOptions.Default, PathRules.Ordinal).Sets);

        Assert.Equal("anidb:40001", set.ShowKey);
        Assert.All(set.Files, file => Assert.Equal(MediaKind.Pending, file.Kind));
    }

    [Fact]
    public void Recognized_videos_of_other_series_in_the_same_managed_folder_are_foreign()
    {
        var series = _shoko.Series(17617);
        var other = _shoko.Series(99);
        _shoko.TmdbShow(Show, "Frieren", 2023, linkedSeries: [series]);
        var own = _shoko.File("Downloads/01.mkv", [_shoko.Episode(series, 1, 1, links: [FakeShoko.Link(Show, 11, 1, 1)])]);
        var stranger = _shoko.File("Downloads/other.mkv", [_shoko.Episode(other, 9, 1)]);
        var unmatched = _shoko.File("Downloads/unknown.mkv", [], hasRelease: false);
        FakeShoko.Attach(series, own);
        var folder = own.ManagedFolder;
        _videos.Setup(v => v.GetManagedFolderByPath(FakeShoko.Root)).Returns(folder);
        _videos.Setup(v => v.GetVideoFilesInManagedFolder(folder, null)).Returns([own, stranger, unmatched]);

        var set = Assert.Single(_collector.CollectForAnime(17617, ResolverOptions.Default, PathRules.Ordinal).Sets);

        Assert.Equal([stranger.Path], set.ForeignVideoPaths);
    }

    [Fact]
    public void Only_videos_in_the_shows_top_level_folders_are_foreign()
    {
        var series = _shoko.Series(17617);
        var other = _shoko.Series(99);
        _shoko.TmdbShow(Show, "Frieren", 2023, linkedSeries: [series]);
        var own = _shoko.File("Frieren/S1/01.mkv", [_shoko.Episode(series, 1, 1, links: [FakeShoko.Link(Show, 11, 1, 1)])]);
        var near = _shoko.File("Frieren/S2/other.mkv", [_shoko.Episode(other, 9, 1)]);
        var far = _shoko.File("Elsewhere/other.mkv", [_shoko.Episode(other, 10, 2)]);
        var inRoot = _shoko.File("loose.mkv", [_shoko.Episode(other, 11, 3)]);
        FakeShoko.Attach(series, own);
        var folder = own.ManagedFolder;
        _videos.Setup(v => v.GetManagedFolderByPath(FakeShoko.Root)).Returns(folder);
        _videos.Setup(v => v.GetVideoFilesInManagedFolder(folder, null)).Returns([own, near, far, inRoot]);

        var set = Assert.Single(_collector.CollectForAnime(17617, ResolverOptions.Default, PathRules.Ordinal).Sets);

        // The layout only looks for other videos below folders between the managed folder and the show's files.
        Assert.Equal([near.Path], set.ForeignVideoPaths);
    }
}
