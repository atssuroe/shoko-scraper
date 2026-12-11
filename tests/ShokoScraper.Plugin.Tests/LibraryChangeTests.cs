using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Video;
using ShokoScraper.Core.Artwork;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Model;
using ShokoScraper.Core.Sync;
using ShokoScraper.Plugin.Shoko;
using ShokoScraper.Plugin.Sync;
using Xunit;

namespace ShokoScraper.Plugin.Tests;

/// <summary>Other shows' videos arriving near a show, reading the library once per batch, and worker bursts (issues 7 and 8).</summary>
public partial class SidecarSyncTests
{
    // Shoko lists these videos in the managed folder (FakeShoko.Root).
    private Mock<IManagedFolder> ListVideos(params IVideoFile[] files)
    {
        var folder = new Mock<IManagedFolder>();
        folder.Setup(f => f.Path).Returns(FakeShoko.Root);
        _videos.Setup(v => v.GetManagedFolderByPath(FakeShoko.Root)).Returns(folder.Object);
        _videos.Setup(v => v.GetVideoFilesInManagedFolder(folder.Object, null)).Returns(files);
        return folder;
    }

    // A second TMDB show, "Other", with one episode in its own folder.
    private Mock<global::Shoko.Abstractions.Metadata.ISeries> OtherShow()
    {
        var other = _shoko.Series(17618, "Other");
        var show = _shoko.TmdbShow(300000, "Other", 2024, linkedSeries: [other]);
        _fs.AddFolder(FakeShoko.Root + "/Other");
        FakeShoko.Attach(other, _shoko.File("Other/01.mkv", [_shoko.Episode(other, 276001, 1, links: [FakeShoko.Link(300000, 4900001, 1, 1)])]));
        return show;
    }

    [Fact]
    public async Task A_worker_burst_shares_one_copy_budget_across_its_batches()
    {
        ShowPosters(ShokoImage("poster.jpg", 1024 * 1024));
        var other = OtherShow();
        var otherPoster = ShokoImage("other-poster.jpg", 1024 * 1024);
        other.Setup(s => s.GetImages(It.Is<global::Shoko.Abstractions.Metadata.Image.Options.ImageFilteringOptions>(o => o.ImageType == global::Shoko.Abstractions.Metadata.Enums.ImageEntityType.Primary && o.LinkedEntityImages == false))).Returns([otherPoster]);
        other.Setup(s => s.GetDefaultImageForType(global::Shoko.Abstractions.Metadata.Enums.ImageEntityType.Primary, false)).Returns(otherPoster);
        LibraryOfTwoBatches();
        _settings.Current = ArtworkOn(megabytes: 1);
        var queue = new DebounceQueue(_shoko.Clock);
        var worker = new SidecarWorker(queue, _sync, _ledger, Mock.Of<ISystemService>(), _shoko.Metadata.Object, _settings, _shoko.Clock, NullLogger<SidecarWorker>.Instance, null!);
        // Frieren in the first batch of 20, Other in the second.
        var keys = Enumerable.Range(1, 19).Select(i => "anidb:" + (90000 + i)).Prepend("anidb:17617").Append("anidb:90020").Append("anidb:17618").ToList();

        await worker.Process(keys, graceMinutes: 1, CancellationToken.None);

        Assert.True(_fs.FileExists($"{ShowFolder}/poster.jpg"));
        Assert.False(_fs.FileExists(FakeShoko.Root + "/Other/poster.jpg"));   // the 1 MB budget was spent: left for the re-check
        Assert.Equal(1, queue.Count);
    }

    [Fact]
    public async Task Another_shows_video_arriving_below_a_show_folder_rechecks_that_show()
    {
        await Sync();
        Assert.True(_fs.FileExists($"{ShowFolder}/tvshow.nfo"));
        var stranger = _shoko.File("Frieren/S2/other.mkv", [_shoko.Episode(_shoko.Series(99, "Stranger"), 9, 1)]);
        ListVideos(stranger);

        await Sync($"folder:{ShowFolder}/S2");

        // The show folder now holds another show's video: the show's files move down to the folder that is its own.
        Assert.False(_fs.FileExists($"{ShowFolder}/tvshow.nfo"));
        Assert.True(_fs.FileExists($"{SeasonFolder}/tvshow.nfo"));
    }

    [Fact]
    public async Task A_batch_reads_the_managed_folder_once()
    {
        OtherShow();
        var folder = ListVideos();

        await Sync("anidb:17617", "anidb:17618");

        _videos.Verify(v => v.GetVideoFilesInManagedFolder(folder.Object, null), Times.Once);
    }

