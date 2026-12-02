using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml;
using ShokoScraper.Core.Model;

namespace ShokoScraper.Core.Render;

/// <summary>The marker that identifies a file this plugin wrote, and the file names it writes.</summary>
public static class SidecarMarker
{
    /// <summary>The text every owned file contains near its start.</summary>
    public const string Text = "managed-by: shoko-scraper";

    /// <summary>
    ///   The marker written before the plugin was renamed (working name "Shoko Sidecar Writer"). Still counts as owned,
    ///   so files written by earlier builds are updated, and get the new marker, on their next render.
    /// </summary>
    public const string LegacyText = "managed-by: shoko-sidecar-writer";

    /// <summary>Format version written after the marker.</summary>
    public const string Version = "v1";

    /// <summary>Plex hint file name.</summary>
    public const string PlexmatchFileName = ".plexmatch";

    /// <summary>Extension of the temporary file used by atomic writes.</summary>
    public const string TempExtension = ".scrtmp";

    /// <summary>The only extensions the plugin ever writes or deletes.</summary>
    public static IReadOnlySet<string> AllowedExtensions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".plexmatch", ".nfo" };

    /// <summary>How far into a file the marker may appear and still count. Covers the XML declaration and root tag.</summary>
    public const int SearchWindow = 512;

    private static readonly byte[] MarkerBytes = Encoding.UTF8.GetBytes(Text);
    private static readonly byte[] LegacyMarkerBytes = Encoding.UTF8.GetBytes(LegacyText);

    /// <summary>Whether <paramref name="content"/> carries the marker (current or legacy) near its start.</summary>
    public static bool IsOwned(ReadOnlySpan<byte> content)
    {
        var window = content[..Math.Min(content.Length, SearchWindow)];
        return window.IndexOf(MarkerBytes) >= 0 || window.IndexOf(LegacyMarkerBytes) >= 0;
    }
}

/// <summary>Text clean-up shared by the renderers.</summary>
internal static class TextClean
{
    /// <summary>One line of text: no line breaks or characters XML cannot hold, trimmed.</summary>
    public static string Line(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '\r' or '\n' or '\t')
                builder.Append(' ');
            else if (XmlConvert.IsXmlChar(c) || char.IsSurrogate(c))
                builder.Append(c);
        }

        return builder.ToString().Trim();
    }

    /// <summary>Multi-line text (plots): <c>\n</c> line breaks only, no characters XML cannot hold.</summary>
    public static string Block(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text.Replace("\r\n", "\n", StringComparison.Ordinal))
        {
            if (c == '\r')
                builder.Append('\n');
            else if (XmlConvert.IsXmlChar(c) || char.IsSurrogate(c))
                builder.Append(c);
        }

        return builder.ToString().Trim();
    }

    public static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Turns a file's episodes into Plex episode tokens (<c>S01E02</c>, <c>SP03</c>, <c>S01E01-E02</c>).</summary>
public static class EpisodeNumbering
{
    /// <summary>
    ///   One token per run of consecutive episodes in the same season, in order. A file holding E01, E02 and E04
    ///   gives <c>S01E01-E02</c> and <c>S01E04</c>.
    /// </summary>
    public static IReadOnlyList<string> Tokens(IEnumerable<EpisodeRef> episodes)
    {
        var numbers = episodes.Select(episode => (episode.Season, episode.Episode)).Distinct().Order().ToList();
        var tokens = new List<string>();
        var index = 0;
        while (index < numbers.Count)
        {
            var (season, first) = numbers[index];
            var last = first;
            while (index + 1 < numbers.Count && numbers[index + 1].Season == season && numbers[index + 1].Episode == last + 1)
                last = numbers[++index].Episode;
            index++;
            tokens.Add(Token(season, first, last));
        }

        return tokens;
    }

    private static string Token(int season, int first, int last)
    {
        var i = CultureInfo.InvariantCulture;
        if (first == last)
            return season == 0 ? string.Create(i, $"SP{first:D2}") : string.Create(i, $"S{season:D2}E{first:D2}");
        return string.Create(i, $"S{season:D2}E{first:D2}-E{last:D2}");
    }
}
