using System;
using System.Linq;
using Moq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Shoko;
using ShokoScraper.Core.Model;
using ShokoScraper.Plugin.Shoko;
using Xunit;

namespace ShokoScraper.Plugin.Tests;

/// <summary>The resolver rows of design bible section 10, plus the owner's decisions since.</summary>
public class IdentityResolverTests
{
    private const int Show = 209867;
    private readonly FakeShoko _shoko = new();
    private readonly IdentityResolver _resolver;

    public IdentityResolverTests()
    {
        _resolver = new IdentityResolver(_shoko.Metadata.Object, _shoko.Clock);
        _shoko.TmdbShow(Show, "Frieren: Beyond Journey's End", 2023, tvdb: 424536, imdb: "tt22248376");
    }

    private Resolution Resolve(Microsoft.Extensions.Logging.Abstractions.NullLogger? _ = null, ResolverOptions? options = null, params Mock<IShokoEpisode>?[] episodes)
        => _resolver.Resolve(_shoko.File("Show/file.mkv", episodes), options ?? ResolverOptions.Default);

    private Resolution Resolve(params Mock<IShokoEpisode>?[] episodes) => Resolve(null, null, episodes);

    private static string Numbers(FileIdentity identity) => string.Join(" ", identity.Episodes.Select(e => $"{e.Season}x{e.Episode}"));

    [Fact]
    public void Linked_episode_takes_the_tmdb_show_season_and_episode()
    {
        var series = _shoko.Series(17617);
        var episode = _shoko.Episode(series, 275001, 1, title: "AniDB title",
            links: [FakeShoko.Link(Show, 4800001, 1, 1, FakeShoko.TmdbEpisode(Show, 1, 1, "The Journey's End"))]);

        var identity = Resolve(episode).Identity;

        Assert.Equal(MediaKind.Episode, identity.Kind);
        Assert.Equal("tmdb:209867", identity.ShowKey);
        Assert.Equal(new ShowRef(Show, 424536, "tt22248376", "Frieren: Beyond Journey's End", 2023), identity.Show);
        var reference = Assert.Single(identity.Episodes);
        Assert.Equal((1, 1, 4800001, 275001, "The Journey's End"), (reference.Season, reference.Episode, reference.TmdbEpisodeId, reference.AnidbEpisodeId, reference.Title));
        Assert.Equal(new AnidbEntryRef(17617, "Show"), identity.AnidbEntry);
    }

    [Fact]
    public void Placeholder_tmdb_title_gives_way_to_a_real_anidb_title()
    {
        var series = _shoko.Series(40002);
        var tmdb = FakeShoko.TmdbEpisode(Show, 1, 10, "Episode 10");
        var withAnidbTitle = _shoko.Episode(series, 400010, 10, title: "Brothers Reunited", links: [FakeShoko.Link(Show, 5000010, 1, 10, tmdb)]);
        var withoutTitle = _shoko.Episode(series, 400011, 11, links: [FakeShoko.Link(Show, 5000011, 1, 11, FakeShoko.TmdbEpisode(Show, 1, 11, "Episode 11"))]);

        Assert.Equal("Brothers Reunited", Resolve(withAnidbTitle).Identity.Episodes.Single().Title);
        Assert.Null(Resolve(withoutTitle).Identity.Episodes.Single().Title);
    }

    [Fact]
    public void Split_cour_second_entry_episode_one_is_s01e13()
    {
        var series = _shoko.Series(17141);
        var episode = _shoko.Episode(series, 270001, 1, links: [FakeShoko.Link(Show, 3500013, 1, 13)]);

        Assert.Equal("1x13", Numbers(Resolve(episode).Identity));
    }

    [Fact]
    public void Ova_linked_to_season_zero_is_a_special()
    {
        var series = _shoko.Series(18001, type: AnimeType.OVA);
        var episode = _shoko.Episode(series, 295001, 1, links: [FakeShoko.Link(Show, 4800105, 0, 5)]);

        Assert.Equal("0x5", Numbers(Resolve(episode).Identity));
    }

