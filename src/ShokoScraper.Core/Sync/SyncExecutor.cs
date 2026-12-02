using System;
using System.Collections.Generic;
using System.IO;

namespace ShokoScraper.Core.Sync;

/// <summary>How a plan is applied.</summary>
public sealed record ApplyOptions
{
    /// <summary>Count what would happen, touch nothing (setting <c>dryRun</c>).</summary>
    public bool DryRun { get; init; }

    /// <summary>Unix permissions for written files (setting <c>fileMode</c>); null inherits.</summary>
    public UnixFileMode? FileMode { get; init; }

    /// <summary>Clock for ledger timestamps.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Parses a <c>fileMode</c> setting such as <c>0664</c>; empty gives null.</summary>
    public static UnixFileMode? ParseFileMode(string? octal)
    {
        if (string.IsNullOrWhiteSpace(octal))
            return null;
        var text = octal.Trim();
        if (text.Length > 4 || text.AsSpan().IndexOfAnyExcept("01234567") >= 0)
            throw new FormatException($"'{octal}' is not an octal file mode like 0664.");
        return (UnixFileMode)Convert.ToInt32(text, 8);
    }
}

/// <summary>A step that failed on disk.</summary>
/// <param name="Path">Absolute path.</param>
/// <param name="Error">The failure message.</param>
public sealed record SyncFailure(string Path, string Error);

/// <summary>What applying a plan did (or would do, in a dry run).</summary>
public sealed record SyncSummary(int Written, int Unchanged, int Deleted, int Adopted, int Forgotten, IReadOnlyList<SyncAction> Conflicts, IReadOnlyList<SyncFailure> Failures, bool DryRun);

/// <summary>Applies a <see cref="SyncPlan"/> to disk and the ledger (design bible section 8, steps 6 and 7).</summary>
public static class SyncExecutor
{
    /// <summary>
    ///   Applies every step. A step that fails on disk (read-only folder, permissions) is recorded and the rest
    ///   still run; the ledger only changes for steps that succeeded. Saving the ledger is the caller's job.
    /// </summary>
    public static SyncSummary Apply(SyncPlan plan, IFileSystem fileSystem, Ledger ledger, ApplyOptions options)
    {
        int written = 0, unchanged = 0, deleted = 0, adopted = 0, forgotten = 0;
        var conflicts = new List<SyncAction>();
        var failures = new List<SyncFailure>();

        foreach (var action in plan.Actions)
        {
            if (action.Kind == SyncActionKind.Unchanged)
            {
                unchanged++;
                continue;
            }

            if (action.Kind == SyncActionKind.Conflict)
            {
                conflicts.Add(action);
                if (action.ReleaseOwnership && !options.DryRun)
                    ledger.Remove(action.Path);
                continue;
            }

            if (options.DryRun)
            {
                Count(action.Kind);
                continue;
            }

            try
            {
                switch (action.Kind)
                {
                    case SyncActionKind.Write:
                        AtomicFileWriter.Write(fileSystem, action.Path, action.Content!, options.FileMode);
                        Record(action);
                        break;
                    case SyncActionKind.Adopt:
                        Record(action);
                        break;
                    case SyncActionKind.Delete:
                        fileSystem.Delete(action.Path);
                        ledger.Remove(action.Path);
                        break;
                    case SyncActionKind.Forget:
                        ledger.Remove(action.Path);
                        break;
                }

                Count(action.Kind);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(new SyncFailure(action.Path, exception.Message));
            }
        }

        return new SyncSummary(written, unchanged, deleted, adopted, forgotten, conflicts, failures, options.DryRun);

        void Record(SyncAction action)
            => ledger.Set(new LedgerEntry(action.Path, plan.ShowKey ?? throw new InvalidOperationException("A purge plan cannot write."), Ledger.HashOf(action.Content!), options.Clock.GetUtcNow(), plan.AnidbAnimeIds));

        void Count(SyncActionKind kind)
        {
            switch (kind)
            {
                case SyncActionKind.Write: written++; break;
                case SyncActionKind.Adopt: adopted++; break;
                case SyncActionKind.Delete: deleted++; break;
                case SyncActionKind.Forget: forgotten++; break;
            }
        }
    }
}