    [Fact]
    public async Task A_rebuild_collects_each_show_once_across_batches()
    {
        await Sync();
        _shoko.Metadata.Setup(m => m.GetAllShokoSeries()).Returns([_series.Object]);
        _series.Invocations.Clear();
        await _sync.RebuildAllAsync(null, default);
        var oneBatch = _series.Invocations.Count(call => call.Method.Name == "get_Videos");

        LibraryOfTwoBatches();
        _series.Invocations.Clear();
        await _sync.RebuildAllAsync(null, default);

        Assert.Equal(oneBatch, _series.Invocations.Count(call => call.Method.Name == "get_Videos"));
    }

    [Fact]
    public async Task A_worker_burst_runs_in_batches_and_retries_only_the_batch_that_failed()
    {
        LibraryOfTwoBatches();
        _shoko.Metadata.Setup(m => m.GetShokoSeriesByAnidbID(90001)).Throws(new InvalidOperationException("broken entry"));
        var queue = new DebounceQueue(_shoko.Clock);
        var worker = new SidecarWorker(queue, _sync, _ledger, Mock.Of<ISystemService>(), _shoko.Metadata.Object, _settings, _shoko.Clock, NullLogger<SidecarWorker>.Instance, null!);
        var keys = Enumerable.Range(1, 20).Select(i => "anidb:" + (90000 + i)).Append("anidb:17617").ToList();

        await worker.Process(keys, graceMinutes: 1, CancellationToken.None);

        Assert.True(_fs.FileExists($"{ShowFolder}/tvshow.nfo"));   // the second batch ran
        Assert.True(_fs.FileExists(LedgerFile));
        Assert.Equal(20, queue.Count);                             // only the failed batch waits for a retry
    }
}

/// <summary>Artwork errors are counted, and a failed download request is asked again (issue 10).</summary>
public partial class SidecarSyncTests
{
    [Fact]
    public async Task An_artwork_error_is_counted_as_a_failure()
    {
        _tmdbShow.Setup(s => s.GetImages(It.IsAny<global::Shoko.Abstractions.Metadata.Image.Options.ImageFilteringOptions>())).Throws(new InvalidOperationException("image store offline"));
        _settings.Current = ArtworkOn();

        var outcome = await Sync();

        Assert.Contains("artwork: image store offline", outcome.Shows.Single().Failures);
        Assert.True(_fs.FileExists($"{ShowFolder}/tvshow.nfo"));
    }

    [Fact]
    public async Task A_download_shoko_failed_to_schedule_is_asked_for_again()
    {
        var waiting = ShokoImage("poster.jpg", 100, downloaded: false);
        ShowPosters(waiting);
        _settings.Current = ArtworkOn();
        _imageManager.Setup(m => m.ScheduleDownloadOfImage(waiting, false)).Returns(Task.FromException(new InvalidOperationException("queue full")));

        var first = await Sync();
        await Sync();

        _imageManager.Verify(m => m.ScheduleDownloadOfImage(waiting, false), Times.Exactly(2));
    }

    [Fact]
    public async Task A_download_shoko_refuses_at_once_is_not_counted_and_asked_for_again()
    {
        var waiting = ShokoImage("poster.jpg", 100, downloaded: false);
        ShowPosters(waiting);
        _settings.Current = ArtworkOn();
        _imageManager.Setup(m => m.ScheduleDownloadOfImage(waiting, false)).Throws(new InvalidOperationException("no scheduler"));

        var first = await Sync();
        await Sync();

        Assert.Equal(0, first.Shows.Single().Artwork!.Requested);
        _imageManager.Verify(m => m.ScheduleDownloadOfImage(waiting, false), Times.Exactly(2));
    }
}

/// <summary>Which folders a change of videos in a folder dirties (issue 7).</summary>
public class FolderKeyTests
{
    private static readonly string[] Roots = ["/media/Anime"];

    [Theory]
    [InlineData("/media/Anime/ShowA/Season 2", "/media/Anime/ShowA/Season 2", true)]   // files in the folder
    [InlineData("/media/Anime/ShowA/Season 2/Extra", "/media/Anime/ShowA/Season 2", true)] // below it
    [InlineData("/media/Anime/ShowA", "/media/Anime/ShowA/Season 2", true)]           // show files above it
    [InlineData("/media/Anime", "/media/Anime/ShowA/Season 2", false)]                // not the managed folder itself
    [InlineData("/media/Anime/ShowB", "/media/Anime/ShowA/Season 2", false)]          // a neighbour
    [InlineData("/media/Anime/ShowA/Season 1", "/media/Anime/ShowA/Season 2", false)] // a sibling season
    public void A_change_reaches_files_in_below_and_above_the_folder(string fileFolder, string changed, bool affected)
        => Assert.Equal(affected, SidecarSync.IsAffectedBy(fileFolder, changed, Roots, PathRules.Ordinal));

