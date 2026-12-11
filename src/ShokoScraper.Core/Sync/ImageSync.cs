using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using ShokoScraper.Core.Artwork;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Render;

namespace ShokoScraper.Core.Sync;

/// <summary>Opens the bytes of an image Shoko has downloaded. The plugin implements it over Shoko's image store.</summary>
public interface IImageSource
{
    /// <summary>A stream of the image's local copy, or null when Shoko has none. The caller disposes it.</summary>
    Stream? Open(string imageId);
}

/// <summary>What to do with one image path.</summary>
public enum ImageActionKind
{
    /// <summary>Stream the image from Shoko into the path (new, or an owned file holding another image).</summary>
    Copy,

    /// <summary>Make the path a hard link to another desired image; copy if linking fails.</summary>
    Link,

    /// <summary>Owned, same image, same size: touch nothing, read nothing.</summary>
    Unchanged,

    /// <summary>On disk and ours (same bytes or same recorded image), but recorded for another show or entry set: re-record only.</summary>
    Adopt,

    /// <summary>Delete an owned image that is no longer desired.</summary>
    Delete,

    /// <summary>A ledger entry whose file is gone: drop the entry.</summary>
    Forget,

    /// <summary>An owned image kept because its slot is waiting for a Shoko download (stale beats missing).</summary>
    Keep,

    /// <summary>A copy left for a later pass: this pass's byte budget is spent.</summary>
    Deferred,

    /// <summary>Refused: a foreign file, a file changed by hand, or a path that breaks a safety rule. Nothing is touched.</summary>
    Conflict,
}

/// <summary>One planned image step.</summary>
/// <param name="Kind">What to do.</param>
/// <param name="Path">Absolute path.</param>
/// <param name="ImageId">The image, for copies, links and adoptions.</param>
/// <param name="Size">Its expected size, when known.</param>
/// <param name="LinkTo">For a link: the desired image path it links to.</param>
/// <param name="Hash">For an adoption: the file's SHA-256.</param>
/// <param name="Reason">Why, for conflicts and kept files.</param>
/// <param name="ReleaseOwnership">For a conflict on an owned path: drop the ledger entry, the file is the user's now.</param>
public sealed record ImageAction(ImageActionKind Kind, string Path, string? ImageId = null, long? Size = null, string? LinkTo = null, string? Hash = null, string? Reason = null, bool ReleaseOwnership = false);

/// <summary>Every image step for one show, or for a purge.</summary>
/// <param name="ShowKey">The show, or null for a purge.</param>
/// <param name="Actions">Steps sorted by path.</param>
/// <param name="AnidbAnimeIds">The show's AniDB entries, recorded with every written image.</param>
/// <param name="HasMore">Copies were deferred by the byte budget: run the show again.</param>
public sealed record ImagePlan(string? ShowKey, IReadOnlyList<ImageAction> Actions, IReadOnlyList<int>? AnidbAnimeIds = null, bool HasMore = false)
{
    /// <summary>Number of steps of one kind.</summary>
    public int Count(ImageActionKind kind) => Actions.Count(action => action.Kind == kind);

    /// <summary>Bytes the copies of this plan are expected to write.</summary>
    public long PlannedBytes => Actions.Where(action => action.Kind == ImageActionKind.Copy).Sum(action => action.Size ?? 0);
}

