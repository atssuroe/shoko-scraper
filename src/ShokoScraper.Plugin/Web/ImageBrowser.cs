using System;
using System.Collections.Generic;
using System.Linq;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Image.Options;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ShokoScraper.Plugin.Web;

/// <summary>One image of a series, as the plugin page shows it.</summary>
public sealed record ImageView(
    Guid Id,
    string Source,
    string Type,
    int? Width,
    int? Height,
    string? Language,
    double? Rating,
    int? Votes,
    bool IsAvailable,
    bool IsEnabled,
    bool IsPreferred,
    bool IsDefault);

/// <summary>A series' images, grouped by type, in the order the page shows the tabs.</summary>
public sealed record SeriesImages(int AnidbId, string Title, IReadOnlyList<ImageGroup> Groups);

/// <summary>The images of one type.</summary>
public sealed record ImageGroup(string Type, string Label, IReadOnlyList<ImageView> Images);

/// <summary>Why an image request was refused.</summary>
public enum ImageRefusal
{
    /// <summary>Done.</summary>
    None,

    /// <summary>No image with that ID in Shoko.</summary>
    UnknownImage,

    /// <summary>The image is not one of the series' images of that type.</summary>
    NotOfSeries,

    /// <summary>The image is not downloaded, so a media server could not get it.</summary>
    NotAvailable,
}

/// <summary>
///   Reads and changes a series' images for the plugin page, the way Shoko's Images tab does: through the Shoko
///   series, which also sees the images of its linked TMDB and AniDB entries (fanart.tv's sit on the TMDB show).
///   Exists because Shoko 6.0's Images tab has no Banners or Discs view.
/// </summary>
public sealed class ImageBrowser(IImageManager imageManager, ILogger<ImageBrowser>? logger = null)
{
    /// <summary>The types, in tab order: banners first, since only this page shows them.</summary>
    public static readonly IReadOnlyList<(string Key, string Label, ImageEntityType Type)> Types =
    [
        ("banner", "Banners", ImageEntityType.Banner),
        ("poster", "Posters", ImageEntityType.Primary),
        ("backdrop", "Backdrops", ImageEntityType.Backdrop),
        ("logo", "Logos", ImageEntityType.Logo),
        ("disc", "Discs", ImageEntityType.Disc),
    ];

    /// <summary>The image type for a tab key, or null.</summary>
    public static ImageEntityType? ParseType(string key)
        => Types.FirstOrDefault(type => type.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) is { Label: not null } found ? found.Type : null;

    /// <summary>Every image of the series, by type. Preferred first, then Shoko's own order.</summary>
    public SeriesImages List(IShokoSeries series, string title)
    {
        var groups = Types.Select(type =>
        {
            var preferred = series.GetPreferredImageForType(type.Type)?.ID;
            var fallback = series.GetDefaultImageForType(type.Type, false)?.ID;
            var images = ImagesOf(series, type.Type)
                .Select(image => View(image, type.Key, preferred, fallback))
                .OrderByDescending(view => view.IsPreferred)
                .ToList();
            return new ImageGroup(type.Key, type.Label, images);
        }).ToList();
        return new SeriesImages(series.AnidbAnimeID, title, groups);
    }

    /// <summary>Makes the image the series' preferred one of its type, as *Set As Preferred* in Shoko does.</summary>
    public ImageRefusal SetPreferred(IShokoSeries series, ImageEntityType type, Guid imageId)
    {
        if (imageManager.GetImageByID(imageId, false) is not { } image)
            return ImageRefusal.UnknownImage;
        if (!ImagesOf(series, type).Any(candidate => candidate.ID == imageId))
            return ImageRefusal.NotOfSeries;
        if (!image.IsAvailable)
            return ImageRefusal.NotAvailable;
        imageManager.SetPreferredImageForEntity(series, type, image);
        return ImageRefusal.None;
    }

    /// <summary>Clears the series' preferred image of a type, so Shoko's default applies again.</summary>
    public bool ClearPreferred(IShokoSeries series, ImageEntityType type)
        => series.GetPreferredImageCrossReferenceForType(type) is { } xref && imageManager.UnsetPreferredImageForEntity(xref);

    /// <summary>Asks Shoko to download an image that is not on disk yet.</summary>
    public ImageRefusal RequestDownload(Guid imageId)
    {
        if (imageManager.GetImageByID(imageId, false) is not { } image)
            return ImageRefusal.UnknownImage;
        if (!image.IsAvailable)
            imageManager.ScheduleDownloadOfImage(image, false).ContinueWith(
                task => (logger ?? NullLogger<ImageBrowser>.Instance).LogWarning(task.Exception, "Shoko Scraper: Shoko could not schedule the download of image {ImageId}.", imageId),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        return ImageRefusal.None;
    }

    /// <summary>The image's bytes and MIME type, or null when Shoko has no local copy.</summary>
    public (System.IO.Stream Stream, string ContentType)? Open(Guid imageId)
    {
        if (imageManager.GetImageByID(imageId, false) is not { } image || image.GetStream() is not { } stream)
            return null;
        return (stream, SafeContentType(image.ContentType));
    }

    // Raster types only: an SVG served inline on Shoko's origin could run script there. Anything else downloads.
    private static readonly string[] RasterTypes = ["image/jpeg", "image/png", "image/webp", "image/gif", "image/avif", "image/bmp"];

    /// <summary>The content type to serve an image's bytes with: its own if it is a raster type, else a download.</summary>
    internal static string SafeContentType(string? contentType)
    {
        var type = contentType?.Split(';')[0].Trim();
        return RasterTypes.FirstOrDefault(raster => string.Equals(raster, type, StringComparison.OrdinalIgnoreCase)) ?? "application/octet-stream";
    }

    private static IReadOnlyList<IImage> ImagesOf(IShokoSeries series, ImageEntityType type)
        => series.GetImages(new ImageFilteringOptions { ImageType = type, LinkedEntityImages = true });

    private static ImageView View(IImage image, string type, Guid? preferred, Guid? fallback) => new(
        image.ID,
        image.Source.Value,
        type,
        image.Width,
        image.Height,
        image.LanguageCode,
        image.Rating,
        image.RatingVotes,
        image.IsAvailable,
        image.IsEnabled,
        image.ID == preferred,
        image.ID == fallback);
}
