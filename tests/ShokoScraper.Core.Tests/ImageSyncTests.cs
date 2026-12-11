using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ShokoScraper.Core.Artwork;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Sync;
using Xunit;

namespace ShokoScraper.Core.Tests;

/// <summary>Shoko's image store, in memory. Counts every image opened.</summary>
internal sealed class FakeImageSource : IImageSource
{
    public Dictionary<string, byte[]> Images { get; } = [];

    public int Opens { get; private set; }

    public FakeImageSource With(string id, string content)
    {
        Images[id] = Encoding.UTF8.GetBytes(content);
        return this;
    }

    public long SizeOf(string id) => Images[id].Length;

    public Stream? Open(string imageId)
    {
        Opens++;
        return Images.TryGetValue(imageId, out var bytes) ? new MemoryStream(bytes, writable: false) : null;
    }
}

public class ImageSyncTests
{
    private const string Root = "/media/Anime";
    private const string Show = "/media/Anime/Frieren";
    private const string Entry = "/media/Anime/Frieren/Sousou no Frieren";
    private const string Key = "tmdb:209867";

    private readonly InMemoryFileSystem _disk = new InMemoryFileSystem(PathRules.Ordinal).AddFolder(Entry);
    private readonly Ledger _ledger = new(PathRules.Ordinal);
    private readonly FakeImageSource _shoko = new FakeImageSource()
        .With("poster-a", "poster A bytes")
        .With("poster-b", "poster B, a different image")
        .With("poster-png", "PNG poster")
        .With("still-1", "still of episode 1");
    private readonly SafetyRules _safety = new([Root], PathRules.Ordinal);
    private readonly DateTimeOffset _now = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    private DesiredImage Want(string path, string imageId, ArtSlot slot = ArtSlot.ShowPoster, string? linkTo = null, long? size = null)
        => new(path, imageId, size ?? _shoko.SizeOf(imageId), linkTo, slot);

    private static ArtworkResult Art(params DesiredImage[] images) => new(Key, images, [], []);

    private ImagePlan Diff(ArtworkResult artwork, long? budget = null) => ImageDiff.Diff(artwork, _ledger, _disk, _safety, _shoko, budget, [17330]);

    private ImageSyncSummary Sync(ArtworkResult artwork, long? budget = null, bool dryRun = false)
        => ImageSyncExecutor.Apply(Diff(artwork, budget), _disk, _ledger, _shoko, new ApplyOptions { DryRun = dryRun, Clock = new ManualClock(_now) });

    private ArtworkResult StandardShow(string poster = "poster-a")
        => Art(
            Want($"{Show}/poster.jpg", poster),
            Want($"{Entry}/Ep 01-thumb.jpg", "still-1", ArtSlot.EpisodeThumb),
            Want($"{Entry}/Ep 01.jpg", "still-1", ArtSlot.EpisodeThumb, linkTo: $"{Entry}/Ep 01-thumb.jpg"));

    [Fact]
    public void First_pass_copies_links_and_records_size_and_hash()
    {
        var summary = Sync(StandardShow());

        Assert.Equal((2, 1), (summary.Copied, summary.Linked));
        Assert.Equal("poster A bytes", Encoding.UTF8.GetString(_disk.Files[$"{Show}/poster.jpg"]));
        Assert.True(_disk.AreLinked($"{Entry}/Ep 01-thumb.jpg", $"{Entry}/Ep 01.jpg"));

        var poster = _ledger.Get($"{Show}/poster.jpg")!;
        Assert.Equal((LedgerEntryKind.Image, "poster-a", _shoko.SizeOf("poster-a")), (poster.Kind!.Value, poster.ImageId, poster.Size!.Value));
        Assert.Equal(Ledger.HashOf(_shoko.Images["poster-a"]), poster.Hash);
        Assert.Equal([17330], poster.AnidbAnimeIds);
        Assert.Equal(LedgerEntryKind.Link, _ledger.Get($"{Entry}/Ep 01.jpg")!.Kind);
        Assert.DoesNotContain(_disk.Files.Keys, path => path.EndsWith(".scrtmp", StringComparison.Ordinal));
    }