/// <summary>
///   Compares desired artwork with the ledger and the disk (artwork bible section 8). An image is described by its
///   Shoko ID and size, so a pass where nothing changed reads no image bytes: it checks file lengths only. Bytes are
///   read only to prove ownership before overwriting or deleting, or to adopt a byte-identical foreign file.
/// </summary>
public static class ImageDiff
{
    /// <summary>The only extensions artwork is written with.</summary>
    public static IReadOnlySet<string> Extensions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".png" };

    /// <summary>Plans one show's image steps.</summary>
    /// <param name="artwork">The planner's result for the show (not deferred).</param>
    /// <param name="ledger">The ledger.</param>
    /// <param name="fileSystem">The disk.</param>
    /// <param name="safety">Where the plugin may write.</param>
    /// <param name="source">Shoko's images, read only to adopt a foreign file.</param>
    /// <param name="budgetBytes">Most bytes to copy in this pass (<c>artworkMaxBytesPerPass</c>, less what earlier shows of the pass copied); null for no limit. One copy always runs while it is above 0.</param>
    /// <param name="anidbAnimeIds">The show's AniDB entries.</param>
    public static ImagePlan Diff(ArtworkResult artwork, Ledger ledger, IFileSystem fileSystem, SafetyRules safety, IImageSource source, long? budgetBytes = null, IEnumerable<int>? anidbAnimeIds = null)
    {
        if (artwork.IsDeferred)
            throw new ArgumentException("A deferred show has no artwork plan; neither write nor delete for it.", nameof(artwork));

        var showKey = artwork.ShowKey;
        var rules = safety.Rules;
        IReadOnlyList<int>? anime = anidbAnimeIds is null ? null : [.. anidbAnimeIds.Distinct().Order()];
        var actions = new List<ImageAction>();
        var spent = 0L;
        var deferred = new HashSet<string>(rules.Comparer);
        var hasMore = false;

        // Copies first, so a link can tell whether its target copy runs in this pass.
        foreach (var image in artwork.Images.OrderBy(image => image.LinkTo is null ? 0 : 1).ThenBy(image => image.Path, StringComparer.Ordinal))
        {
            var path = image.Path;
            if (RefusalFor(image, safety) is { } refusal)
            {
                actions.Add(new(ImageActionKind.Conflict, path, image.ImageId, Reason: refusal));
                continue;
            }

            if (!fileSystem.DirectoryExists(PathRules.FolderOf(path)))
            {
                actions.Add(new(ImageActionKind.Conflict, path, image.ImageId, Reason: "folder does not exist"));
                continue;
            }

            try
            {
                var entry = ledger.Get(path);
                var exists = fileSystem.FileExists(path);
                if (exists && entry is { IsImage: true } owned)
                {
                    var length = fileSystem.GetLength(path);
                    if (owned.ImageId == image.ImageId && length == owned.Size && (image.Size is null || image.Size == owned.Size))
                    {
                        var isRecorded = owned.ShowKey == showKey && (anime is null || (owned.AnidbAnimeIds ?? []).SequenceEqual(anime));
                        actions.Add(isRecorded
                            ? new(ImageActionKind.Unchanged, path, image.ImageId, owned.Size)
                            : new(ImageActionKind.Adopt, path, image.ImageId, owned.Size, Hash: owned.Hash));
                        continue;
                    }

                    // Another image goes here: overwrite only a file that is still exactly what was written.
                    if (length != owned.Size || HashOf(fileSystem, path) != owned.Hash)
                    {
                        actions.Add(new(ImageActionKind.Conflict, path, image.ImageId, Reason: "changed by hand since it was written; left as is", ReleaseOwnership: true));
                        continue;
                    }
                }
                else if (exists)
                {
                    // Not ours (or a text entry, which cannot be at an image path): adopt only the very same bytes.
                    if (entry is null && SameBytes(fileSystem, path, source, image.ImageId) is { } hash)
                    {
                        actions.Add(new(ImageActionKind.Adopt, path, image.ImageId, fileSystem.GetLength(path), Hash: hash));
                        continue;
                    }

                    actions.Add(new(ImageActionKind.Conflict, path, image.ImageId, Reason: "a file the plugin did not write is in the way"));
                    continue;
                }
            }
            catch (Exception exception) when (DiffEngine.IsReadError(exception))
            {
                // Kept in the ledger: still ours, only unreadable right now.
                actions.Add(new(ImageActionKind.Conflict, path, image.ImageId, Reason: DiffEngine.UnreadableReason(exception)));
                continue;
            }

            if (image.LinkTo is { } target)
            {
                if (deferred.Contains(target))
                {
                    deferred.Add(path);
                    actions.Add(new(ImageActionKind.Deferred, path, image.ImageId, image.Size, target));
                }
                else
                {
                    actions.Add(new(ImageActionKind.Link, path, image.ImageId, image.Size, target));
                }

                continue;
            }

            var size = image.Size ?? 0;
            // One copy always runs while budget is left; once a pass has spent it all (budget 0), nothing more is copied.
            if (budgetBytes is { } budget && (spent > 0 || budget <= 0) && spent + size > budget)
            {
                deferred.Add(path);
                hasMore = true;
                actions.Add(new(ImageActionKind.Deferred, path, image.ImageId, image.Size));
                continue;
            }

            spent += size;
            actions.Add(new(ImageActionKind.Copy, path, image.ImageId, image.Size));
        }

        // Owned images no longer wanted: delete, unless their slot is only waiting for a download.
        var desired = new HashSet<string>(artwork.Images.Select(image => image.Path), rules.Comparer);
        var keep = new HashSet<string>(artwork.KeepStems, rules.Comparer);
        foreach (var entry in ledger.EntriesFor(showKey).Where(entry => entry.IsImage && !desired.Contains(entry.Path)))
        {
            if (keep.Contains(Path.ChangeExtension(entry.Path, null)) && fileSystem.FileExists(entry.Path))
                actions.Add(new(ImageActionKind.Keep, entry.Path, entry.ImageId, entry.Size, Reason: "waiting for Shoko to download the new image"));
            else
                actions.Add(PlanRemoval(entry, fileSystem));
        }

        actions.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return new ImagePlan(showKey, actions, anime, hasMore);
    }

    /// <summary>
    ///   Plans deleting every owned image still exactly as written (<c>Purge artwork</c>, and the image half of
    ///   <c>Purge all</c>). An image the user replaced survives: its hash no longer matches.
    /// </summary>
    public static ImagePlan PlanPurge(Ledger ledger, IFileSystem fileSystem)
    {
        var actions = ledger.All().Where(entry => entry.IsImage).Select(entry => PlanRemoval(entry, fileSystem)).ToList();
        actions.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return new ImagePlan(null, actions);
    }

    /// <summary>SHA-256 of a file, streamed, lowercase hex.</summary>
    public static string HashOf(IFileSystem fileSystem, string path)
    {
        using var stream = fileSystem.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static ImageAction PlanRemoval(LedgerEntry entry, IFileSystem fileSystem)
    {
        if (!fileSystem.FileExists(entry.Path))
            return new(ImageActionKind.Forget, entry.Path, entry.ImageId);
        try
        {
            return fileSystem.GetLength(entry.Path) == entry.Size && HashOf(fileSystem, entry.Path) == entry.Hash
                ? new(ImageActionKind.Delete, entry.Path, entry.ImageId, entry.Size)
                : new(ImageActionKind.Conflict, entry.Path, entry.ImageId, Reason: "changed by hand since it was written; not deleted", ReleaseOwnership: true);
        }
        catch (Exception exception) when (DiffEngine.IsReadError(exception))
        {
            return new(ImageActionKind.Conflict, entry.Path, entry.ImageId, Reason: DiffEngine.UnreadableReason(exception));
        }
    }

    // The file's hash when it holds exactly the image's bytes, else null.
    private static string? SameBytes(IFileSystem fileSystem, string path, IImageSource source, string imageId)
    {
        using var image = source.Open(imageId);
        if (image is null)
            return null;
        var wanted = Convert.ToHexStringLower(SHA256.HashData(image));
        var actual = HashOf(fileSystem, path);
        return wanted == actual ? actual : null;
    }

    private static string? RefusalFor(DesiredImage image, SafetyRules safety)
    {
        var extension = Path.GetExtension(image.Path);
        if (!Extensions.Contains(extension))
            return $"extension '{extension}' is not one the plugin writes for artwork";
        if (!safety.ManagedFolderRoots.Any(root => safety.Rules.IsStrictlyUnder(image.Path, root)))
            return "outside every included managed folder";

        // Show, season and film art in a library root would apply to every show in it. A still names its own video.
        if (image.Slot != ArtSlot.EpisodeThumb && safety.ManagedFolderRoots.Any(root => safety.Rules.AreEqual(PathRules.FolderOf(image.Path), root)))
            return "folder-level artwork in a managed-folder root";
        return null;
    }
}

