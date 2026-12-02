using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace ShokoScraper.Core.Sync;

/// <summary>
///   Collects dirty keys and releases each once it has been quiet for the debounce period, or once it has waited the
///   longest allowed delay (design bible section 8, step 2). A burst of events for one show, such as a 26-episode
///   import, becomes one render. Keys can also be scheduled for a set time, for re-checks after a grace period.
///   Thread-safe; it never blocks the event raiser.
/// </summary>
public sealed class DebounceQueue(TimeProvider clock)
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>Keys waiting.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
                return _entries.Count;
        }
    }

    /// <summary>Marks keys dirty now. Each touch restarts the key's quiet period, never its longest wait.</summary>
    public void Touch(IEnumerable<string> keys)
    {
        var now = clock.GetUtcNow();
        lock (_lock)
        {
            foreach (var key in keys)
            {
                _entries[key] = _entries.TryGetValue(key, out var entry)
                    ? entry with { FirstTouch = entry.FirstTouch ?? now, LastTouch = now }
                    : new Entry(now, now, null);
            }
        }
    }

    /// <summary>Makes a key due at a set time, unless a touch makes it due sooner.</summary>
    public void Schedule(string key, DateTimeOffset at)
    {
        lock (_lock)
        {
            _entries[key] = _entries.TryGetValue(key, out var entry)
                ? entry with { ScheduledAt = entry.ScheduledAt is { } existing && existing < at ? existing : at }
                : new Entry(null, null, at);
        }
    }

    /// <summary>Removes and returns every key that is due, in key order.</summary>
    public IReadOnlyList<string> TakeReady(TimeSpan debounce, TimeSpan maxDelay)
    {
        var now = clock.GetUtcNow();
        lock (_lock)
        {
            var ready = _entries.Where(pair => DueAt(pair.Value, debounce, maxDelay) <= now).Select(pair => pair.Key).Order(StringComparer.Ordinal).ToList();
            foreach (var key in ready)
                _entries.Remove(key);
            return ready;
        }
    }

    /// <summary>When the next key falls due, or null when nothing waits.</summary>
    public DateTimeOffset? NextDue(TimeSpan debounce, TimeSpan maxDelay)
    {
        lock (_lock)
            return _entries.Count == 0 ? null : _entries.Values.Min(entry => DueAt(entry, debounce, maxDelay));
    }

    private static DateTimeOffset DueAt(Entry entry, TimeSpan debounce, TimeSpan maxDelay)
    {
        var due = DateTimeOffset.MaxValue;
        if (entry.LastTouch is { } last && entry.FirstTouch is { } first)
        {
            var quiet = last + debounce;
            var longest = first + maxDelay;
            due = quiet < longest ? quiet : longest;
        }

        return entry.ScheduledAt is { } scheduled && scheduled < due ? scheduled : due;
    }

    private sealed record Entry(DateTimeOffset? FirstTouch, DateTimeOffset? LastTouch, DateTimeOffset? ScheduledAt);
}