    [Fact]
    public void A_steady_state_pass_reads_no_bytes_and_writes_nothing()
    {
        Sync(StandardShow());
        var operations = _disk.Operations.Count;
        var (opens, read) = (_shoko.Opens, _disk.BytesRead);

        var summary = Sync(StandardShow());

        Assert.Equal(3, summary.Unchanged);
        Assert.Equal(operations, _disk.Operations.Count);
        Assert.Equal(opens, _shoko.Opens);
        Assert.Equal(read, _disk.BytesRead);
    }

    [Fact]
    public void A_new_preferred_image_overwrites_the_owned_file_once()
    {
        Sync(StandardShow());

        var summary = Sync(StandardShow(poster: "poster-b"));

        Assert.Equal(1, summary.Copied);
        Assert.Equal("poster B, a different image", Encoding.UTF8.GetString(_disk.Files[$"{Show}/poster.jpg"]));
        Assert.Equal("poster-b", _ledger.Get($"{Show}/poster.jpg")!.ImageId);
    }

    [Fact]
    public void A_format_change_deletes_the_old_extension_in_the_same_pass()
    {
        Sync(StandardShow());
        var artwork = Art(Want($"{Show}/poster.png", "poster-png"), Want($"{Entry}/Ep 01-thumb.jpg", "still-1", ArtSlot.EpisodeThumb), Want($"{Entry}/Ep 01.jpg", "still-1", ArtSlot.EpisodeThumb, linkTo: $"{Entry}/Ep 01-thumb.jpg"));

        var summary = Sync(artwork);

        Assert.Equal((1, 1), (summary.Copied, summary.Deleted));
        Assert.False(_disk.FileExists($"{Show}/poster.jpg"));
        Assert.True(_disk.FileExists($"{Show}/poster.png"));
        Assert.Null(_ledger.Get($"{Show}/poster.jpg"));
    }

    [Fact]
    public void A_foreign_file_is_never_touched()
    {
        _disk.AddFile($"{Show}/poster.jpg", Encoding.UTF8.GetBytes("someone else's poster"));

        var summary = Sync(StandardShow());

        var conflict = Assert.Single(summary.Conflicts);
        Assert.Equal($"{Show}/poster.jpg", conflict.Path);
        Assert.Equal("someone else's poster", Encoding.UTF8.GetString(_disk.Files[$"{Show}/poster.jpg"]));
        Assert.Null(_ledger.Get($"{Show}/poster.jpg"));
    }

    [Fact]
    public void A_byte_identical_foreign_file_is_adopted_without_writing()
    {
        _disk.AddFile($"{Show}/poster.jpg", _shoko.Images["poster-a"].ToArray());

        var summary = Sync(StandardShow());

        Assert.Equal(1, summary.Adopted);
        Assert.DoesNotContain("write " + $"{Show}/poster.jpg", _disk.Operations);
        Assert.Equal("poster-a", _ledger.Get($"{Show}/poster.jpg")!.ImageId);
    }

    [Fact]
    public void A_file_replaced_by_hand_is_released_and_never_overwritten()
    {
        Sync(StandardShow());
        _disk.AddFile($"{Show}/poster.jpg", Encoding.UTF8.GetBytes("my own poster, longer than the original"));

        var first = Sync(StandardShow(poster: "poster-b"));
        var second = Sync(StandardShow(poster: "poster-b"));

        Assert.Single(first.Conflicts);
        Assert.Single(second.Conflicts);
        Assert.Equal("my own poster, longer than the original", Encoding.UTF8.GetString(_disk.Files[$"{Show}/poster.jpg"]));
        Assert.Null(_ledger.Get($"{Show}/poster.jpg"));
    }

    [Fact]
    public void A_same_size_replacement_is_caught_by_the_hash_before_overwriting()
    {
        Sync(StandardShow());
        var original = _disk.Files[$"{Show}/poster.jpg"];
        _disk.AddFile($"{Show}/poster.jpg", Encoding.UTF8.GetBytes(new string('x', original.Length)));

        var summary = Sync(StandardShow(poster: "poster-b"));

        Assert.Single(summary.Conflicts);
        Assert.Equal(new string('x', original.Length), Encoding.UTF8.GetString(_disk.Files[$"{Show}/poster.jpg"]));
    }

