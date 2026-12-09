using System;
using System.Collections.Generic;
using System.Linq;
using Moq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Shoko;
using ShokoScraper.Core.Model;
using ShokoScraper.Core.Render;
using ShokoScraper.Plugin.Shoko;
using Xunit;

namespace ShokoScraper.Plugin.Tests;

/// <summary>Milestone N2 of the numbering-modes design: the resolver fills absolute and AniDB numbering.</summary>
public class NumberingResolverTests
{
    private const int Show = 37854;
    private readonly FakeShoko _shoko = new();
    private readonly IdentityResolver _resolver;

    public NumberingResolverTests()
    {
        _resolver = new IdentityResolver(_shoko.Metadata.Object, _shoko.Clock);
        _shoko.TmdbShow(Show, "One Piece", 1999, tvdb: 81797);
    }

    private Resolution Resolve(ResolverOptions? options = null, params Mock<IShokoEpisode>[] episodes)
        => _resolver.Resolve(_shoko.File("One Piece/file.mkv", episodes), options ?? ResolverOptions.Default);

    [Fact]
    public void An_episode_group_gives_shokos_continuous_absolute_number()
    {
        var series = _shoko.Series(69, "One Piece", 1999);
        var tmdb = FakeShoko.TmdbEpisode(Show, 21, 892, preferred: FakeShoko.Place(20, 10, isDefault: false, absolute: 1000));
        var episode = _shoko.Episode(series, 2000, 1000, links: [FakeShoko.Link(Show, 101000, 21, 892, tmdb)]);

        var reference = Resolve(episodes: episode).Identity.Episodes.Single();

        Assert.Equal((20, 10, 1000), (reference.Season, reference.Episode, reference.Absolute));
    }

    [Fact]
    public void The_default_ordering_gives_the_episodes_own_absolute_number()
    {
        var series = _shoko.Series(69, "One Piece", 1999);
        var tmdb = FakeShoko.TmdbEpisode(Show, 21, 892, absolute: 1000);
        var episode = _shoko.Episode(series, 2000, 1000, links: [FakeShoko.Link(Show, 101000, 21, 892, tmdb)]);

        Assert.Equal(1000, Resolve(episodes: episode).Identity.Episodes.Single().Absolute);
    }

    [Fact]
    public void Without_one_the_absolute_number_is_counted_from_the_ordering_once_per_pass()
    {
        var series = _shoko.Series(69, "One Piece", 1999);
        var defaultOrdering = Ordering(isDefault: true, (100001, 1, 1), (100002, 1, 2), (100062, 2, 1), (100090, 0, 1));
        var show = new Mock<ISeries> { DefaultValue = DefaultValue.Empty };
        show.Setup(s => s.Orderings).Returns([defaultOrdering.Object]);
        show.Setup(s => s.CrossSourceIDs).Returns([]);
        show.Setup(s => s.Title).Returns("One Piece");
        _shoko.Metadata.Setup(m => m.GetSeries(FakeShoko.Guid("series", Show))).Returns(show.Object);
        var episode = _shoko.Episode(series, 1062, 62, links: [FakeShoko.Link(Show, 100062, 2, 1, FakeShoko.TmdbEpisode(Show, 2, 1))]);
        var other = _shoko.Episode(series, 1002, 2, links: [FakeShoko.Link(Show, 100002, 1, 2, FakeShoko.TmdbEpisode(Show, 1, 2))]);

        var resolution = Resolve(episodes: episode);
        var second = Resolve(episodes: other);

        Assert.Equal(3, resolution.Identity.Episodes.Single().Absolute);          // after S01E01, S01E02; the special does not count
        Assert.Contains(resolution.Notes, note => note.Contains("counted", StringComparison.Ordinal));
        Assert.Equal(2, second.Identity.Episodes.Single().Absolute);
        defaultOrdering.Verify(o => o.Episodes, Times.Once);                       // cached
    }

    [Fact]
    public void An_episode_with_no_absolute_number_and_no_countable_ordering_has_none_and_says_so()
    {
        var series = _shoko.Series(69, "One Piece", 1999);
        var episode = _shoko.Episode(series, 1062, 62, links: [FakeShoko.Link(Show, 100062, 2, 1, FakeShoko.TmdbEpisode(Show, 2, 1))]);

        var resolution = Resolve(episodes: episode);

        Assert.Null(resolution.Identity.Episodes.Single().Absolute);
        Assert.Contains(resolution.Notes, note => note.Contains("no absolute number", StringComparison.Ordinal));
    }

