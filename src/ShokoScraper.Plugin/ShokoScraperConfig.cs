using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.UI.Attributes;
using Shoko.Abstractions.UI.Components;
using Shoko.Abstractions.Video.Services;
using ShokoScraper.Core.Render;

namespace ShokoScraper.Plugin;

/// <summary>What NFO files say (design bible section 7).</summary>
public enum NfoContentMode
{
    /// <summary>IDs, numbers, titles and year. The media server fetches the rest from TMDB.</summary>
    [Display(Name = "Identity only")]
    Identity,

    /// <summary>Also plots, air dates and special placement.</summary>
    [Display(Name = "Full")]
    Full,
}

/// <summary>What to do with credits, trailers, parodies and other extras.</summary>
public enum ExtrasMode
{
    /// <summary>Write nothing for them.</summary>
    [Display(Name = "Skip")]
    Skip,

    /// <summary>Write them as season 0 specials, after the real specials.</summary>
    [Display(Name = "As specials")]
    Specials,
}

/// <summary>Which title goes in <c>title:</c> and <c>&lt;title&gt;</c>.</summary>
public enum TitlePreference
{
    /// <summary>Whatever Shoko's own title settings choose.</summary>
    [Display(Name = "Shoko's preferred title")]
    Shoko,

    /// <summary>Romaji (x-jat).</summary>
    [Display(Name = "Romaji")]
    Romaji,

    /// <summary>English.</summary>
    [Display(Name = "English")]
    English,

    /// <summary>Japanese.</summary>
    [Display(Name = "Japanese")]
    Japanese,
}

/// <summary>
///   Every setting of the plugin (design bible section 9). Shoko generates the settings page from this class. The
///   defaults give a working setup for a Plex + Jellyfin user with no changes. Never put <c>[Required]</c> on a
///   member: an unfilled one makes every <c>Load()</c> throw.
/// </summary>
[Display(Name = "Shoko Scraper")]
public class ShokoScraperConfig : IPluginConfiguration
{
    /// <summary>Master switch. Off: events are ignored and nothing is written.</summary>
    [SectionName("General")]
    [Display(Name = "Enabled", Description = "Write sidecar files when Shoko identifies, moves or deletes files.")]
    [DefaultValue(true)]
    public bool Enabled { get; set; } = true;

    /// <summary>Log the planned changes without touching disk.</summary>
    [SectionName("General")]
    [Display(Name = "Dry run", Description = "Log every file that would be written or deleted, and change nothing on disk.")]
    [DefaultValue(false)]
    public bool DryRun { get; set; }

    /// <summary>Emit <c>.plexmatch</c> files.</summary>
    [SectionName("Output")]
    [Display(Name = "Write .plexmatch (Plex)")]
    [DefaultValue(true)]
    public bool WritePlexmatch { get; set; } = true;

    /// <summary>Emit NFO files.</summary>
    [SectionName("Output")]
    [Display(Name = "Write NFO (Jellyfin, Plex NFO agent)", Description = "Turn off Jellyfin's own NFO saver for these libraries, or the two will overwrite each other.")]
    [DefaultValue(true)]
    public bool WriteNfo { get; set; } = true;

    /// <summary>How much NFO files say.</summary>
    [SectionName("Output")]
    [Display(Name = "NFO content", Description = "Full adds plots and air dates; use it when a show uses a non-default TMDB ordering or has no TMDB link.")]
    [DefaultValue(NfoContentMode.Identity)]
    public NfoContentMode NfoMode { get; set; } = NfoContentMode.Identity;

    /// <summary>Add <c>&lt;lockdata&gt;true&lt;/lockdata&gt;</c> to NFO files.</summary>
    [SectionName("Output")]
    [Display(Name = "Lock metadata in Jellyfin", Description = "Stops edits in the media server's UI. Leave off unless you know you want it.")]
    [DefaultValue(false)]
    public bool LockData { get; set; }

