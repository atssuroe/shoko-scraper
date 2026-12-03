using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using ShokoScraper.Core.Artwork;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Model;
using ShokoScraper.Core.Sync;
using Xunit;

namespace ShokoScraper.Core.Tests;

/// <summary>
///   The offline half of acceptance A-T7 (artwork bible section 12): a 100-show, 2,000-episode library with every slot
///   filled, enabled at once. It finishes over budgeted passes, then a steady-state pass reads no image bytes.
/// </summary>
public class ArtworkScaleTests
{
    private const string Root = "/media/Anime";
    private const int Shows = 100;
    private const int EpisodesPerShow = 20;

    [Fact]
    public void Enabling_artwork_on_a_large_library_finishes_in_budgeted_passes_then_costs_only_lengths()
    {
        var disk = new InMemoryFileSystem(PathRules.Ordinal);
        var ledger = new Ledger(PathRules.Ordinal);
        var shoko = new FakeImageSource();
        var safety = new SafetyRules([Root], PathRules.Ordinal);
        var shows = Enumerable.Range(1, Shows).Select(show => Library(show, disk, shoko)).ToList();
        var results = shows.Select(show => ArtworkPlanner.Plan(show.Key, show.Files, [], show.Artwork, new ArtworkOptions(), PathRules.Ordinal)).ToList();
        var wanted = results.Sum(result => result.Images.Count);
        Assert.Equal(Shows * (4 + 1 + 2 * EpisodesPerShow), wanted);   // show art, one season poster, two still names per episode

        // Passes as the worker runs them: one budget per pass, shows in order, until nothing is left.
        const long Budget = 200L * 1024 * 1024;
        var passes = 0;
        bool more;
        do
        {
            more = false;
            var left = Budget;
            foreach (var (result, show) in results.Zip(shows))
            {
                var plan = ImageDiff.Diff(result, ledger, disk, safety, shoko, Math.Max(0, left), [show.Anime]);
                var summary = ImageSyncExecutor.Apply(plan, disk, ledger, shoko, new ApplyOptions());
                left -= summary.BytesCopied;
                Assert.True(summary.BytesCopied <= Budget + 1024 * 1024, "one pass copied far more than its budget");
                more |= plan.HasMore;
            }

            Assert.True(++passes < 20, "the library never finished");
        }
        while (more);

        Assert.True(passes > 1, "the library fit one pass; the budget was not exercised");
        Assert.Equal(wanted, ledger.All().Count(entry => entry.IsImage));

        // Steady state: lengths only. No image opened, no byte read, nothing written.
        var (opens, read, writes) = (shoko.Opens, disk.BytesRead, disk.Operations.Count);
        var timer = Stopwatch.StartNew();
        foreach (var (result, show) in results.Zip(shows))
        {
            var plan = ImageDiff.Diff(result, ledger, disk, safety, shoko, Budget, [show.Anime]);
            Assert.Equal(result.Images.Count, plan.Count(ImageActionKind.Unchanged));
            ImageSyncExecutor.Apply(plan, disk, ledger, shoko, new ApplyOptions());
        }

        timer.Stop();
        Assert.Equal((opens, read, writes), (shoko.Opens, disk.BytesRead, disk.Operations.Count));
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), $"a steady-state pass over {wanted} images took {timer.Elapsed}");
    }

    private sealed record Show(string Key, int Anime, IReadOnlyList<FileIdentity> Files, ShowArtwork Artwork);

    // One show folder with its episodes, and a candidate per slot sized like real art: posters 300 KB, backdrops
    // 600 KB, logos and banners 100 KB, stills 150 KB.
    private static Show Library(int number, InMemoryFileSystem disk, FakeImageSource shoko)
    {
        var id = number.ToString("000", CultureInfo.InvariantCulture);
        var folder = $"{Root}/Show {id}";
        disk.AddFolder(folder);
        var files = Enumerable.Range(1, EpisodesPerShow).Select(episode =>
        {
            var path = $"{folder}/Show {id} - {episode:00}.mkv";
            disk.AddFile(path, [0]);
            return new FileIdentity(path, Root, MediaKind.Episode, new ShowRef(1000 + number, null, null, "Show " + id, 2020), new AnidbEntryRef(number, "Show " + id),
                [new EpisodeRef(1, episode, 50000 + number * 100 + episode, number * 100 + episode)]);
        }).ToList();

        ImageInfo Image(string name, ImageKind kind, int kilobytes, ImageFormat format = ImageFormat.Jpeg)
        {
            var imageId = $"{id}-{name}";
            shoko.Images[imageId] = new byte[kilobytes * 1024];
            return new ImageInfo(imageId, kind, ArtSource.Tmdb, format, Size: kilobytes * 1024);
        }

        var artwork = new ShowArtwork(
            new Dictionary<ArtSlot, IReadOnlyList<ImageInfo>>
            {
                [ArtSlot.ShowPoster] = [Image("poster", ImageKind.Poster, 300)],
                [ArtSlot.ShowBackdrop] = [Image("backdrop", ImageKind.Backdrop, 600)],
                [ArtSlot.ShowLogo] = [Image("logo", ImageKind.Logo, 100, ImageFormat.Png)],
                [ArtSlot.ShowBanner] = [Image("banner", ImageKind.Banner, 100)],
            },
            new Dictionary<int, IReadOnlyList<ImageInfo>> { [1] = [Image("s1", ImageKind.Poster, 300)] },
            files.ToDictionary(file => file.Episodes[0].AnidbEpisodeId, file => (IReadOnlyList<ImageInfo>)[Image("e" + file.Episodes[0].AnidbEpisodeId, ImageKind.Backdrop, 150)]));
        return new Show(files[0].ShowKey, number, files, artwork);
    }
}
