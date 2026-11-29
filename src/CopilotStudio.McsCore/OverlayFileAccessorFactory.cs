// Copyright (C) Microsoft Corporation. All rights reserved.

namespace Microsoft.CopilotStudio.McsCore;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

/// <summary>
/// Opens workspaces on disk, holding every write in memory while an overlay is active.
/// </summary>
public sealed class OverlayFileAccessorFactory : IFileAccessorFactory
{
    private readonly AsyncLocal<WorkspaceOverlay?> activeOverlay = new AsyncLocal<WorkspaceOverlay?>();

    private readonly IFileAccessorFactory inner;

    private readonly Func<string, bool?> directoryIgnoresCase;

    public OverlayFileAccessorFactory()
        : this(new FileAccessorFactory())
    {
    }

    internal OverlayFileAccessorFactory(IFileAccessorFactory inner, Func<string, bool?>? directoryIgnoresCase = null)
    {
        this.inner = inner;
        this.directoryIgnoresCase = directoryIgnoresCase ?? WorkspaceOverlay.DirectoryIgnoresCase;
    }

    public bool IsMemoryBacked => false;

    public IFileAccessor Create(DirectoryPath root)
    {
        var accessor = this.inner.Create(root);
        if (this.activeOverlay.Value is not { } overlay)
        {
            return accessor;
        }

        var rootKey = WorkspaceOverlay.DirectoryKeyOf(root.ToString());
        return overlay.Holds(rootKey) ? new OverlayFileAccessor(accessor, root, rootKey, overlay) : accessor;
    }

    public void Release(DirectoryPath root) => this.inner.Release(root);

    /// <summary>
    /// Starts an overlay for the calling flow, which holds every write until it is disposed.
    /// </summary>
    public WorkspaceOverlay Begin()
    {
        if (this.activeOverlay.Value is { IsActive: true })
        {
            throw new InvalidOperationException("This flow already has an active workspace overlay. Dispose it before beginning another.");
        }

        var overlay = new WorkspaceOverlay(this.activeOverlay, this.directoryIgnoresCase);
        this.activeOverlay.Value = overlay;
        return overlay;
    }
}

/// <summary>
/// Holds the writes made while it is active and discards them when disposed.
/// </summary>
public sealed class WorkspaceOverlay : IDisposable
{
    internal static readonly bool PlatformIgnoresCase = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

    private readonly object gate = new object();

    private readonly AsyncLocal<WorkspaceOverlay?> activeOverlay;

    private readonly Func<string, bool?> directoryIgnoresCase;

    private readonly ConcurrentDictionary<string, bool?> caseRulesByDirectory = new ConcurrentDictionary<string, bool?>(StringComparer.Ordinal);

    private readonly Dictionary<string, HeldFile> files;

    private readonly List<string> deletedDirectories = new List<string>();

    private readonly List<string> writeThroughDirectories = new List<string>();

    private volatile bool ended;

    internal WorkspaceOverlay(AsyncLocal<WorkspaceOverlay?> activeOverlay, Func<string, bool?> directoryIgnoresCase)
    {
        this.activeOverlay = activeOverlay;
        this.directoryIgnoresCase = directoryIgnoresCase;
        this.files = new Dictionary<string, HeldFile>(new PathKeyComparer(this));
    }

    internal bool IsActive => !this.ended;

    /// <summary>
    /// Lets writes at or under a directory reach the disk.
    /// </summary>
    /// <param name="root">The directory at or under which writes reach the disk.</param>
    public void WriteThrough(DirectoryPath root)
    {
        var directoryKey = DirectoryKeyOf(root.ToString());
        lock (this.gate)
        {
            this.ThrowIfEnded();
            if (this.IsAtOrUnderAny(directoryKey, this.writeThroughDirectories))
            {
                return;
            }

            this.writeThroughDirectories.RemoveAll(directory => this.IsAtOrUnder(directory, directoryKey));
            this.writeThroughDirectories.Add(directoryKey);
            this.deletedDirectories.RemoveAll(directory => this.IsAtOrUnder(directory, directoryKey));
            this.RemoveFilesUnder(directoryKey);
        }
    }

