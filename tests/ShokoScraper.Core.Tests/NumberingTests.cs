using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Model;
using ShokoScraper.Core.Render;
using ShokoScraper.Core.Sync;
using Xunit;

namespace ShokoScraper.Core.Tests;

public class NumberingTests
{
    private static readonly ShowRef Show = new(500, 600, "tt1", "Show", 2020);
    private static readonly AnidbEntryRef Entry = new(77, "Entry");

    private static FileIdentity File(MediaKind kind = MediaKind.Episode, IdentitySource source = IdentitySource.Tmdb, AnidbView? anidb = null, params EpisodeRef[] episodes)
        => new("/m/Show/a.mkv", "/m", kind, Show, Entry, episodes, Source: source, Anidb: anidb);

    [Fact]
    public void Tmdb_mode_returns_the_files_untouched()
    {
        IReadOnlyList<FileIdentity> files = [File(episodes: new EpisodeRef(2, 3, 1, 2, Absolute: 30))];

        Assert.Same(files, Numbering.Apply(files, NumberingMode.Tmdb).Files);
    }

    [Fact]
    public void Absolute_puts_regular_episodes_in_season_1_and_keeps_specials()
    {
        var file = File(episodes: [
            new EpisodeRef(0, 5, 10, 20, AirsBeforeSeason: 2, AirsBeforeEpisode: 1),
            new EpisodeRef(2, 1, 11, 21, Absolute: 29)]);

        var numbered = Numbering.Apply([file], NumberingMode.Absolute).Files.Single();

        Assert.Equal([(1, 29), (0, 5)], numbered.Episodes.Select(e => (e.Season, e.Episode)));
        Assert.All(numbered.Episodes, e => Assert.Null(e.AirsBeforeSeason));   // TMDB seasons do not exist here
        Assert.Equal(file.ShowKey, numbered.ShowKey);
    }

    [Fact]
    public void A_file_the_mode_cannot_number_is_not_written_half_numbered()
    {
        var noAbsolute = File(episodes: [new EpisodeRef(1, 1, 11, 21, Absolute: 1), new EpisodeRef(1, 2, 12, 22)]);
        var noView = File(episodes: new EpisodeRef(1, 1, 11, 21));

        var (absolute, absoluteWarnings) = Numbering.Apply([noAbsolute], NumberingMode.Absolute);
        var (anidb, anidbWarnings) = Numbering.Apply([noView], NumberingMode.Anidb);

        Assert.Equal(MediaKind.Unresolved, absolute.Single().Kind);
        Assert.Contains("S01E02", Assert.Single(absoluteWarnings));
        Assert.Equal(MediaKind.Unresolved, anidb.Single().Kind);
        Assert.Single(anidbWarnings);
    }

    [Fact]
    public void Anidb_makes_the_entry_the_show_with_no_tmdb_tvdb_or_imdb_id()
    {
        var view = new AnidbView(new ShowRef(500, 600, "tt1", "Entry", 2021), [new EpisodeRef(1, 1, 11, 21)]);
        var numbered = Numbering.Apply([File(anidb: view, episodes: new EpisodeRef(2, 1, 11, 21))], NumberingMode.Anidb).Files.Single();

        Assert.Equal("anidb:77", numbered.ShowKey);
        Assert.Equal(new ShowRef(null, null, null, "Entry", 2021), numbered.Show);
        Assert.Equal((1, 1), (numbered.Episodes[0].Season, numbered.Episodes[0].Episode));
    }

    [Theory]
    [InlineData(MediaKind.Movie)]
    [InlineData(MediaKind.Extra)]
    [InlineData(MediaKind.Pending)]
    [InlineData(MediaKind.Unresolved)]
    public void Other_kinds_pass_through_every_mode(MediaKind kind)
    {
        var file = File(kind, episodes: new EpisodeRef(2, 1, 11, 21));

        Assert.Same(file, Numbering.Apply([file], NumberingMode.Absolute).Files.Single());
        Assert.Same(file, Numbering.Apply([file], NumberingMode.Anidb).Files.Single());
    }