    [Fact]
    public void A_slot_waiting_for_a_download_keeps_its_owned_file()
    {
        Sync(StandardShow());

        // The poster slot is NotLocal now: the planner reports its stem, whatever extension the new image will have.
        var waiting = Art(Want($"{Entry}/Ep 01-thumb.jpg", "still-1", ArtSlot.EpisodeThumb)) with { KeepStems = [$"{Show}/poster"] };
        var summary = Sync(waiting);

        Assert.Equal(1, summary.Kept);
        Assert.True(_disk.FileExists($"{Show}/poster.jpg"));
        Assert.NotNull(_ledger.Get($"{Show}/poster.jpg"));
    }

    [Fact]
    public void An_empty_slot_deletes_the_owned_file()
    {
        Sync(StandardShow());

        var summary = Sync(Art(Want($"{Entry}/Ep 01-thumb.jpg", "still-1", ArtSlot.EpisodeThumb)));

        Assert.Equal(2, summary.Deleted);
        Assert.False(_disk.FileExists($"{Show}/poster.jpg"));
        Assert.False(_disk.FileExists($"{Entry}/Ep 01.jpg"));
        Assert.True(_disk.FileExists($"{Entry}/Ep 01-thumb.jpg"));
    }

    [Fact]
    public void A_file_already_gone_is_forgotten()
    {
        Sync(StandardShow());
        _disk.Delete($"{Show}/poster.jpg");

        var summary = Sync(Art());

        Assert.Equal(1, summary.Forgotten);
        Assert.Null(_ledger.Get($"{Show}/poster.jpg"));
    }

    [Fact]
    public void A_failed_hard_link_falls_back_to_a_copy_and_says_so()
    {
        _disk.DisableHardLinks(Entry);

        var summary = Sync(StandardShow());

        Assert.Equal([$"{Entry}/Ep 01.jpg"], summary.LinkFallbacks);
        Assert.False(_disk.AreLinked($"{Entry}/Ep 01-thumb.jpg", $"{Entry}/Ep 01.jpg"));
        Assert.Equal(_disk.Files[$"{Entry}/Ep 01-thumb.jpg"], _disk.Files[$"{Entry}/Ep 01.jpg"]);
        Assert.Equal(LedgerEntryKind.Image, _ledger.Get($"{Entry}/Ep 01.jpg")!.Kind);

        // Next pass: the copy is accepted as it is, linking is not retried every pass.
        Assert.Equal(3, Sync(StandardShow()).Unchanged);
    }

    [Fact]
    public void An_image_shoko_no_longer_has_is_a_failure_that_changes_nothing()
    {
        _shoko.Images.Remove("poster-a");

        var summary = Sync(Art(Want($"{Show}/poster.jpg", "poster-a", size: 10)));

        Assert.Single(summary.Failures);
        Assert.False(_disk.FileExists($"{Show}/poster.jpg"));
        Assert.False(_disk.FileExists($"{Show}/poster.jpg.scrtmp"));
        Assert.Null(_ledger.Get($"{Show}/poster.jpg"));
    }

    [Fact]
    public void A_dry_run_touches_nothing()
    {
        var summary = Sync(StandardShow(), dryRun: true);

        Assert.True(summary.DryRun);
        Assert.Equal((2, 1), (summary.Copied, summary.Linked));
        Assert.Empty(_disk.Operations);
        Assert.Equal(0, _ledger.Count);
        Assert.Equal(0, _shoko.Opens);
    }

    [Fact]
    public void Folder_art_in_a_library_root_and_foreign_extensions_are_refused()
    {
        _disk.AddFolder(Root);
        var plan = Diff(Art(
            Want($"{Root}/poster.jpg", "poster-a"),
            Want($"{Root}/Ep 01-thumb.jpg", "still-1", ArtSlot.EpisodeThumb),
            Want($"{Show}/poster.webp", "poster-a"),
            Want("/elsewhere/poster.jpg", "poster-a")));

        Assert.Equal(ImageActionKind.Copy, plan.Actions.Single(action => action.Path == $"{Root}/Ep 01-thumb.jpg").Kind);
        Assert.Equal(3, plan.Count(ImageActionKind.Conflict));
    }

