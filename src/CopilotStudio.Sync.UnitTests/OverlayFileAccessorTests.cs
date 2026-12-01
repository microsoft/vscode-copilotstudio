// Copyright (C) Microsoft Corporation. All rights reserved.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.CopilotStudio.McsCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;
using ProductionInMemoryFileAccessorFactory = Microsoft.CopilotStudio.McsCore.InMemoryFileAccessorFactory;

namespace Microsoft.CopilotStudio.Sync.UnitTests;

public sealed class OverlayFileAccessorTests : IDisposable
{
    private static readonly string[] SeededFiles =
    [
        "agent.mcs.yml",
        "settings.mcs.yml",
        "noextension",
        "trailing.",
        "topics/Greeting.mcs.yml",
        "topics/Goodbye.mcs.yml",
        "topics/notes.txt",
        "topics/sub/Nested.mcs.yml",
        "knowledge/Doc.mcs.yml",
        "knowledge/files/Doc.txt",
        "knowledge-extra/Notes.txt",
        "agents/Helper/agent.mcs.yml",
        "agents/Helper/topics/Child.mcs.yml",
        ".mcs/botdefinition.json",
        ".mcs/changetoken.txt",
    ];

    private readonly string _testPath;
    private readonly string _workspacePath;
    private readonly DirectoryPath _workspace;
    private readonly OverlayFileAccessorFactory _factory;

    public OverlayFileAccessorTests()
    {
        _testPath = Path.Combine(Path.GetTempPath(), "mcs-overlay-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        _workspacePath = Path.Combine(_testPath, "workspace");
        Directory.CreateDirectory(_workspacePath);
        _workspace = ToDirectoryPath(_workspacePath);
        _factory = new OverlayFileAccessorFactory();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_testPath, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Create_OutsideAnOverlay_HoldsWritesOnlyWhileTheCallingFlowHasOne()
    {
        var copyPath = Path.Combine(_testPath, "copy");
        SeedDisk(_workspacePath);
        SeedDisk(copyPath);
        var physical = new FileAccessorFactory().Create(ToDirectoryPath(copyPath));
        ChangeFiles(physical);
        physical.CreateHiddenDirectory(new AgentFilePath(".hidden"));
        var diskBefore = ReadDisk(_workspacePath);
        var accessor = _factory.Create(_workspace);

        using (_factory.Begin())
        {
            ChangeFiles(accessor);
            accessor.CreateHiddenDirectory(new AgentFilePath(".hidden"));

            Assert.Equal(ListPaths(physical, null, "*"), ListPaths(accessor, null, "*"));
            Assert.Equal("changed", Read(accessor, "topics/Greeting.mcs.yml"));
            Assert.False(accessor.Exists(new AgentFilePath("topics/Goodbye.mcs.yml")));
            Assert.Equal(diskBefore, ReadDisk(_workspacePath));
        }

        Assert.Equal("topics/Greeting.mcs.yml", Read(accessor, "topics/Greeting.mcs.yml"));
        Assert.True(accessor.Exists(new AgentFilePath("topics/Goodbye.mcs.yml")));

        ChangeFiles(accessor);
        accessor.CreateHiddenDirectory(new AgentFilePath(".hidden"));

        Assert.Equal(ReadDisk(copyPath), ReadDisk(_workspacePath));
    }

    [Fact]
    public void LeaseWorkspace_TakenBeforeAnOverlay_HoldsWritesWhileItIsActive()
    {
        WriteOnDisk(_workspacePath, "settings.mcs.yml", "disk");
        var diskBefore = ReadDisk(_workspacePath);
        using var lease = _factory.LeaseWorkspace(_workspace);

        using (_factory.Begin())
        {
            using var reacquired = _factory.LeaseWorkspace(_workspace);
            Write(lease.Accessor, "settings.mcs.yml", "held");
            Write(reacquired.Accessor, "topics/Added.mcs.yml", "added");

            Assert.Same(lease.Accessor, reacquired.Accessor);
            Assert.Equal("held", Read(reacquired.Accessor, "settings.mcs.yml"));
            Assert.Equal("added", Read(lease.Accessor, "topics/Added.mcs.yml"));
            Assert.Equal(diskBefore, ReadDisk(_workspacePath));
        }

        Assert.Equal("disk", Read(lease.Accessor, "settings.mcs.yml"));
        Assert.False(lease.Accessor.Exists(new AgentFilePath("topics/Added.mcs.yml")));
    }

    [Fact]
    public async Task OpenWrite_UnderAnOverlay_LeavesTheDiskAlone()
    {
        WriteOnDisk(_workspacePath, "settings.mcs.yml", "disk");
        var diskBefore = ReadDisk(_workspacePath);

        using var overlay = _factory.Begin();
        Write(_factory.Create(_workspace), "settings.mcs.yml", "a longer held content");
        Write(_factory.Create(_workspace), "settings.mcs.yml", "held");
        await using (var stream = _factory.Create(_workspace).OpenWrite(new AgentFilePath("topics/Added.mcs.yml")))
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes("added"));
        }

        var accessor = _factory.Create(_workspace);
        Assert.Equal("held", Read(accessor, "settings.mcs.yml"));
        Assert.Equal("added", Read(accessor, "topics/Added.mcs.yml"));
        Assert.True(accessor.Exists(new AgentFilePath("topics/Added.mcs.yml")));
        Assert.Equal(diskBefore, ReadDisk(_workspacePath));
    }

    [Fact]
    public void OpenRead_UnderAnOverlay_ReadsAnUntouchedFileFromTheDisk()
    {
        WriteOnDisk(_workspacePath, "knowledge/files/Doc.txt", "disk-content");

        using var overlay = _factory.Begin();
        var accessor = _factory.Create(_workspace);

        Assert.True(accessor.Exists(new AgentFilePath("knowledge/files/Doc.txt")));
        Assert.Equal("disk-content", Read(accessor, "knowledge/files/Doc.txt"));
        File.WriteAllText(Path.Combine(_workspacePath, "knowledge", "files", "Doc.txt"), "changed-on-disk");
        Assert.Equal("changed-on-disk", Read(accessor, "knowledge/files/Doc.txt"));
        Assert.False(accessor.Exists(new AgentFilePath("knowledge/files/Missing.txt")));
        Assert.Throws<FileNotFoundException>(() => accessor.OpenRead(new AgentFilePath("knowledge/files/Missing.txt")));
    }