    /// <summary>
    /// Reports whether a directory is, or lies beneath, another, comparing names as the disk does.
    /// </summary>
    /// <param name="directory">The directory to place.</param>
    /// <param name="root">The directory it may be at or under.</param>
    public bool IsAtOrUnder(DirectoryPath directory, DirectoryPath root) => this.IsAtOrUnder(DirectoryKeyOf(directory.ToString()), DirectoryKeyOf(root.ToString()));

    public void Dispose()
    {
        lock (this.gate)
        {
            this.ended = true;
            this.files.Clear();
            this.deletedDirectories.Clear();
            this.writeThroughDirectories.Clear();
        }

        if (ReferenceEquals(this.activeOverlay.Value, this))
        {
            this.activeOverlay.Value = null;
        }
    }

    internal static string DirectoryKeyOf(string directory)
    {
        var fullPath = Path.GetFullPath(directory.Length == 0 ? "." : directory);
        return fullPath[fullPath.Length - 1] == Path.DirectorySeparatorChar ? fullPath : fullPath + Path.DirectorySeparatorChar;
    }

    internal static bool? DirectoryIgnoresCase(string directory)
    {
        try
        {
            return IgnoresCaseAmong(new HashSet<string>(new DirectoryInfo(directory).EnumerateFileSystemInfos().Select(entry => entry.Name), StringComparer.Ordinal), name => File.Exists(Path.Combine(directory, name)) || Directory.Exists(Path.Combine(directory, name)));
        }
        catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static bool? IgnoresCaseAmong(ISet<string> entryNames, Func<string, bool> entryExists)
    {
        foreach (var name in entryNames)
        {
            var swappedName = SwapAsciiCase(name);
            if (!string.Equals(swappedName, name, StringComparison.Ordinal))
            {
                return !entryNames.Contains(swappedName) && entryExists(swappedName);
            }
        }

        return null;
    }

    internal bool SamePath(string key, string otherKey) => string.Equals(key, otherKey, StringComparison.Ordinal) || (string.Equals(key, otherKey, StringComparison.OrdinalIgnoreCase) && this.DiskIgnoresCaseDifferences(key, otherKey, key.Length));

    internal bool IsAtOrUnder(string key, string directoryKey) => key.StartsWith(directoryKey, StringComparison.Ordinal) || (key.StartsWith(directoryKey, StringComparison.OrdinalIgnoreCase) && this.DiskIgnoresCaseDifferences(key, directoryKey, directoryKey.Length));

    internal bool Holds(string directoryKey)
    {
        lock (this.gate)
        {
            return !this.ended && !this.IsAtOrUnderAny(directoryKey, this.writeThroughDirectories);
        }
    }

    internal bool WritesThrough(string key)
    {
        lock (this.gate)
        {
            this.ThrowIfEnded();
            return this.IsAtOrUnderAny(key, this.writeThroughDirectories);
        }
    }

    internal HeldFile? Find(string key)
    {
        lock (this.gate)
        {
            this.ThrowIfEnded();
            if (this.files.TryGetValue(key, out var file))
            {
                return file;
            }

            return this.IsAtOrUnderAny(key, this.deletedDirectories) && !this.IsAtOrUnderAny(key, this.writeThroughDirectories) ? HeldFile.Deleted : null;
        }
    }

    internal void Hold(string key, byte[] content, int length)
    {
        lock (this.gate)
        {
            if (!this.ended && !this.IsAtOrUnderAny(key, this.writeThroughDirectories))
            {
                this.SetFile(key, new HeldFile(content, length));
            }
        }
    }

    internal void Delete(string key)
    {
        lock (this.gate)
        {
            this.ThrowIfEnded();
            this.files[key] = HeldFile.Deleted;
        }
    }

    internal List<string> DeleteDirectory(string directoryKey)
    {
        lock (this.gate)
        {
            this.ThrowIfEnded();
            this.RemoveFilesUnder(directoryKey);
            if (!this.IsAtOrUnderAny(directoryKey, this.deletedDirectories))
            {
                this.deletedDirectories.RemoveAll(directory => this.IsAtOrUnder(directory, directoryKey));
                this.deletedDirectories.Add(directoryKey);
            }

            return this.writeThroughDirectories.FindAll(directory => this.IsAtOrUnder(directory, directoryKey));
        }
    }

    internal bool Move(string sourceKey, string targetKey)
    {
        lock (this.gate)
        {
            this.ThrowIfEnded();
            if (!this.files.TryGetValue(sourceKey, out var file) || file.Content is null)
            {
                return false;
            }

            this.files[sourceKey] = HeldFile.Deleted;
            this.SetFile(targetKey, file);
            return true;
        }
    }

    internal List<string> Snapshot(string directoryKey, out Predicate<string>? hidesFromDisk)
    {
        lock (this.gate)
        {
            this.ThrowIfEnded();
            var held = new List<string>();
            var entries = new HashSet<string>(this.files.Comparer);
            foreach (var file in this.files)
            {
                if (this.IsAtOrUnder(file.Key, directoryKey))
                {
                    entries.Add(file.Key);
                    if (file.Value.Content is not null)
                    {
                        held.Add(file.Key);
                    }
                }
            }

            var deleted = this.deletedDirectories.FindAll(directory => this.Overlaps(directory, directoryKey));
            var writtenThrough = this.writeThroughDirectories.FindAll(directory => this.Overlaps(directory, directoryKey));
            hidesFromDisk = entries.Count == 0 && deleted.Count == 0 ? null : key => entries.Contains(key) || (this.IsAtOrUnderAny(key, deleted) && !this.IsAtOrUnderAny(key, writtenThrough));
            return held;
        }
    }

    private static string SwapAsciiCase(string name)
    {
        var characters = name.ToCharArray();
        for (var index = 0; index < characters.Length; index++)
        {
            characters[index] = characters[index] switch
            {
                >= 'a' and <= 'z' => (char)(characters[index] - 'a' + 'A'),
                >= 'A' and <= 'Z' => (char)(characters[index] - 'A' + 'a'),
                var character => character,
            };
        }

        return new string(characters);
    }

    private bool Overlaps(string directory, string otherDirectory) => this.IsAtOrUnder(directory, otherDirectory) || this.IsAtOrUnder(otherDirectory, directory);

    private bool IsAtOrUnderAny(string key, List<string> directories)
    {
        foreach (var directory in directories)
        {
            if (this.IsAtOrUnder(key, directory))
            {
                return true;
            }
        }

        return false;
    }

    private bool DiskIgnoresCaseDifferences(string key, string otherKey, int length)
    {
        for (var index = Path.GetPathRoot(otherKey)?.Length ?? 0; index < length; index++)
        {
            if (key[index] != otherKey[index] && !this.IgnoresCase(otherKey.Substring(0, otherKey.LastIndexOf(Path.DirectorySeparatorChar, index) + 1)))
            {
                return false;
            }
        }

        return true;
    }

    private bool IgnoresCase(string path)
    {
        for (var directory = Path.GetDirectoryName(path); !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
        {
            if (this.caseRulesByDirectory.GetOrAdd(directory, this.directoryIgnoresCase) is { } ignoresCase)
            {
                return ignoresCase;
            }
        }

        return PlatformIgnoresCase;
    }

    private void SetFile(string key, HeldFile file)
    {
        if (this.files.TryGetValue(key, out var existing) && existing.Content is null)
        {
            this.files.Remove(key);
        }

        this.files[key] = file;
    }

    private void RemoveFilesUnder(string directoryKey)
    {
        var removed = new List<string>();
        foreach (var key in this.files.Keys)
        {
            if (this.IsAtOrUnder(key, directoryKey))
            {
                removed.Add(key);
            }
        }

        foreach (var key in removed)
        {
            this.files.Remove(key);
        }
    }

    private void ThrowIfEnded()
    {
        if (this.ended)
        {
            throw new ObjectDisposedException(nameof(WorkspaceOverlay));
        }
    }

    internal sealed class HeldFile
    {
        internal static readonly HeldFile Deleted = new HeldFile(null, 0);

        internal HeldFile(byte[]? content, int length)
        {
            this.Content = content;
            this.Length = length;
        }

        internal byte[]? Content { get; }

        internal int Length { get; }
    }

    private sealed class PathKeyComparer : IEqualityComparer<string>
    {
        private readonly WorkspaceOverlay overlay;

        internal PathKeyComparer(WorkspaceOverlay overlay)
        {
            this.overlay = overlay;
        }

        public bool Equals(string? key, string? otherKey) => key is null || otherKey is null ? ReferenceEquals(key, otherKey) : this.overlay.SamePath(key, otherKey);

        public int GetHashCode(string key) => StringComparer.OrdinalIgnoreCase.GetHashCode(key);
    }
}

internal sealed class OverlayFileAccessor : IFileAccessor
{
    private const string ReplaceStagingSuffix = ".replace.tmp";

    private readonly IFileAccessor inner;

    private readonly DirectoryPath root;

    private readonly string rootPath;

    private readonly string rootKey;

    private readonly WorkspaceOverlay overlay;

    internal OverlayFileAccessor(IFileAccessor inner, DirectoryPath root, string rootKey, WorkspaceOverlay overlay)
    {
        this.inner = inner;
        this.root = root;
        this.rootPath = root.ToString();
        this.rootKey = rootKey;
        this.overlay = overlay;
    }

    public bool Exists(AgentFilePath path) => this.overlay.Find(this.KeyOf(path)) is { } held ? held.Content is not null : this.inner.Exists(path);

    public void CreateHiddenDirectory(AgentFilePath path)
    {
        if (this.overlay.WritesThrough(this.DirectoryKeyOf(path)))
        {
            this.inner.CreateHiddenDirectory(path);
        }
    }

    public Stream OpenWrite(AgentFilePath path)
    {
        var key = this.KeyOf(path);
        return this.overlay.WritesThrough(key) ? this.inner.OpenWrite(path) : new HeldWriteStream(this.overlay, key);
    }

    public Stream OpenRead(AgentFilePath path)
    {
        if (this.overlay.Find(this.KeyOf(path)) is not { } held)
        {
            return this.inner.OpenRead(path);
        }

        return held.Content is { } content ? new MemoryStream(content, 0, held.Length, writable: false) : throw new FileNotFoundException($"File not found: {path}");
    }

    public void Delete(AgentFilePath path)
    {
        var key = this.KeyOf(path);
        if (this.overlay.WritesThrough(key))
        {
            this.inner.Delete(path);
        }
        else
        {
            this.overlay.Delete(key);
        }
    }

    public void DeleteDirectory(AgentFilePath path)
    {
        var directoryKey = this.DirectoryKeyOf(path);
        if (this.overlay.WritesThrough(directoryKey))
        {
            this.inner.DeleteDirectory(path);
            return;
        }

        foreach (var writtenThrough in this.overlay.DeleteDirectory(directoryKey))
        {
            this.inner.DeleteDirectory(new AgentFilePath(writtenThrough.Substring(this.rootKey.Length).TrimEnd(Path.DirectorySeparatorChar).Replace('\\', '/')));
        }
    }

    public void Replace(AgentFilePath sourcePath, AgentFilePath targetPath)
    {
        var sourceKey = this.KeyOf(sourcePath);
        var targetKey = this.KeyOf(targetPath);
        var sourceWritesThrough = this.overlay.WritesThrough(sourceKey);
        var targetWritesThrough = this.overlay.WritesThrough(targetKey);
        if (sourceWritesThrough && targetWritesThrough)
        {
            this.inner.Replace(sourcePath, targetPath);
            return;
        }

        if (!sourceWritesThrough && !targetWritesThrough && this.overlay.Move(sourceKey, targetKey))
        {
            return;
        }

        var stagingPath = new AgentFilePath($"{targetPath}.{Guid.NewGuid():N}{ReplaceStagingSuffix}");
        using (var source = this.OpenRead(sourcePath))
        {
            try
            {
                using (var staging = this.OpenWrite(stagingPath))
                {
                    source.CopyTo(staging);
                }

                this.Replace(stagingPath, targetPath);
            }
            catch
            {
                this.Delete(stagingPath);
                throw;
            }
        }

        if (!this.overlay.SamePath(sourceKey, targetKey))
        {
            this.Delete(sourcePath);
        }
    }

    public IEnumerable<AgentFilePath> ListFiles(string? relativeFolder = null, string filePattern = "*.*")
    {
        var folder = relativeFolder?.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        var directoryKey = WorkspaceOverlay.DirectoryKeyOf(string.IsNullOrEmpty(folder) ? this.rootPath : Path.Combine(this.rootPath, folder));
        var held = this.overlay.Snapshot(directoryKey, out var hidesFromDisk);
        foreach (var path in this.inner.ListFiles(relativeFolder, filePattern))
        {
            if (hidesFromDisk is null || !hidesFromDisk(this.KeyOf(path)))
            {
                yield return path;
            }
        }

        if (!this.overlay.IsAtOrUnder(directoryKey, this.rootKey))
        {
            yield break;
        }

        var folderPath = directoryKey.Substring(this.rootKey.Length);
        foreach (var key in held)
        {
            if (MatchesFilePattern(filePattern, key.Substring(key.LastIndexOf(Path.DirectorySeparatorChar) + 1)))
            {
                yield return new AgentFilePath((folderPath + key.Substring(directoryKey.Length)).Replace('\\', '/'));
            }
        }
    }

    private static bool MatchesFilePattern(string filePattern, string fileName) => filePattern.Length == 0 || filePattern == "*" || filePattern == "*.*" || filePattern == "." || MatchesFilePatternFrom(filePattern, 0, fileName, 0);

    private static bool MatchesFilePatternFrom(string filePattern, int patternIndex, string fileName, int nameIndex)
    {
        for (; patternIndex < filePattern.Length; patternIndex++)
        {
            var patternCharacter = filePattern[patternIndex];
            if (patternCharacter == '*')
            {
                var stopsAtFinalPeriod = patternIndex == filePattern.Length - 2 && filePattern[filePattern.Length - 1] == '.';
                var finalPeriod = stopsAtFinalPeriod ? fileName.LastIndexOf('.') : -1;
                var lastEnd = finalPeriod >= nameIndex ? finalPeriod + 1 : fileName.Length;
                for (var end = nameIndex; end <= lastEnd; end++)
                {
                    if (MatchesFilePatternFrom(filePattern, stopsAtFinalPeriod ? filePattern.Length : patternIndex + 1, fileName, end))
                    {
                        return true;
                    }
                }

                return false;
            }

            var nameEnded = nameIndex == fileName.Length;
            if (patternCharacter == '?')
            {
                if (!nameEnded && (fileName[nameIndex] != '.' || patternIndex == filePattern.Length - 1))
                {
                    nameIndex++;
                }
            }
            else if (patternCharacter == '.' && patternIndex < filePattern.Length - 1 && (filePattern[patternIndex + 1] == '*' || filePattern[patternIndex + 1] == '?'))
            {
                if (!nameEnded)
                {
                    if (fileName[nameIndex] != '.')
                    {
                        return false;
                    }

                    nameIndex++;
                }
            }
            else if (!nameEnded && (WorkspaceOverlay.PlatformIgnoresCase ? char.ToUpperInvariant(patternCharacter) == char.ToUpperInvariant(fileName[nameIndex]) : patternCharacter == fileName[nameIndex]))
            {
                nameIndex++;
            }
            else
            {
                return false;
            }
        }

        return nameIndex == fileName.Length;
    }

    private string KeyOf(AgentFilePath path) => Path.GetFullPath(this.rootPath + path.ToString());

    private string DirectoryKeyOf(AgentFilePath path) => WorkspaceOverlay.DirectoryKeyOf(this.root.GetChildDirectoryPath(path.ToString()).ToString());

    private sealed class HeldWriteStream : MemoryStream
    {
        private readonly WorkspaceOverlay overlay;

        private readonly string key;

        private bool committed;

        public HeldWriteStream(WorkspaceOverlay overlay, string key)
        {
            this.overlay = overlay;
            this.key = key;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !this.committed)
            {
                this.committed = true;
                this.overlay.Hold(this.key, this.GetBuffer(), (int)this.Length);
            }

            base.Dispose(disposing);
        }
    }
}