    [Fact]
    public void Specials_have_no_absolute_number()
    {
        var series = _shoko.Series(69, "One Piece", 1999);
        var episode = _shoko.Episode(series, 9001, 1, EpisodeType.Special, links: [FakeShoko.Link(Show, 109001, 0, 5, FakeShoko.TmdbEpisode(Show, 0, 5, absolute: 999))]);

        Assert.Null(Resolve(episodes: episode).Identity.Episodes.Single().Absolute);
    }

    [Fact]
    public void A_tmdb_numbered_file_carries_its_anidb_numbering_with_the_entry_as_the_show()
    {
        var series = _shoko.Series(18897, "Sousou no Frieren (2026)", 2026);
        var episode = _shoko.Episode(series, 310001, 1, title: "AniDB title", links: [FakeShoko.Link(Show, 4900001, 2, 1, FakeShoko.TmdbEpisode(Show, 2, 1))]);

        var identity = Resolve(episodes: episode).Identity;

        Assert.Equal((2, 1), (identity.Episodes[0].Season, identity.Episodes[0].Episode));   // TMDB numbering unchanged
        var view = Assert.IsType<AnidbView>(identity.Anidb);
        Assert.Equal(new ShowRef(null, null, null, "Sousou no Frieren (2026)", 2026), view.Show);
        var anidb = Assert.Single(view.Episodes);
        Assert.Equal((1, 1, 4900001, 310001, "AniDB title"), (anidb.Season, anidb.Episode, anidb.TmdbEpisodeId, anidb.AnidbEpisodeId, anidb.Title));
    }

    [Fact]
    public void Anidb_numbering_puts_specials_in_season_0_and_extras_after_them()
    {
        var credits = FakeShoko.AnidbEpisode(80001, EpisodeType.Credits, 1);
        var special = FakeShoko.AnidbEpisode(70002, EpisodeType.Special, 2);
        var series = _shoko.Series(5000, "Example", 2020, anidbEpisodes: [special, credits]);
        var specialEpisode = _shoko.Episode(series, 70002, 2, EpisodeType.Special, links: [FakeShoko.Link(Show, 9102, 0, 2, FakeShoko.TmdbEpisode(Show, 0, 2))]);
        var creditsEpisode = _shoko.Episode(series, 80001, 1, EpisodeType.Credits, links: [FakeShoko.Link(Show, 9103, 0, 3, FakeShoko.TmdbEpisode(Show, 0, 3))]);

        var view = Resolve(ResolverOptions.Default with { ExtrasMode = ExtrasMode.Specials }, specialEpisode, creditsEpisode).Identity.Anidb!;

        Assert.Equal([(0, 2), (0, 3)], view.Episodes.Select(e => (e.Season, e.Episode)));  // credits C1 after the last special, S2
    }

    [Fact]
    public void A_double_length_file_is_one_anidb_episode()
    {
        var series = _shoko.Series(5000, "Example", 2020);
        var episode = _shoko.Episode(series, 50001, 1, links: [
            FakeShoko.Link(Show, 9001, 1, 1, FakeShoko.TmdbEpisode(Show, 1, 1)),
            FakeShoko.Link(Show, 9002, 1, 2, FakeShoko.TmdbEpisode(Show, 1, 2))]);

        var identity = Resolve(episodes: episode).Identity;

        Assert.Equal(2, identity.Episodes.Count);
        var anidb = Assert.Single(identity.Anidb!.Episodes);
        Assert.Equal((1, 1, 9001), (anidb.Season, anidb.Episode, anidb.TmdbEpisodeId));
    }

    [Fact]
    public void A_file_with_no_tmdb_link_needs_no_view_its_numbering_is_already_anidbs()
    {
        var series = _shoko.Series(4242, "Obscure OVA", 1994, autoLinkDisabled: true);
        var episode = _shoko.Episode(series, 42001, 1);

        var identity = Resolve(episodes: episode).Identity;

        Assert.Equal(IdentitySource.AnidbFallback, identity.Source);
        Assert.Null(identity.Anidb);
    }

    [Fact]
    public void The_audit_shows_the_other_numberings_of_a_file()
    {
        var series = _shoko.Series(69, "One Piece", 1999);
        var tmdb = FakeShoko.TmdbEpisode(Show, 21, 892, absolute: 1000);
        var episode = _shoko.Episode(series, 2000, 1000, links: [FakeShoko.Link(Show, 101000, 21, 892, tmdb)]);

        var line = AuditService.OtherNumberings(Resolve(episodes: episode).Identity);

        Assert.Equal("absolute: S01E1000; AniDB: S01E1000 of \"One Piece\"", line);
    }

