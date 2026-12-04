using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.Metadata.Shoko;
using ShokoScraper.Core.Sync;
using ShokoScraper.Plugin.Shoko;
using ShokoScraper.Plugin.Sync;
using Xunit;

namespace ShokoScraper.Plugin.Tests;

/// <summary>Rebuilds and audits over several batches, and a pass that fails partway (issues 2 and 3).</summary>
public partial class SidecarSyncTests
{
    // Frieren plus enough AniDB entries with no files that the ledger's show key lands in a second batch of 20.
    private void LibraryOfTwoBatches()
    {
        var fillers = Enumerable.Range(1, 20).Select(i => _shoko.Series(90000 + i, "Filler " + i)).ToList();
        foreach (var filler in fillers)
            FakeShoko.Attach(filler);
        _shoko.Metadata.Setup(m => m.GetAllShokoSeries()).Returns([_series.Object, .. fillers.Select(filler => filler.Object)]);
    }

    private sealed class OnProgress(Action<decimal> report) : IProgress<decimal>
    {
        public void Report(decimal value) => report(value);
    }

    [Fact]
    public async Task Rebuild_reports_what_it_wrote_when_a_show_is_reached_twice()
    {
        await Sync();
        _fs.Delete($"{ShowFolder}/tvshow.nfo");
        LibraryOfTwoBatches();

        var summaries = await _sync.RebuildAllAsync(null, default);

        Assert.Equal(1, summaries.Single(s => s.ShowKey == "tmdb:209867").Written);
    }

    [Fact]
    public async Task Audit_counts_a_show_against_the_budget_once()
    {
        ShowPosters(ShokoImage("poster.jpg", 1024 * 1024));
        await Sync();
        _settings.Current = ArtworkOn(megabytes: 1);
        LibraryOfTwoBatches();

        var summaries = await _sync.AuditAllAsync(null, default);

        var show = summaries.Single(s => s.ShowKey == "tmdb:209867");
        Assert.Equal((1, 0), (show.Artwork!.Copied, show.Artwork.Deferred));
    }

    [Fact]
    public async Task A_sync_between_batches_keeps_its_own_budget()
    {
        ShowPosters(ShokoImage("poster.jpg", 1024 * 1024));
        _settings.Current = ArtworkOn(megabytes: 1);
        _shoko.Metadata.Setup(m => m.GetAllShokoSeries()).Returns([_series.Object]);
        SyncOutcome? live = null;
        // The audit plans the whole 1 MB budget; an event synced while it runs must still copy.
        var progress = new OnProgress(value =>
        {
            if (value > 0 && live is null)
                live = _sync.SyncAsync(["anidb:17617"]).GetAwaiter().GetResult();
        });

        await _sync.AuditAllAsync(progress, default);

        Assert.Equal(1, live!.Shows.Single().Artwork!.Copied);
        Assert.True(_fs.FileExists($"{ShowFolder}/poster.jpg"));
    }

    [Fact]
    public async Task Ledger_is_saved_when_a_later_show_fails()
    {
        var other = _shoko.Series(17618, "Other");
        _shoko.TmdbShow(300000, "Other", 2024, linkedSeries: [other]);
        _fs.AddFolder(FakeShoko.Root + "/Other");
        FakeShoko.Attach(other, _shoko.File("Other/01.mkv", [_shoko.Episode(other, 276001, 1, links: [FakeShoko.Link(300000, 4900001, 1, 1)])]));
        var tripping = new TrippingFileSystem(_fs, path => path.StartsWith(FakeShoko.Root + "/Other/", StringComparison.Ordinal));
        var sync = new SidecarSync(
            new ShowCollector(_shoko.Metadata.Object, _videos.Object, new IdentityResolver(_shoko.Metadata.Object, _shoko.Clock)),
            _shoko.Metadata.Object, _videos.Object, _settings, _ledger, tripping, _shoko.Clock, NullLogger<SidecarSync>.Instance,
            new ArtworkResolver(_shoko.Metadata.Object), _images, _imageManager.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.SyncAsync(["anidb:17617", "anidb:17618"]));

        Assert.True(_fs.FileExists($"{ShowFolder}/tvshow.nfo"));
        Assert.True(_fs.FileExists(LedgerFile));
        Assert.Contains($"{ShowFolder}/tvshow.nfo", Encoding.UTF8.GetString(_fs.Files[LedgerFile]), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_locked_sidecar_is_reported_and_the_rest_is_written()
    {
        await Sync();
        _fs.Delete($"{ShowFolder}/tvshow.nfo");
        _fs.Lock($"{SeasonFolder}/01.nfo");

        var outcome = await Sync();

        var show = outcome.Shows.Single();
        Assert.True(_fs.FileExists($"{ShowFolder}/tvshow.nfo"));
        Assert.Contains(show.Conflicts, conflict => conflict.StartsWith($"{SeasonFolder}/01.nfo (could not be read", StringComparison.Ordinal));
        Assert.NotNull(_ledger.Ledger.Get($"{SeasonFolder}/01.nfo"));
    }

    [Fact]
    public async Task Purge_leaves_a_locked_file_and_deletes_the_rest()
    {
        await Sync();
        _fs.Lock($"{ShowFolder}/tvshow.nfo");

        var summary = await _sync.PurgeAllAsync(default);

        Assert.Equal([$"{ShowFolder}/tvshow.nfo"], Sidecars());
        Assert.Single(summary.Conflicts);
    }

    // Throws on any existence check under one folder: a failure partway through a pass, after earlier shows wrote.
    private sealed class TrippingFileSystem(InMemoryFileSystem inner, Func<string, bool> trips) : IFileSystem
    {
        public bool FileExists(string path) => trips(path) ? throw new InvalidOperationException("tripped: " + path) : inner.FileExists(path);

        public bool DirectoryExists(string path) => inner.DirectoryExists(path);

        public byte[] ReadAllBytes(string path) => inner.ReadAllBytes(path);

        public void WriteAllBytes(string path, byte[] content) => inner.WriteAllBytes(path, content);

        public void Replace(string source, string destination) => inner.Replace(source, destination);

        public void Delete(string path) => inner.Delete(path);

        public void SetUnixFileMode(string path, UnixFileMode mode) => inner.SetUnixFileMode(path, mode);

        public long GetLength(string path) => inner.GetLength(path);

        public Stream OpenRead(string path) => inner.OpenRead(path);

        public Stream Create(string path) => inner.Create(path);

        public bool TryCreateHardLink(string existing, string link) => inner.TryCreateHardLink(existing, link);
    }
}

/// <summary>Which settings saves re-render every series (issue 1).</summary>
public class SettingsSaveTests
{
    [Theory]
    [InlineData(new[] { "ArtworkDefaultApplied", "ArtworkEnabled" }, false)] // first start of a new install
    [InlineData(new[] { "ArtworkDefaultApplied" }, false)] // first start after an upgrade
    [InlineData(new[] { "ArtworkEnabled" }, true)] // the user turns artwork on
    [InlineData(new[] { "Numbering" }, true)]
    [InlineData(new[] { "DebounceSeconds", "FanartPersonalKey" }, false)]
    public void Rerenders_on_output_changes_but_not_on_the_first_start_default(string[] changed, bool rerenders)
        => Assert.Equal(rerenders, ShokoEventBridge.RerendersOnSave(changed));
}
