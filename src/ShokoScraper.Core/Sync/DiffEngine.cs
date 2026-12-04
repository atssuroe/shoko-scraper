using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Render;

namespace ShokoScraper.Core.Sync;

/// <summary>What to do with one path.</summary>
public enum SyncActionKind
{
    /// <summary>Write the desired bytes (missing, or owned with different content).</summary>
    Write,

    /// <summary>Delete an owned file that is no longer desired.</summary>
    Delete,

    /// <summary>Already on disk byte for byte and in the ledger: touch nothing.</summary>
    Unchanged,

    /// <summary>
    ///   Already on disk byte for byte but not in the ledger for this show (a lost ledger, or a file moving between
    ///   shows): record it without writing. The bytes carry the marker, so it is ours.
    /// </summary>
    Adopt,

    /// <summary>A ledger entry whose file is gone: drop the entry.</summary>
    Forget,

    /// <summary>Refused: the file is foreign, or the path breaks a safety rule. Nothing on disk is touched.</summary>
    Conflict,
}

/// <summary>One planned step.</summary>
/// <param name="Kind">What to do.</param>
/// <param name="Path">Absolute path.</param>
/// <param name="Content">Bytes to write, for <see cref="SyncActionKind.Write"/> and <see cref="SyncActionKind.Adopt"/>.</param>
/// <param name="Reason">Why, for conflicts.</param>
/// <param name="ReleaseOwnership">For a conflict on a ledger entry: drop the entry, since the file is no longer ours.</param>
public sealed record SyncAction(SyncActionKind Kind, string Path, byte[]? Content = null, string? Reason = null, bool ReleaseOwnership = false);

/// <summary>Everything to do for one show (or for a purge, every owned file).</summary>
/// <param name="ShowKey">The show, or null for a purge.</param>
/// <param name="Actions">Steps sorted by path.</param>
/// <param name="AnidbAnimeIds">The AniDB entries the show is made of, recorded with every written or adopted file.</param>
public sealed record SyncPlan(string? ShowKey, IReadOnlyList<SyncAction> Actions, IReadOnlyList<int>? AnidbAnimeIds = null)
{
    /// <summary>The same plan without the steps <paramref name="drop"/> selects (excluded or out-of-scope paths).</summary>
    public SyncPlan Without(Func<SyncAction, bool> drop) => this with { Actions = [.. Actions.Where(action => !drop(action))] };

    /// <summary>Number of steps of one kind.</summary>
    public int Count(SyncActionKind kind) => Actions.Count(action => action.Kind == kind);
}

/// <summary>Where the plugin may write at all.</summary>
/// <param name="ManagedFolderRoots">Shoko managed folders included by the configuration.</param>
/// <param name="Rules">Path comparison for the library.</param>
public sealed record SafetyRules(IReadOnlyList<string> ManagedFolderRoots, PathRules Rules);

/// <summary>
///   Compares desired files with the ledger and the disk (design bible section 8, step 5). Reads only; nothing
///   changes until <see cref="SyncExecutor.Apply"/>.
/// </summary>
public static class DiffEngine
{
    private static readonly HashSet<string> FolderLevelNames = new(StringComparer.OrdinalIgnoreCase)
    {
        SidecarMarker.PlexmatchFileName, "tvshow.nfo", "season.nfo", "movie.nfo",
    };