    [Fact]
    public void Delete_UnderAnOverlay_HidesTheFile()
    {
        WriteOnDisk(_workspacePath, "topics/Greeting.mcs.yml", "disk");
        var diskBefore = ReadDisk(_workspacePath);

        using var overlay = _factory.Begin();
        var accessor = _factory.Create(_workspace);
        accessor.Delete(new AgentFilePath("topics/Greeting.mcs.yml"));
        Write(accessor, "topics/Held.mcs.yml", "held");
        accessor.Delete(new AgentFilePath("topics/Held.mcs.yml"));

        Assert.False(accessor.Exists(new AgentFilePath("topics/Greeting.mcs.yml")));
        Assert.Throws<FileNotFoundException>(() => accessor.OpenRead(new AgentFilePath("topics/Greeting.mcs.yml")));
        Assert.False(accessor.Exists(new AgentFilePath("topics/Held.mcs.yml")));
        Assert.Throws<FileNotFoundException>(() => accessor.OpenRead(new AgentFilePath("topics/Held.mcs.yml")));
        Assert.Empty(accessor.ListFiles("topics"));
        Assert.Equal(diskBefore, ReadDisk(_workspacePath));

        Write(accessor, "topics/Greeting.mcs.yml", "rewritten");

        Assert.Equal("rewritten", Read(accessor, "topics/Greeting.mcs.yml"));
        Assert.Equal(diskBefore, ReadDisk(_workspacePath));
    }