    [Fact]
    public void Anidb_special_that_tmdb_counts_as_regular_follows_the_link()
    {
        var series = _shoko.Series(17617);
        var recap = _shoko.Episode(series, 290002, 2, EpisodeType.Special, links: [FakeShoko.Link(Show, 4800013, 1, 13)]);

        Assert.Equal("1x13", Numbers(Resolve(recap).Identity));
    }

    [Fact]
    public void Double_length_episode_gives_both_tmdb_episodes()
    {
        var series = _shoko.Series(17617);
        var episode = _shoko.Episode(series, 275001, 1, links: [FakeShoko.Link(Show, 4800002, 1, 2, ordering: 1), FakeShoko.Link(Show, 4800001, 1, 1, ordering: 0)]);

        Assert.Equal("1x1 1x2", Numbers(Resolve(episode).Identity));
    }

    [Fact]
    public void Multi_episode_file_concatenates_its_episodes_in_order()
    {
        var series = _shoko.Series(17617);
        var third = _shoko.Episode(series, 275003, 3, links: [FakeShoko.Link(Show, 4800003, 1, 3)]);
        var first = _shoko.Episode(series, 275001, 1, links: [FakeShoko.Link(Show, 4800001, 1, 1)]);

        Assert.Equal("1x1 1x3", Numbers(Resolve(third, first).Identity));
    }

    [Fact]
    public void Episodes_of_different_tmdb_shows_in_one_file_write_nothing()
    {
        var series = _shoko.Series(6000);
        var a = _shoko.Episode(series, 60001, 1, links: [FakeShoko.Link(2001, 20001, 1, 1)]);
        var b = _shoko.Episode(series, 60027, 27, links: [FakeShoko.Link(2002, 20101, 1, 1)]);

        var identity = Resolve(a, b).Identity;

        Assert.Equal(MediaKind.Unresolved, identity.Kind);
        Assert.Contains("different TMDB shows", identity.SkipReason);
    }

    [Fact]
    public void Show_id_comes_from_the_episode_link_not_the_series()
    {
        var series = _shoko.Series(6000);
        var episode = _shoko.Episode(series, 60027, 27, links: [FakeShoko.Link(2002, 20101, 1, 1)]);
        _shoko.TmdbShow(2002, "Sequel Show", 2012);

        Assert.Equal("tmdb:2002", Resolve(episode).Identity.ShowKey);
    }

    [Fact]
    public void Preferred_tmdb_ordering_renumbers_the_episode()
    {
        var series = _shoko.Series(17617);
        var tmdb = FakeShoko.TmdbEpisode(Show, 1, 13, preferred: FakeShoko.Place(2, 1, isDefault: false));
        var episode = _shoko.Episode(series, 275013, 13, links: [FakeShoko.Link(Show, 4800013, 1, 13, tmdb)]);

        Assert.Equal("2x1", Numbers(Resolve(episode).Identity));
        Assert.Equal("1x13", Numbers(Resolve(null, ResolverOptions.Default with { RespectPreferredOrdering = false }, episode).Identity));
    }

    [Fact]
    public void Episode_left_out_of_the_preferred_ordering_uses_default_tmdb_numbering()
    {
        var series = _shoko.Series(17617);
        var tmdb = FakeShoko.TmdbEpisode(Show, 1, 13, preferredIsMissing: true);
        var episode = _shoko.Episode(series, 275013, 13, links: [FakeShoko.Link(Show, 4800013, 1, 13, tmdb)]);

        var resolution = Resolve(episode);

        Assert.Equal("1x13", Numbers(resolution.Identity));
        Assert.Contains(resolution.Notes, note => note.Contains("left out of its show's preferred ordering", StringComparison.Ordinal));
    }