    /// <summary>Plans the steps that bring one show's files on disk in line with <paramref name="desired"/>.</summary>
    public static SyncPlan Diff(string showKey, IReadOnlyDictionary<string, byte[]> desired, Ledger ledger, IFileSystem fileSystem, SafetyRules safety, IEnumerable<int>? anidbAnimeIds = null)
    {
        var rules = safety.Rules;
        IReadOnlyList<int>? anime = anidbAnimeIds is null ? null : [.. anidbAnimeIds.Distinct().Order()];
        var actions = new List<SyncAction>();

        foreach (var (path, content) in desired.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (RefusalFor(path, safety) is { } refusal)
            {
                actions.Add(new(SyncActionKind.Conflict, path, Reason: refusal));
                continue;
            }

            if (!fileSystem.DirectoryExists(PathRules.FolderOf(path)))
            {
                actions.Add(new(SyncActionKind.Conflict, path, Reason: "folder does not exist"));
                continue;
            }

            var entry = ledger.Get(path);
            if (!fileSystem.FileExists(path))
            {
                actions.Add(new(SyncActionKind.Write, path, content));
                continue;
            }

            byte[] existing;
            try
            {
                existing = fileSystem.ReadAllBytes(path);
            }
            catch (Exception exception) when (IsReadError(exception))
            {
                actions.Add(Unreadable(path, exception));
                continue;
            }

            if (existing.AsSpan().SequenceEqual(content))
            {
                var isRecorded = entry is not null && entry.ShowKey == showKey && entry.Hash == Ledger.HashOf(content)
                    && (anime is null || (entry.AnidbAnimeIds ?? []).SequenceEqual(anime));
                actions.Add(new(isRecorded ? SyncActionKind.Unchanged : SyncActionKind.Adopt, path, content));
                continue;
            }

            // Overwrite only what is both in the ledger and still marked (bible section 8).
            if (entry is not null && SidecarMarker.IsOwned(existing))
                actions.Add(new(SyncActionKind.Write, path, content));
            else if (entry is not null)
                actions.Add(new(SyncActionKind.Conflict, path, Reason: "marker removed since it was written; left as is", ReleaseOwnership: true));
            else
                actions.Add(new(SyncActionKind.Conflict, path, Reason: "a file the plugin did not write is in the way"));
        }

        var desiredPaths = new HashSet<string>(desired.Keys, rules.Comparer);
        // Images are the artwork diff's: they carry no marker, so this pass would wrongly disown them.
        foreach (var entry in ledger.EntriesFor(showKey).Where(entry => entry.IsText))
        {
            if (!desiredPaths.Contains(entry.Path))
                actions.Add(PlanRemoval(entry.Path, fileSystem));
        }

        return new SyncPlan(showKey, Sorted(actions), anime);
    }

    /// <summary>Plans deleting every owned text file that still carries the marker. Images: <see cref="ImageDiff.PlanPurge"/>.</summary>
    public static SyncPlan PlanPurge(Ledger ledger, IFileSystem fileSystem)
        => new(null, Sorted([.. ledger.All().Where(entry => entry.IsText).Select(entry => PlanRemoval(entry.Path, fileSystem))]));

    private static SyncAction PlanRemoval(string path, IFileSystem fileSystem)
    {
        if (!fileSystem.FileExists(path))
            return new(SyncActionKind.Forget, path);
        try
        {
            return SidecarMarker.IsOwned(fileSystem.ReadAllBytes(path))
                ? new(SyncActionKind.Delete, path)
                : new(SyncActionKind.Conflict, path, Reason: "marker removed since it was written; not deleted", ReleaseOwnership: true);
        }
        catch (Exception exception) when (IsReadError(exception))
        {
            return Unreadable(path, exception);
        }
    }

    /// <summary>
    ///   An error reading one file (locked by a media server, no permission, gone since it was checked), which must
    ///   not stop the other files and shows of a pass.
    /// </summary>
    public static bool IsReadError(Exception exception) => exception is IOException or UnauthorizedAccessException;

    /// <summary>The reason given for a file left alone because it could not be read; it is tried again next time.</summary>
    public static string UnreadableReason(Exception exception) => $"could not be read ({exception.Message}); left as is, tried again next time";

    // Kept in the ledger: the file is still ours, only unreadable right now.
    private static SyncAction Unreadable(string path, Exception exception)
        => new(SyncActionKind.Conflict, path, Reason: UnreadableReason(exception));

    private static string? RefusalFor(string path, SafetyRules safety)
    {
        var name = Path.GetFileName(path);
        var extension = name == SidecarMarker.PlexmatchFileName ? name : Path.GetExtension(name);
        if (!SidecarMarker.AllowedExtensions.Contains(extension))
            return $"extension '{extension}' is not one the plugin writes";
        if (!safety.ManagedFolderRoots.Any(root => safety.Rules.IsStrictlyUnder(path, root)))
            return "outside every included managed folder";

        // A folder-level file at a library root would apply to every show in it. Per-video NFOs are fine there.
        if (FolderLevelNames.Contains(name) && safety.ManagedFolderRoots.Any(root => safety.Rules.AreEqual(PathRules.FolderOf(path), root)))
            return "folder-level file in a managed-folder root";
        return null;
    }

    private static List<SyncAction> Sorted(List<SyncAction> actions)
    {
        actions.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return actions;
    }
}
