using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using ShokoScraper.Core.Layout;

namespace ShokoScraper.Core.Sync;

/// <summary>What kind of file a ledger entry records (artwork bible section 8, "Ledger v2").</summary>
public enum LedgerEntryKind
{
    /// <summary>A <c>.plexmatch</c> or NFO file, owned by its marker and hash (v1).</summary>
    Text,

    /// <summary>An image copied from Shoko, owned by its size and hash (it carries no marker).</summary>
    Image,

    /// <summary>A hard link to another owned image.</summary>
    Link,
}

/// <summary>One file the plugin wrote.</summary>
/// <param name="Path">Absolute path.</param>
/// <param name="ShowKey">The show it was written for.</param>
/// <param name="Hash">SHA-256 of the bytes written, lowercase hex.</param>
/// <param name="WrittenAt">When it was written or adopted.</param>
/// <param name="AnidbAnimeIds">
///   The AniDB entries the show was made of when this was written, sorted. When an entry later moves to another show,
///   this is how its old show's files are found and re-rendered, even across restarts.
/// </param>
/// <param name="Kind">What was written; null (as every v1 entry reads) means text.</param>
/// <param name="ImageId">For an image or link: the Shoko image it is a copy of.</param>
/// <param name="Size">For an image or link: its length in bytes, checked instead of reading it.</param>
public sealed record LedgerEntry(
    string Path,
    string ShowKey,
    string Hash,
    DateTimeOffset WrittenAt,
    IReadOnlyList<int>? AnidbAnimeIds = null,
    LedgerEntryKind? Kind = null,
    string? ImageId = null,
    long? Size = null)
{
    /// <summary>Whether the entry was written for this AniDB entry.</summary>
    public bool Covers(int anidbAnimeId) => AnidbAnimeIds?.Contains(anidbAnimeId) == true;

    /// <summary>A <c>.plexmatch</c> or NFO file.</summary>
    [JsonIgnore]
    public bool IsText => Kind is null or LedgerEntryKind.Text;

    /// <summary>An image or a hard link to one.</summary>
    [JsonIgnore]
    public bool IsImage => Kind is LedgerEntryKind.Image or LedgerEntryKind.Link;
}

/// <summary>
///   The source of truth for which files the plugin owns (design bible section 8). Kept as a JSON file in the
///   plugin's data folder. Thread-safe.
/// </summary>
public sealed class Ledger
{
    /// <summary>
    ///   Version 1 holds text entries only; version 2 adds images (artwork bible section 8). A ledger is saved as
    ///   version 1 while it holds no image, so going back to a v1 build stays possible until artwork is written.
    /// </summary>
    private const int TextOnlyVersion = 1;

    private const int ImageVersion = 2;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly Dictionary<string, LedgerEntry> _entries;
    private readonly Dictionary<string, DateTimeOffset> _imageRequests = new(StringComparer.Ordinal);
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
        {
            _entries.Clear();
            _imageRequests.Clear();
        }
    }

    /// <summary>
    ///   Records a request for Shoko to download an image, unless one was made within <paramref name="interval"/>
    ///   (artwork bible section 8: at most once a day per image). Returns whether to request it now.
    /// </summary>
    public bool TryRecordImageRequest(string imageId, DateTimeOffset now, TimeSpan interval)
    {
        lock (_lock)
        {
            if (_imageRequests.TryGetValue(imageId, out var last) && now - last < interval)
                return false;
            _imageRequests[imageId] = now;

            // Requests older than a week say nothing any more.
            foreach (var stale in _imageRequests.Where(pair => now - pair.Value > TimeSpan.FromDays(7)).Select(pair => pair.Key).ToList())
                _imageRequests.Remove(stale);
            return true;
        }
    }

    /// <summary>Forgets that an image was requested, so the next pass may ask again (the request failed). Returns whether one was recorded.</summary>
    public bool ForgetImageRequest(string imageId)
    {
        lock (_lock)
            return _imageRequests.Remove(imageId);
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
        foreach (var (imageId, at) in document.ImageRequests ?? new Dictionary<string, DateTimeOffset>())
            ledger._imageRequests[imageId] = at;
        if (document.Version is < TextOnlyVersion or > ImageVersion)
            throw new InvalidOperationException($"Ledger '{file}' has version {document.Version}; this build reads {TextOnlyVersion} and {ImageVersion}.");
        foreach (var entry in document.Entries)
            ledger._entries[entry.Path] = entry;
        return ledger;
    }

    /// <summary>Saves the ledger atomically. Output is sorted, so an unchanged ledger saves identical bytes.</summary>
    public void Save(IFileSystem fileSystem, string file)
    {
        var entries = All();
        var version = entries.Any(entry => !entry.IsText) ? ImageVersion : TextOnlyVersion;
        Dictionary<string, DateTimeOffset>? requests;
        lock (_lock)
            requests = _imageRequests.Count == 0 ? null : new Dictionary<string, DateTimeOffset>(_imageRequests.OrderBy(pair => pair.Key, StringComparer.Ordinal));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new LedgerDocument(version, entries, requests), Json);
        AtomicFileWriter.Write(fileSystem, file, bytes);
    }

    // ImageRequests is omitted when empty; a v1 build reading it ignores the unknown property.
    private sealed record LedgerDocument(int Version, IReadOnlyList<LedgerEntry> Entries, Dictionary<string, DateTimeOffset>? ImageRequests = null);
}