    /// <summary>Name seasons after their AniDB entry.</summary>
    [SectionName("Output")]
    [Display(Name = "Name seasons after AniDB entries", Description = "Only when one AniDB entry is exactly one TMDB season.")]
    [DefaultValue(true)]
    public bool SeasonNamesFromAnidb { get; set; } = true;

    /// <summary>Which title to write.</summary>
    [SectionName("Output")]
    [Display(Name = "Title language")]
    [DefaultValue(TitlePreference.Shoko)]
    public TitlePreference PreferredTitleLanguage { get; set; } = TitlePreference.Shoko;

    /// <summary>Write AniDB-numbered sidecars when no TMDB link exists.</summary>
    [SectionName("Matching")]
    [Display(Name = "Fall back to AniDB numbering", Description = "When a file has no TMDB link, write AniDB titles and numbers instead of nothing. TMDB IDs are never guessed.")]
    [DefaultValue(true)]
    public bool AnidbFallback { get; set; } = true;

    /// <summary>Minutes to wait for TMDB auto-linking on a newly added series before falling back.</summary>
    [SectionName("Matching")]
    [Display(Name = "Wait for TMDB links (minutes)", Description = "A newly added series is left alone this long while Shoko links it to TMDB, so the media server never sees AniDB numbering first. 0 = no wait.")]
    [Range(0, 1440)]
    [DefaultValue(10)]
    public int LinkGraceMinutes { get; set; } = 10;

    /// <summary>Use the show's preferred TMDB ordering.</summary>
    [SectionName("Matching")]
    [Display(Name = "Use the preferred TMDB ordering", Description = "Set the same ordering on the show in Plex and Jellyfin.")]
    [DefaultValue(true)]
    public bool RespectPreferredOrdering { get; set; } = true;

    /// <summary>What to do with extras.</summary>
    [SectionName("Matching")]
    [Display(Name = "Credits, trailers and other extras")]
    [DefaultValue(ExtrasMode.Skip)]
    public ExtrasMode ExtrasMode { get; set; } = ExtrasMode.Skip;

    /// <summary>Managed folders to write into; empty means all.</summary>
    [SectionName("Folders")]
    [Display(Name = "Only these managed folders", Description = "Leave empty for all. Leave out a drop or staging folder.")]
    public List<int> IncludeManagedFolders { get; set; } = [];

    /// <summary>Paths never written into.</summary>
    [SectionName("Folders")]
    [Display(Name = "Never write into", Description = "Glob patterns, one per entry, e.g. **/Extras/**.")]
    public List<string> ExcludePathGlobs { get; set; } = [];

    /// <summary>Unix permissions for written files.</summary>
    [SectionName("Folders")]
    [Display(Name = "File mode", Description = "Octal, e.g. 0664, for Docker setups where the media server runs as another user. Empty = inherit.")]
    [RegularExpression("^$|^[0-7]{3,4}$")]
    [Visibility(Advanced = true)]
    public string FileMode { get; set; } = "";

    /// <summary>Quiet period per show before it is rendered.</summary>
    [SectionName("Timing")]
    [Display(Name = "Quiet period (seconds)", Description = "Wait this long after the last change to a show before writing.")]
    [Range(0, 300)]
    [DefaultValue(3)]
    [Visibility(Advanced = true)]
    public int DebounceSeconds { get; set; } = 3;

    /// <summary>Longest a busy show waits before it is written anyway.</summary>
    [SectionName("Timing")]
    [Display(Name = "Longest wait (seconds)")]
    [Range(1, 3600)]
    [DefaultValue(30)]
    [Visibility(Advanced = true)]
    public int MaxDelaySeconds { get; set; } = 30;

    /// <summary>Re-render everything at startup.</summary>
    [SectionName("Timing")]
    [Display(Name = "Rebuild everything at startup")]
    [DefaultValue(false)]
    [Visibility(Advanced = true)]
    public bool RebuildOnStartup { get; set; }

