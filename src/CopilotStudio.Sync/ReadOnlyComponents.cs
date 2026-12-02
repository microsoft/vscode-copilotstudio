// Copyright (C) Microsoft Corporation. All rights reserved.

using Microsoft.Agents.ObjectModel;
using Microsoft.CopilotStudio.McsCore;

namespace Microsoft.CopilotStudio.Sync;

internal static class ReadOnlyComponents
{
    internal const string SummaryPrefix = "Read-only components:";

    internal const string TypeNumbersMessage = "Couldn't read the environment's component type names, so read-only components show their type numbers.";

    private const long LastLegacyComponentType = 8;
    private const long LastKnownComponentType = 20;

    internal static IEnumerable<BotComponentBase> GetListed(DefinitionBase cloudCache) => cloudCache.Components.Where(CacheOnlyComponents.IsListedReadOnly);

    internal static bool NeedsComponentTypeLabels(IEnumerable<BotComponentBase> components) => components.Any(component => component is LegacyOrUnknownComponent);

    internal static string? DescribeSummary(DefinitionBase cloudCache) => GetListed(cloudCache).Count() switch
    {
        0 => null,
        1 => $"{SummaryPrefix} 1 can't be edited in this tool; edit it in Copilot Studio.",
        var count => $"{SummaryPrefix} {count} can't be edited in this tool; edit them in Copilot Studio.",
    };

    internal static ReadOnlyComponentInfo Describe(BotComponentBase component, IReadOnlyDictionary<long, string> componentTypeLabels) => new()
    {
        Id = component.Id.HasValue ? component.Id.Value.ToString() : string.Empty,
        SchemaName = component.SchemaNameString ?? string.Empty,
        DisplayName = component.DisplayName is { Length: > 0 } displayName ? displayName : component.SchemaNameString ?? string.Empty,
        Cause = component switch
        {
            LegacyOrUnknownComponent { ComponentTypeInt: >= 0 and <= LastLegacyComponentType } => ReadOnlyComponentCause.Legacy,
            LegacyOrUnknownComponent { ComponentTypeInt: > LastLegacyComponentType and <= LastKnownComponentType } => ReadOnlyComponentCause.Unreadable,
            _ => ReadOnlyComponentCause.Newer,
        },
        Label = component is LegacyOrUnknownComponent legacy ? GetComponentTypeLabel(legacy.ComponentTypeInt, componentTypeLabels) : GetKind(component.RootElement),
    };

    internal static string SerializeContent(BotComponentBase component)
    {
        if (component.RootElement is null)
        {
            return CodeSerializer.Serialize(component);
        }

        using var writer = new StringWriter();
        CodeSerializer.SerializeAsMcsYml(writer, component);
        return writer.ToString();
    }

    private static string GetComponentTypeLabel(long componentType, IReadOnlyDictionary<long, string> componentTypeLabels) => componentTypeLabels.TryGetValue(componentType, out var label) ? label : $"Component type {componentType}";

    private static string GetKind(BotElement? rootElement) => rootElement is IUnknown { RawData: RecordDataValue record } && record.Properties.TryGetValue("kind", out var kind) && kind is StringDataValue { Value: { Length: > 0 } kindName } ? kindName : "Unknown kind";
}
