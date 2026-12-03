using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ShokoScraper.Core.Model;

namespace ShokoScraper.Core.Render;

/// <summary>How episodes are numbered in what the plugin writes (numbering-modes design, owner decision 2026-12-02).</summary>
public enum NumberingMode
{
    /// <summary>One TMDB show, TMDB's seasons and episode numbers (<c>S21E892</c>).</summary>
    Tmdb,

    /// <summary>One TMDB show, one running number through the run as season 1 (<c>S01E1000</c>); specials as TMDB's.</summary>
    Absolute,

    /// <summary>
    ///   Each AniDB entry its own show, with AniDB's numbers (<c>S01E01</c> of each cour), in the NFO files only:
    ///   <c>.plexmatch</c> keeps TMDB numbering, since Plex has no AniDB agent (owner decision 2026-12-03).
    /// </summary>
    Anidb,
}

/// <summary>Applies a numbering mode to resolved files, before anything is rendered. Pure.</summary>
public static class Numbering
{
    /// <summary>The files as the mode numbers them, and a warning per file that cannot be numbered that way.</summary>
    /// <remarks>
    ///   Only TMDB-linked episode files change. Films, extras, pending and unresolved files pass through, and so do
    ///   files already in AniDB numbering (no TMDB link): those are numbered the same in every mode. A file the mode
    ///   cannot number becomes <see cref="MediaKind.Unresolved"/>, so nothing half-numbered is ever written.
    /// </remarks>
    public static (IReadOnlyList<FileIdentity> Files, IReadOnlyList<string> Warnings) Apply(IReadOnlyList<FileIdentity> files, NumberingMode mode)
    {
        if (mode == NumberingMode.Tmdb)
            return (files, []);

        var warnings = new List<string>();
        var result = new List<FileIdentity>(files.Count);
        foreach (var file in files)
        {
            if (file.Kind != MediaKind.Episode || file.Source != IdentitySource.Tmdb || file.Episodes.Count == 0)
            {
                result.Add(file);
                continue;
            }

            var numbered = mode == NumberingMode.Absolute ? Absolute(file) : Anidb(file);
            if (numbered.Kind == MediaKind.Unresolved)
                warnings.Add($"'{file.VideoPath}' is not written: {numbered.SkipReason}.");
            result.Add(numbered);
        }

        return (result, warnings);
    }

    // Regular episodes become season 1 with their absolute number; specials keep TMDB's season 0 numbers. The
    // airs-before placement names TMDB seasons, which no longer exist here, so it is dropped.
    private static FileIdentity Absolute(FileIdentity file)
    {
        var episodes = new List<EpisodeRef>(file.Episodes.Count);
        foreach (var episode in file.Episodes)
        {
            if (episode.Season == 0)
            {
                episodes.Add(episode with { AirsBeforeSeason = null, AirsBeforeEpisode = null });
                continue;
            }

            if (episode.Absolute is not { } absolute)
                return Unresolved(file, $"no absolute number for TMDB S{Two(episode.Season)}E{Two(episode.Episode)}");
            episodes.Add(episode with { Season = 1, Episode = absolute, AirsBeforeSeason = null, AirsBeforeEpisode = null });
        }

        return file with { Episodes = [.. episodes.OrderBy(e => e.Season == 0 ? 1 : 0).ThenBy(e => e.Episode)] };
    }

    // The entry becomes the show (its key turns anidb:<entry>), with the entry's own episode numbers.
    private static FileIdentity Anidb(FileIdentity file)
        => file.Anidb is { Episodes.Count: > 0 } view
            ? file with { Show = view.Show with { TmdbShowId = null, TvdbId = null, ImdbId = null }, Episodes = view.Episodes }
            : Unresolved(file, "no AniDB numbering for it");

    private static FileIdentity Unresolved(FileIdentity file, string reason)
        => file with { Kind = MediaKind.Unresolved, SkipReason = reason };

    private static string Two(int number) => number.ToString("00", CultureInfo.InvariantCulture);
}
