using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ShokoScraper.Core.Layout;

/// <summary>
///   Path comparison for one library. Case-insensitive file systems (an SMB share from Windows) need
///   <see cref="IgnoreCase"/> so a path differing only in case is recognised as the same file.
/// </summary>
public sealed class PathRules
{
    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    private PathRules(StringComparison comparison, StringComparer comparer)
    {
        Comparison = comparison;
        Comparer = comparer;
    }

    /// <summary>Case-sensitive comparison (Linux file systems).</summary>
    public static PathRules Ordinal { get; } = new(StringComparison.Ordinal, StringComparer.Ordinal);

    /// <summary>Case-insensitive comparison (Windows and SMB shares).</summary>
    public static PathRules IgnoreCase { get; } = new(StringComparison.OrdinalIgnoreCase, StringComparer.OrdinalIgnoreCase);

    /// <summary>How two paths are compared.</summary>
    public StringComparison Comparison { get; }

    /// <summary>A comparer for dictionaries and sets keyed by path.</summary>
    public StringComparer Comparer { get; }

    /// <summary>The path without a trailing separator (a bare root keeps its separator).</summary>
    public static string Normalize(string path) => Path.TrimEndingDirectorySeparator(path);

    /// <summary>The folder holding <paramref name="path"/>.</summary>
    public static string FolderOf(string path)
        => Path.GetDirectoryName(Normalize(path)) ?? throw new ArgumentException($"'{path}' has no parent folder.", nameof(path));

    /// <summary>Whether two paths name the same entry.</summary>
    public bool AreEqual(string a, string b) => string.Equals(Normalize(a), Normalize(b), Comparison);

    /// <summary>Whether <paramref name="path"/> lies strictly inside <paramref name="folder"/>, at any depth.</summary>
    public bool IsStrictlyUnder(string path, string folder)
    {
        var root = Normalize(folder);
        var prefix = Separators.Contains(root[^1]) ? root : root + Path.DirectorySeparatorChar;
        var candidate = Normalize(path);
        return candidate.Length > prefix.Length && candidate.StartsWith(prefix, Comparison);
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or lies inside it.</summary>
    public bool IsUnderOrEqual(string path, string folder) => AreEqual(path, folder) || IsStrictlyUnder(path, folder);

    /// <summary>The deepest folder that contains every one of <paramref name="folders"/>.</summary>
    public string CommonAncestor(IEnumerable<string> folders)
    {
        string[]? common = null;
        foreach (var folder in folders)
        {
            var parts = Normalize(folder).Split(Separators);
            if (common is null)
            {
                common = parts;
                continue;
            }

            var length = 0;
            while (length < common.Length && length < parts.Length && string.Equals(common[length], parts[length], Comparison))
                length++;
            common = common[..length];
        }

        if (common is null)
            throw new ArgumentException("At least one folder is required.", nameof(folders));

        var joined = string.Join(Path.DirectorySeparatorChar, common);
        return joined.Length == 0 || (common.Length == 1 && joined.EndsWith(':'))
            ? joined + Path.DirectorySeparatorChar
            : joined;
    }
}
