using System.Collections.Generic;
using System.Linq;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Model;
using ShokoScraper.Core.Render;
using Xunit;

namespace ShokoScraper.Core.Tests;

public class EpisodeNumberingTests
{
    private static EpisodeRef Ep(int season, int episode) => new(season, episode, null, 0);

    [Theory]
    [InlineData(new[] { 1, 1 }, "S01E01")]
    [InlineData(new[] { 0, 4 }, "SP04")]
    [InlineData(new[] { 1, 1, 1, 2 }, "S01E01-E02")]
    [InlineData(new[] { 1, 1, 1, 2, 1, 4 }, "S01E01-E02|S01E04")]
    [InlineData(new[] { 3, 12, 4, 1 }, "S03E12|S04E01")]
    [InlineData(new[] { 0, 4, 0, 5 }, "S00E04-E05")]
    [InlineData(new[] { 21, 892 }, "S21E892")]
    [InlineData(new[] { 1, 2, 1, 1, 1, 2 }, "S01E01-E02")]
    public void Formats_runs(int[] pairs, string expected)
    {
        var episodes = Enumerable.Range(0, pairs.Length / 2).Select(i => Ep(pairs[2 * i], pairs[2 * i + 1]));
        Assert.Equal(expected, string.Join('|', EpisodeNumbering.Tokens(episodes)));
    }
}

public class PathRulesTests
{
    [Theory]
    [InlineData("/a/b/c", "/a/b", true)]
    [InlineData("/a/b", "/a/b", false)]
    [InlineData("/a/bc", "/a/b", false)]
    [InlineData("/a/b/", "/a", true)]
    [InlineData("/a/b", "/", true)]
    public void Strictly_under(string path, string folder, bool expected)
        => Assert.Equal(expected, PathRules.Ordinal.IsStrictlyUnder(path, folder));

    [Fact]
    public void Case_rules_differ()
    {
        Assert.False(PathRules.Ordinal.IsStrictlyUnder("/Media/x", "/media"));
        Assert.True(PathRules.IgnoreCase.IsStrictlyUnder("/Media/x", "/media"));
    }

    [Theory]
    [InlineData("/a/b/c|/a/b/d", "/a/b")]
    [InlineData("/a/b/c", "/a/b/c")]
    [InlineData("/a/x|/b/y", "/")]
    [InlineData("/a/bc|/a/bd", "/a")]
    public void Common_ancestor(string folders, string expected)
        => Assert.Equal(expected, PathRules.Ordinal.CommonAncestor(folders.Split('|')));
}

public class LayoutAndRendererTests
{
    private const string Root = "/media/Anime";

    private static FileIdentity Episode(string path, int season = 1, int episode = 1, int show = 1, MediaKind kind = MediaKind.Episode)
        => new(path, Root, kind, new ShowRef(show, null, null, "Show " + show, 2020), new AnidbEntryRef(100 + show, "Entry"),
            kind == MediaKind.Episode ? [new EpisodeRef(season, episode, 1000 + episode, 2000 + episode)] : []);

    [Fact]
    public void Show_root_climbs_to_the_top_level_folder()
    {
        var plan = LayoutPlanner.PlanShow("tmdb:1", [Episode($"{Root}/Show/Entry/a.mkv")], [], PathRules.Ordinal);

        Assert.Equal(LayoutKind.ShowFolder, plan.Layout);
        Assert.Equal([$"{Root}/Show", $"{Root}/Show/Entry"], plan.Folders.Select(folder => folder.Path));
        Assert.True(plan.Folders[0].IsShowRoot);
        Assert.True(plan.Folders[1].IsSeasonFolder);
    }

    [Fact]
    public void Show_root_stops_below_a_folder_holding_another_show()
    {
        var foreign = new[] { $"{Root}/Seasonal/Other/x.mkv" };
        var plan = LayoutPlanner.PlanShow("tmdb:1", [Episode($"{Root}/Seasonal/Show/Entry/a.mkv")], foreign, PathRules.Ordinal);

        Assert.Equal(LayoutKind.ShowFolder, plan.Layout);
        Assert.Equal($"{Root}/Seasonal/Show", plan.Folders.Single(folder => folder.IsShowRoot).Path);
    }