    [Fact]
    public void A_show_over_budget_finishes_in_three_passes_and_is_correct_after_the_last()
    {
        // The bible's 500 MB under a 200 MB budget, scaled to bytes: five 100-byte posters under a 200-byte budget.
        for (var i = 1; i <= 5; i++)
            _shoko.Images[$"season-{i}"] = Encoding.UTF8.GetBytes(new string((char)('a' + i), 100));
        var images = Enumerable.Range(1, 5).Select(i => Want($"{Show}/season0{i}-poster.jpg", $"season-{i}", ArtSlot.SeasonPoster)).ToArray();
        var artwork = Art(images);

        var passes = 0;
        ImagePlan plan;
        do
        {
            plan = Diff(artwork, budget: 200);
            Assert.True(plan.PlannedBytes <= 200);
            ImageSyncExecutor.Apply(plan, _disk, _ledger, _shoko, new ApplyOptions());
            Assert.True(++passes <= 5, "the budget never lets the show finish");
        }
        while (plan.HasMore);

        Assert.Equal(3, passes);
        Assert.All(images, image => Assert.Equal(_shoko.Images[image.ImageId], _disk.Files[image.Path]));
        Assert.Equal(5, Diff(artwork, budget: 200).Count(ImageActionKind.Unchanged));
    }

    [Fact]
    public void One_copy_always_runs_even_when_it_alone_is_over_budget()
    {
        var plan = Diff(Art(Want($"{Show}/poster.jpg", "poster-a", size: 500)), budget: 100);

        Assert.Equal(1, plan.Count(ImageActionKind.Copy));
        Assert.False(plan.HasMore);
    }

    [Fact]
    public void A_link_waits_when_its_target_copy_is_deferred()
    {
        // Copies run in path order: Ep 00's still spends the budget, so Ep 01's still waits, and its Plex alias with it.
        var plan = Diff(Art(
            Want($"{Entry}/Ep 00-thumb.jpg", "poster-a", ArtSlot.EpisodeThumb, size: 100),
            Want($"{Entry}/Ep 01-thumb.jpg", "still-1", ArtSlot.EpisodeThumb, size: 100),
            Want($"{Entry}/Ep 01.jpg", "still-1", ArtSlot.EpisodeThumb, linkTo: $"{Entry}/Ep 01-thumb.jpg", size: 100)), budget: 150);

        Assert.True(plan.HasMore);
        Assert.Equal(2, plan.Count(ImageActionKind.Deferred));
        Assert.Equal(0, plan.Count(ImageActionKind.Link));
    }

    [Fact]
    public void Purge_removes_owned_images_spares_a_replaced_one_and_leaves_text_files_alone()
    {
        Sync(StandardShow());
        _disk.AddFile($"{Show}/tvshow.nfo", Encoding.UTF8.GetBytes("<!-- managed-by: shoko-scraper v1 --><tvshow/>"));
        _ledger.Set(new LedgerEntry($"{Show}/tvshow.nfo", Key, Ledger.HashOf(_disk.Files[$"{Show}/tvshow.nfo"]), _now));
        _disk.AddFile($"{Entry}/Ep 01-thumb.jpg", Encoding.UTF8.GetBytes("the user's own still"));

        var summary = ImageSyncExecutor.Apply(ImageDiff.PlanPurge(_ledger, _disk), _disk, _ledger, _shoko, new ApplyOptions());

        Assert.Equal(2, summary.Deleted);
        Assert.Single(summary.Conflicts);
        Assert.Equal("the user's own still", Encoding.UTF8.GetString(_disk.Files[$"{Entry}/Ep 01-thumb.jpg"]));
        Assert.True(_disk.FileExists($"{Show}/tvshow.nfo"));
        Assert.NotNull(_ledger.Get($"{Show}/tvshow.nfo"));
        Assert.Equal(1, _ledger.Count);
    }

    [Fact]
    public void The_text_diff_and_text_purge_leave_image_entries_alone()
    {
        Sync(StandardShow());

        var textPlan = DiffEngine.Diff(Key, new Dictionary<string, byte[]>(), _ledger, _disk, _safety);
        var textPurge = DiffEngine.PlanPurge(_ledger, _disk);

        Assert.Empty(textPlan.Actions);
        Assert.Empty(textPurge.Actions);
    }