    [Fact]
    public void A_saved_release_dirties_its_folder_too()
    {
        var shoko = new FakeShoko();
        var series = shoko.Series(17617);
        var file = shoko.File("ShowA/Season 2/01.mkv", [shoko.Episode(series, 1, 1)], anidbAnimeIds: 17617);

        var keys = ShokoEventBridge.ReleaseSavedKeys(file.Video!);

        Assert.Contains(FakeShoko.Root + "/ShowA/Season 2", keys.Folders);
    }
}

/// <summary>The settings' folders and exclusions, shared by the sync and the dry-run audit (issue 6).</summary>
public class SyncScopeTests
{
    private const string Kept = "/media/Anime";
    private const string Left = "/media/Staging";

    private static SyncScope Scope(params string[] excluded)
    {
        Mock<IManagedFolder> Folder(int id, string path)
        {
            var folder = new Mock<IManagedFolder>();
            folder.Setup(f => f.ID).Returns(id);
            folder.Setup(f => f.Path).Returns(path);
            return folder;
        }

        var config = new ShokoScraperConfig { IncludeManagedFolders = [1], ExcludePathGlobs = [.. excluded] };
        return SyncScope.From(config, [Folder(1, Kept).Object, Folder(2, Left).Object], PathRules.Ordinal);
    }

    [Fact]
    public void Files_in_a_managed_folder_left_out_are_not_rendered()
    {
        static FileIdentity Identity(string root) => new(
            root + "/Show/01.mkv", root, MediaKind.Episode, new ShowRef(1, null, null, "Show", 2020), new AnidbEntryRef(1, "Show"), []);

        var files = Scope().FilesInScope([Identity(Kept), Identity(Left)]);

        Assert.Equal([Kept], files.Select(file => file.ManagedFolderRoot));
    }

    [Fact]
    public void Excluded_paths_and_folders_left_out_are_out_of_reach()
    {
        var scope = Scope("**/Extras/**");

        Assert.True(scope.IsOutOfReach(Kept + "/Show/Extras/tvshow.nfo"));
        Assert.True(scope.IsOutOfReach(Left + "/Show/tvshow.nfo"));
        Assert.False(scope.IsOutOfReach(Kept + "/Show/tvshow.nfo"));
        Assert.False(scope.IsOutOfReach("/media/Gone/Show/tvshow.nfo"));   // a managed folder Shoko no longer has: cleaned up
        Assert.Equal([Kept + "/Show/tvshow.nfo"], scope.Desired(new Dictionary<string, byte[]> { [Kept + "/Show/tvshow.nfo"] = [], [Kept + "/Show/Extras/a.nfo"] = [] }).Keys);
    }

    [Theory]
    [InlineData(ArtSlot.EpisodeThumb, "/media/Anime/Show/S1/01.mkv", "01.mkv")]
    [InlineData(ArtSlot.EpisodeThumb, @"D:\Anime\Show\S1\01.mkv", "01.mkv")]
    [InlineData(ArtSlot.EpisodeThumb, @"\\nas\Anime\Show\01.mkv", "01.mkv")]
    [InlineData(ArtSlot.SeasonPoster, "season 1", "season 1")]
    public void The_audit_names_an_episode_still_by_its_file_on_any_os(ArtSlot slot, string subject, string shown)
        => Assert.Equal(shown, AuditService.SubjectOf(slot, subject));
}

/// <summary>Top-level folders under a managed folder (issue 8).</summary>
public class VideoIndexTests
{
    [Theory]
    [InlineData("/media/Anime/Show/S1/01.mkv", "/media/Anime/Show")]
    [InlineData("/media/Anime/Show/01.mkv", "/media/Anime/Show")]
    [InlineData("/media/Anime/01.mkv", null)]          // in the managed folder itself
    [InlineData("/media/Other/Show/01.mkv", null)]     // outside it
    public void A_path_belongs_to_the_folder_directly_under_the_managed_folder(string path, string? top)
        => Assert.Equal(top, VideoIndex.TopFolder(path, "/media/Anime", PathRules.Ordinal));
}