    [Fact]
    public void Foreign_video_in_a_sibling_folder_keeps_the_root_at_the_entry_folder()
    {
        var foreign = new[] { $"{Root}/Show/Entry2/x.mkv" };
        var plan = LayoutPlanner.PlanShow("tmdb:1", [Episode($"{Root}/Show/Entry/a.mkv")], foreign, PathRules.Ordinal);

        Assert.Equal(LayoutKind.ShowFolder, plan.Layout);
        var folder = Assert.Single(plan.Folders);
        Assert.Equal($"{Root}/Show/Entry", folder.Path);
        Assert.True(folder.IsShowRoot);
    }

    [Fact]
    public void Foreign_video_between_the_show_folders_forces_layout_b()
    {
        var files = new[] { Episode($"{Root}/Show/S1/a.mkv"), Episode($"{Root}/Show/S2/b.mkv", season: 2) };
        var plan = LayoutPlanner.PlanShow("tmdb:1", files, [$"{Root}/Show/x.mkv"], PathRules.Ordinal);

        Assert.Equal(LayoutKind.PerFolder, plan.Layout);
        Assert.All(plan.Folders, folder => Assert.True(folder.IsShowRoot && !folder.IsShared));
    }

    [Fact]
    public void Case_insensitive_rules_group_folders_that_differ_only_in_case()
    {
        var files = new[] { Episode($"{Root}/Show/a.mkv"), Episode($"{Root}/SHOW/b.mkv", episode: 2) };
        var plan = LayoutPlanner.PlanShow("tmdb:1", files, [], PathRules.IgnoreCase);

        Assert.Single(plan.Folders);
        Assert.Equal(2, plan.Folders[0].Files.Count);
    }

    [Fact]
    public void A_pending_file_defers_the_whole_show()
    {
        var files = new[] { Episode($"{Root}/Show/a.mkv"), Episode($"{Root}/Show/b.mkv", kind: MediaKind.Pending) };
        var result = ShowRenderer.Render("tmdb:1", files, [], new RenderOptions(), PathRules.Ordinal);

        Assert.True(result.IsDeferred);
        Assert.Empty(result.Files);
    }

    [Fact]
    public void Rendering_is_deterministic_regardless_of_input_order()
    {
        var files = new List<FileIdentity>
        {
            Episode($"{Root}/Show/S1/a.mkv"),
            Episode($"{Root}/Show/S1/b.mkv", episode: 2),
            Episode($"{Root}/Show/S2/c.mkv", season: 2),
        };
        var first = ShowRenderer.Render("tmdb:1", files, [], new RenderOptions(), PathRules.Ordinal);
        files.Reverse();
        var second = ShowRenderer.Render("tmdb:1", files, [], new RenderOptions(), PathRules.Ordinal);

        Assert.Equal(first.Files.Keys.Order(), second.Files.Keys.Order());
        foreach (var (path, bytes) in first.Files)
            Assert.Equal(bytes, second.Files[path]);
    }

    [Fact]
    public void Every_rendered_file_carries_the_marker_and_no_bom()
    {
        var result = ShowRenderer.Render("tmdb:1", [Episode($"{Root}/Show/S1/a.mkv")], [], new RenderOptions(), PathRules.Ordinal);

        Assert.NotEmpty(result.Files);
        foreach (var bytes in result.Files.Values)
        {
            Assert.True(SidecarMarker.IsOwned(bytes));
            Assert.NotEqual(0xEF, bytes[0]);
            Assert.DoesNotContain((byte)'\r', bytes);
        }
    }
}

public class ArchitectureTests
{
    [Fact]
    public void Core_never_references_shoko()
    {
        var references = typeof(FileIdentity).Assembly.GetReferencedAssemblies().Select(name => name.Name ?? "");
        Assert.DoesNotContain(references, name => name.StartsWith("Shoko", System.StringComparison.OrdinalIgnoreCase));
    }
}
