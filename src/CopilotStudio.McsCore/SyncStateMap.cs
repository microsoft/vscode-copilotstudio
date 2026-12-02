// Copyright (C) Microsoft Corporation. All rights reserved.

using System.Text.Json;

namespace Microsoft.CopilotStudio.McsCore;

internal static class SyncStateMap
{
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    internal static Dictionary<string, string> Read(IFileAccessor fileAccessor, AgentFilePath path) => TryRead(fileAccessor, path, out var state) ? state : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    internal static bool TryRead(IFileAccessor fileAccessor, AgentFilePath path, out Dictionary<string, string> state)
    {
        state = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!fileAccessor.Exists(path))
            {
                return true;
            }

            using var stream = fileAccessor.OpenRead(path);
            if (JsonSerializer.Deserialize<Dictionary<string, string>>(stream) is not { } parsed)
            {
                return false;
            }

            state = new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static void Write(IFileAccessor fileAccessor, AgentFilePath path, IReadOnlyDictionary<string, string> state)
    {
        try
        {
            using var stream = fileAccessor.OpenWrite(path);
            JsonSerializer.Serialize(stream, state, IndentedJsonOptions);
        }
        catch (Exception)
        {
        }
    }

    internal static void WriteAtomically(IFileAccessor fileAccessor, AgentFilePath path, IReadOnlyDictionary<string, string> state)
    {
        var pendingPath = new AgentFilePath($"{path}.tmp");
        using (var stream = fileAccessor.OpenWrite(pendingPath))
        {
            JsonSerializer.Serialize(stream, state, IndentedJsonOptions);
        }

        fileAccessor.Replace(pendingPath, path);
    }
}
