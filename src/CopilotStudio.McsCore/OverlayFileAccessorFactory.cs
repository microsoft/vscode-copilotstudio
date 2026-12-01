// Copyright (C) Microsoft Corporation. All rights reserved.

#if !NETSTANDARD2_0
namespace Microsoft.CopilotStudio.McsCore;

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Enumeration;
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
        this.directoryIgnoresCase = directoryIgnoresCase ?? DiskPathComparer.DirectoryIgnoresCase;
    }

    public bool IsMemoryBacked => false;

    internal WorkspaceOverlay? ActiveOverlay => this.activeOverlay.Value is { IsActive: true } overlay ? overlay : null;

    public IFileAccessor Create(DirectoryPath root)
    {
        var accessor = this.inner.Create(root);
        return this.ActiveOverlay is { } overlay ? new OverlayFileAccessor(accessor, root, overlay) : new OverlayRoutingFileAccessor(this, accessor, root);
    }

    public void Release(DirectoryPath root) => this.inner.Release(root);

    /// <summary>
    /// Starts an overlay for the calling flow, which holds every write until it is disposed.
    /// </summary>
    public WorkspaceOverlay Begin()
    {
        if (this.ActiveOverlay is not null)
        {
            throw new InvalidOperationException("This flow already has an active workspace overlay. Dispose it before beginning another.");
        }

        var overlay = new WorkspaceOverlay(this.activeOverlay, new DiskPathComparer(this.directoryIgnoresCase));
        this.activeOverlay.Value = overlay;
        return overlay;
    }
}

/// <summary>
/// Holds the writes made while it is active and discards them when disposed.
/// </summary>
public sealed class WorkspaceOverlay : IDisposable
{
    private readonly object gate = new object();

    private readonly AsyncLocal<WorkspaceOverlay?> activeOverlay;

    private readonly DiskPathComparer pathComparer;

    private readonly Dictionary<string, HeldFile> files;

    private readonly List<string> deletedDirectories = new List<string>();

    private readonly List<string> writeThroughDirectories = new List<string>();

    private volatile bool ended;

