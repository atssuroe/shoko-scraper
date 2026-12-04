using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Model;
using ShokoScraper.Core.Render;
using ShokoScraper.Core.Sync;
using Xunit;

namespace ShokoScraper.Core.Tests;

public class SyncTests
{
    private const string Root = "/media/Anime";
    private const string Show = "tmdb:1";
    private static readonly SafetyRules Safety = new([Root], PathRules.Ordinal);
    private static readonly byte[] Owned = Encoding.UTF8.GetBytes($"# {SidecarMarker.Text} v1\ntitle: x\n");
    private static readonly byte[] Foreign = Encoding.UTF8.GetBytes("<tvshow><title>by hand</title></tvshow>");

    private readonly InMemoryFileSystem _fs = new InMemoryFileSystem(PathRules.Ordinal).AddFolder($"{Root}/Show");
    private readonly Ledger _ledger = new(PathRules.Ordinal);

    private SyncSummary Sync(IReadOnlyDictionary<string, byte[]> desired, ApplyOptions? options = null)
        => SyncExecutor.Apply(DiffEngine.Diff(Show, desired, _ledger, _fs, Safety), _fs, _ledger, options ?? new ApplyOptions());

    private static Dictionary<string, byte[]> Desired(params (string Path, string Text)[] files)
        => files.ToDictionary(file => file.Path, file => Encoding.UTF8.GetBytes($"# {SidecarMarker.Text} v1\n{file.Text}\n"));

    [Fact]
    public void Writes_missing_files_and_records_them()
    {
        var summary = Sync(Desired(($"{Root}/Show/.plexmatch", "a")));

        Assert.Equal(1, summary.Written);
        Assert.True(_fs.FileExists($"{Root}/Show/.plexmatch"));
        Assert.Equal(Show, _ledger.Get($"{Root}/Show/.plexmatch")?.ShowKey);
        Assert.DoesNotContain(_fs.Files.Keys, path => path.EndsWith(SidecarMarker.TempExtension, StringComparison.Ordinal));
    }

    [Fact]
    public void Second_pass_with_the_same_content_touches_nothing()
    {
        var desired = Desired(($"{Root}/Show/.plexmatch", "a"), ($"{Root}/Show/tvshow.nfo", "b"));
        Sync(desired);
        _fs.Operations.Clear();

        var summary = Sync(desired);

        Assert.Equal(0, summary.Written);
        Assert.Equal(2, summary.Unchanged);
        Assert.Empty(_fs.Operations);
    }

    [Fact]
    public void Changed_content_overwrites_an_owned_file_atomically()
    {
        Sync(Desired(($"{Root}/Show/.plexmatch", "a")));
        _fs.Operations.Clear();

        var summary = Sync(Desired(($"{Root}/Show/.plexmatch", "b")));

        Assert.Equal(1, summary.Written);
        Assert.Equal(
            [$"write {Root}/Show/.plexmatch.scrtmp", $"replace {Root}/Show/.plexmatch.scrtmp -> {Root}/Show/.plexmatch"],
            _fs.Operations);
    }

    [Fact]
    public void Never_overwrites_a_foreign_file()
    {
        _fs.AddFile($"{Root}/Show/tvshow.nfo", Foreign);

        var summary = Sync(Desired(($"{Root}/Show/tvshow.nfo", "ours")));

        var conflict = Assert.Single(summary.Conflicts);
        Assert.Equal($"{Root}/Show/tvshow.nfo", conflict.Path);
        Assert.Equal(Foreign, _fs.Files[$"{Root}/Show/tvshow.nfo"]);
        Assert.Null(_ledger.Get($"{Root}/Show/tvshow.nfo"));
    }

    [Fact]
    public void Never_overwrites_a_marked_file_that_is_not_in_the_ledger()
    {
        _fs.AddFile($"{Root}/Show/tvshow.nfo", Owned);

        var summary = Sync(Desired(($"{Root}/Show/tvshow.nfo", "different")));

        Assert.Single(summary.Conflicts);
        Assert.Equal(Owned, _fs.Files[$"{Root}/Show/tvshow.nfo"]);
    }

    [Fact]
    public void A_file_whose_marker_was_removed_is_released_not_overwritten()
    {
        Sync(Desired(($"{Root}/Show/tvshow.nfo", "a")));
        _fs.AddFile($"{Root}/Show/tvshow.nfo", Foreign);

        var summary = Sync(Desired(($"{Root}/Show/tvshow.nfo", "b")));

        Assert.Single(summary.Conflicts);
        Assert.Equal(Foreign, _fs.Files[$"{Root}/Show/tvshow.nfo"]);
        Assert.Null(_ledger.Get($"{Root}/Show/tvshow.nfo"));
    }

