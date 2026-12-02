using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Model;

namespace ShokoScraper.Core.Render;

/// <summary>
///   Writes Plex <c>.plexmatch</c> hint files (design bible section 6). UTF-8 without BOM, <c>\n</c> line endings,
///   one <c>name: value</c> per line.
/// </summary>
public static class PlexmatchRenderer
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private static string MarkerLine => $"# {SidecarMarker.Text} {SidecarMarker.Version} — regenerated automatically, edits will be overwritten";

    /// <summary>The <c>.plexmatch</c> files for one show, keyed by path.</summary>
    public static IEnumerable<KeyValuePair<string, byte[]>> RenderShow(ShowPlan plan)
    {
        foreach (var folder in plan.Folders)
        {
            // A folder-level hint in a shared folder would steer the other show's files too.
            if (folder.IsShared)
                continue;

            var lines = new List<string> { MarkerLine };
            if (folder.IsShowRoot)
            {
                lines.Add("# anidb-anime: " + AnimeIds(folder.CoveredFiles));
                AddShowHints(lines, plan.Show);
            }
            else
            {
                lines.Add("# anidb-anime: " + AnimeIds(folder.Files));
            }

            if (folder.Files.Count > 0)
            {
                if (folder.SingleSeason is { } season)
                    lines.Add("season: " + TextClean.Number(season));
                lines.AddRange(EpisodeLines(folder.Files));
            }

            yield return new(Path.Combine(folder.Path, SidecarMarker.PlexmatchFileName), Encode(lines));
        }
    }

    /// <summary>The <c>.plexmatch</c> for a film that has its folder to itself, or nothing.</summary>
    public static KeyValuePair<string, byte[]>? RenderMovie(MovieFolderPlan folder)
    {
        if (!folder.IsAlone)
            return null;

        var movie = folder.Files[0];
        var lines = new List<string> { MarkerLine, "# anidb-anime: " + AnimeIds(folder.Files), "title: " + TextClean.Line(movie.Show.Title) };
        if (movie.Show.Year is { } year)
            lines.Add("year: " + TextClean.Number(year));
        if (movie.TmdbMovieId is { } tmdb)
            lines.Add("tmdbid: " + TextClean.Number(tmdb));
        if (movie.Show.ImdbId is { Length: > 0 } imdb)
            lines.Add("imdbid: " + TextClean.Line(imdb));
        return new(Path.Combine(folder.Path, SidecarMarker.PlexmatchFileName), Encode(lines));
    }

    private static void AddShowHints(List<string> lines, ShowRef show)
    {
        lines.Add("title: " + TextClean.Line(show.Title));
        if (show.Year is { } year)
            lines.Add("year: " + TextClean.Number(year));

        // Plex has no AniDB hint, so a fallback show gets title and year only.
        if (show.TmdbShowId is { } tmdb)
            lines.Add("tmdbid: " + TextClean.Number(tmdb));
        if (show.TvdbId is { } tvdb)
            lines.Add("tvdbid: " + TextClean.Number(tvdb));
        if (show.ImdbId is { Length: > 0 } imdb)
            lines.Add("imdbid: " + TextClean.Line(imdb));
    }

    private static IEnumerable<string> EpisodeLines(IReadOnlyList<FileIdentity> files)
        => files
            .Select(file => (File: file, Tokens: EpisodeNumbering.Tokens(file.Episodes), First: file.Episodes.Min(e => (e.Season, e.Episode))))
            .OrderBy(entry => entry.First.Season)
            .ThenBy(entry => entry.First.Episode)
            .ThenBy(entry => Path.GetFileName(entry.File.VideoPath), StringComparer.Ordinal)
            // The file name must match exactly, leading spaces and all, so it is not cleaned.
            .SelectMany(entry => entry.Tokens.Select(token => $"ep: {token}: {Path.GetFileName(entry.File.VideoPath)}"));

    private static string AnimeIds(IEnumerable<FileIdentity> files)
        => string.Join(", ", files.Select(file => file.AnidbEntry.AnimeId).Distinct().Order().Select(TextClean.Number));

    private static byte[] Encode(List<string> lines) => Utf8.GetBytes(string.Join('\n', lines) + "\n");
}