    [Fact]
    public void A_local_user_ordering_is_not_followed()
    {
        var series = _shoko.Series(17617);
        var tmdb = FakeShoko.TmdbEpisode(Show, 1, 13, preferred: FakeShoko.Place(5, 5, isDefault: false, orderingSource: "user"));
        var episode = _shoko.Episode(series, 275013, 13, links: [FakeShoko.Link(Show, 4800013, 1, 13, tmdb)]);

        var resolution = Resolve(episode);

        Assert.Equal("1x13", Numbers(resolution.Identity));
        Assert.Contains(resolution.Notes, note => note.Contains("local user ordering", StringComparison.Ordinal));
    }

    [Fact]
    public void Special_carries_its_airs_before_placement()
    {
        var series = _shoko.Series(17617);
        var tmdb = FakeShoko.TmdbEpisode(Show, 0, 1, airsBeforeSeason: 1, airsBeforeEpisode: 2);
        var special = _shoko.Episode(series, 290001, 1, EpisodeType.Special, links: [FakeShoko.Link(Show, 4800101, 0, 1, tmdb)]);

        var reference = Assert.Single(Resolve(special).Identity.Episodes);
        Assert.Equal((1, 2), (reference.AirsBeforeSeason, reference.AirsBeforeEpisode));
    }

    [Fact]
    public void Movie_link_resolves_to_a_tmdb_movie()
    {
        var series = _shoko.Series(16780, type: AnimeType.Movie);
        var episode = _shoko.Episode(series, 230001, 1, movieLinks: [FakeShoko.MovieLink(916224, FakeShoko.Movie("Suzume", 2022, "tt16428256"))]);

        var identity = Resolve(episode).Identity;

        Assert.Equal(MediaKind.Movie, identity.Kind);
        Assert.Equal(916224, identity.TmdbMovieId);
        Assert.Equal(("Suzume", 2022, "tt16428256"), (identity.Show.Title, identity.Show.Year, identity.Show.ImdbId));
    }

    [Fact]
    public void Movie_tmdb_lists_as_an_episode_follows_the_episode_link()
    {
        var series = _shoko.Series(16780, type: AnimeType.Movie);
        var episode = _shoko.Episode(series, 230001, 1, links: [FakeShoko.Link(Show, 4800120, 0, 20)], movieLinks: [FakeShoko.MovieLink(916224)]);

        var identity = Resolve(episode).Identity;

        Assert.Equal(MediaKind.Episode, identity.Kind);
        Assert.Equal("0x20", Numbers(identity));
    }

    [Fact]
    public void Unlinked_new_series_waits_during_the_grace_period()
    {
        var series = _shoko.Series(40001);
        var episode = _shoko.Episode(series, 300004, 4);

        var identity = _resolver.Resolve(_shoko.File("Show/04.mkv", [episode], releaseAge: TimeSpan.FromSeconds(3)), ResolverOptions.Default).Identity;

        Assert.Equal(MediaKind.Pending, identity.Kind);
        Assert.Equal("anidb:40001", identity.ShowKey);
    }

    [Fact]
    public void Unlinked_series_falls_back_to_anidb_numbering_after_the_grace_period()
    {
        var series = _shoko.Series(4242, "Obscure OVA", 1994);
        var regular = _shoko.Episode(series, 42001, 1, title: "First");
        var special = _shoko.Episode(series, 42101, 1, EpisodeType.Special);

        var identity = Resolve(regular, special).Identity;

        Assert.Equal(MediaKind.Episode, identity.Kind);
        Assert.Equal(IdentitySource.AnidbFallback, identity.Source);
        Assert.Equal("anidb:4242", identity.ShowKey);
        Assert.Equal("0x1 1x1", Numbers(identity));
        Assert.Equal(new ShowRef(null, null, null, "Obscure OVA", 1994), identity.Show);
        Assert.Equal("First", identity.Episodes.Single(e => e.Season == 1).Title);
        Assert.Null(identity.Episodes.Single(e => e.Season == 0).Title);
    }

