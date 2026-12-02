using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using ShokoScraper.Core.Layout;

namespace ShokoScraper.Core.Sync;

/// <summary>One file the plugin wrote.</summary>
/// <param name="Path">Absolute path.</param>
/// <param name="ShowKey">The show it was written for.</param>
/// <param name="Hash">SHA-256 of the bytes written, lowercase hex.</param>
/// <param name="WrittenAt">When it was written or adopted.</param>
/// <param name="AnidbAnimeIds">
///   The AniDB entries the show was made of when this was written, sorted. When an entry later moves to another show,
///   this is how its old show's files are found and re-rendered, even across restarts.
/// </param>
public sealed record LedgerEntry(string Path, string ShowKey, string Hash, DateTimeOffset WrittenAt, IReadOnlyList<int>? AnidbAnimeIds = null)
{
    /// <summary>Whether the entry was written for this AniDB entry.</summary>
    public bool Covers(int anidbAnimeId) => AnidbAnimeIds?.Contains(anidbAnimeId) == true;
}

/// <summary>
///   The source of truth for which files the plugin owns (design bible section 8). Kept as a JSON file in the
///   plugin's data folder. Thread-safe.
/// </summary>
public sealed class Ledger
{
    private const int FormatVersion = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Dictionary<string, LedgerEntry> _entries;
    private readonly Lock _lock = new();

    /// <summary>An empty ledger.</summary>
    public Ledger(PathRules rules) => _entries = new(rules.Comparer);

    /// <summary>Number of owned files.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
                return _entries.Count;
        }
    }

    /// <summary>The entry for a path, if owned.</summary>
    public LedgerEntry? Get(string path)
    {
        lock (_lock)
            return _entries.GetValueOrDefault(path);
    }

    /// <summary>Every entry written for a show, sorted by path.</summary>
    public IReadOnlyList<LedgerEntry> EntriesFor(string showKey)
    {
        lock (_lock)
            return [.. _entries.Values.Where(entry => entry.ShowKey == showKey).OrderBy(entry => entry.Path, StringComparer.Ordinal)];
    }

    /// <summary>Every entry, sorted by path.</summary>
    public IReadOnlyList<LedgerEntry> All()
    {
        lock (_lock)
            return [.. _entries.Values.OrderBy(entry => entry.Path, StringComparer.Ordinal)];
    }

    /// <summary>Every entry written for a show that included this AniDB entry.</summary>
    public IReadOnlyList<LedgerEntry> EntriesCovering(int anidbAnimeId)
    {
        lock (_lock)
            return [.. _entries.Values.Where(entry => entry.Covers(anidbAnimeId)).OrderBy(entry => entry.Path, StringComparer.Ordinal)];
    }

    /// <summary>Records or replaces the entry for its path.</summary>
    public void Set(LedgerEntry entry)
    {
        lock (_lock)
            _entries[entry.Path] = entry;
    }

    /// <summary>Forgets a path.</summary>
    public void Remove(string path)
    {
        lock (_lock)
            _entries.Remove(path);
    }

    /// <summary>Forgets everything.</summary>
    public void Clear()
    {
        lock (_lock)
            _entries.Clear();
    }

    /// <summary>SHA-256 of some content, lowercase hex.</summary>
    public static string HashOf(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>Loads a ledger file; a missing file gives an empty ledger.</summary>
    public static Ledger Load(IFileSystem fileSystem, string file, PathRules rules)
    {
        var ledger = new Ledger(rules);
        if (!fileSystem.FileExists(file))
            return ledger;

        var document = JsonSerializer.Deserialize<LedgerDocument>(fileSystem.ReadAllBytes(file), Json)
            ?? throw new InvalidOperationException($"Ledger '{file}' is empty.");
        if (document.Version != FormatVersion)
            throw new InvalidOperationException($"Ledger '{file}' has version {document.Version}; this build reads {FormatVersion}.");
        foreach (var entry in document.Entries)
            ledger._entries[entry.Path] = entry;
        return ledger;
    }

    /// <summary>Saves the ledger atomically. Output is sorted, so an unchanged ledger saves identical bytes.</summary>
    public void Save(IFileSystem fileSystem, string file)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new LedgerDocument(FormatVersion, All()), Json);
        AtomicFileWriter.Write(fileSystem, file, bytes);
    }

    private sealed record LedgerDocument(int Version, IReadOnlyList<LedgerEntry> Entries);
}