    [Fact]
    public void Identical_bytes_are_adopted_after_a_lost_ledger()
    {
        var desired = Desired(($"{Root}/Show/.plexmatch", "a"));
        _fs.AddFile($"{Root}/Show/.plexmatch", desired[$"{Root}/Show/.plexmatch"]);

        var summary = Sync(desired);

        Assert.Equal(1, summary.Adopted);
        Assert.Empty(_fs.Operations);
        Assert.NotNull(_ledger.Get($"{Root}/Show/.plexmatch"));
    }

    [Fact]
    public void Move_deletes_the_old_nfo_and_writes_the_new_one()
    {
        _fs.AddFolder($"{Root}/Show/New");
        Sync(Desired(($"{Root}/Show/old.nfo", "ep")));

        var summary = Sync(Desired(($"{Root}/Show/New/new.nfo", "ep")));

        Assert.Equal(1, summary.Written);
        Assert.Equal(1, summary.Deleted);
        Assert.False(_fs.FileExists($"{Root}/Show/old.nfo"));
        Assert.True(_fs.FileExists($"{Root}/Show/New/new.nfo"));
        Assert.Null(_ledger.Get($"{Root}/Show/old.nfo"));
    }

    [Fact]
    public void Undesired_file_that_is_already_gone_is_forgotten()
    {
        Sync(Desired(($"{Root}/Show/old.nfo", "ep")));
        _fs.Delete($"{Root}/Show/old.nfo");

        var summary = Sync(new Dictionary<string, byte[]>());

        Assert.Equal(1, summary.Forgotten);
        Assert.Equal(0, _ledger.Count);
    }

    [Fact]
    public void Another_shows_files_are_left_alone()
    {
        _ledger.Set(new LedgerEntry($"{Root}/Show/other.nfo", "tmdb:2", "x", DateTimeOffset.UnixEpoch));
        _fs.AddFile($"{Root}/Show/other.nfo", Owned);

        Sync(new Dictionary<string, byte[]>());

        Assert.True(_fs.FileExists($"{Root}/Show/other.nfo"));
    }

    [Theory]
    [InlineData("/elsewhere/Show/.plexmatch")]
    [InlineData("/media/Anime/Show/episode.mkv")]
    [InlineData("/media/Anime/Show/poster.jpg")]
    [InlineData("/media/Anime/.plexmatch")]
    public void Refuses_unsafe_paths(string path)
    {
        _fs.AddFolder(Path.GetDirectoryName(path)!);

        var summary = Sync(new Dictionary<string, byte[]> { [path] = Owned });

        Assert.Single(summary.Conflicts);
        Assert.Empty(_fs.Operations);
    }

    [Fact]
    public void Purge_removes_only_marked_files_and_empties_the_ledger()
    {
        Sync(Desired(($"{Root}/Show/a.nfo", "a"), ($"{Root}/Show/b.nfo", "b")));
        _fs.AddFile($"{Root}/Show/b.nfo", Foreign);
        _fs.AddFile($"{Root}/Show/hand.nfo", Foreign);

        var summary = SyncExecutor.Apply(DiffEngine.PlanPurge(_ledger, _fs), _fs, _ledger, new ApplyOptions());

        Assert.Equal(1, summary.Deleted);
        Assert.False(_fs.FileExists($"{Root}/Show/a.nfo"));
        Assert.Equal(Foreign, _fs.Files[$"{Root}/Show/b.nfo"]);
        Assert.True(_fs.FileExists($"{Root}/Show/hand.nfo"));
        Assert.Equal(0, _ledger.Count);
    }

    [Fact]
    public void Dry_run_changes_nothing()
    {
        Sync(Desired(($"{Root}/Show/old.nfo", "a")));
        _fs.Operations.Clear();

        var summary = Sync(Desired(($"{Root}/Show/new.nfo", "b")), new ApplyOptions { DryRun = true });

        Assert.Equal(1, summary.Written);
        Assert.Equal(1, summary.Deleted);
        Assert.Empty(_fs.Operations);
        Assert.NotNull(_ledger.Get($"{Root}/Show/old.nfo"));
        Assert.Null(_ledger.Get($"{Root}/Show/new.nfo"));
    }