    [Fact]
    public void A_show_moving_to_another_key_re_records_its_images_without_copying()
    {
        Sync(StandardShow());
        var opens = _shoko.Opens;

        var moved = ImageDiff.Diff(StandardShow() with { ShowKey = "tmdb:1" }, _ledger, _disk, _safety, _shoko, null, [17330]);

        Assert.Equal(3, moved.Count(ImageActionKind.Adopt));
        ImageSyncExecutor.Apply(moved, _disk, _ledger, _shoko, new ApplyOptions());
        Assert.Equal("tmdb:1", _ledger.Get($"{Show}/poster.jpg")!.ShowKey);
        Assert.Equal(LedgerEntryKind.Link, _ledger.Get($"{Entry}/Ep 01.jpg")!.Kind);
        Assert.Equal(opens, _shoko.Opens);
    }

    [Fact]
    public void An_image_that_cannot_be_read_is_left_and_the_others_are_copied()
    {
        Sync(StandardShow());
        _disk.Lock($"{Show}/poster.jpg");

        var plan = Diff(Art(Want($"{Show}/poster.jpg", "poster-b"), Want($"{Show}/background.jpg", "poster-png", ArtSlot.ShowBackdrop)));

        var conflict = Assert.Single(plan.Actions, action => action.Kind == ImageActionKind.Conflict);
        Assert.Equal($"{Show}/poster.jpg", conflict.Path);
        Assert.StartsWith("could not be read", conflict.Reason, StringComparison.Ordinal);
        Assert.False(conflict.ReleaseOwnership);
        Assert.Equal(1, plan.Count(ImageActionKind.Copy));
    }

    [Fact]
    public void Purge_leaves_an_image_that_cannot_be_read()
    {
        Sync(StandardShow());
        _disk.Lock($"{Show}/poster.jpg");

        var summary = ImageSyncExecutor.Apply(ImageDiff.PlanPurge(_ledger, _disk), _disk, _ledger, _shoko, new ApplyOptions());

        Assert.Equal(2, summary.Deleted);
        Assert.True(_disk.FileExists($"{Show}/poster.jpg"));
        Assert.NotNull(_ledger.Get($"{Show}/poster.jpg"));
    }

    [Fact]
    public void A_still_copied_because_its_link_target_was_not_written_is_no_link_fallback()
    {
        _disk.AddFile($"{Entry}/Ep 01-thumb.jpg", Encoding.UTF8.GetBytes("someone else's thumb"));

        var summary = Sync(StandardShow());

        Assert.Single(summary.Conflicts);                                    // the -thumb file is not ours
        Assert.Equal("still of episode 1", Encoding.UTF8.GetString(_disk.Files[$"{Entry}/Ep 01.jpg"]));
        Assert.Empty(summary.LinkFallbacks);                                 // nothing tried to link: links do work here
    }

    [Fact]
    public void A_refused_link_is_a_link_fallback()
    {
        _disk.DisableHardLinks(Entry);

        var summary = Sync(StandardShow());

        Assert.Equal([$"{Entry}/Ep 01.jpg"], summary.LinkFallbacks);
    }
}

public class LedgerMigrationTests
{
    private const string File = "/data/ledger.json";
    private readonly InMemoryFileSystem _disk = new InMemoryFileSystem(PathRules.Ordinal).AddFolder("/data");

    [Fact]
    public void A_v1_ledger_loads_and_every_entry_stays_owned_text()
    {
        _disk.AddFile(File, Encoding.UTF8.GetBytes("""
            { "version": 1, "entries": [ { "path": "/a/tvshow.nfo", "showKey": "tmdb:1", "hash": "abc", "writtenAt": "2026-12-01T00:00:00+00:00", "anidbAnimeIds": [ 7 ] } ] }
            """));

        var ledger = Ledger.Load(_disk, File, PathRules.Ordinal);

        var entry = Assert.Single(ledger.All());
        Assert.True(entry.IsText);
        Assert.False(entry.IsImage);
        Assert.Equal("abc", entry.Hash);
    }