    [Fact]
    public void DeleteDirectory_UnderAnOverlay_HidesEveryFileBeneathIt()
    {
        WriteOnDisk(_workspacePath, "knowledge/Doc.mcs.yml", "disk");
        WriteOnDisk(_workspacePath, "knowledge/files/Doc.txt", "disk");
        WriteOnDisk(_workspacePath, "knowledge-extra/Notes.txt", "disk");
        var diskBefore = ReadDisk(_workspacePath);

        using var overlay = _factory.Begin();
        var accessor = _factory.Create(_workspace);
        Write(accessor, "knowledge/files/Held.txt", "held");
        accessor.DeleteDirectory(new AgentFilePath("knowledge"));

        foreach (var hidden in new[] { "knowledge/Doc.mcs.yml", "knowledge/files/Doc.txt", "knowledge/files/Held.txt" })
        {
            Assert.False(accessor.Exists(new AgentFilePath(hidden)));
            Assert.Throws<FileNotFoundException>(() => accessor.OpenRead(new AgentFilePath(hidden)));
        }

        Assert.Empty(accessor.ListFiles("knowledge"));
        Assert.True(accessor.Exists(new AgentFilePath("knowledge-extra/Notes.txt")));

        Write(accessor, "knowledge/files/Doc.txt", "again");

        Assert.Equal("again", Read(accessor, "knowledge/files/Doc.txt"));
        Assert.Equal(["knowledge/files/Doc.txt"], ListPaths(accessor, "knowledge", "*"));
        Assert.False(accessor.Exists(new AgentFilePath("knowledge/Doc.mcs.yml")));
        Assert.Equal(diskBefore, ReadDisk(_workspacePath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Replace_UnderAnOverlay_MovesTheContentInMemory(bool sourceOnDisk)
    {
        WriteOnDisk(_workspacePath, "knowledge/files/Doc.txt", "old-content");
        if (sourceOnDisk)
        {
            WriteOnDisk(_workspacePath, "staged.tmp", "new-content");
        }

        var diskBefore = ReadDisk(_workspacePath);

        using var overlay = _factory.Begin();
        var accessor = _factory.Create(_workspace);
        if (!sourceOnDisk)
        {
            Write(accessor, "staged.tmp", "new-content");
        }

        accessor.Replace(new AgentFilePath("staged.tmp"), new AgentFilePath("knowledge/files/Doc.txt"));

        Assert.Equal("new-content", Read(accessor, "knowledge/files/Doc.txt"));
        Assert.False(accessor.Exists(new AgentFilePath("staged.tmp")));
        Assert.Equal(["knowledge/files/Doc.txt"], ListPaths(accessor, "knowledge/files", "*"));
        Assert.Throws<FileNotFoundException>(() => accessor.Replace(new AgentFilePath("staged.tmp"), new AgentFilePath("knowledge/files/Doc.txt")));
        Assert.Throws<FileNotFoundException>(() => accessor.Replace(new AgentFilePath("never-existed.tmp"), new AgentFilePath("knowledge/files/Other.txt")));
        Assert.Equal("new-content", Read(accessor, "knowledge/files/Doc.txt"));
        Assert.False(accessor.Exists(new AgentFilePath("knowledge/files/Other.txt")));
        Assert.Equal(diskBefore, ReadDisk(_workspacePath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Replace_WhenTheCopyFails_KeepsTheTargetAndLeavesNoStagingFile(bool targetWritesThrough)
    {
        WriteOnDisk(_workspacePath, "staged.txt", "new-content");
        WriteOnDisk(_workspacePath, "collection/Doc.txt", "old-content");
        var diskBefore = ReadDisk(_workspacePath);
        var inner = new Mock<IFileAccessorFactory>();
        inner.Setup(factory => factory.Create(It.IsAny<DirectoryPath>())).Returns((DirectoryPath root) => new FailingReadAccessor(new FileAccessorFactory().Create(root), "staged.txt"));
        var factory = new OverlayFileAccessorFactory(inner.Object);

        using var overlay = factory.Begin();
        if (targetWritesThrough)
        {
            overlay.WriteThrough(_workspace.GetChildDirectoryPath("collection"));
        }

        var accessor = factory.Create(_workspace);

        Assert.Throws<IOException>(() => accessor.Replace(new AgentFilePath("staged.txt"), new AgentFilePath("collection/Doc.txt")));
        Assert.Equal("old-content", Read(accessor, "collection/Doc.txt"));
        Assert.True(accessor.Exists(new AgentFilePath("staged.txt")));
        Assert.Equal(["collection/Doc.txt"], ListPaths(accessor, "collection", "*"));
        Assert.Equal(diskBefore, ReadDisk(_workspacePath));
    }

    [Theory]
    [InlineData(null, "*")]
    [InlineData(null, "*.*")]
    [InlineData(null, "*.mcs.yml")]
    [InlineData(null, "settings.mcs.yml")]
    [InlineData(null, "*.")]
    [InlineData(null, "trailing?")]
    [InlineData("agents", "agent.mcs.yml")]
    [InlineData("topics", "*")]
    [InlineData("topics", "?reeting.mcs.yml")]
    [InlineData("TOPICS", "*.MCS.YML")]
    [InlineData("added", "*.*")]
    [InlineData("knowledge", "*")]
    [InlineData(".mcs", "*.json")]
    [InlineData("missing", "*")]
    [InlineData(null, "topics/*.mcs.yml")]
    [InlineData(null, "topics/")]
    [InlineData(null, "topics\\sub\\*")]
    [InlineData(null, "added/*.*")]
    [InlineData(null, "knowledge/files/*")]
    [InlineData("agents", "Helper/*.yml")]
    [InlineData(null, "<.mcs.yml")]
    [InlineData("topics", ">reeting.mcs.yml")]
    public void ListFiles_UnderAnOverlay_ListsWhatTheDiskWouldHold(string? folder, string filePattern)
    {
        var copyPath = Path.Combine(_testPath, "copy");
        SeedDisk(_workspacePath);
        SeedDisk(copyPath);
        var physical = new FileAccessorFactory().Create(ToDirectoryPath(copyPath));
        ChangeFiles(physical);
        var diskBefore = ReadDisk(_workspacePath);

        using var overlay = _factory.Begin();
        var accessor = _factory.Create(_workspace);
        ChangeFiles(accessor);

        Assert.Equal(ListPaths(physical, folder, filePattern), ListPaths(accessor, folder, filePattern));
        Assert.Equal(diskBefore, ReadDisk(_workspacePath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ListFiles_MatchesPatternsAsTheDiskAccessorDoes_WhateverTheCaseRuleOfTheDisk(bool ignoresCase)
    {
        var copyPath = Path.Combine(_testPath, "copy");
        WriteOnDisk(_workspacePath, "B.TXT", "disk");
        WriteOnDisk(copyPath, "A.TXT", "held");
        WriteOnDisk(copyPath, "B.TXT", "disk");
        var factory = new OverlayFileAccessorFactory(new FileAccessorFactory(), _ => ignoresCase);

        using var overlay = factory.Begin();
        var accessor = factory.Create(_workspace);
        Write(accessor, "A.TXT", "held");

        Assert.Equal(ListPaths(new FileAccessorFactory().Create(ToDirectoryPath(copyPath)), null, "*.txt"), ListPaths(accessor, null, "*.txt"));
    }

    [Fact]
    public void ListFiles_WithARootedPattern_ThrowsAsTheDiskAccessorDoes()
    {
        using var overlay = _factory.Begin();

        Assert.Throws<ArgumentException>(() => new FileAccessorFactory().Create(_workspace).ListFiles(null, "/topics/*").ToList());
        Assert.Throws<ArgumentException>(() => _factory.Create(_workspace).ListFiles(null, "/topics/*").ToList());
    }

    [Fact]
    public void ListFiles_UnderAnOverlay_AllowsChangesWhileEnumerating()
    {
        WriteOnDisk(_workspacePath, "topics/A.mcs.yml", "a");
        WriteOnDisk(_workspacePath, "topics/B.mcs.yml", "b");
        var diskBefore = ReadDisk(_workspacePath);

        using var overlay = _factory.Begin();
        var accessor = _factory.Create(_workspace);
        Write(accessor, "topics/C.mcs.yml", "c");

        foreach (var path in accessor.ListFiles("topics"))
        {
            accessor.Delete(path);
            Write(accessor, "archive/" + path, "archived");
        }

        Assert.Empty(accessor.ListFiles("topics"));
        Assert.Equal(["archive/topics/A.mcs.yml", "archive/topics/B.mcs.yml", "archive/topics/C.mcs.yml"], ListPaths(accessor, "archive", "*"));
        Assert.Equal(diskBefore, ReadDisk(_workspacePath));
    }

    [Fact]
    public void CreateHiddenDirectory_UnderAnOverlay_LeavesTheDiskAlone()
    {
        using var overlay = _factory.Begin();

        _factory.Create(_workspace).CreateHiddenDirectory(new AgentFilePath(".mcs"));

        Assert.False(Directory.Exists(Path.Combine(_workspacePath, ".mcs")));
    }

    [Fact]
    public void Overlay_IsSharedByAccessorsOnNestedRoots()
    {
        WriteOnDisk(_workspacePath, "agents/Helper/agent.mcs.yml", "disk");
        var diskBefore = ReadDisk(_workspacePath);

        using var overlay = _factory.Begin();
        var workspace = _factory.Create(_workspace);
        var child = _factory.Create(_workspace.GetChildDirectoryPath("agents/Helper"));
        Write(workspace, "agents/Helper/topics/Greeting.mcs.yml", "from-workspace");
        Write(child, "settings.mcs.yml", "from-child");
        child.Delete(new AgentFilePath("agent.mcs.yml"));

        Assert.Equal("from-workspace", Read(child, "topics/Greeting.mcs.yml"));
        Assert.Equal("from-child", Read(workspace, "agents/Helper/settings.mcs.yml"));
        Assert.False(workspace.Exists(new AgentFilePath("agents/Helper/agent.mcs.yml")));
        Assert.Equal(["agents/Helper/settings.mcs.yml", "agents/Helper/topics/Greeting.mcs.yml"], ListPaths(workspace, "agents", "*"));
        Assert.Equal(["settings.mcs.yml", "topics/Greeting.mcs.yml"], ListPaths(child, null, "*"));
        Assert.Equal(diskBefore, ReadDisk(_workspacePath));
    }

    [Fact]
    public void Overlay_ComparesPathsAsTheFileSystemDoes()
    {
        WriteOnDisk(_workspacePath, "CaseProbe.txt", "probe");
        var ignoresCase = File.Exists(Path.Combine(_workspacePath, "caseprobe.txt"));

        using var overlay = _factory.Begin();
        var accessor = _factory.Create(_workspace);
        Write(accessor, "A.txt", "upper");

        Assert.False(File.Exists(Path.Combine(_workspacePath, "A.txt")));
        Assert.Equal(ignoresCase, accessor.Exists(new AgentFilePath("a.txt")));
        if (ignoresCase)
        {
            Assert.Equal("upper", Read(accessor, "a.txt"));
        }
        else
        {
            Assert.Throws<FileNotFoundException>(() => accessor.OpenRead(new AgentFilePath("a.txt")));
        }

        accessor.Delete(new AgentFilePath("a.txt"));

        Assert.Equal(!ignoresCase, accessor.Exists(new AgentFilePath("A.txt")));
    }

    [Fact]
    public void Overlay_InAnEmptyWorkspace_ComparesNamesByTheRuleTheFileSystemReports()
    {
        var ignoresCase = DiskIgnoresCaseUnder(_testPath);

        using var overlay = _factory.Begin();
        var accessor = _factory.Create(_workspace);
        Write(accessor, "A.txt", "upper");
        Write(accessor, "Added/B.txt", "added");

        Assert.Equal(ignoresCase, accessor.Exists(new AgentFilePath("a.txt")));
        Assert.Equal(ignoresCase, accessor.Exists(new AgentFilePath("added/b.txt")));
        Write(accessor, "a.txt", "lower");
        Assert.Equal(ignoresCase ? ["A.txt", "Added/B.txt"] : ["A.txt", "Added/B.txt", "a.txt"], ListPaths(accessor, null, "*"));
        Assert.Equal(ignoresCase ? "lower" : "upper", Read(accessor, "A.txt"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_workspacePath));
    }

    [Fact]
    public void Overlay_InAnEmptyCaseSensitiveWindowsDirectory_KeepsNamesDifferingInCaseDistinct()
    {
        var sensitivePath = Path.Combine(_workspacePath, "Sensitive");
        Directory.CreateDirectory(sensitivePath);
        if (!OperatingSystem.IsWindows() || !TryMarkCaseSensitive(sensitivePath))
        {
            return;
        }

        using var overlay = _factory.Begin();
        var accessor = _factory.Create(_workspace);
        Write(accessor, "Sensitive/A.txt", "upper");
        Write(accessor, "Sensitive/a.txt", "lower");
        Write(accessor, "Sensitive/Added/B.txt", "added");

        Assert.False(DiskPathComparer.FileSystemIgnoresCase(sensitivePath));
        Assert.Equal("upper", Read(accessor, "Sensitive/A.txt"));
        Assert.Equal("lower", Read(accessor, "Sensitive/a.txt"));
        Assert.False(accessor.Exists(new AgentFilePath("Sensitive/Added/b.txt")));
        Assert.True(accessor.Exists(new AgentFilePath("sensitive/A.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Overlay_HoldsWritesAndDeletesByTheCaseRuleOfTheDisk(bool ignoresCase)
    {
        var factory = new OverlayFileAccessorFactory(new FileAccessorFactory(), _ => ignoresCase);

        using var overlay = factory.Begin();
        var accessor = factory.Create(_workspace);
        Write(accessor, "A.txt", "upper");
        Write(accessor, "a.txt", "lower");
        Write(accessor, "Topics/Greeting.mcs.yml", "greeting");
        accessor.DeleteDirectory(new AgentFilePath("topics"));

        Assert.Equal(ignoresCase ? ["A.txt"] : ["A.txt", "Topics/Greeting.mcs.yml", "a.txt"], ListPaths(accessor, null, "*"));
        Assert.Equal(ignoresCase ? "lower" : "upper", Read(accessor, "A.txt"));
        Assert.False(Directory.Exists(Path.Combine(_workspacePath, "Topics")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Replace_ChangingOnlyTheCaseOfAFileOnDisk_KeepsItsContent(bool ignoresCase)
    {
        WriteOnDisk(_workspacePath, "A.txt", "disk");
        var factory = new OverlayFileAccessorFactory(new FileAccessorFactory(), _ => ignoresCase);

        using var overlay = factory.Begin();
        var accessor = factory.Create(_workspace);
        accessor.Replace(new AgentFilePath("A.txt"), new AgentFilePath("a.txt"));

        Assert.Equal(["a.txt"], ListPaths(accessor, null, "*"));
        Assert.Equal("disk", Read(accessor, "a.txt"));
        Assert.Equal(ignoresCase, accessor.Exists(new AgentFilePath("A.txt")));
        Assert.Equal("disk", File.ReadAllText(Path.Combine(_workspacePath, "A.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WriteThrough_ReachesAPathThatDiffersOnlyInCaseWhenTheDiskIgnoresCase(bool ignoresCase)
    {
        var factory = new OverlayFileAccessorFactory(new FileAccessorFactory(), _ => ignoresCase);

        using var overlay = factory.Begin();
        overlay.WriteThrough(_workspace.GetChildDirectoryPath("Collection"));
        Write(factory.Create(_workspace), "collection/notes.txt", "notes");

        Assert.Equal(ignoresCase, File.Exists(Path.Combine(_workspacePath, "collection", "notes.txt")));
    }

    [Fact]
    public void Overlay_ProbesTheDiskOnlyForPathsThatDifferJustInCase_OncePerDirectory()
    {
        var probedDirectories = new List<string>();
        var factory = new OverlayFileAccessorFactory(new FileAccessorFactory(), directory =>
        {
            probedDirectories.Add(directory);
            return true;
        });

        using var overlay = factory.Begin();
        var accessor = factory.Create(_workspace);
        Write(accessor, "topics/A.txt", "upper");
        Write(accessor, "topics/B.txt", "other");
        Assert.Equal("upper", Read(accessor, "topics/A.txt"));
        Assert.Equal(["topics/A.txt", "topics/B.txt"], ListPaths(accessor, "topics", "*"));

        Assert.Empty(probedDirectories);

        Assert.Equal("upper", Read(accessor, "topics/a.txt"));
        Assert.True(accessor.Exists(new AgentFilePath("topics/b.txt")));

        Assert.Equal([Path.Combine(_workspacePath, "topics")], probedDirectories);
    }

    [Fact]
    public void Overlay_WhenTheDirectoryHoldingANameHasNoKnownCaseRule_TreatsNamesDifferingInCaseAsDistinct()
    {
        var undecidedDirectory = Path.Combine(_workspacePath, "Agent");
        var factory = new OverlayFileAccessorFactory(new FileAccessorFactory(), directory => string.Equals(directory, undecidedDirectory, StringComparison.OrdinalIgnoreCase) ? null : true);

        using var overlay = factory.Begin();
        var accessor = factory.Create(_workspace);
        Write(accessor, "Agent/A.txt", "upper");
        Write(accessor, "agent/a.txt", "lower");
        overlay.WriteThrough(_workspace.GetChildDirectoryPath("Agent/Collection"));
        Write(accessor, "Agent/collection/notes.txt", "held");

        Assert.Equal("upper", Read(accessor, "agent/A.txt"));
        Assert.Equal("lower", Read(accessor, "Agent/a.txt"));
        Assert.Equal(["Agent/A.txt", "Agent/a.txt", "Agent/collection/notes.txt"], ListPaths(accessor, "Agent", "*"));
        Assert.False(overlay.IsAtOrUnder(_workspace.GetChildDirectoryPath("Agent/collection"), _workspace.GetChildDirectoryPath("Agent/Collection")));
        Assert.False(Directory.Exists(undecidedDirectory));
    }

    [Fact]
    public void Overlay_ReadsTheCaseRuleOfTheDirectoryHoldingEachNameThatDiffers()
    {
        var caseSensitiveDirectory = Path.Combine(_workspacePath, "Agent");
        var probedDirectories = new List<string>();
        var factory = new OverlayFileAccessorFactory(new FileAccessorFactory(), directory =>
        {
            probedDirectories.Add(directory);
            return !string.Equals(directory, caseSensitiveDirectory, StringComparison.Ordinal);
        });

        using var overlay = factory.Begin();
        var accessor = factory.Create(_workspace);
        Write(accessor, "Agent/A.txt", "held");

        Assert.Equal("held", Read(accessor, "agent/A.txt"));
        Assert.False(accessor.Exists(new AgentFilePath("Agent/a.txt")));
        Assert.True(overlay.IsAtOrUnder(_workspace.GetChildDirectoryPath("agent/topics"), _workspace.GetChildDirectoryPath("Agent")));
        Assert.Equal([_workspacePath, caseSensitiveDirectory], probedDirectories);
    }

    [Theory]
    [InlineData("Agent", "Agent", false, true)]
    [InlineData("Agent/topics", "Agent", false, true)]
    [InlineData("Agent", "Agent/topics", true, false)]
    [InlineData("Agent 2", "Agent", true, false)]
    [InlineData("agent/topics", "Agent", true, true)]
    [InlineData("agent/topics", "Agent", false, false)]
    public void IsAtOrUnder_PlacesADirectoryAsTheDiskDoes(string directory, string root, bool ignoresCase, bool expected)
    {
        using var overlay = new OverlayFileAccessorFactory(new FileAccessorFactory(), _ => ignoresCase).Begin();

        Assert.Equal(expected, overlay.IsAtOrUnder(_workspace.GetChildDirectoryPath(directory), _workspace.GetChildDirectoryPath(root)));
    }

    [Theory]
    [InlineData(new[] { "Agent" }, true, true)]
    [InlineData(new[] { "Agent" }, false, false)]
    [InlineData(new[] { "123", "Agent" }, true, true)]
    [InlineData(new[] { "Agent", "aGENT" }, true, false)]
    [InlineData(new[] { "123", "ÄÖ", "_" }, true, null)]
    public void IgnoresCaseAmong_ReadsTheRuleFromTheFirstNameWithAsciiLetters(string[] entryNames, bool swappedNameExists, bool? expected)
    {
        Assert.Equal(expected, DiskPathComparer.IgnoresCaseAmong(new HashSet<string>(entryNames, StringComparer.Ordinal), _ => swappedNameExists));
    }

    [Fact]
    public void DirectoryIgnoresCase_ReadsTheRuleFromTheDisk()
    {
        var ignoresCase = DiskIgnoresCaseUnder(_testPath);
        WriteOnDisk(_testPath, "digits/123", "digits");
        Directory.CreateDirectory(Path.Combine(_testPath, "empty"));

        Assert.Equal(ignoresCase, DiskPathComparer.DirectoryIgnoresCase(Path.Combine(_testPath, "probe")));
        Assert.Equal(ignoresCase, DiskPathComparer.DirectoryIgnoresCase(Path.Combine(_testPath, "digits")) == true);
        Assert.Equal(ignoresCase, DiskPathComparer.DirectoryIgnoresCase(Path.Combine(_testPath, "empty")) == true);
        Assert.Equal(ignoresCase, DiskPathComparer.DirectoryIgnoresCase(Path.Combine(_testPath, "missing", "deeper")) == true);
        Assert.Null(DiskPathComparer.FileSystemIgnoresCase(Path.Combine(_testPath, "missing")));
    }

    [Fact]
    public void DirectoryIgnoresCase_AsksTheFileSystemOnlyWhenTheEntriesCannotShowTheRule()
    {
        var ignoresCase = DiskIgnoresCaseUnder(_testPath);
        WriteOnDisk(_testPath, "digits/123", "digits");
        Directory.CreateDirectory(Path.Combine(_testPath, "empty"));
        var askedDirectories = new List<string>();
        Func<string, bool?> fileSystemIgnoresCase = directory =>
        {
            askedDirectories.Add(directory);
            return !ignoresCase;
        };

        Assert.Equal(ignoresCase, DiskPathComparer.DirectoryIgnoresCase(Path.Combine(_testPath, "probe"), fileSystemIgnoresCase));
        Assert.Equal(!ignoresCase, DiskPathComparer.DirectoryIgnoresCase(Path.Combine(_testPath, "digits"), fileSystemIgnoresCase));
        Assert.Equal(!ignoresCase, DiskPathComparer.DirectoryIgnoresCase(Path.Combine(_testPath, "empty"), fileSystemIgnoresCase));
        Assert.Equal([Path.Combine(_testPath, "digits"), Path.Combine(_testPath, "empty")], askedDirectories);
    }

    [Fact]
    public void DirectoryIgnoresCase_ForADirectoryMissingOnDisk_TakesTheRuleOfTheNearestDirectoryOnDisk()
    {
        var ignoringPath = Path.Combine(_testPath, "ignoring");
        var respectingPath = Path.Combine(ignoringPath, "123");
        var undecidedPath = Path.Combine(_testPath, "undecided");
        Directory.CreateDirectory(respectingPath);
        Directory.CreateDirectory(undecidedPath);
        Func<string, bool?> fileSystemIgnoresCase = directory => directory == ignoringPath ? true : directory == respectingPath ? false : null;

        Assert.True(DiskPathComparer.DirectoryIgnoresCase(Path.Combine(ignoringPath, "added", "deeper"), fileSystemIgnoresCase));
        Assert.False(DiskPathComparer.DirectoryIgnoresCase(respectingPath, fileSystemIgnoresCase));
        Assert.False(DiskPathComparer.DirectoryIgnoresCase(Path.Combine(respectingPath, "added"), fileSystemIgnoresCase));
        Assert.Null(DiskPathComparer.DirectoryIgnoresCase(Path.Combine(undecidedPath, "added"), fileSystemIgnoresCase));
    }

    [Fact]
    public void WriteThrough_LetsOnlyThatDirectoryReachTheDisk()
    {
        WriteOnDisk(_workspacePath, "collection/.mcs/conn.json", "old");
        WriteOnDisk(_workspacePath, "collection/old.txt", "old");
        var collectionRoot = _workspace.GetChildDirectoryPath("collection");

        using var overlay = _factory.Begin();
        overlay.WriteThrough(collectionRoot);
        var collection = _factory.Create(collectionRoot);
        var workspace = _factory.Create(_workspace);
        Write(collection, ".mcs/conn.json", "new");
        Write(workspace, "collection/topics/Added.mcs.yml", "added");
        workspace.Delete(new AgentFilePath("collection/old.txt"));
        collection.CreateHiddenDirectory(new AgentFilePath("cache"));
        Write(workspace, "settings.mcs.yml", "held");
        Write(workspace, "collection-other/notes.txt", "held");
        workspace.CreateHiddenDirectory(new AgentFilePath(".mcs"));

        Assert.Equal("new", File.ReadAllText(Path.Combine(_workspacePath, "collection", ".mcs", "conn.json")));
        Assert.Equal("added", File.ReadAllText(Path.Combine(_workspacePath, "collection", "topics", "Added.mcs.yml")));
        Assert.False(File.Exists(Path.Combine(_workspacePath, "collection", "old.txt")));
        Assert.True(Directory.Exists(Path.Combine(_workspacePath, "collection", "cache")));
        Assert.False(File.Exists(Path.Combine(_workspacePath, "settings.mcs.yml")));
        Assert.False(Directory.Exists(Path.Combine(_workspacePath, "collection-other")));
        Assert.False(Directory.Exists(Path.Combine(_workspacePath, ".mcs")));
        Assert.Equal("held", Read(workspace, "settings.mcs.yml"));
        Assert.Equal("added", Read(collection, "topics/Added.mcs.yml"));
        Assert.Equal(["collection/.mcs/conn.json", "collection/topics/Added.mcs.yml"], ListPaths(workspace, "collection", "*"));
    }

    [Fact]
    public void WriteThrough_RoutesEachPathOfAReplaceOrDeleteDirectory()
    {
        WriteOnDisk(_workspacePath, "nested/collection/.mcs/cache.json", "old-cache");
        WriteOnDisk(_workspacePath, "nested/collection/staged.txt", "staged-on-disk");
        WriteOnDisk(_workspacePath, "nested/collection/rename.tmp", "renamed-on-disk");
        WriteOnDisk(_workspacePath, "nested/other.txt", "other");

        using var overlay = _factory.Begin();
        overlay.WriteThrough(_workspace.GetChildDirectoryPath("nested/collection"));
        var workspace = _factory.Create(_workspace);
        Write(workspace, "held.tmp", "from-memory");
        workspace.Replace(new AgentFilePath("held.tmp"), new AgentFilePath("nested/collection/.mcs/cache.json"));
        workspace.Replace(new AgentFilePath("nested/collection/staged.txt"), new AgentFilePath("moved.txt"));
        workspace.Replace(new AgentFilePath("nested/collection/rename.tmp"), new AgentFilePath("nested/collection/renamed.txt"));

        Assert.Equal("from-memory", File.ReadAllText(Path.Combine(_workspacePath, "nested", "collection", ".mcs", "cache.json")));
        Assert.False(workspace.Exists(new AgentFilePath("held.tmp")));
        Assert.False(File.Exists(Path.Combine(_workspacePath, "nested", "collection", "staged.txt")));
        Assert.False(File.Exists(Path.Combine(_workspacePath, "moved.txt")));
        Assert.Equal("staged-on-disk", Read(workspace, "moved.txt"));
        Assert.Equal("renamed-on-disk", File.ReadAllText(Path.Combine(_workspacePath, "nested", "collection", "renamed.txt")));
        Assert.Equal(["nested/collection/.mcs/cache.json", "nested/collection/renamed.txt"], ListPaths(workspace, "nested/collection", "*"));

        workspace.DeleteDirectory(new AgentFilePath("nested"));

        Assert.False(Directory.Exists(Path.Combine(_workspacePath, "nested", "collection")));
        Assert.True(File.Exists(Path.Combine(_workspacePath, "nested", "other.txt")));
        Assert.False(workspace.Exists(new AgentFilePath("nested/other.txt")));

        Write(workspace, "nested/collection/again.txt", "again");

        Assert.Equal("again", File.ReadAllText(Path.Combine(_workspacePath, "nested", "collection", "again.txt")));
        Assert.Equal(["nested/collection/again.txt"], ListPaths(workspace, "nested", "*"));
    }

    [Fact]
    public void WriteThrough_DiscardsAWriteStillOpenWhenItBegins()
    {
        WriteOnDisk(_workspacePath, "collection/notes.txt", "on-disk");
        var collectionRoot = _workspace.GetChildDirectoryPath("collection");

        using var overlay = _factory.Begin();
        var workspace = _factory.Create(_workspace);
        using (var pendingChange = workspace.OpenWrite(new AgentFilePath("collection/notes.txt")))
        using (var pendingAddition = workspace.OpenWrite(new AgentFilePath("collection/added.txt")))
        {
            pendingChange.Write(Encoding.UTF8.GetBytes("held"));
            pendingAddition.Write(Encoding.UTF8.GetBytes("held"));
            overlay.WriteThrough(collectionRoot);
        }

        Assert.Equal("on-disk", Read(workspace, "collection/notes.txt"));
        Assert.Equal("on-disk", Read(_factory.Create(collectionRoot), "notes.txt"));
        Assert.False(workspace.Exists(new AgentFilePath("collection/added.txt")));
        Assert.Equal(["collection/notes.txt"], ListPaths(workspace, "collection", "*"));
        Assert.Equal("on-disk", File.ReadAllText(Path.Combine(_workspacePath, "collection", "notes.txt")));
        Assert.False(File.Exists(Path.Combine(_workspacePath, "collection", "added.txt")));
    }

    [Fact]
    public void WriteThrough_RefusesHeldDeletesAndMovesDecidedBeforeItBegan()
    {
        WriteOnDisk(_workspacePath, "collection/notes.txt", "on-disk");
        var collectionKey = WorkspaceOverlay.DirectoryKeyOf(Path.Combine(_workspacePath, "collection"));

        using var overlay = _factory.Begin();
        var workspace = _factory.Create(_workspace);
        Write(workspace, "held.txt", "held");
        overlay.WriteThrough(_workspace.GetChildDirectoryPath("collection"));

        Assert.False(overlay.TryHoldDelete(collectionKey + "notes.txt"));
        Assert.False(overlay.TryHoldDeleteDirectory(collectionKey, out _));
        Assert.False(overlay.TryMove(Path.GetFullPath(Path.Combine(_workspacePath, "held.txt")), collectionKey + "moved.txt"));
        Assert.Equal("on-disk", Read(workspace, "collection/notes.txt"));
        Assert.Equal(["collection/notes.txt"], ListPaths(workspace, "collection", "*"));
        Assert.Equal("held", Read(workspace, "held.txt"));
    }

    [Fact]
    public void WriteThrough_AfterDispose_Throws()
    {
        var overlay = _factory.Begin();
        overlay.Dispose();

        Assert.Throws<ObjectDisposedException>(() => overlay.WriteThrough(_workspace));
    }

    [Fact]
    public void Dispose_DropsEverythingItHeld()
    {
        WriteOnDisk(_workspacePath, "settings.mcs.yml", "disk");
        WriteOnDisk(_workspacePath, "topics/Greeting.mcs.yml", "disk");
        var diskBefore = ReadDisk(_workspacePath);

        var overlay = _factory.Begin();
        var accessor = _factory.Create(_workspace);
        Write(accessor, "settings.mcs.yml", "held");
        Write(accessor, "topics/Added.mcs.yml", "held");
        accessor.Delete(new AgentFilePath("topics/Greeting.mcs.yml"));
        overlay.Dispose();
        overlay.Dispose();

        var after = _factory.Create(_workspace);
        Assert.Equal("disk", Read(after, "settings.mcs.yml"));
        Assert.True(after.Exists(new AgentFilePath("topics/Greeting.mcs.yml")));
        Assert.False(after.Exists(new AgentFilePath("topics/Added.mcs.yml")));
        Assert.Equal(diskBefore, ReadDisk(_workspacePath));

        Write(after, "settings.mcs.yml", "physical");

        Assert.Equal("physical", File.ReadAllText(Path.Combine(_workspacePath, "settings.mcs.yml")));
    }

    [Fact]
    public void Dispose_RefusesTheAccessorsItHandedOut()
    {
        var overlay = _factory.Begin();
        var accessor = _factory.Create(_workspace);
        var pending = accessor.OpenWrite(new AgentFilePath("late.txt"));
        pending.Write(Encoding.UTF8.GetBytes("late"));

        overlay.Dispose();
        pending.Dispose();

        Assert.Throws<ObjectDisposedException>(() => accessor.Exists(new AgentFilePath("late.txt")));
        Assert.Throws<ObjectDisposedException>(() => accessor.OpenRead(new AgentFilePath("late.txt")));
        Assert.Throws<ObjectDisposedException>(() => accessor.OpenWrite(new AgentFilePath("late.txt")));
        Assert.Throws<ObjectDisposedException>(() => accessor.Delete(new AgentFilePath("late.txt")));
        Assert.Throws<ObjectDisposedException>(() => accessor.ListFiles().ToList());
        Assert.False(File.Exists(Path.Combine(_workspacePath, "late.txt")));
        using var next = _factory.Begin();
        Assert.False(_factory.Create(_workspace).Exists(new AgentFilePath("late.txt")));
    }

    [Fact]
    public async Task Dispose_FromAnotherFlow_EndsTheOverlayInItsFlow()
    {
        var overlay = _factory.Begin();
        Write(_factory.Create(_workspace), "before.txt", "held");
        Task disposal;
        using (ExecutionContext.SuppressFlow())
        {
            disposal = Task.Run(overlay.Dispose);
        }

        await disposal;
        Write(_factory.Create(_workspace), "after.txt", "disk");

        Assert.False(File.Exists(Path.Combine(_workspacePath, "before.txt")));
        Assert.Equal("disk", File.ReadAllText(Path.Combine(_workspacePath, "after.txt")));
        using var next = _factory.Begin();
    }

    [Fact]
    public void Begin_WhenTheFlowHasAnOverlay_Throws()
    {
        using var overlay = _factory.Begin();

        Assert.Throws<InvalidOperationException>(() => _factory.Begin());
    }

    [Fact]
    public void Begin_AfterTheOverlayIsDisposed_StartsAnEmptyOne()
    {
        var first = _factory.Begin();
        Write(_factory.Create(_workspace), "first.txt", "first");
        first.Dispose();

        using var second = _factory.Begin();
        var accessor = _factory.Create(_workspace);
        Write(accessor, "second.txt", "second");

        Assert.False(accessor.Exists(new AgentFilePath("first.txt")));
        Assert.Equal("second", Read(accessor, "second.txt"));
        Assert.False(File.Exists(Path.Combine(_workspacePath, "second.txt")));
    }

    [Fact]
    public void Begin_OnAnotherFactory_StartsAnIndependentOverlay()
    {
        var otherFactory = new OverlayFileAccessorFactory();

        using var overlay = _factory.Begin();
        using var otherOverlay = otherFactory.Begin();
        Write(otherFactory.Create(_workspace), "other.txt", "other");

        Assert.False(_factory.Create(_workspace).Exists(new AgentFilePath("other.txt")));
        Assert.Equal("other", Read(otherFactory.Create(_workspace), "other.txt"));
        Assert.False(File.Exists(Path.Combine(_workspacePath, "other.txt")));
    }

    [Fact]
    public async Task Overlay_FollowsItsFlowOnly()
    {
        using var overlay = _factory.Begin();
        await Task.Run(() => Write(_factory.Create(_workspace), "from-task.txt", "task"));
        Task independent;
        using (ExecutionContext.SuppressFlow())
        {
            independent = Task.Run(() => Write(_factory.Create(_workspace), "independent.txt", "independent"));
        }

        await independent;

        Assert.False(File.Exists(Path.Combine(_workspacePath, "from-task.txt")));
        Assert.Equal("task", Read(_factory.Create(_workspace), "from-task.txt"));
        Assert.Equal("independent", File.ReadAllText(Path.Combine(_workspacePath, "independent.txt")));
    }

    [Fact]
    public async Task Overlay_BegunInsideAnAsyncMethod_DoesNotReachItsCaller()
    {
        using var overlay = await BeginAndWriteAfterYieldingAsync(_factory, _workspace);

        Write(_factory.Create(_workspace), "caller.txt", "caller");

        Assert.False(File.Exists(Path.Combine(_workspacePath, "callee.txt")));
        Assert.Equal("caller", File.ReadAllText(Path.Combine(_workspacePath, "caller.txt")));
    }

    [Fact]
    public async Task Overlay_HoldsWritesFromParallelTasks()
    {
        var indexes = Enumerable.Range(0, 32).ToList();

        using var overlay = _factory.Begin();
        await Task.WhenAll(indexes.Select(index => Task.Run(() => Write(_factory.Create(_workspace), $"parallel/File{index}.txt", index.ToString(CultureInfo.InvariantCulture)))));

        var accessor = _factory.Create(_workspace);
        Assert.Equal(indexes.Count, accessor.ListFiles("parallel").Count());
        Assert.All(indexes, index => Assert.Equal(index.ToString(CultureInfo.InvariantCulture), Read(accessor, $"parallel/File{index}.txt")));
        Assert.False(Directory.Exists(Path.Combine(_workspacePath, "parallel")));
    }

    [Fact]
    public void Release_PassesTheRootToTheInnerFactory()
    {
        var inner = new Mock<IFileAccessorFactory>();

        new OverlayFileAccessorFactory(inner.Object).Release(_workspace);

        inner.Verify(factory => factory.Release(_workspace), Times.Once);
    }

    [Fact]
    public void AddSyncServices_Overlay_RegistersOneFactory()
    {
        using var overlayProvider = BuildProvider(SyncStorageMode.Overlay);
        using var physicalProvider = BuildProvider(SyncStorageMode.Physical);
        using var inMemoryProvider = BuildProvider(SyncStorageMode.InMemory);

        Assert.Same(overlayProvider.GetRequiredService<OverlayFileAccessorFactory>(), overlayProvider.GetRequiredService<IFileAccessorFactory>());
        Assert.False(overlayProvider.GetRequiredService<IFileAccessorFactory>().IsMemoryBacked);
        Assert.IsType<FileAccessorFactory>(physicalProvider.GetRequiredService<IFileAccessorFactory>());
        Assert.IsType<ProductionInMemoryFileAccessorFactory>(inMemoryProvider.GetRequiredService<IFileAccessorFactory>());
        Assert.Null(physicalProvider.GetService<OverlayFileAccessorFactory>());
        Assert.Null(inMemoryProvider.GetService<OverlayFileAccessorFactory>());
    }

    private static async Task<WorkspaceOverlay> BeginAndWriteAfterYieldingAsync(OverlayFileAccessorFactory factory, DirectoryPath workspace)
    {
        await Task.Yield();
        var overlay = factory.Begin();
        Write(factory.Create(workspace), "callee.txt", "callee");
        return overlay;
    }

    private static ServiceProvider BuildProvider(SyncStorageMode storageMode)
    {
        var services = new ServiceCollection();
        services.AddSyncServices(storageMode: storageMode);
        return services.BuildServiceProvider();
    }

    private static void ChangeFiles(IFileAccessor accessor)
    {
        Write(accessor, "topics/Added.mcs.yml", "added");
        Write(accessor, "topics/Greeting.mcs.yml", "changed");
        Write(accessor, "added/New.mcs.yml", "new");
        Write(accessor, "added/deeper/notes.txt", "notes");
        Write(accessor, "agents/Added/agent.mcs.yml", "child");
        Write(accessor, ".mcs/changetoken.txt", "token-2");
        Write(accessor, ".mcs/connections.json", "{}");
        Write(accessor, "extensionless", "none");
        Write(accessor, "transient.txt", "transient");
        accessor.Delete(new AgentFilePath("transient.txt"));
        accessor.Delete(new AgentFilePath("topics/Goodbye.mcs.yml"));
        accessor.Delete(new AgentFilePath("never-existed.txt"));
        Write(accessor, "settings.mcs.yml.tmp", "replaced");
        accessor.Replace(new AgentFilePath("settings.mcs.yml.tmp"), new AgentFilePath("settings.mcs.yml"));
        accessor.Replace(new AgentFilePath("topics/notes.txt"), new AgentFilePath("topics/sub/renamed.txt"));
        accessor.DeleteDirectory(new AgentFilePath("knowledge"));
        Write(accessor, "knowledge/files/Recreated.txt", "recreated");
    }

    private static void SeedDisk(string rootPath)
    {
        foreach (var path in SeededFiles)
        {
            WriteOnDisk(rootPath, path, path);
        }
    }

    private static List<string> ListPaths(IFileAccessor accessor, string? folder, string filePattern)
    {
        return accessor.ListFiles(folder, filePattern).Select(path => path.ToString()).OrderBy(path => path, StringComparer.Ordinal).ToList();
    }

    private static DirectoryPath ToDirectoryPath(string path) => new DirectoryPath(path.Replace('\\', '/') + "/");

    private static void Write(IFileAccessor accessor, string path, string content)
    {
        using var stream = accessor.OpenWrite(new AgentFilePath(path));
        stream.Write(Encoding.UTF8.GetBytes(content));
    }

    private static string Read(IFileAccessor accessor, string path)
    {
        using var reader = new StreamReader(accessor.OpenRead(new AgentFilePath(path)));
        return reader.ReadToEnd();
    }

    private static void WriteOnDisk(string rootPath, string relativePath, string content)
    {
        var fullPath = Path.Combine(rootPath, relativePath);
        new FileInfo(fullPath).Directory?.Create();
        File.WriteAllText(fullPath, content);
    }

    private static bool DiskIgnoresCaseUnder(string rootPath)
    {
        WriteOnDisk(rootPath, "probe/CaseProbe.txt", "probe");
        return File.Exists(Path.Combine(rootPath, "probe", "caseprobe.txt"));
    }

    private static bool TryMarkCaseSensitive(string directoryPath)
    {
        using var fileSystemUtility = Process.Start(new ProcessStartInfo("fsutil", ["file", "setCaseSensitiveInfo", directoryPath, "enable"]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true });
        fileSystemUtility?.WaitForExit();
        return fileSystemUtility?.ExitCode == 0;
    }

    private static SortedDictionary<string, string> ReadDisk(string rootPath)
    {
        var disk = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var directory in Directory.EnumerateDirectories(rootPath, "*", SearchOption.AllDirectories))
        {
            disk[Path.GetRelativePath(rootPath, directory).Replace('\\', '/') + "/"] = string.Empty;
        }

        foreach (var file in Directory.EnumerateFiles(rootPath, "*", SearchOption.AllDirectories))
        {
            disk[Path.GetRelativePath(rootPath, file).Replace('\\', '/')] = File.ReadAllText(file);
        }

        return disk;
    }

    private sealed class FailingReadAccessor : IFileAccessor
    {
        private readonly IFileAccessor _inner;
        private readonly string _failingPath;

        public FailingReadAccessor(IFileAccessor inner, string failingPath)
        {
            _inner = inner;
            _failingPath = failingPath;
        }

        public bool Exists(AgentFilePath path) => _inner.Exists(path);

        public void CreateHiddenDirectory(AgentFilePath path) => _inner.CreateHiddenDirectory(path);

        public Stream OpenWrite(AgentFilePath path) => _inner.OpenWrite(path);

        public Stream OpenRead(AgentFilePath path) => path.ToString() == _failingPath ? new FailsAfterFirstReadStream(_inner.OpenRead(path)) : _inner.OpenRead(path);

        public void Delete(AgentFilePath path) => _inner.Delete(path);

        public void DeleteDirectory(AgentFilePath path) => _inner.DeleteDirectory(path);

        public void Replace(AgentFilePath sourcePath, AgentFilePath targetPath) => _inner.Replace(sourcePath, targetPath);

        public IEnumerable<AgentFilePath> ListFiles(string? relativeFolder = null, string filePattern = "*.*") => _inner.ListFiles(relativeFolder, filePattern);
    }

    private sealed class FailsAfterFirstReadStream : Stream
    {
        private readonly Stream _inner;
        private bool _read;

        public FailsAfterFirstReadStream(Stream inner) => _inner = inner;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_read)
            {
                throw new IOException("The disk stopped answering mid-copy.");
            }

            _read = true;
            return _inner.Read(buffer, offset, Math.Min(count, 3));
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
