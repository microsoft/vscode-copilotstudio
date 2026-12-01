// Copyright (C) Microsoft Corporation. All rights reserved.

#if !NETSTANDARD2_0
namespace Microsoft.CopilotStudio.McsCore;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal sealed class DiskPathComparer : IEqualityComparer<string>
{
    private const uint FileReadAttributes = 0x80;

    private const uint FileFlagBackupSemantics = 0x02000000;

    private const int FileCaseSensitiveInformationClass = 23;

    private const uint CaseSensitiveDirectoryFlag = 0x1;

    private const int PathConfigurationCaseSensitive = 11;

    private readonly Func<string, bool?> directoryIgnoresCase;

    private readonly ConcurrentDictionary<string, bool?> caseRulesByDirectory = new ConcurrentDictionary<string, bool?>(StringComparer.Ordinal);

    internal DiskPathComparer(Func<string, bool?> directoryIgnoresCase)
    {
        this.directoryIgnoresCase = directoryIgnoresCase;
    }

    public bool Equals(string? key, string? otherKey) => key is null || otherKey is null ? ReferenceEquals(key, otherKey) : string.Equals(key, otherKey, StringComparison.Ordinal) || (string.Equals(key, otherKey, StringComparison.OrdinalIgnoreCase) && this.DiskIgnoresCaseDifferences(key, otherKey, key.Length));

    public int GetHashCode(string key) => StringComparer.OrdinalIgnoreCase.GetHashCode(key);

    internal static bool? DirectoryIgnoresCase(string directory) => DirectoryIgnoresCase(directory, FileSystemIgnoresCase);

    internal static bool? DirectoryIgnoresCase(string directory, Func<string, bool?> fileSystemIgnoresCase)
    {
        try
        {
            return IgnoresCaseAmong(new HashSet<string>(new DirectoryInfo(directory).EnumerateFileSystemInfos().Select(entry => entry.Name), StringComparer.Ordinal), name => File.Exists(Path.Combine(directory, name)) || Directory.Exists(Path.Combine(directory, name))) ?? fileSystemIgnoresCase(directory);
        }
        catch (DirectoryNotFoundException)
        {
            return Path.GetDirectoryName(directory) is { } parentDirectory ? DirectoryIgnoresCase(parentDirectory, fileSystemIgnoresCase) : null;
        }
        catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static bool? FileSystemIgnoresCase(string directory) => OperatingSystem.IsWindows() ? WindowsDirectoryIgnoresCase(directory) : OperatingSystem.IsMacOS() ? MacVolumeIgnoresCase(directory) : null;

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

    internal bool IsAtOrUnder(string key, string directoryKey) => key.StartsWith(directoryKey, StringComparison.Ordinal) || (key.StartsWith(directoryKey, StringComparison.OrdinalIgnoreCase) && this.DiskIgnoresCaseDifferences(key, directoryKey, directoryKey.Length));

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

    private static bool? WindowsDirectoryIgnoresCase(string directory)
    {
        using var directoryHandle = CreateFile(directory, FileReadAttributes, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, FileFlagBackupSemantics, IntPtr.Zero);
        return !directoryHandle.IsInvalid && GetFileInformationByHandleEx(directoryHandle, FileCaseSensitiveInformationClass, out var caseSensitiveFlags, sizeof(uint)) ? (caseSensitiveFlags & CaseSensitiveDirectoryFlag) == 0 : null;
    }

    private static bool? MacVolumeIgnoresCase(string directory) => PathConfiguration(directory, PathConfigurationCaseSensitive) switch { 0 => true, 1 => false, _ => null };

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, FileShare shareMode, IntPtr securityAttributes, FileMode creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int fileInformationClass, out uint fileInformation, uint bufferSize);

    [DllImport("libc", EntryPoint = "pathconf")]
    private static extern nint PathConfiguration([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int name);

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

    private bool IgnoresCase(string path) => this.caseRulesByDirectory.GetOrAdd(Path.GetDirectoryName(path) ?? path, this.directoryIgnoresCase) == true;
}
#endif
