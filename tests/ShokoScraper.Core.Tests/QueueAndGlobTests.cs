using System;
using System.Collections.Generic;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Sync;
using Xunit;

namespace ShokoScraper.Core.Tests;

internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; private set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

public class DebounceQueueTests
{
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(30);
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
    private readonly DebounceQueue _queue;

    public DebounceQueueTests() => _queue = new DebounceQueue(_clock);

    [Fact]
    public void Fifty_events_in_two_seconds_give_exactly_one_render()
    {
        var renders = new List<string>();
        for (var i = 0; i < 50; i++)
        {
            _queue.Touch(["anidb:40001"]);
            renders.AddRange(_queue.TakeReady(Debounce, MaxDelay));
            _clock.Advance(TimeSpan.FromMilliseconds(40));
        }

        for (var i = 0; i < 100; i++)
        {
            renders.AddRange(_queue.TakeReady(Debounce, MaxDelay));
            _clock.Advance(TimeSpan.FromMilliseconds(100));
        }

        Assert.Equal(["anidb:40001"], renders);
    }

    [Fact]
    public void A_key_that_never_goes_quiet_is_released_at_the_longest_wait()
    {
        var start = _clock.Now;
        IReadOnlyList<string> ready = [];
        while (ready.Count == 0)
        {
            _queue.Touch(["anidb:1"]);
            _clock.Advance(TimeSpan.FromSeconds(1));
            ready = _queue.TakeReady(Debounce, MaxDelay);
        }

        Assert.Equal(MaxDelay, _clock.Now - start);
    }

    [Fact]
    public void Next_due_reports_the_quiet_period_end()
    {
        Assert.Null(_queue.NextDue(Debounce, MaxDelay));
        _queue.Touch(["anidb:1"]);

        Assert.Equal(_clock.Now + Debounce, _queue.NextDue(Debounce, MaxDelay));
    }

    [Fact]
    public void Scheduled_key_waits_for_its_time_and_a_touch_can_bring_it_forward()
    {
        _queue.Schedule("anidb:2", _clock.Now + TimeSpan.FromMinutes(1));
        _clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Empty(_queue.TakeReady(Debounce, MaxDelay));

        _queue.Touch(["anidb:2"]);
        _clock.Advance(Debounce);

        Assert.Equal(["anidb:2"], _queue.TakeReady(Debounce, MaxDelay));
        Assert.Equal(0, _queue.Count);
    }

    [Fact]
    public void Separate_keys_are_released_separately()
    {
        _queue.Touch(["anidb:1"]);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _queue.Touch(["anidb:2"]);
        _clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(["anidb:1"], _queue.TakeReady(Debounce, MaxDelay));
        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(["anidb:2"], _queue.TakeReady(Debounce, MaxDelay));
    }
}

public class PathGlobTests
{
    [Theory]
    [InlineData("**/Extras/**", "/media/Anime/Show/Extras/x.nfo", true)]
    [InlineData("**/Extras/**", "/media/Anime/Show/MoreExtras/x.nfo", false)]
    [InlineData("Extras/**", "/media/Anime/Show/Extras/a/b.nfo", true)]
    [InlineData("/media/Anime/Drop/**", "/media/Anime/Drop/x/.plexmatch", true)]
    [InlineData("/media/Anime/Drop/**", "/other/media/Anime/Drop/x.nfo", false)]
    [InlineData("*.nfo", "/media/Anime/Show/ep.nfo", true)]
    [InlineData("Show ?/**", "/media/Anime/Show 2/ep.nfo", true)]
    [InlineData("**/[Raw]/**", "/media/Anime/[Raw]/ep.nfo", true)]
    [InlineData("**\\Extras\\**", "D:\\Anime\\Show\\Extras\\x.nfo", true)]
    public void Matches(string pattern, string path, bool expected)
        => Assert.Equal(expected, new PathGlob([pattern], PathRules.Ordinal).Matches(path));

    [Fact]
    public void Case_follows_the_path_rules()
    {
        Assert.False(new PathGlob(["**/extras/**"], PathRules.Ordinal).Matches("/a/Extras/x.nfo"));
        Assert.True(new PathGlob(["**/extras/**"], PathRules.IgnoreCase).Matches("/a/Extras/x.nfo"));
    }

    [Fact]
    public void Blank_patterns_match_nothing()
        => Assert.True(new PathGlob(["", "  "], PathRules.Ordinal).IsEmpty);
}
