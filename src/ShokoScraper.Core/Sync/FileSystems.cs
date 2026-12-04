using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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

    /// <summary>A file's length in bytes. Reads no content.</summary>
    long GetLength(string path);

    /// <summary>Opens a file for streaming reads.</summary>
    Stream OpenRead(string path);

    /// <summary>Creates or replaces a file for streaming writes; flushed to disk when the stream is disposed.</summary>
    Stream Create(string path);

    /// <summary>
    ///   Makes <paramref name="link"/> a hard link to <paramref name="existing"/>. False when the file system cannot
    ///   (SMB, some FUSE mounts, another device, Windows without NTFS); the caller then copies instead.
    /// </summary>
    bool TryCreateHardLink(string existing, string link);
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

    /// <inheritdoc />
    public long GetLength(string path) => new FileInfo(path).Length;

    /// <inheritdoc />
    public Stream OpenRead(string path) => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);

    /// <inheritdoc />
    public Stream Create(string path) => new FlushingFileStream(path);

    /// <inheritdoc />
    public bool TryCreateHardLink(string existing, string link)
    {
        try
        {
            return OperatingSystem.IsWindows()
                ? NativeLinks.CreateHardLinkW(link, existing, IntPtr.Zero)
                : NativeLinks.link(existing, link) == 0;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private sealed class FlushingFileStream(string path) : FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920)
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Flush(flushToDisk: true);
            base.Dispose(disposing);
        }
    }

    private static class NativeLinks
    {
        [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        internal static extern int link(string oldpath, string newpath);

        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
    }
}

/// <summary>A file system held in memory, for tests. Records every mutating call in <see cref="Operations"/>.</summary>
public sealed class InMemoryFileSystem(PathRules rules) : IFileSystem
{
    private readonly Dictionary<string, byte[]> _files = new(rules.Comparer);
    private readonly HashSet<string> _folders = new(rules.Comparer);
    private readonly HashSet<string> _readOnlyFolders = new(rules.Comparer);
    private readonly HashSet<string> _noLinkFolders = new(rules.Comparer);
    private readonly HashSet<string> _locked = new(rules.Comparer);

    /// <summary>Mutating calls, in order, as <c>"write path"</c>, <c>"replace a -> b"</c>, <c>"delete path"</c>.</summary>
    public List<string> Operations { get; } = [];

    /// <summary>Unix modes set per path.</summary>
    public Dictionary<string, UnixFileMode> Modes { get; } = new(rules.Comparer);

    /// <summary>Every file, by path. Hard-linked paths share one array.</summary>
    public IReadOnlyDictionary<string, byte[]> Files => _files;

    /// <summary>Bytes read through <see cref="ReadAllBytes"/> and <see cref="OpenRead"/>, to prove a pass read nothing.</summary>
    public long BytesRead { get; private set; }

    /// <summary>Whether two paths are hard links to one file.</summary>
    public bool AreLinked(string a, string b)
        => _files.TryGetValue(a, out var first) && _files.TryGetValue(b, out var second) && ReferenceEquals(first, second);

    /// <summary>Makes hard links into a folder fail, like an SMB share.</summary>
    public InMemoryFileSystem DisableHardLinks(string folder)
    {
        _noLinkFolders.Add(PathRules.Normalize(folder));
        return this;
    }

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

    /// <summary>Makes reads of a file fail, like a file a media server holds open on Windows.</summary>
    public InMemoryFileSystem Lock(string path)
    {
        _locked.Add(path);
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
    {
        ThrowIfLocked(path);
        var content = _files.TryGetValue(path, out var found) ? found : throw new FileNotFoundException("No such file.", path);
        BytesRead += content.Length;
        return content.ToArray();
    }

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

    /// <inheritdoc />
    public long GetLength(string path)
        => _locked.Contains(path) ? throw Locked(path) : _files.TryGetValue(path, out var content) ? content.Length : throw new FileNotFoundException("No such file.", path);

    /// <inheritdoc />
    public Stream OpenRead(string path) => new MemoryStream(ReadAllBytes(path), writable: false);

    /// <inheritdoc />
    public Stream Create(string path)
    {
        EnsureWritable(path);
        return new CommitStream(bytes =>
        {
            Operations.Add("write " + path);
            _files[path] = bytes;
        });
    }

    /// <inheritdoc />
    public bool TryCreateHardLink(string existing, string link)
    {
        EnsureWritable(link);
        if (_noLinkFolders.Contains(PathRules.FolderOf(link)) || !_files.TryGetValue(existing, out var content) || _files.ContainsKey(link))
            return false;
        Operations.Add($"link {existing} -> {link}");
        _files[link] = content;
        return true;
    }

    private void ThrowIfLocked(string path)
    {
        if (_locked.Contains(path))
            throw Locked(path);
    }

    private static IOException Locked(string path)
        => new($"The process cannot access the file '{path}' because it is being used by another process.");

    private sealed class CommitStream(Action<byte[]> commit) : MemoryStream
    {
        private bool _committed;

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_committed)
            {
                _committed = true;
                commit(ToArray());
            }

            base.Dispose(disposing);
        }
    }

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