    [Fact]
    public void Series_with_auto_linking_off_falls_back_at_once()
    {
        var series = _shoko.Series(4242, autoLinkDisabled: true);
        var episode = _shoko.Episode(series, 42001, 1);

        var identity = _resolver.Resolve(_shoko.File("Show/01.mkv", [episode], releaseAge: TimeSpan.FromSeconds(3)), ResolverOptions.Default).Identity;

        Assert.Equal(IdentitySource.AnidbFallback, identity.Source);
    }

    [Fact]
    public void Fallback_off_leaves_unlinked_files_unresolved()
    {
        var series = _shoko.Series(4242);
        var episode = _shoko.Episode(series, 42001, 1);

        var identity = Resolve(null, ResolverOptions.Default with { AnidbFallback = false }, episode).Identity;

        Assert.Equal(MediaKind.Unresolved, identity.Kind);
        Assert.Equal("no TMDB link", identity.SkipReason);
    }

    [Fact]
    public void Unlinked_episode_of_a_linked_series_never_gets_anidb_numbering()
    {
        var series = _shoko.Series(17141);
        _shoko.SeriesHasTmdbLinks(17141);
        var episode = _shoko.Episode(series, 270012, 12);

        var waiting = _resolver.Resolve(_shoko.File("Show/12.mkv", [episode], releaseAge: TimeSpan.FromMinutes(1)), ResolverOptions.Default).Identity;
        var later = Resolve(episode).Identity;

        Assert.Equal(MediaKind.Pending, waiting.Kind);
        Assert.Equal(MediaKind.Unresolved, later.Kind);
        Assert.Contains("has no TMDB link", later.SkipReason);
    }

    [Fact]
    public void Missing_shoko_episode_waits_then_is_unresolved_not_a_fallback()
    {
        var waiting = _resolver.Resolve(_shoko.File("Show/01.mkv", [null], TimeSpan.FromSeconds(3), false, true, 40001), ResolverOptions.Default).Identity;
        var later = _resolver.Resolve(_shoko.File("Show/01.mkv", [null], TimeSpan.FromHours(1), false, true, 40001), ResolverOptions.Default).Identity;

        Assert.Equal((MediaKind.Pending, "anidb:40001"), (waiting.Kind, waiting.ShowKey));
        Assert.Equal(MediaKind.Unresolved, later.Kind);
        Assert.Equal("AniDB metadata not imported yet", later.SkipReason);
    }

    [Fact]
    public void Ignored_video_and_video_without_release_write_nothing()
    {
        var series = _shoko.Series(17617);
        var episode = _shoko.Episode(series, 275001, 1, links: [FakeShoko.Link(Show, 4800001, 1, 1)]);

        var ignored = _resolver.Resolve(_shoko.File("a.mkv", [episode], ignored: true), ResolverOptions.Default).Identity;
        var unmatched = _resolver.Resolve(_shoko.File("b.mkv", [episode], hasRelease: false), ResolverOptions.Default).Identity;

        Assert.Equal(("video is ignored", "no release"), (ignored.SkipReason, unmatched.SkipReason));
        Assert.All(new[] { ignored, unmatched }, identity => Assert.Equal(MediaKind.Unresolved, identity.Kind));
    }

    [Fact]
    public void Hidden_episode_writes_nothing()
    {
        var series = _shoko.Series(17617);
        var episode = _shoko.Episode(series, 275001, 1, hidden: true, links: [FakeShoko.Link(Show, 4800001, 1, 1)]);

        Assert.Equal(MediaKind.Unresolved, Resolve(episode).Identity.Kind);
    }

    [Fact]
    public void Link_to_nothing_counts_as_no_link()
    {
        var series = _shoko.Series(4242);
        var episode = _shoko.Episode(series, 42001, 1, links: [FakeShoko.Link(Show, 0, null, null, linkedToNothing: true)]);

        Assert.Equal(IdentitySource.AnidbFallback, Resolve(episode).Identity.Source);
    }

