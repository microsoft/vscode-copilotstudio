// Copyright (C) Microsoft Corporation. All rights reserved.

using Microsoft.Agents.ObjectModel;

namespace Microsoft.CopilotStudio.McsCore;

internal sealed class ReadOnlyComponentRecord
{
    internal const string UnreadableMessage = "Couldn't read .mcs/.readonly-components.json, so files missing from this agent aren't deleted in Copilot Studio. Pull the latest changes to restore them.";

    internal static readonly AgentFilePath RecordPath = new(".mcs/.readonly-components.json");

    private readonly IReadOnlyDictionary<string, string>? _schemaNamesByComponentId;

    private ReadOnlyComponentRecord(IReadOnlyDictionary<string, string>? schemaNamesByComponentId) => _schemaNamesByComponentId = schemaNamesByComponentId;

    internal bool IsUnreadable => _schemaNamesByComponentId is null;

    internal bool Protects(BotComponentBase component) => _schemaNamesByComponentId is null || (component.Id.HasValue && _schemaNamesByComponentId.ContainsKey(component.Id.Value.ToString()));

    internal static ReadOnlyComponentRecord Read(IFileAccessor fileAccessor) => new(SyncStateMap.TryRead(fileAccessor, RecordPath, out var schemaNamesByComponentId) ? schemaNamesByComponentId : null);

    internal static void Write(IFileAccessor fileAccessor, DefinitionBase cloudCache)
    {
        var readOnlyComponents = cloudCache.Components.Where(component => !CacheOnlyComponents.HasFileProjection(component) && component.Id.HasValue).GroupBy(component => component.Id.Value.ToString(), StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First().SchemaNameString ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        if (readOnlyComponents.Count > 0)
        {
            SyncStateMap.WriteAtomically(fileAccessor, RecordPath, readOnlyComponents);
        }
        else if (fileAccessor.Exists(RecordPath))
        {
            fileAccessor.Delete(RecordPath);
        }
    }
}
