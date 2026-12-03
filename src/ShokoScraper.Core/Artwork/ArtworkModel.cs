using System;
using System.Collections.Generic;

namespace ShokoScraper.Core.Artwork;

/// <summary>Where an image comes from, as far as the art-source setting cares (artwork bible section 4).</summary>
public enum ArtSource
{
    /// <summary>TMDB.</summary>
    Tmdb,

    /// <summary>AniDB.</summary>
    Anidb,

    /// <summary>fanart.tv, through the plugin's contributor (section 15).</summary>
    Fanart,

    /// <summary>Anything else Shoko holds: user uploads, other plugins' contributors.</summary>
    Other,
}

/// <summary>The role of an image, matching Shoko's image types.</summary>
public enum ImageKind
{
    /// <summary>A poster (Shoko's <c>Primary</c>).</summary>
    Poster,

    /// <summary>A backdrop; also an episode still.</summary>
    Backdrop,

    /// <summary>A transparent logo.</summary>
    Logo,

    /// <summary>A wide banner.</summary>
    Banner,
}

/// <summary>The file format of an image's bytes. Only JPEG and PNG are written; nothing is re-encoded.</summary>
public enum ImageFormat
{
    /// <summary>JPEG, written as <c>.jpg</c>.</summary>
    Jpeg,

    /// <summary>PNG, written as <c>.png</c>.</summary>
    Png,

    /// <summary>Anything else (WebP, SVG, unknown): never written.</summary>
    Other,
}

/// <summary>One image Shoko holds for an entity, as the selector sees it. Pure data; no Shoko types.</summary>
/// <param name="ImageId">Shoko's stable image ID; the ledger's identity for the copied file.</param>
/// <param name="Kind">The image's role.</param>
/// <param name="Source">Where it comes from.</param>
/// <param name="Format">Its file format.</param>
/// <param name="Language">ISO 639-1 code of the text in the image, or null for none.</param>
/// <param name="Rating">Rating from 1 to 10, when known.</param>
/// <param name="Votes">Votes or likes, when known.</param>
/// <param name="Width">Width in pixels, when known.</param>
/// <param name="Height">Height in pixels, when known.</param>
/// <param name="IsPreferred">The image the user marked preferred in Shoko, read through the Shoko series or episode.</param>
/// <param name="IsDefault">Shoko's default image of that type for the entity.</param>
/// <param name="IsLocal">Shoko has the bytes on disk.</param>
/// <param name="IsEnabled">Not disabled in Shoko.</param>
/// <param name="Size">Size of the local copy in bytes, when local: the length of Shoko's file, exactly. The image diff compares it with the ledger to skip unchanged images without reading them.</param>
public sealed record ImageInfo(
    string ImageId,
    ImageKind Kind,
    ArtSource Source,
    ImageFormat Format,
    string? Language = null,
    double? Rating = null,
    int? Votes = null,
    int? Width = null,
    int? Height = null,
    bool IsPreferred = false,
    bool IsDefault = false,
    bool IsLocal = true,
    bool IsEnabled = true,
    long? Size = null);

/// <summary>An artwork slot: at most one image each (section 4).</summary>
public enum ArtSlot
{
    /// <summary><c>poster</c> in the show root.</summary>
    ShowPoster,

    /// <summary><c>fanart</c> in the show root.</summary>
    ShowBackdrop,

    /// <summary><c>clearlogo.png</c> in the show root.</summary>
    ShowLogo,

    /// <summary><c>banner</c> in the show root.</summary>
    ShowBanner,

    /// <summary>A season's poster (<c>seasonNN-poster</c>, <c>season-specials-poster</c>, Plex <c>SeasonNN</c>).</summary>
    SeasonPoster,

    /// <summary>An episode's still beside the video.</summary>
    EpisodeThumb,

    /// <summary><c>poster</c> in a film's folder.</summary>
    MoviePoster,

    /// <summary><c>fanart</c> in a film's folder.</summary>
    MovieBackdrop,