    [Fact]
    public void Crossover_uses_the_series_of_the_first_link()
    {
        var first = _shoko.Series(17617);
        var other = _shoko.Series(99);
        var a = _shoko.Episode(first, 275001, 1, links: [FakeShoko.Link(Show, 4800001, 1, 1)]);
        var b = _shoko.Episode(other, 990001, 1, links: [FakeShoko.Link(5, 50001, 1, 1)]);

        var resolution = Resolve(a, b);

        Assert.Equal("tmdb:209867", resolution.Identity.ShowKey);
        Assert.Equal("1x1", Numbers(resolution.Identity));
        Assert.Contains(resolution.Notes, note => note.Contains("crossover", StringComparison.Ordinal));
    }

    [Fact]
    public void Extras_are_skipped_by_default()
    {
        var series = _shoko.Series(17617);
        var credits = _shoko.Episode(series, 280001, 1, EpisodeType.Credits);

        Assert.Equal(MediaKind.Extra, Resolve(credits).Identity.Kind);
    }

    [Fact]
    public void Extras_as_specials_follow_the_last_real_special_in_a_fallback_show()
    {
        var series = _shoko.Series(4242, anidbEpisodes:
        [
            FakeShoko.AnidbEpisode(42101, EpisodeType.Special, 1),
            FakeShoko.AnidbEpisode(42102, EpisodeType.Special, 2),
            FakeShoko.AnidbEpisode(42201, EpisodeType.Credits, 1),
            FakeShoko.AnidbEpisode(42301, EpisodeType.Trailer, 1),
        ]);
        var trailer = _shoko.Episode(series, 42301, 1, EpisodeType.Trailer);

        var identity = Resolve(null, ResolverOptions.Default with { ExtrasMode = ExtrasMode.Specials }, trailer).Identity;

        Assert.Equal("0x4", Numbers(identity));
    }

    [Fact]
    public void Unlinked_extra_in_a_tmdb_show_is_not_numbered_into_season_zero()
    {
        var series = _shoko.Series(17617);
        _shoko.SeriesHasTmdbLinks(17617);
        var credits = _shoko.Episode(series, 280001, 1, EpisodeType.Credits);

        var identity = Resolve(null, ResolverOptions.Default with { ExtrasMode = ExtrasMode.Specials }, credits).Identity;

        Assert.Equal(MediaKind.Unresolved, identity.Kind);
    }

    [Fact]
    public void Title_language_setting_picks_that_language()
    {
        var series = _shoko.Series(4242, "Obscure OVA");
        var episode = _shoko.Episode(series, 42001, 1);

        var identity = Resolve(null, ResolverOptions.Default with { TitleLanguage = TitlePreference.English }, episode).Identity;

        Assert.Equal("Obscure OVA (EN)", identity.Show.Title);
    }

    [Fact]
    public void Fallback_movie_without_tmdb_link_is_an_anidb_movie()
    {
        var series = _shoko.Series(30000, "Old Film", 1988, type: AnimeType.Movie);
        var episode = _shoko.Episode(series, 300001, 1);

        var identity = Resolve(episode).Identity;

        Assert.Equal((MediaKind.Movie, IdentitySource.AnidbFallback, "anidb-movie:30000"), (identity.Kind, identity.Source, identity.ShowKey));
    }
}

public class PlaceholderTitleTests
{
    [Theory]
    [InlineData("Episode 10", true)]
    [InlineData("episode 3", true)]
    [InlineData("Ep. 7", true)]
    [InlineData("Episode #12", true)]
    [InlineData("第10話", true)]
    [InlineData("Folge 4", true)]
    [InlineData("Episode 10: The Return", false)]
    [InlineData("The Tenth Episode", false)]
    [InlineData("Each of Their Roles", false)]
    public void Recognises_generic_titles(string title, bool expected)
        => Assert.Equal(expected, IdentityResolver.IsPlaceholderTitle(title));
}
