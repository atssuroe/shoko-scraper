using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Services;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Render;
using ShokoScraper.Core.Sync;
using ShokoScraper.Plugin.Shoko;
using ShokoScraper.Plugin.Sync;
using Xunit;

namespace ShokoScraper.Plugin.Tests;

/// <summary>The write pipeline end to end, on fake Shoko data and an in-memory disk.</summary>
public partial class SidecarSyncTests
{
    private const int Show = 209867;
    private const string ShowFolder = FakeShoko.Root + "/Frieren";
    private const string SeasonFolder = ShowFolder + "/S1";
    private const string LedgerFile = "/data/ledger.json";

    private readonly FakeShoko _shoko = new();
    private readonly Mock<IVideoService> _videos = new() { DefaultValue = DefaultValue.Empty };
    private readonly InMemoryFileSystem _fs = new InMemoryFileSystem(PathRules.Ordinal).AddFolder(SeasonFolder).AddFolder("/data");
    private readonly TestSettings _settings = new();
    private readonly LedgerStore _ledger;
    private readonly SidecarSync _sync;
    private readonly Mock<IShokoSeries> _series;
    private readonly FakeImages _images = new();
    private readonly Mock<IImageManager> _imageManager = new();
    private readonly Mock<ISeries> _tmdbShow;

    public SidecarSyncTests()
    {
        var folder = new Mock<IManagedFolder>();
        folder.Setup(f => f.ID).Returns(1);
        folder.Setup(f => f.Path).Returns(FakeShoko.Root);
        _videos.Setup(v => v.GetAllManagedFolders()).Returns([folder.Object]);
        _videos.Setup(v => v.GetManagedFolderByPath(It.IsAny<string>())).Returns((IManagedFolder?)null);

        var resolver = new IdentityResolver(_shoko.Metadata.Object, _shoko.Clock);
        var collector = new ShowCollector(_shoko.Metadata.Object, _videos.Object, resolver);
        _ledger = new LedgerStore(() => LedgerFile, _fs, NullLogger<LedgerStore>.Instance);
        _sync = new SidecarSync(collector, _shoko.Metadata.Object, _videos.Object, _settings, _ledger, _fs, _shoko.Clock, NullLogger<SidecarSync>.Instance, new ArtworkResolver(_shoko.Metadata.Object), _images, _imageManager.Object);

        _series = _shoko.Series(17617, "Sousou no Frieren");
        _tmdbShow = _shoko.TmdbShow(Show, "Frieren", 2023, linkedSeries: [_series]);
        Attach("S1/01.mkv", "S1/02.mkv");
    }

    private sealed class TestSettings : ISidecarSettings
    {
        public ShokoScraperConfig Current { get; set; } = new();
    }

    private void Attach(params string[] relativePaths)
        => FakeShoko.Attach(_series, [.. relativePaths.Select((path, index) => _shoko.File("Frieren/" + path, [Episode(index + 1)]))]);

    private Mock<IShokoEpisode> Episode(int number, bool hidden = false)
        => _shoko.Episode(_series, 275000 + number, number, hidden: hidden, links: [FakeShoko.Link(Show, 4800000 + number, 1, number)]);

    private Task<SyncOutcome> Sync(params string[] keys) => _sync.SyncAsync(keys.Length == 0 ? ["anidb:17617"] : keys);

