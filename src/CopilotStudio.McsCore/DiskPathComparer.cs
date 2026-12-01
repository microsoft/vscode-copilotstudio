// Copyright (C) Microsoft Corporation. All rights reserved.

#if !NETSTANDARD2_0
namespace Microsoft.CopilotStudio.McsCore;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

internal sealed class DiskPathComparer : IEqualityComparer<string>
{
    private readonly Func<string, bool?> directoryIgnoresCase;

    private readonly ConcurrentDictionary<string, bool?> caseRulesByDirectory = new ConcurrentDictionary<string, bool?>(StringComparer.Ordinal);

    internal DiskPathComparer(Func<string, bool?> directoryIgnoresCase)
    {
        this.directoryIgnoresCase = directoryIgnoresCase;
    }

    public bool Equals(string? key, string? otherKey) => key is null || otherKey is null ? ReferenceEquals(key, otherKey) : string.Equals(key, otherKey, StringComparison.Ordinal) || (string.Equals(key, otherKey, StringComparison.OrdinalIgnoreCase) && this.DiskIgnoresCaseDifferences(key, otherKey, key.Length));

    public int GetHashCode(string key) => StringComparer.OrdinalIgnoreCase.GetHashCode(key);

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