    /// <summary>Offer fanart.tv's images to Shoko (artwork bible section 15). Does nothing until a key is set.</summary>
    [SectionName("fanart.tv")]
    [Display(Name = "Use fanart.tv", Description = "Adds fanart.tv images to TMDB shows and movies in Shoko. Needs a personal API key from your fanart.tv account.")]
    [DefaultValue(true)]
    public bool FanartEnabled { get; set; } = true;

    /// <summary>The user's personal fanart.tv key. A secret: masked whenever settings leave the server.</summary>
    [SectionName("fanart.tv")]
    [Display(Name = "Personal API key", Description = "fanart.tv → your account → Personal API Keys. Sent only to fanart.tv.")]
    [PasswordPropertyText(true)]
    public string FanartPersonalKey { get; set; } = "";

    /// <summary>An optional fanart.tv project key, sent alongside the personal key.</summary>
    [SectionName("fanart.tv")]
    [Display(Name = "Project API key (optional)", Description = "Only if you have one. A personal key alone is enough.")]
    [PasswordPropertyText(true)]
    [Visibility(Advanced = true)]
    public string FanartProjectKey { get; set; } = "";

    /// <summary>Take fanart.tv banners.</summary>
    [SectionName("fanart.tv")]
    [Display(Name = "Banners")]
    [DefaultValue(true)]
    public bool FanartBanners { get; set; } = true;

    /// <summary>Take fanart.tv logos.</summary>
    [SectionName("fanart.tv")]
    [Display(Name = "Logos")]
    [DefaultValue(false)]
    public bool FanartLogos { get; set; }

    /// <summary>Take fanart.tv backgrounds.</summary>
    [SectionName("fanart.tv")]
    [Display(Name = "Backgrounds")]
    [DefaultValue(false)]
    public bool FanartBackdrops { get; set; }

    /// <summary>Take fanart.tv posters.</summary>
    [SectionName("fanart.tv")]
    [Display(Name = "Posters")]
    [DefaultValue(false)]
    public bool FanartPosters { get; set; }

    /// <summary>Lists the managed folders for <see cref="IncludeManagedFolders"/>.</summary>
    [OptionsProvider(nameof(IncludeManagedFolders))]
    public IReadOnlyList<SelectOption<int>> ListManagedFolders(IVideoService videoService)
        => [.. videoService.GetAllManagedFolders().OrderBy(folder => folder.Name).Select(folder => new SelectOption<int>(folder.ID, $"{folder.Name} ({folder.Path})"))];

    /// <summary>The render settings the core library takes.</summary>
    public RenderOptions ToRenderOptions() => new()
    {
        WritePlexmatch = WritePlexmatch,
        WriteNfo = WriteNfo,
        NfoMode = NfoMode == NfoContentMode.Full ? Core.Render.NfoMode.Full : Core.Render.NfoMode.Identity,
        LockData = LockData,
        SeasonNamesFromAnidb = SeasonNamesFromAnidb,
    };

    /// <summary>The fanart.tv keys.</summary>
    public Core.Fanart.FanartKeys ToFanartKeys() => new(FanartPersonalKey, FanartProjectKey);

    /// <summary>Whether fanart.tv images of this role are wanted.</summary>
    public bool WantsFanart(Core.Fanart.FanartArt art) => art switch
    {
        Core.Fanart.FanartArt.Banner => FanartBanners,
        Core.Fanart.FanartArt.Logo => FanartLogos,
        Core.Fanart.FanartArt.Backdrop => FanartBackdrops,
        Core.Fanart.FanartArt.Poster => FanartPosters,
        _ => false,
    };

    /// <summary>Settings that change nothing the plugin writes, so saving them re-renders nothing.</summary>
    internal static readonly string[] NoOutputEffect =
    [
        nameof(DebounceSeconds), nameof(MaxDelaySeconds), nameof(RebuildOnStartup), nameof(LinkGraceMinutes),
        nameof(FanartEnabled), nameof(FanartPersonalKey), nameof(FanartProjectKey),
        nameof(FanartBanners), nameof(FanartLogos), nameof(FanartBackdrops), nameof(FanartPosters),
    ];
}