    /// <summary><c>clearlogo.png</c> in a film's folder.</summary>
    MovieLogo,
}

/// <summary>The candidate images of one show or film, as the resolver gathered them (A3).</summary>
/// <param name="Slots">Candidates for the show-level and movie slots.</param>
/// <param name="SeasonPosters">Candidates per season number; 0 = specials.</param>
/// <param name="EpisodeThumbs">Candidates per AniDB episode ID.</param>
/// <param name="OriginalLanguage">The show's original language (ISO 639-1), for the <c>original</c> language token.</param>
/// <param name="EntryPosters">
///   Candidates per AniDB entry (anime ID) for the entry's own poster: in AniDB numbering each entry is a show, and
///   this is its poster and its one season's poster (numbering-modes design, section 5).
/// </param>
public sealed record ShowArtwork(
    IReadOnlyDictionary<ArtSlot, IReadOnlyList<ImageInfo>> Slots,
    IReadOnlyDictionary<int, IReadOnlyList<ImageInfo>> SeasonPosters,
    IReadOnlyDictionary<int, IReadOnlyList<ImageInfo>> EpisodeThumbs,
    string? OriginalLanguage = null,
    IReadOnlyDictionary<int, IReadOnlyList<ImageInfo>>? EntryPosters = null)
{
    /// <summary>No candidates at all.</summary>
    public static ShowArtwork Empty { get; } = new(new Dictionary<ArtSlot, IReadOnlyList<ImageInfo>>(), new Dictionary<int, IReadOnlyList<ImageInfo>>(), new Dictionary<int, IReadOnlyList<ImageInfo>>());

    /// <summary>Candidates for a show-level or movie slot.</summary>
    public IReadOnlyList<ImageInfo> For(ArtSlot slot) => Slots.TryGetValue(slot, out var list) ? list : [];
}

/// <summary>Which art the user wants from where (<c>artworkSource</c>).</summary>
public enum ArtworkSourceMode
{
    /// <summary>Whatever Shoko shows: every source, Shoko's preferred then default image.</summary>
    Shoko,

    /// <summary>TMDB images only, ranked; AniDB as fallback; fanart.tv last.</summary>
    Tmdb,

    /// <summary>AniDB images only, ranked; TMDB as fallback; fanart.tv last.</summary>
    Anidb,
}

/// <summary>The media servers whose file names are written (<c>artworkTargets</c>).</summary>
[Flags]
public enum ArtworkTargets
{
    /// <summary>None: nothing is written.</summary>
    None = 0,

    /// <summary>Plex: adds the <c>SeasonNN</c> and <c>&lt;video name&gt;</c> aliases (Plex Series agent only).</summary>
    Plex = 1,

    /// <summary>Jellyfin: adds <c>&lt;video name&gt;-thumb</c>.</summary>
    Jellyfin = 2,

    /// <summary>Kodi: adds <c>&lt;video name&gt;-thumb</c>.</summary>
    Kodi = 4,

    /// <summary>All three.</summary>
    All = Plex | Jellyfin | Kodi,
}

/// <summary>Which Plex agent the Plex libraries use (<c>plexAgent</c>).</summary>
public enum PlexAgent
{
    /// <summary>Plex Series / Plex Movie, reading <c>.plexmatch</c>: the Plex aliases are written.</summary>
    Series,

    /// <summary>Plex NFO agent: no Plex aliases (owner decision 2026-12-02).</summary>
    Nfo,
}

/// <summary>The artwork settings (section 9) the core uses.</summary>
public sealed record ArtworkOptions
{
    /// <summary>Master switch.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Which servers' names to write.</summary>
    public ArtworkTargets Targets { get; init; } = ArtworkTargets.All;

    /// <summary>The Plex agent.</summary>
    public PlexAgent PlexAgent { get; init; } = PlexAgent.Series;

    /// <summary>The slots to fill; all by default (banners on, owner decision 2026-12-02).</summary>
    public IReadOnlySet<ArtSlot> Slots { get; init; } = new HashSet<ArtSlot>(Enum.GetValues<ArtSlot>());