    [Fact]
    public void Files_already_in_anidb_numbering_are_the_same_in_every_mode()
    {
        var fallback = File(source: IdentitySource.AnidbFallback, episodes: new EpisodeRef(1, 1, null, 21));

        Assert.Same(fallback, Numbering.Apply([fallback], NumberingMode.Absolute).Files.Single());
        Assert.Same(fallback, Numbering.Apply([fallback], NumberingMode.Anidb).Files.Single());
    }
}

/// <summary>Switching numbering on a library already written (numbering-modes design, section 7).</summary>
public class NumberingSwitchTests
{
    private const string Show = "/media/Anime/Frieren - Beyond Journey's End";

    [Fact]
    public void Switching_tmdb_to_anidb_and_back_moves_tvshow_nfo_and_touches_nothing_foreign()
    {
        var input = JsonSerializer.Deserialize<GoldenTests.GoldenInput>(System.IO.File.ReadAllBytes(Path.Combine(GoldenRoot(), "anidb-nested-entries", "input.json")), ArtworkGoldenTests.Json)!;
        var disk = new InMemoryFileSystem(PathRules.Ordinal);
        foreach (var file in input.Files)
            disk.AddFile(file.VideoPath, [1]);
        disk.AddFile($"{Show}/Sousou no Frieren/notes.txt", Encoding.UTF8.GetBytes("the user's"));
        var ledger = new Ledger(PathRules.Ordinal);
        var safety = new SafetyRules(["/media/Anime"], PathRules.Ordinal);

        SyncSummary Pass(NumberingMode mode)
        {
            var key = input.Files[0].ShowKey;
            var render = ShowRenderer.Render(key, input.Files, [], input.Options with { Numbering = mode }, PathRules.Ordinal);
            return SyncExecutor.Apply(DiffEngine.Diff(key, render.Files, ledger, disk, safety), disk, ledger, new ApplyOptions());
        }

        Pass(NumberingMode.Tmdb);
        Assert.True(disk.FileExists($"{Show}/tvshow.nfo"));
        Assert.False(disk.FileExists($"{Show}/Sousou no Frieren/tvshow.nfo"));

        var toAnidb = Pass(NumberingMode.Anidb);
        Assert.False(disk.FileExists($"{Show}/tvshow.nfo"));                       // owned, no longer wanted: deleted
        Assert.True(disk.FileExists($"{Show}/Sousou no Frieren/tvshow.nfo"));
        Assert.True(disk.FileExists($"{Show}/Sousou no Frieren (2026)/tvshow.nfo"));
        Assert.Contains("<episode>1</episode>", Encoding.UTF8.GetString(disk.Files[$"{Show}/Sousou no Frieren (2026)/[Group] Frieren S2 - 01.nfo"]));
        Assert.Empty(toAnidb.Conflicts);

        var back = Pass(NumberingMode.Tmdb);
        Assert.True(disk.FileExists($"{Show}/tvshow.nfo"));
        Assert.False(disk.FileExists($"{Show}/Sousou no Frieren/tvshow.nfo"));
        Assert.Contains("<season>2</season>", Encoding.UTF8.GetString(disk.Files[$"{Show}/Sousou no Frieren (2026)/[Group] Frieren S2 - 01.nfo"]));
        Assert.Empty(back.Conflicts);
        Assert.Equal("the user's", Encoding.UTF8.GetString(disk.Files[$"{Show}/Sousou no Frieren/notes.txt"]));
        Assert.Equal(0, Pass(NumberingMode.Tmdb).Written);                       // and it settles
    }

    private static string GoldenRoot([CallerFilePath] string thisFile = "")
        => Path.Combine(Path.GetDirectoryName(thisFile)!, "Golden");
}