    private string[] Sidecars() => [.. _fs.Files.Keys.Where(path => !path.StartsWith("/data", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];

    private string Text(string path) => Encoding.UTF8.GetString(_fs.Files[path]);

    [Fact]
    public async Task Writes_every_sidecar_of_the_show_and_records_them()
    {
        var outcome = await Sync();

        Assert.Equal(
        [
            $"{ShowFolder}/.plexmatch",
            $"{SeasonFolder}/.plexmatch",
            $"{SeasonFolder}/01.nfo",
            $"{SeasonFolder}/02.nfo",
            $"{SeasonFolder}/season.nfo",
            $"{ShowFolder}/tvshow.nfo",
        ], Sidecars());
        Assert.Equal(6, Assert.Single(outcome.Shows).Written);
        Assert.True(_fs.FileExists(LedgerFile));
        Assert.Equal(6, _ledger.Ledger.Count);
        Assert.All(_ledger.Ledger.All(), entry => Assert.Equal([17617], entry.AnidbAnimeIds));
    }

    [Fact]
    public async Task Anidb_numbering_rewrites_the_nfo_files_with_the_entry_as_the_show_and_keeps_plexmatch_on_tmdb()
    {
        await Sync();
        var plexmatch = Text($"{SeasonFolder}/.plexmatch");
        _settings.Current = new ShokoScraperConfig { Numbering = NumberingChoice.Anidb };

        var outcome = await Sync();

        var tvshow = Text($"{ShowFolder}/tvshow.nfo");
        Assert.Contains("<title>Sousou no Frieren</title>", tvshow, StringComparison.Ordinal);
        Assert.Contains("<uniqueid type=\"anidb\" default=\"true\">17617</uniqueid>", tvshow, StringComparison.Ordinal);
        Assert.DoesNotContain("type=\"tmdb\"", tvshow, StringComparison.Ordinal);
        Assert.StartsWith("<uniqueid type=\"anidb\" default=\"true\">275001</uniqueid>", Text($"{SeasonFolder}/01.nfo").Split('\n').Select(line => line.Trim()).First(line => line.StartsWith("<uniqueid", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Equal(plexmatch, Text($"{SeasonFolder}/.plexmatch"));
        Assert.Empty(Assert.Single(outcome.Shows).Conflicts);
    }

    [Fact]
    public async Task Second_pass_writes_nothing()
    {
        await Sync();
        _fs.Operations.Clear();

        var outcome = await Sync();

        Assert.Empty(_fs.Operations);
        Assert.Equal(6, Assert.Single(outcome.Shows).Unchanged);
    }

    [Fact]
    public async Task Renamed_file_gets_a_new_nfo_and_the_old_one_is_deleted()
    {
        await Sync();
        Attach("S1/01.mkv", "S1/02 [v2].mkv");

        await Sync();

        Assert.False(_fs.FileExists($"{SeasonFolder}/02.nfo"));
        Assert.True(_fs.FileExists($"{SeasonFolder}/02 [v2].nfo"));
        Assert.Contains("ep: S01E02: 02 [v2].mkv", Text($"{SeasonFolder}/.plexmatch"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Entry_relinked_to_another_tmdb_show_moves_every_file_to_it()
    {
        await Sync();
        _shoko.TmdbShow(999, "Other Show", 2024, linkedSeries: [_series]);
        FakeShoko.Attach(_series,
            _shoko.File("Frieren/S1/01.mkv", [_shoko.Episode(_series, 275001, 1, links: [FakeShoko.Link(999, 1, 1, 1)])]),
            _shoko.File("Frieren/S1/02.mkv", [_shoko.Episode(_series, 275002, 2, links: [FakeShoko.Link(999, 2, 1, 2)])]));

        await Sync();

        Assert.Equal(6, Sidecars().Length);
        Assert.Contains("tmdbid: 999", Text($"{ShowFolder}/.plexmatch"), StringComparison.Ordinal);
        Assert.All(_ledger.Ledger.All(), entry => Assert.Equal("tmdb:999", entry.ShowKey));
    }

    [Fact]
    public async Task Hidden_episode_loses_its_nfo_and_its_plexmatch_line()
    {
        await Sync();
        FakeShoko.Attach(_series,
            _shoko.File("Frieren/S1/01.mkv", [Episode(1)]),
            _shoko.File("Frieren/S1/02.mkv", [Episode(2, hidden: true)]));

        await Sync();

        Assert.False(_fs.FileExists($"{SeasonFolder}/02.nfo"));
        Assert.DoesNotContain("02.mkv", Text($"{SeasonFolder}/.plexmatch"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Series_removed_from_shoko_takes_its_sidecars_with_it()
    {
        await Sync();
        _shoko.Metadata.Setup(m => m.GetShokoSeriesByAnidbID(17617)).Returns((IShokoSeries?)null);
        _shoko.TmdbShow(Show, "Frieren", 2023);

        await Sync();

        Assert.Empty(Sidecars());
        Assert.Equal(0, _ledger.Ledger.Count);
    }

    [Fact]
    public async Task Pending_files_defer_the_show_and_are_reported_for_a_recheck()
    {
        var series = _shoko.Series(40001);
        FakeShoko.Attach(series, _shoko.File("NewShow/04.mkv", [_shoko.Episode(series, 400004, 4)], releaseAge: TimeSpan.FromSeconds(5)));
        _fs.AddFolder(FakeShoko.Root + "/NewShow");

        var outcome = await Sync("anidb:40001");

        Assert.Empty(Sidecars());
        Assert.Equal([40001], outcome.DeferredAnime);
        Assert.True(Assert.Single(outcome.Shows).Deferred);
    }

    [Fact]
    public async Task Foreign_file_is_left_alone_and_reported()
    {
        var foreign = Encoding.UTF8.GetBytes("<tvshow><title>tinyMediaManager</title></tvshow>");
        _fs.AddFile($"{ShowFolder}/tvshow.nfo", foreign);

        var outcome = await Sync();

        Assert.Equal(foreign, _fs.Files[$"{ShowFolder}/tvshow.nfo"]);
        Assert.Contains($"{ShowFolder}/tvshow.nfo", Assert.Single(Assert.Single(outcome.Shows).Conflicts), StringComparison.Ordinal);
        Assert.Equal(5, _ledger.Ledger.Count);
    }

    [Fact]
    public async Task Dry_run_changes_nothing()
    {
        _settings.Current = new ShokoScraperConfig { DryRun = true };

        var outcome = await Sync();

        Assert.Empty(Sidecars());
        Assert.False(_fs.FileExists(LedgerFile));
        Assert.Equal(6, Assert.Single(outcome.Shows).Written);
    }

    [Fact]
    public async Task Excluded_paths_are_never_written_or_deleted()
    {
        _settings.Current = new ShokoScraperConfig { ExcludePathGlobs = ["**/S1/**"] };

        await Sync();

        Assert.Equal([$"{ShowFolder}/.plexmatch", $"{ShowFolder}/tvshow.nfo"], Sidecars());
    }

    [Fact]
    public async Task Deselected_managed_folder_is_left_as_it_is()
    {
        await Sync();
        _settings.Current = new ShokoScraperConfig { IncludeManagedFolders = [2] };
        Attach("S1/01.mkv");
        _fs.Operations.Clear();

        await Sync();

        Assert.Empty(_fs.Operations);
        Assert.Equal(6, Sidecars().Length);
    }

    [Fact]
    public async Task Writing_nfo_off_removes_the_nfo_files_already_written()
    {
        await Sync();
        _settings.Current = new ShokoScraperConfig { WriteNfo = false };

        await Sync();

        Assert.Equal([$"{ShowFolder}/.plexmatch", $"{SeasonFolder}/.plexmatch"], Sidecars());
    }

    [Fact]
    public async Task Folder_key_re_renders_the_shows_owning_files_there()
    {
        await Sync();
        _fs.Delete($"{SeasonFolder}/01.nfo");

        await Sync($"folder:{SeasonFolder}");

        Assert.True(_fs.FileExists($"{SeasonFolder}/01.nfo"));
    }

    [Fact]
    public async Task Purge_deletes_owned_files_and_empties_the_ledger()
    {
        await Sync();
        _fs.AddFile($"{ShowFolder}/poster.nfo", Encoding.UTF8.GetBytes("not ours"));

        var summary = await _sync.PurgeAllAsync(default);

        Assert.Equal(6, summary.Deleted);
        Assert.Equal([$"{ShowFolder}/poster.nfo"], Sidecars());
        Assert.Equal(0, _ledger.Ledger.Count);
    }

    [Fact]
    public async Task Lost_ledger_adopts_identical_files_without_rewriting_them()
    {
        await Sync();
        var files = _fs.Files.Where(pair => pair.Key != LedgerFile).ToList();
        var freshFs = new InMemoryFileSystem(PathRules.Ordinal).AddFolder(SeasonFolder).AddFolder("/data");
        foreach (var (path, bytes) in files)
            freshFs.AddFile(path, bytes);
        var ledger = new LedgerStore(() => LedgerFile, freshFs, NullLogger<LedgerStore>.Instance);
        var collector = new ShowCollector(_shoko.Metadata.Object, _videos.Object, new IdentityResolver(_shoko.Metadata.Object, _shoko.Clock));
        var sync = new SidecarSync(collector, _shoko.Metadata.Object, _videos.Object, _settings, ledger, freshFs, _shoko.Clock, NullLogger<SidecarSync>.Instance, new ArtworkResolver(_shoko.Metadata.Object), _images, _imageManager.Object);

        var outcome = await sync.SyncAsync(["anidb:17617"]);

        Assert.Equal(6, Assert.Single(outcome.Shows).Adopted);
        Assert.DoesNotContain(freshFs.Operations, operation => operation.StartsWith("write " + ShowFolder, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unreadable_ledger_is_set_aside_and_nothing_is_overwritten()
    {
        await Sync();
        _fs.AddFile(LedgerFile, Encoding.UTF8.GetBytes("{ not json"));
        _fs.AddFile($"{ShowFolder}/tvshow.nfo", Encoding.UTF8.GetBytes($"<!-- {SidecarMarker.Text} --> edited"));
        var ledger = new LedgerStore(() => LedgerFile, _fs, NullLogger<LedgerStore>.Instance);

        Assert.Equal(0, ledger.Ledger.Count);
        Assert.Contains(_fs.Files.Keys, path => path.StartsWith(LedgerFile + ".unreadable-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Bulk_runs_do_not_overlap()
    {
        var rebuild = _sync.RebuildAllAsync(null, default);
        var overlapping = await Record.ExceptionAsync(() => _sync.PurgeAllAsync(default));
        await rebuild;

        if (overlapping is not null)
            Assert.IsType<InvalidOperationException>(overlapping);
        Assert.False(_sync.IsBulkRunning);
    }

    [Fact]
    public async Task Rebuild_snapshot_counts_skipped_files_with_reasons()
    {
        FakeShoko.Attach(_series,
            _shoko.File("Frieren/S1/01.mkv", [Episode(1)]),
            _shoko.File("Frieren/S1/02.mkv", [Episode(2, hidden: true)]));
        _shoko.Metadata.Setup(m => m.GetAllShokoSeries()).Returns([_series.Object]);

        await _sync.RebuildAllAsync(null, default);

        var library = _sync.LastLibrary!;
        Assert.False(library.FromAudit);
        var skipped = Assert.Single(library.Skipped);
        Assert.Equal(($"{SeasonFolder}/02.mkv", "every episode in the file is hidden"), (skipped.Path, skipped.Reason));
        Assert.Empty(library.PerFolderShows);
        Assert.Equal(_ledger.Ledger.Count, library.OwnedFiles);
    }

    [Fact]
    public async Task Audit_snapshot_lists_shows_without_a_show_folder()
    {
        _fs.AddFolder(FakeShoko.Root + "/Sousou no Frieren").AddFolder(FakeShoko.Root + "/Sousou no Frieren 2");
        FakeShoko.Attach(_series,
            _shoko.File("Sousou no Frieren/01.mkv", [Episode(1)]),
            _shoko.File("Sousou no Frieren 2/02.mkv", [Episode(2)]));
        _shoko.Metadata.Setup(m => m.GetAllShokoSeries()).Returns([_series.Object]);

        await _sync.AuditAllAsync(null, default);

        Assert.Equal(["tmdb:209867"], _sync.LastLibrary!.PerFolderShows);
        Assert.Contains("No show folder (Layout B", _sync.LastLibraryAudit!.Value.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Library_audit_reports_without_writing()
    {
        _shoko.Metadata.Setup(m => m.GetAllShokoSeries()).Returns([_series.Object]);

        var summaries = await _sync.AuditAllAsync(null, default);

        Assert.Empty(Sidecars());
        Assert.Equal(6, summaries.Single(s => s.ShowKey == "tmdb:209867").Written);
        Assert.Contains("tmdb:209867: 6 to write", _sync.LastLibraryAudit!.Value.Text, StringComparison.Ordinal);
    }
}
