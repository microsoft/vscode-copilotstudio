// Copyright (C) Microsoft Corporation. All rights reserved.

using Microsoft.Agents.ObjectModel;
using Microsoft.Agents.ObjectModel.FileProjection;

namespace Microsoft.CopilotStudio.McsCore;

internal static class CacheOnlyComponents
{
    internal const string NewerToolMessage = "This agent was last synced by a newer version of the Copilot Studio extension, PAC or msagent. Update this tool and try again.";

    internal static bool HasFileProjection(BotComponentBase component) => IsReadableRow(component) && component.RootElement is not IUnknownBotElement;

    internal static bool IsCacheOnly(BotComponentBase component) => !HasFileProjection(component) || IsShared(component) || IsManagedAndNotCustomizable(component);

    internal static bool IsListedReadOnly(BotComponentBase component) => !HasFileProjection(component) && !IsShared(component) && !IsManagedAndNotCustomizable(component);

    internal static bool HasUnknownComponentKinds(DefinitionBase? definition) => definition?.Components.Any(component => component is UnknownBotComponentBase) == true;

    internal static DefinitionBase WithoutUnknownComponentKinds(DefinitionBase definition) => HasUnknownComponentKinds(definition) ? definition.WithComponents(definition.Components.Where(component => component is not UnknownBotComponentBase)) : definition;

    internal static bool HasUnreadableCloudCopy(string? schemaName, DefinitionBase cloudCache) => schemaName is { Length: > 0 } && cloudCache.TryGetComponentBySchemaName(schemaName, out var cloudComponent) && (!HasFileProjection(cloudComponent) || HasUnreadableParent(cloudComponent, cloudCache));

    internal static bool HasUnreadableCloudCopy(BotComponentBase localComponent, DefinitionBase cloudCache) => HasUnreadableCloudCopy(localComponent.SchemaNameString, cloudCache) || (localComponent.Id.HasValue && cloudCache.TryGetBotComponentById(localComponent.Id, out var cloudComponent) && !HasFileProjection(cloudComponent));

    internal static bool HasUnreadableCloudCopy(BotElement fileModel, AgentFilePath relativePath, DefinitionBase cloudCache, IComponentPathResolver pathResolver, string? botName, AuthoringShape shape) => GetCandidateSchemaNames(fileModel, relativePath, cloudCache, pathResolver, botName, shape).Any(schemaName => HasUnreadableCloudCopy(schemaName, cloudCache));

    internal static bool HasUnreadableParent(BotComponentBase component, DefinitionBase cloudCache) => component.ParentBotComponentId.HasValue && cloudCache.TryGetBotComponentById(component.ParentBotComponentId.Value, out var parent) && !HasFileProjection(parent);

    internal static string DescribeReadOnlyFile(string subject) => $"{subject} is read-only in this version because its cloud copy uses content this version can't read. Edit it in Copilot Studio; you can delete this file.";

    private static bool IsReadableRow(BotComponentBase component) => component is not (LegacyOrUnknownComponent or UnknownBotComponentBase);

    private static bool IsShared(BotComponentBase component) => component.ShareContext?.ReusePolicy is BotComponentReusePolicyWrapper reusePolicy && !reusePolicy.IsUnknown() && reusePolicy.Value is BotComponentReusePolicy.Private or BotComponentReusePolicy.Public;

    private static bool IsManagedAndNotCustomizable(BotComponentBase component) => component.ManagedProperties is ManagedProperties managedProperties && managedProperties.IsManaged && !managedProperties.IsCustomizable;

    private static IEnumerable<string?> GetCandidateSchemaNames(BotElement fileModel, AgentFilePath relativePath, DefinitionBase cloudCache, IComponentPathResolver pathResolver, string? botName, AuthoringShape shape)
    {
        if (McsFileParserCore.ReadMcsMetadata(fileModel).SchemaName is { Length: > 0 } authoredSchemaName)
        {
            yield return authoredSchemaName;
            yield break;
        }

        yield return McsFileParserCore.DeriveSchemaName(LspProjectorService.Instance, fileModel, relativePath, new ProjectionContext(botName), shape);
        if (fileModel is not IUnknownBotElement)
        {
            yield break;
        }

        foreach (var component in cloudCache.Components.Where(component => IsReadableRow(component) && component.RootElement is IUnknownBotElement && IsProjectedAt(component, cloudCache, pathResolver, relativePath)))
        {
            yield return component.SchemaNameString;
        }

        var pathWithoutExtension = relativePath.RemoveExtension().ToString();
        if (LspProjection.FolderToElementTypes.TryGetValue(pathWithoutExtension.Substring(0, pathWithoutExtension.LastIndexOf('/') + 1), out var parentFolderElementTypes))
        {
            foreach (var elementType in parentFolderElementTypes)
            {
                yield return LspProjection.GetSchemaName(pathWithoutExtension, botName, elementType, shape);
            }
        }
    }

    private static bool IsProjectedAt(BotComponentBase component, DefinitionBase cloudCache, IComponentPathResolver pathResolver, AgentFilePath relativePath)
    {
        try
        {
            return string.Equals(pathResolver.GetComponentPath(component, cloudCache), relativePath.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
