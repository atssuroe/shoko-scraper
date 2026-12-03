using System;
using System.Collections.Generic;
using System.Globalization;

namespace ShokoScraper.Core.Model;

/// <summary>What the resolver decided a video file is.</summary>
public enum MediaKind
{
    /// <summary>One or more episodes of a show.</summary>
    Episode,

    /// <summary>A film.</summary>
    Movie,

    /// <summary>A credit, trailer, parody or other extra that is not written (extrasMode = skip).</summary>
    Extra,

    /// <summary>
    ///   Waiting for Shoko to finish linking (design bible section 5, step 7). A show holding a pending
    ///   file is not rendered at all, so nothing is written and nothing is deleted.
    /// </summary>
    Pending,

    /// <summary>Nothing can be written for this file; <see cref="FileIdentity.SkipReason"/> says why.</summary>
    Unresolved,
}

/// <summary>Where the numbering came from.</summary>
public enum IdentitySource
{
    /// <summary>TMDB links held by Shoko.</summary>
    Tmdb,

    /// <summary>AniDB numbering, because no TMDB link exists.</summary>
    AnidbFallback,
}

/// <summary>The show (or film) a file belongs to, as the media server should see it.</summary>
/// <param name="TmdbShowId">TMDB show ID, or for a movie identity, unused (see <see cref="FileIdentity.TmdbMovieId"/>).</param>
/// <param name="TvdbId">TVDB series ID, when the TMDB show carries one.</param>
/// <param name="ImdbId">IMDb ID (<c>tt…</c>), when known.</param>
/// <param name="Title">Title to write.</param>
/// <param name="Year">First-air or release year.</param>
/// <param name="Plot">Overview, written in full NFO mode only.</param>
public sealed record ShowRef(int? TmdbShowId, int? TvdbId, string? ImdbId, string Title, int? Year, string? Plot = null);

/// <summary>
///   The AniDB entry a file comes from. Moved out of <see cref="ShowRef"/> (the bible had it there) because one
///   TMDB show spans several AniDB entries, while each file comes from exactly one.
/// </summary>
/// <param name="AnimeId">AniDB anime ID.</param>
/// <param name="Title">The entry's title, used for season names.</param>
public sealed record AnidbEntryRef(int AnimeId, string Title);

/// <summary>One episode a file holds, numbered the way the media server will number it.</summary>
/// <param name="Season">Season number; 0 = specials.</param>
/// <param name="Episode">Episode number within the season.</param>
/// <param name="TmdbEpisodeId">TMDB episode ID, null for AniDB fallback.</param>
/// <param name="AnidbEpisodeId">AniDB episode ID.</param>
/// <param name="Title">Episode title.</param>
/// <param name="Aired">Air date (full NFO mode).</param>
/// <param name="Plot">Overview (full NFO mode).</param>
/// <param name="AirsBeforeSeason">For a special: the season it airs before (full NFO mode).</param>
/// <param name="AirsBeforeEpisode">For a special: the episode it airs before (full NFO mode).</param>
/// <param name="Absolute">
///   For a regular TMDB episode: its number across the whole run, from the ordering the episode is numbered with
///   (numbering-modes design, section 3). Used only in absolute numbering.
/// </param>
public sealed record EpisodeRef(
    int Season,
    int Episode,
    int? TmdbEpisodeId,
    int AnidbEpisodeId,
    string? Title = null,
    DateOnly? Aired = null,
    string? Plot = null,
    int? AirsBeforeSeason = null,
    int? AirsBeforeEpisode = null,
    int? Absolute = null);

/// <summary>
///   A file as AniDB numbers it: its AniDB entry as a show of its own, and the entry's own episode numbers (regular
///   episodes season 1, specials and extras season 0, as the AniDB fallback numbers them). Used only in AniDB numbering.
/// </summary>
/// <param name="Show">The entry as a show: its title and year, no TMDB, TVDB or IMDb ID (owner decision 2026-12-03).</param>
/// <param name="Episodes">The file's episodes in AniDB numbering; each keeps its TMDB episode ID, when linked, as a second ID.</param>
public sealed record AnidbView(ShowRef Show, IReadOnlyList<EpisodeRef> Episodes);

/// <summary>Everything the renderers need to know about one video file. Pure data; no Shoko types.</summary>
/// <param name="VideoPath">Absolute path of the video.</param>
/// <param name="ManagedFolderRoot">Absolute path of the Shoko managed folder holding it.</param>
/// <param name="Kind">What the file is.</param>
/// <param name="Show">The show or film.</param>
/// <param name="AnidbEntry">The AniDB entry the file comes from.</param>
/// <param name="Episodes">Episodes in file order; more than one for a multi-episode file. Empty for movies.</param>
/// <param name="TmdbMovieId">TMDB movie ID for <see cref="MediaKind.Movie"/>.</param>
/// <param name="Source">Where the numbering came from.</param>
/// <param name="SkipReason">Why a file is <see cref="MediaKind.Unresolved"/> or <see cref="MediaKind.Pending"/>.</param>
/// <param name="Anidb">The file in AniDB numbering, when the resolver could build it.</param>
public sealed record FileIdentity(
    string VideoPath,
    string ManagedFolderRoot,
    MediaKind Kind,
    ShowRef Show,
    AnidbEntryRef AnidbEntry,
    IReadOnlyList<EpisodeRef> Episodes,
    int? TmdbMovieId = null,
    IdentitySource Source = IdentitySource.Tmdb,
    string? SkipReason = null,
    AnidbView? Anidb = null)
{
    /// <summary>
    ///   The render unit this file belongs to: one TMDB show (<c>tmdb:ID</c>), one AniDB-only show
    ///   (<c>anidb:ID</c>), or one film (<c>tmdb-movie:ID</c> / <c>anidb-movie:ID</c>).
    /// </summary>
    public string ShowKey => Kind == MediaKind.Movie
        ? TmdbMovieId is { } movieId ? Key("tmdb-movie", movieId) : Key("anidb-movie", AnidbEntry.AnimeId)
        : Show.TmdbShowId is { } showId ? Key("tmdb", showId) : Key("anidb", AnidbEntry.AnimeId);

    private static string Key(string prefix, int id) => prefix + ":" + id.ToString(CultureInfo.InvariantCulture);
}