    [Fact]
    public void A_text_only_ledger_stays_version_1_so_a_downgrade_still_reads_it()
    {
        var ledger = new Ledger(PathRules.Ordinal);
        ledger.Set(new LedgerEntry("/a/tvshow.nfo", "tmdb:1", "abc", DateTimeOffset.UnixEpoch));

        ledger.Save(_disk, File);

        var text = Encoding.UTF8.GetString(_disk.Files[File]);
        Assert.Contains("\"version\": 1", text);
        Assert.DoesNotContain("kind", text);
    }

    [Fact]
    public void A_ledger_with_images_saves_as_version_2_and_loads_back()
    {
        var ledger = new Ledger(PathRules.Ordinal);
        ledger.Set(new LedgerEntry("/a/tvshow.nfo", "tmdb:1", "abc", DateTimeOffset.UnixEpoch));
        ledger.Set(new LedgerEntry("/a/poster.jpg", "tmdb:1", "def", DateTimeOffset.UnixEpoch, [7], LedgerEntryKind.Image, "img-1", 1234));
        ledger.Set(new LedgerEntry("/a/b/ep.jpg", "tmdb:1", "ghi", DateTimeOffset.UnixEpoch, [7], LedgerEntryKind.Link, "img-2", 99));

        ledger.Save(_disk, File);
        var loaded = Ledger.Load(_disk, File, PathRules.Ordinal);

        Assert.Contains("\"version\": 2", Encoding.UTF8.GetString(_disk.Files[File]));
        Assert.Equal(ledger.All(), loaded.All(), new EntryComparer());
        Assert.Equal(LedgerEntryKind.Link, loaded.Get("/a/b/ep.jpg")!.Kind);
        Assert.Equal(1234, loaded.Get("/a/poster.jpg")!.Size);
    }

    [Fact]
    public void Image_download_requests_are_throttled_and_survive_a_restart()
    {
        var ledger = new Ledger(PathRules.Ordinal);
        var now = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);

        Assert.True(ledger.TryRecordImageRequest("img-1", now, TimeSpan.FromHours(24)));
        Assert.False(ledger.TryRecordImageRequest("img-1", now.AddHours(23), TimeSpan.FromHours(24)));
        ledger.Save(_disk, File);
        var loaded = Ledger.Load(_disk, File, PathRules.Ordinal);

        Assert.False(loaded.TryRecordImageRequest("img-1", now.AddHours(23), TimeSpan.FromHours(24)));
        Assert.True(loaded.TryRecordImageRequest("img-1", now.AddHours(25), TimeSpan.FromHours(24)));
        Assert.Contains("\"version\": 1", Encoding.UTF8.GetString(_disk.Files[File]));   // requests alone keep version 1
    }

    [Fact]
    public void A_ledger_from_a_newer_build_is_refused()
    {
        _disk.AddFile(File, Encoding.UTF8.GetBytes("""{ "version": 3, "entries": [] }"""));

        Assert.Throws<InvalidOperationException>(() => Ledger.Load(_disk, File, PathRules.Ordinal));
    }

    private sealed class EntryComparer : IEqualityComparer<LedgerEntry>
    {
        public bool Equals(LedgerEntry? a, LedgerEntry? b)
            => a is not null && b is not null && a with { AnidbAnimeIds = null } == b with { AnidbAnimeIds = null }
                && (a.AnidbAnimeIds ?? []).SequenceEqual(b.AnidbAnimeIds ?? []);

        public int GetHashCode(LedgerEntry entry) => entry.Path.GetHashCode(StringComparison.Ordinal);
    }
}

public class PhysicalHardLinkTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("shoko-scraper-links-").FullName;

    [Fact]
    public void Hard_links_work_on_this_platform_and_share_content()
    {
        var disk = new PhysicalFileSystem();
        var first = Path.Combine(_folder, "a-thumb.jpg");
        var second = Path.Combine(_folder, "a.jpg");
        using (var stream = disk.Create(first))
            stream.Write("still"u8);

        Assert.True(disk.TryCreateHardLink(first, second));
        Assert.Equal("still", System.IO.File.ReadAllText(second));
        Assert.Equal(5, disk.GetLength(second));
        Assert.False(disk.TryCreateHardLink(first, second), "linking over an existing file must fail, not replace it");
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