    [Fact]
    public void Read_only_folder_is_reported_and_the_rest_still_runs()
    {
        _fs.AddFolder($"{Root}/Locked").MakeReadOnly($"{Root}/Locked");

        var summary = Sync(Desired(($"{Root}/Locked/a.nfo", "a"), ($"{Root}/Show/b.nfo", "b")));

        Assert.Equal($"{Root}/Locked/a.nfo", Assert.Single(summary.Failures).Path);
        Assert.Equal(1, summary.Written);
        Assert.Null(_ledger.Get($"{Root}/Locked/a.nfo"));
        Assert.DoesNotContain(_fs.Files.Keys, path => path.EndsWith(SidecarMarker.TempExtension, StringComparison.Ordinal));
    }

    [Fact]
    public void Case_insensitive_library_matches_paths_that_differ_in_case()
    {
        var fs = new InMemoryFileSystem(PathRules.IgnoreCase).AddFolder($"{Root}/Show");
        var ledger = new Ledger(PathRules.IgnoreCase);
        var safety = new SafetyRules([Root], PathRules.IgnoreCase);
        var desired = Desired(($"{Root}/Show/a.nfo", "a"));
        SyncExecutor.Apply(DiffEngine.Diff(Show, desired, ledger, fs, safety), fs, ledger, new ApplyOptions());

        var upper = new Dictionary<string, byte[]> { [$"{Root}/SHOW/A.NFO"] = desired[$"{Root}/Show/a.nfo"] };
        var plan = DiffEngine.Diff(Show, upper, ledger, fs, safety);

        Assert.Equal(SyncActionKind.Unchanged, Assert.Single(plan.Actions).Kind);
    }

    [Fact]
    public void File_mode_is_applied_to_written_files()
    {
        Sync(Desired(($"{Root}/Show/a.nfo", "a")), new ApplyOptions { FileMode = ApplyOptions.ParseFileMode("0664") });

        Assert.Equal((UnixFileMode)Convert.ToInt32("664", 8), _fs.Modes[$"{Root}/Show/a.nfo.scrtmp"]);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("0664", 436)]
    [InlineData("755", 493)]
    public void Parses_file_modes(string text, int? expected)
        => Assert.Equal(expected, (int?)ApplyOptions.ParseFileMode(text));

    [Theory]
    [InlineData("0668")]
    [InlineData("rw-r--r--")]
    [InlineData("10664")]
    public void Rejects_bad_file_modes(string text)
        => Assert.Throws<FormatException>(() => ApplyOptions.ParseFileMode(text));

    [Fact]
    public void Ledger_round_trips_and_saves_identical_bytes()
    {
        _ledger.Set(new LedgerEntry($"{Root}/Show/b.nfo", Show, "bb", DateTimeOffset.UnixEpoch));
        _ledger.Set(new LedgerEntry($"{Root}/Show/a.nfo", Show, "aa", DateTimeOffset.UnixEpoch));
        _fs.AddFolder("/data");
        _ledger.Save(_fs, "/data/ledger.json");
        var first = _fs.Files["/data/ledger.json"];

        var loaded = Ledger.Load(_fs, "/data/ledger.json", PathRules.Ordinal);
        loaded.Save(_fs, "/data/ledger.json");

        Assert.Equal(_ledger.All(), loaded.All());
        Assert.Equal(first, _fs.Files["/data/ledger.json"]);
    }

    [Fact]
    public void Missing_ledger_file_loads_empty()
        => Assert.Equal(0, Ledger.Load(_fs, "/data/none.json", PathRules.Ordinal).Count);

    [Fact]
    public void Full_render_then_sync_is_idempotent()
    {
        var files = new[]
        {
            new FileIdentity($"{Root}/Show/S1/a.mkv", Root, MediaKind.Episode, new ShowRef(1, null, null, "Show", 2020), new AnidbEntryRef(1, "Entry"), [new EpisodeRef(1, 1, 10, 20)]),
            new FileIdentity($"{Root}/Show/S1/b.mkv", Root, MediaKind.Episode, new ShowRef(1, null, null, "Show", 2020), new AnidbEntryRef(1, "Entry"), [new EpisodeRef(1, 2, 11, 21)]),
        };
        _fs.AddFolder($"{Root}/Show/S1");

        var render = ShowRenderer.Render(Show, files, [], new RenderOptions(), PathRules.Ordinal);
        var firstPass = Sync(render.Files);
        _fs.Operations.Clear();
        var secondPass = Sync(ShowRenderer.Render(Show, files, [], new RenderOptions(), PathRules.Ordinal).Files);

        Assert.Equal(render.Files.Count, firstPass.Written);
        Assert.Equal(0, secondPass.Written);
        Assert.Equal(render.Files.Count, secondPass.Unchanged);
        Assert.Empty(_fs.Operations);
    }