    /// <summary>Where images come from.</summary>
    public ArtworkSourceMode Source { get; init; } = ArtworkSourceMode.Shoko;

    /// <summary>Fill a slot the chosen source cannot fill from the other of TMDB and AniDB.</summary>
    public bool SourceFallback { get; init; } = true;

    /// <summary>The image marked preferred in Shoko wins, when the source allows it.</summary>
    public bool RespectPreferred { get; init; } = true;

    /// <summary>Language order: codes, <c>original</c> (the show's) and <c>any</c>.</summary>
    public IReadOnlyList<string> Languages { get; init; } = ["en", "original", "any"];

    /// <summary>Prefer images without text for backdrops and episode stills.</summary>
    public bool TextlessBackdrops { get; init; } = true;

    /// <summary>Make the second episode-thumb alias a hard link to the first.</summary>
    public bool DedupeWithHardlinks { get; init; } = true;
}

/// <summary>An image file the plugin wants on disk.</summary>
/// <param name="Path">Absolute path.</param>
/// <param name="ImageId">The image to copy there.</param>
/// <param name="Size">Its size in bytes, when known.</param>
/// <param name="LinkTo">When set, the path of an identical desired image this one should be a hard link to.</param>
/// <param name="Slot">The slot it fills.</param>
public sealed record DesiredImage(string Path, string ImageId, long? Size, string? LinkTo, ArtSlot Slot);

/// <summary>How a slot ended.</summary>
public enum SlotState
{
    /// <summary>An image was chosen.</summary>
    Chosen,

    /// <summary>
    ///   An image would be chosen but Shoko has no local copy yet. An owned file in the slot is kept (stale beats
    ///   missing) and the image can be requested (section 8).
    /// </summary>
    NotLocal,

    /// <summary>No usable image of that type for the entity: the slot is empty and an owned file there goes.</summary>
    Empty,
}

/// <summary>The selector's answer for one slot.</summary>
/// <param name="State">How it ended.</param>
/// <param name="Image">The chosen image, for <see cref="SlotState.Chosen"/>.</param>
/// <param name="Missing">An image to have Shoko download: for <see cref="SlotState.NotLocal"/> the one that would be chosen, for <see cref="SlotState.Chosen"/> a preferred image not downloaded yet.</param>
/// <param name="Reason">Why, for the log and the dry-run audit.</param>
public sealed record SlotChoice(SlotState State, ImageInfo? Image, ImageInfo? Missing, string Reason);

/// <summary>One slot of one show, as decided, for the audit and the dashboard.</summary>
/// <param name="Slot">The slot.</param>
/// <param name="Subject">What it is for: <c>show</c>, <c>season 2</c>, a video path, <c>movie</c>.</param>
/// <param name="Choice">The selector's answer.</param>
/// <param name="Paths">The files it fills (empty when nothing is written).</param>
public sealed record SlotReport(ArtSlot Slot, string Subject, SlotChoice Choice, IReadOnlyList<string> Paths);

/// <summary>The artwork one show or film should have on disk.</summary>
/// <param name="ShowKey">The show's key.</param>
/// <param name="Images">Desired image files, sorted by path.</param>
/// <param name="Slots">Every slot decided, for the audit.</param>
/// <param name="Warnings">Things worth a log line.</param>
public sealed record ArtworkResult(string ShowKey, IReadOnlyList<DesiredImage> Images, IReadOnlyList<SlotReport> Slots, IReadOnlyList<string> Warnings)
{
    /// <summary>The show holds a pending file: nothing was planned, and the caller must neither write nor delete.</summary>
    public bool IsDeferred { get; init; }

    /// <summary>
    ///   Paths without extension (<c>/show/poster</c>) of slots whose image Shoko has not downloaded yet. An owned file
    ///   with one of these stems is kept as it is, whatever its extension: stale beats missing (section 8).
    /// </summary>
    public IReadOnlyList<string> KeepStems { get; init; } = [];
}