    // A counted show (issue 5): TMDB gives no absolute numbers, so they are counted from its default ordering.
    private Mock<IOrdering> CountedShow(Mock<IShokoSeries> series, params (int Id, int Season, int Number)[] episodes)
        => CountedShow("default", episodes);

    private Mock<IOrdering> CountedShow(string orderingName, params (int Id, int Season, int Number)[] episodes)
    {
        var ordering = Ordering(orderingName, isDefault: true, episodes);
        var show = new Mock<ISeries> { DefaultValue = DefaultValue.Empty };
        show.Setup(s => s.Orderings).Returns([ordering.Object]);
        show.Setup(s => s.CrossSourceIDs).Returns([]);
        show.Setup(s => s.Title).Returns("One Piece");
        _shoko.Metadata.Setup(m => m.GetSeries(FakeShoko.Guid("series", Show))).Returns(show.Object);
        return ordering;
    }

    [Fact]
    public void An_episode_added_since_the_ordering_was_counted_is_counted_again()
    {
        var series = _shoko.Series(69, "One Piece", 1999);
        var ordering = CountedShow(series, (100001, 1, 1), (100002, 1, 2));
        Resolve(episodes: _shoko.Episode(series, 1002, 2, links: [FakeShoko.Link(Show, 100002, 1, 2, FakeShoko.TmdbEpisode(Show, 1, 2))]));
        var newer = Ordering(isDefault: true, (100001, 1, 1), (100002, 1, 2), (100003, 1, 3));
        ordering.Setup(o => o.Episodes).Returns(newer.Object.Episodes);

        var added = Resolve(episodes: _shoko.Episode(series, 1003, 3, links: [FakeShoko.Link(Show, 100003, 1, 3, FakeShoko.TmdbEpisode(Show, 1, 3))]));

        Assert.Equal(MediaKind.Episode, added.Identity.Kind);
        Assert.Equal(3, added.Identity.Episodes.Single().Absolute);
    }

    [Fact]
    public void Counts_not_used_for_a_while_are_dropped()
    {
        var clock = new SteppingClock(_shoko.Clock.GetUtcNow());
        var resolver = new IdentityResolver(_shoko.Metadata.Object, clock);
        var series = _shoko.Series(69, "One Piece", 1999);
        CountedShow("first", (100001, 1, 1));
        resolver.Resolve(_shoko.File("One Piece/1.mkv", [_shoko.Episode(series, 1001, 1, links: [FakeShoko.Link(Show, 100001, 1, 1, FakeShoko.TmdbEpisode(Show, 1, 1))])]), ResolverOptions.Default);
        Assert.Equal(1, resolver.CachedCounts);
        clock.Advance(TimeSpan.FromMinutes(11));
        CountedShow("second", (100001, 1, 1));   // the show's ordering is another one from now on

        resolver.Resolve(_shoko.File("One Piece/1.mkv", [_shoko.Episode(series, 1001, 1, links: [FakeShoko.Link(Show, 100001, 1, 1, FakeShoko.TmdbEpisode(Show, 1, 1))])]), ResolverOptions.Default);

        Assert.Equal(1, resolver.CachedCounts);
    }

    private sealed class SteppingClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private static Mock<IOrdering> Ordering(bool isDefault, params (int Id, int Season, int Number)[] episodes)
        => Ordering("default", isDefault, episodes);

    private static Mock<IOrdering> Ordering(string name, bool isDefault, params (int Id, int Season, int Number)[] episodes)
    {
        var id = new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Ordering, name);
        var ordering = new Mock<IOrdering> { DefaultValue = DefaultValue.Empty };
        ordering.Setup(o => o.ID).Returns(id);
        ordering.Setup(o => o.IsDefault).Returns(isDefault);
        ordering.Setup(o => o.Episodes).Returns([.. episodes.Select(e =>
        {
            var place = new Mock<IEpisodeOrderingInformation>();
            place.Setup(p => p.OrderingID).Returns(id);
            place.Setup(p => p.SeasonNumber).Returns(e.Season);
            place.Setup(p => p.EpisodeNumber).Returns(e.Number);
            var episode = new Mock<IEpisode> { DefaultValue = DefaultValue.Empty };
            episode.Setup(x => x.ID).Returns(FakeShoko.Guid("episode", e.Id));
            episode.Setup(x => x.Orderings).Returns([place.Object]);
            return episode.Object;
        })]);
        return ordering;
    }
}
