using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ShokoScraper.Core.Layout;

/// <summary>
///   Glob patterns for the <c>excludePathGlobs</c> setting: <c>**</c> spans folders, <c>*</c> and <c>?</c> stay within
///   one name. A pattern not starting with a separator matches anywhere in the path (<c>**/Extras/**</c> and
///   <c>Extras/**</c> both match <c>/media/Anime/Show/Extras/x.nfo</c>). Back slashes count as forward slashes.
/// </summary>
public sealed class PathGlob
{
    private readonly List<Regex> _patterns;

    /// <summary>Compiles the patterns; blank ones are ignored.</summary>
    public PathGlob(IEnumerable<string> patterns, PathRules rules)
    {
        var options = RegexOptions.CultureInvariant | (rules.Comparison == StringComparison.OrdinalIgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
        _patterns = [.. patterns.Where(pattern => !string.IsNullOrWhiteSpace(pattern)).Select(pattern => new Regex(ToRegex(pattern.Trim()), options))];
    }

    /// <summary>Whether no pattern is set.</summary>
    public bool IsEmpty => _patterns.Count == 0;

    /// <summary>Whether a path matches any pattern.</summary>
    public bool Matches(string path)
    {
        if (_patterns.Count == 0)
            return false;
        var normalized = path.Replace('\\', '/');
        return _patterns.Any(pattern => pattern.IsMatch(normalized));
    }

    private static string ToRegex(string pattern)
    {
        var glob = pattern.Replace('\\', '/');
        var anchored = glob.StartsWith('/') || (glob.Length > 1 && glob[1] == ':');
        var builder = new StringBuilder(anchored ? "^" : "(^|/)");
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                // "**/" matches zero or more folders; a trailing "**" matches everything below.
                var slash = i + 2 < glob.Length && glob[i + 2] == '/';
                builder.Append(slash ? "(.*/)?" : ".*");
                i += slash ? 2 : 1;
            }
            else if (c == '*')
            {
                builder.Append("[^/]*");
            }
            else if (c == '?')
            {
                builder.Append("[^/]");
            }
            else
            {
                builder.Append(Regex.Escape(c.ToString()));
            }
        }

        return builder.Append('$').ToString();
    }
}