    [Fact]
    public void A_file_that_cannot_be_read_is_left_and_the_others_are_written()
    {
        var desired = Desired(($"{Root}/Show/.plexmatch", "a"), ($"{Root}/Show/tvshow.nfo", "b"));
        Sync(desired);
        _fs.Lock($"{Root}/Show/.plexmatch");

        var summary = Sync(Desired(($"{Root}/Show/.plexmatch", "a2"), ($"{Root}/Show/tvshow.nfo", "b2")));

        Assert.Equal(1, summary.Written);
        var conflict = Assert.Single(summary.Conflicts);
        Assert.Equal($"{Root}/Show/.plexmatch", conflict.Path);
        Assert.StartsWith("could not be read", conflict.Reason, StringComparison.Ordinal);
        Assert.NotNull(_ledger.Get($"{Root}/Show/.plexmatch"));
    }

    [Fact]
    public void Removal_and_purge_leave_a_file_that_cannot_be_read()
    {
        Sync(Desired(($"{Root}/Show/.plexmatch", "a"), ($"{Root}/Show/tvshow.nfo", "b")));
        _fs.Lock($"{Root}/Show/.plexmatch");

        var removal = Sync(new Dictionary<string, byte[]>());
        var purge = SyncExecutor.Apply(DiffEngine.PlanPurge(_ledger, _fs), _fs, _ledger, new ApplyOptions());

        Assert.Equal((1, 0), (removal.Deleted, purge.Deleted));
        Assert.True(_fs.FileExists($"{Root}/Show/.plexmatch"));
        Assert.NotNull(_ledger.Get($"{Root}/Show/.plexmatch"));
    }
}

public class LedgerAnimeTests
{
    [Fact]
    public void Written_files_record_their_anidb_entries_and_a_new_entry_set_is_adopted_without_a_write()
    {
        var fs = new InMemoryFileSystem(PathRules.Ordinal).AddFolder("/media/Anime/Show");
        var ledger = new Ledger(PathRules.Ordinal);
        var safety = new SafetyRules(["/media/Anime"], PathRules.Ordinal);
        var desired = new Dictionary<string, byte[]> { ["/media/Anime/Show/tvshow.nfo"] = Encoding.UTF8.GetBytes($"<!-- {SidecarMarker.Text} -->") };

        SyncExecutor.Apply(DiffEngine.Diff("tmdb:1", desired, ledger, fs, safety, [17617]), fs, ledger, new ApplyOptions());
        Assert.Equal([17617], ledger.Get("/media/Anime/Show/tvshow.nfo")!.AnidbAnimeIds);
        fs.Operations.Clear();

        var second = DiffEngine.Diff("tmdb:1", desired, ledger, fs, safety, [18897, 17617]);
        SyncExecutor.Apply(second, fs, ledger, new ApplyOptions());

        Assert.Equal(SyncActionKind.Adopt, Assert.Single(second.Actions).Kind);
        Assert.Empty(fs.Operations);
        Assert.Equal([17617, 18897], ledger.Get("/media/Anime/Show/tvshow.nfo")!.AnidbAnimeIds);
        Assert.Single(ledger.EntriesCovering(18897));
    }
}

public class LegacyMarkerTests
{
    [Fact]
    public void Files_with_the_pre_rename_marker_are_still_owned_and_get_rewritten_with_the_new_one()
    {
        var fs = new InMemoryFileSystem(PathRules.Ordinal).AddFolder("/media/Anime/Show");
        var ledger = new Ledger(PathRules.Ordinal);
        var old = Encoding.UTF8.GetBytes("# managed-by: shoko-sidecar-writer v1\ntitle: x\n");
        fs.AddFile("/media/Anime/Show/.plexmatch", old);
        ledger.Set(new LedgerEntry("/media/Anime/Show/.plexmatch", "tmdb:1", Ledger.HashOf(old), DateTimeOffset.UnixEpoch));
        var updated = Encoding.UTF8.GetBytes($"# {SidecarMarker.Text} v1\ntitle: x\n");

        Assert.True(SidecarMarker.IsOwned(old));
        var plan = DiffEngine.Diff("tmdb:1", new Dictionary<string, byte[]> { ["/media/Anime/Show/.plexmatch"] = updated }, ledger, fs, new SafetyRules(["/media/Anime"], PathRules.Ordinal));
        SyncExecutor.Apply(plan, fs, ledger, new ApplyOptions());

        Assert.Equal(SyncActionKind.Write, Assert.Single(plan.Actions).Kind);
        Assert.Equal(updated, fs.Files["/media/Anime/Show/.plexmatch"]);
    }
}