    internal WorkspaceOverlay(AsyncLocal<WorkspaceOverlay?> activeOverlay, DiskPathComparer pathComparer)
    {
        this.activeOverlay = activeOverlay;
        this.pathComparer = pathComparer;
        this.files = new Dictionary<string, HeldFile>(pathComparer);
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

    internal bool SamePath(string key, string otherKey) => this.pathComparer.Equals(key, otherKey);

    internal bool IsAtOrUnder(string key, string directoryKey) => this.pathComparer.IsAtOrUnder(key, directoryKey);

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

    internal bool TryHoldDelete(string key)
    {
        lock (this.gate)
        {
            this.ThrowIfEnded();
            if (this.IsAtOrUnderAny(key, this.writeThroughDirectories))
            {
                return false;
            }

            this.files[key] = HeldFile.Deleted;
            return true;
        }
    }

    internal bool TryHoldDeleteDirectory(string directoryKey, [NotNullWhen(true)] out List<string>? writtenThroughDirectories)
    {
        lock (this.gate)
        {
            this.ThrowIfEnded();
            if (this.IsAtOrUnderAny(directoryKey, this.writeThroughDirectories))
            {
                writtenThroughDirectories = null;
                return false;
            }

            this.RemoveFilesUnder(directoryKey);
            if (!this.IsAtOrUnderAny(directoryKey, this.deletedDirectories))
            {
                this.deletedDirectories.RemoveAll(directory => this.IsAtOrUnder(directory, directoryKey));
                this.deletedDirectories.Add(directoryKey);
            }

            writtenThroughDirectories = this.writeThroughDirectories.FindAll(directory => this.IsAtOrUnder(directory, directoryKey));
            return true;
        }
    }

    internal bool TryMove(string sourceKey, string targetKey)
    {
        lock (this.gate)
        {
            this.ThrowIfEnded();
            if (this.IsAtOrUnderAny(targetKey, this.writeThroughDirectories) || !this.files.TryGetValue(sourceKey, out var file) || file.Content is null)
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
}

internal sealed class OverlayFileAccessor : IFileAccessor
{
    private const string ReplaceStagingSuffix = ".replace.tmp";

    private static readonly bool PlatformIgnoresCase = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    private static readonly char[] PatternSeparators = { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };

    private readonly IFileAccessor inner;

    private readonly DirectoryPath root;

    private readonly string rootPath;

    private readonly string rootKey;

    private readonly WorkspaceOverlay overlay;

    internal OverlayFileAccessor(IFileAccessor inner, DirectoryPath root, WorkspaceOverlay overlay)
    {
        this.inner = inner;
        this.root = root;
        this.rootPath = root.ToString();
        this.rootKey = WorkspaceOverlay.DirectoryKeyOf(this.rootPath);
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
        if (!this.overlay.TryHoldDelete(this.KeyOf(path)))
        {
            this.inner.Delete(path);
        }
    }

    public void DeleteDirectory(AgentFilePath path)
    {
        if (!this.overlay.TryHoldDeleteDirectory(this.DirectoryKeyOf(path), out var writtenThroughDirectories))
        {
            this.inner.DeleteDirectory(path);
            return;
        }

        foreach (var writtenThrough in writtenThroughDirectories)
        {
            this.inner.DeleteDirectory(new AgentFilePath(writtenThrough.Substring(this.rootKey.Length).TrimEnd(Path.DirectorySeparatorChar).Replace('\\', '/')));
        }
    }

    public void Replace(AgentFilePath sourcePath, AgentFilePath targetPath)
    {
        var sourceKey = this.KeyOf(sourcePath);
        var targetKey = this.KeyOf(targetPath);
        if (this.overlay.WritesThrough(sourceKey) && this.overlay.WritesThrough(targetKey))
        {
            this.inner.Replace(sourcePath, targetPath);
            return;
        }

        if (this.overlay.TryMove(sourceKey, targetKey))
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
        var nameStart = Path.IsPathRooted(filePattern) ? 0 : filePattern.LastIndexOfAny(PatternSeparators) + 1;
        var searchFolder = Path.Combine(relativeFolder?.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar) ?? string.Empty, filePattern.Substring(0, nameStart));
        var namePattern = filePattern.Substring(nameStart);
        var directoryKey = WorkspaceOverlay.DirectoryKeyOf(Path.Combine(this.rootPath, searchFolder));
        var held = this.overlay.Snapshot(directoryKey, out var hidesFromDisk);
        foreach (var path in this.inner.ListFiles(searchFolder, namePattern))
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
        var expression = Win32Expression(namePattern);
        foreach (var key in held)
        {
            if (FileSystemName.MatchesWin32Expression(expression, key.AsSpan(key.LastIndexOf(Path.DirectorySeparatorChar) + 1), PlatformIgnoresCase))
            {
                yield return new AgentFilePath((folderPath + key.Substring(directoryKey.Length)).Replace('\\', '/'));
            }
        }
    }

    private static string Win32Expression(string namePattern) => namePattern == "." ? "*" : FileSystemName.TranslateWin32Expression(Path.DirectorySeparatorChar == '\\' ? namePattern : namePattern.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace(">", "\\>").Replace("<", "\\<"));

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

internal sealed class OverlayRoutingFileAccessor : IFileAccessor
{
    private readonly OverlayFileAccessorFactory factory;

    private readonly IFileAccessor inner;

    private readonly DirectoryPath root;

    internal OverlayRoutingFileAccessor(OverlayFileAccessorFactory factory, IFileAccessor inner, DirectoryPath root)
    {
        this.factory = factory;
        this.inner = inner;
        this.root = root;
    }

    public bool Exists(AgentFilePath path) => this.AccessorForCallingFlow().Exists(path);

    public void CreateHiddenDirectory(AgentFilePath path) => this.AccessorForCallingFlow().CreateHiddenDirectory(path);

    public Stream OpenWrite(AgentFilePath path) => this.AccessorForCallingFlow().OpenWrite(path);

    public Stream OpenRead(AgentFilePath path) => this.AccessorForCallingFlow().OpenRead(path);

    public void Delete(AgentFilePath path) => this.AccessorForCallingFlow().Delete(path);

    public void DeleteDirectory(AgentFilePath path) => this.AccessorForCallingFlow().DeleteDirectory(path);

    public void Replace(AgentFilePath sourcePath, AgentFilePath targetPath) => this.AccessorForCallingFlow().Replace(sourcePath, targetPath);

    public IEnumerable<AgentFilePath> ListFiles(string? relativeFolder = null, string filePattern = "*.*") => this.AccessorForCallingFlow().ListFiles(relativeFolder, filePattern);

    private IFileAccessor AccessorForCallingFlow() => this.factory.ActiveOverlay is { } overlay ? new OverlayFileAccessor(this.inner, this.root, overlay) : this.inner;
}
#endif
