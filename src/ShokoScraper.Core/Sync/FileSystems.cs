using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ShokoScraper.Core.Layout;

namespace ShokoScraper.Core.Sync;

/// <summary>The few file operations the sync layer needs, so it can run against memory in tests.</summary>
public interface IFileSystem
{
    /// <summary>Whether a file exists.</summary>
    bool FileExists(string path);

    /// <summary>Whether a folder exists.</summary>
    bool DirectoryExists(string path);

    /// <summary>Reads a whole file.</summary>
    byte[] ReadAllBytes(string path);

    /// <summary>Creates or replaces a file and flushes it to disk.</summary>
    void WriteAllBytes(string path, byte[] content);

    /// <summary>Renames a file, replacing the target if it exists.</summary>
    void Replace(string source, string destination);

    /// <summary>Deletes a file; no error if it is gone.</summary>
    void Delete(string path);

    /// <summary>Sets Unix permission bits; does nothing where they do not exist.</summary>
    void SetUnixFileMode(string path, UnixFileMode mode);
}

/// <summary>The real file system.</summary>
public sealed class PhysicalFileSystem : IFileSystem
{
    /// <inheritdoc />
    public bool FileExists(string path) => File.Exists(path);

    /// <inheritdoc />
    public bool DirectoryExists(string path) => Directory.Exists(path);

    /// <inheritdoc />
    public byte[] ReadAllBytes(string path) => File.ReadAllBytes(path);

    /// <inheritdoc />
    public void WriteAllBytes(string path, byte[] content)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        stream.Write(content);
        stream.Flush(flushToDisk: true);
    }

    /// <inheritdoc />
    public void Replace(string source, string destination) => File.Move(source, destination, overwrite: true);

    /// <inheritdoc />
    public void Delete(string path) => File.Delete(path);

    /// <inheritdoc />
    public void SetUnixFileMode(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, mode);
    }
}

/// <summary>A file system held in memory, for tests. Records every mutating call in <see cref="Operations"/>.</summary>
public sealed class InMemoryFileSystem(PathRules rules) : IFileSystem
{
    private readonly Dictionary<string, byte[]> _files = new(rules.Comparer);
    private readonly HashSet<string> _folders = new(rules.Comparer);
    private readonly HashSet<string> _readOnlyFolders = new(rules.Comparer);

    /// <summary>Mutating calls, in order, as <c>"write path"</c>, <c>"replace a -> b"</c>, <c>"delete path"</c>.</summary>
    public List<string> Operations { get; } = [];

    /// <summary>Unix modes set per path.</summary>
    public Dictionary<string, UnixFileMode> Modes { get; } = new(rules.Comparer);

    /// <summary>Every file, by path.</summary>
    public IReadOnlyDictionary<string, byte[]> Files => _files;

    /// <summary>Adds a folder (and its parents).</summary>
    public InMemoryFileSystem AddFolder(string path)
    {
        for (var folder = PathRules.Normalize(path); !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
            if (!_folders.Add(folder))
                break;
        return this;
    }

    /// <summary>Adds a file (and its folder) without recording an operation.</summary>
    public InMemoryFileSystem AddFile(string path, byte[] content)
    {
        AddFolder(PathRules.FolderOf(path));
        _files[path] = content;
        return this;
    }

    /// <summary>Makes writes into a folder fail like a read-only mount.</summary>
    public InMemoryFileSystem MakeReadOnly(string folder)
    {
        _readOnlyFolders.Add(PathRules.Normalize(folder));
        return this;
    }

    /// <inheritdoc />
    public bool FileExists(string path) => _files.ContainsKey(path);

    /// <inheritdoc />
    public bool DirectoryExists(string path) => _folders.Contains(PathRules.Normalize(path));

    /// <inheritdoc />
    public byte[] ReadAllBytes(string path)
        => _files.TryGetValue(path, out var content) ? content.ToArray() : throw new FileNotFoundException("No such file.", path);

    /// <inheritdoc />
    public void WriteAllBytes(string path, byte[] content)
    {
        EnsureWritable(path);
        Operations.Add("write " + path);
        _files[path] = content.ToArray();
    }

    /// <inheritdoc />
    public void Replace(string source, string destination)
    {
        EnsureWritable(destination);
        if (!_files.Remove(source, out var content))
            throw new FileNotFoundException("No such file.", source);
        Operations.Add($"replace {source} -> {destination}");
        _files.Remove(destination);
        _files[destination] = content;
    }

    /// <inheritdoc />
    public void Delete(string path)
    {
        EnsureWritable(path);
        if (_files.Remove(path))
            Operations.Add("delete " + path);
    }

    /// <inheritdoc />
    public void SetUnixFileMode(string path, UnixFileMode mode) => Modes[path] = mode;

    private void EnsureWritable(string path)
    {
        var folder = PathRules.FolderOf(path);
        if (!_folders.Contains(folder))
            throw new DirectoryNotFoundException($"No folder '{folder}'.");
        if (_readOnlyFolders.Contains(folder))
            throw new UnauthorizedAccessException($"'{folder}' is read-only.");
    }
}

/// <summary>Writes a file so a reader never sees it half-written: a temporary file in the same folder, then a rename.</summary>
public static class AtomicFileWriter
{
    /// <summary>Writes <paramref name="content"/> to <paramref name="path"/>, applying <paramref name="mode"/> if given.</summary>
    public static void Write(IFileSystem fileSystem, string path, byte[] content, UnixFileMode? mode = null)
    {
        var temporary = path + Render.SidecarMarker.TempExtension;
        try
        {
            fileSystem.WriteAllBytes(temporary, content);
            if (mode is { } unixMode)
                fileSystem.SetUnixFileMode(temporary, unixMode);
            fileSystem.Replace(temporary, path);
        }
        catch
        {
            try
            {
                fileSystem.Delete(temporary);
            }
            catch (Exception)
            {
                // The original failure is the one worth reporting.
            }

            throw;
        }
    }
}