/// <summary>What applying an image plan did (or would do, in a dry run).</summary>
/// <param name="Copied">Images copied.</param>
/// <param name="Linked">Hard links made.</param>
/// <param name="LinkFallbacks">Paths copied because a hard link failed there.</param>
/// <param name="Unchanged">Images already right.</param>
/// <param name="Deleted">Images deleted.</param>
/// <param name="Adopted">Images re-recorded without writing.</param>
/// <param name="Forgotten">Entries dropped for files already gone.</param>
/// <param name="Kept">Owned images kept while their slot waits for a download.</param>
/// <param name="Deferred">Copies left for a later pass.</param>
/// <param name="BytesCopied">Bytes written by copies.</param>
/// <param name="Conflicts">Refused steps.</param>
/// <param name="Failures">Steps that failed on disk or for want of a local copy.</param>
/// <param name="DryRun">Nothing was touched.</param>
public sealed record ImageSyncSummary(
    int Copied,
    int Linked,
    IReadOnlyList<string> LinkFallbacks,
    int Unchanged,
    int Deleted,
    int Adopted,
    int Forgotten,
    int Kept,
    int Deferred,
    long BytesCopied,
    IReadOnlyList<ImageAction> Conflicts,
    IReadOnlyList<SyncFailure> Failures,
    bool DryRun);

