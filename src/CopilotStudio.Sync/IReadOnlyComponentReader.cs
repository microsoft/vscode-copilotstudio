// Copyright (C) Microsoft Corporation. All rights reserved.

using Microsoft.CopilotStudio.McsCore;
using Microsoft.CopilotStudio.Sync.Dataverse;
using System.Collections.Immutable;

namespace Microsoft.CopilotStudio.Sync;

/// <summary>Reads the agent's components that this tool keeps only in the cloud because it can't edit them.</summary>
public interface IReadOnlyComponentReader
{
    /// <summary>Lists the agent's read-only components from the local cloud cache.</summary>
    /// <param name="workspaceFolder">The location of the root of the workspace.</param>
    /// <param name="dataverseClient">Reads component type labels when a listed component needs one; without it, labels show the component type number.</param>
    /// <param name="cancellationToken">Used to cancel the request.</param>
    Task<ImmutableArray<ReadOnlyComponentInfo>> ListReadOnlyComponentsAsync(DirectoryPath workspaceFolder, ISyncDataverseClient? dataverseClient, CancellationToken cancellationToken);

    /// <summary>Gets a component's content from the local cloud cache without resolving a file path, or null when the cache doesn't hold it.</summary>
    /// <param name="workspaceFolder">The location of the root of the workspace.</param>
    /// <param name="componentId">The ID of the component to read.</param>
    string? GetCloudComponentContent(DirectoryPath workspaceFolder, string componentId);
}