/// <summary>Applies an <see cref="ImagePlan"/> to disk and the ledger.</summary>
public static class ImageSyncExecutor
{
    /// <summary>
    ///   Applies every step: copies and adoptions first, then links (whose targets now exist), then deletions. A step
    ///   that fails is recorded and the rest still run; the ledger changes only for steps that succeeded. Saving the
    ///   ledger is the caller's job.
    /// </summary>
    public static ImageSyncSummary Apply(ImagePlan plan, IFileSystem fileSystem, Ledger ledger, IImageSource source, ApplyOptions options)
    {
        int copied = 0, linked = 0, unchanged = 0, deleted = 0, adopted = 0, forgotten = 0, kept = 0, deferred = 0;
        long bytes = 0;
        var fallbacks = new List<string>();
        var conflicts = new List<ImageAction>();
        var failures = new List<SyncFailure>();

        static int Phase(ImageAction action) => action.Kind switch
        {
            ImageActionKind.Copy or ImageActionKind.Adopt => 0,
            ImageActionKind.Link => 1,
            _ => 2,
        };

        foreach (var action in plan.Actions.OrderBy(Phase).ThenBy(action => action.Path, StringComparer.Ordinal))
        {
            switch (action.Kind)
            {
                case ImageActionKind.Unchanged: unchanged++; continue;
                case ImageActionKind.Keep: kept++; continue;
                case ImageActionKind.Deferred: deferred++; continue;
                case ImageActionKind.Conflict:
                    conflicts.Add(action);
                    if (action.ReleaseOwnership && !options.DryRun)
                        ledger.Remove(action.Path);
                    continue;
            }

            if (options.DryRun)
            {
                switch (action.Kind)
                {
                    case ImageActionKind.Copy: copied++; bytes += action.Size ?? 0; break;
                    case ImageActionKind.Link: linked++; break;
                    case ImageActionKind.Adopt: adopted++; break;
                    case ImageActionKind.Delete: deleted++; break;
                    case ImageActionKind.Forget: forgotten++; break;
                }

                continue;
            }

            try
            {
                switch (action.Kind)
                {
                    case ImageActionKind.Copy:
                    {
                        var (hash, size) = CopyFromShoko(fileSystem, source, action, options);
                        Record(action, LedgerEntryKind.Image, hash, size);
                        copied++;
                        bytes += size;
                        break;
                    }

                    case ImageActionKind.Link:
                    {
                        // Linking needs the target written by this plugin with the same image. Without it (a foreign
                        // file in the way, an excluded path, a failed copy) the still is copied; only a link the file
                        // system refused counts as a fallback, which the dashboard reports as links not working there.
                        var target = ledger.Get(action.LinkTo!);
                        var linkable = target is { IsImage: true } && target.ImageId == action.ImageId;
                        if (linkable && LinkAtomically(fileSystem, action.LinkTo!, action.Path))
                        {
                            Record(action, LedgerEntryKind.Link, target!.Hash, target.Size ?? fileSystem.GetLength(action.Path));
                            linked++;
                        }
                        else
                        {
                            var (hash, size) = CopyFromShoko(fileSystem, source, action, options);
                            Record(action, LedgerEntryKind.Image, hash, size);
                            if (linkable)
                                fallbacks.Add(action.Path);
                            copied++;
                            bytes += size;
                        }

                        break;
                    }

                    case ImageActionKind.Adopt:
                        Record(action, ledger.Get(action.Path)?.Kind ?? LedgerEntryKind.Image, action.Hash!, action.Size ?? fileSystem.GetLength(action.Path));
                        adopted++;
                        break;

                    case ImageActionKind.Delete:
                        fileSystem.Delete(action.Path);
                        ledger.Remove(action.Path);
                        deleted++;
                        break;

                    case ImageActionKind.Forget:
                        ledger.Remove(action.Path);
                        forgotten++;
                        break;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or MissingImageException)
            {
                failures.Add(new SyncFailure(action.Path, exception.Message));
            }
        }

        return new ImageSyncSummary(copied, linked, fallbacks, unchanged, deleted, adopted, forgotten, kept, deferred, bytes, conflicts, failures, options.DryRun);

        void Record(ImageAction action, LedgerEntryKind kind, string hash, long size)
            => ledger.Set(new LedgerEntry(
                action.Path,
                plan.ShowKey ?? throw new InvalidOperationException("A purge plan cannot write."),
                hash,
                options.Clock.GetUtcNow(),
                plan.AnidbAnimeIds,
                kind,
                action.ImageId,
                size));
    }

    // Streams the image into a temporary file beside the target, hashing as it goes, then renames it into place.
    private static (string Hash, long Size) CopyFromShoko(IFileSystem fileSystem, IImageSource source, ImageAction action, ApplyOptions options)
    {
        using var input = source.Open(action.ImageId!) ?? throw new MissingImageException($"Shoko has no local copy of image {action.ImageId}.");
        var temporary = action.Path + SidecarMarker.TempExtension;
        try
        {
            string hash;
            long size = 0;
            using (var output = fileSystem.Create(temporary))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    sha.AppendData(buffer, 0, read);
                    output.Write(buffer, 0, read);
                    size += read;
                }

                hash = Convert.ToHexStringLower(sha.GetHashAndReset());
            }

            if (options.FileMode is { } mode)
                fileSystem.SetUnixFileMode(temporary, mode);
            fileSystem.Replace(temporary, action.Path);
            return (hash, size);
        }
        catch
        {
            TryDelete(fileSystem, temporary);
            throw;
        }
    }

    // A link made under a temporary name and renamed over the target, so a reader never sees a missing file.
    private static bool LinkAtomically(IFileSystem fileSystem, string existing, string path)
    {
        var temporary = path + SidecarMarker.TempExtension;
        TryDelete(fileSystem, temporary);
        if (!fileSystem.TryCreateHardLink(existing, temporary))
            return false;
        try
        {
            fileSystem.Replace(temporary, path);
            return true;
        }
        catch
        {
            TryDelete(fileSystem, temporary);
            throw;
        }
    }

    private static void TryDelete(IFileSystem fileSystem, string path)
    {
        try
        {
            fileSystem.Delete(path);
        }
        catch (Exception)
        {
            // The original failure is the one worth reporting.
        }
    }
}

/// <summary>Shoko had no local copy of an image when it was to be copied.</summary>
public sealed class MissingImageException(string message) : Exception(message);
