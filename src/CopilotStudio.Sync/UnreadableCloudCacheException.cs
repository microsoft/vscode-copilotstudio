// Copyright (C) Microsoft Corporation. All rights reserved.

using Microsoft.Agents.ObjectModel;
using Microsoft.CopilotStudio.McsCore;

namespace Microsoft.CopilotStudio.Sync;

/// <summary>Thrown when the cloud cache holds components this version can't read because a newer tool synced the agent.</summary>
public sealed class UnreadableCloudCacheException : Exception
{
    /// <summary>Creates the failure that asks the user to update the tool.</summary>
    public UnreadableCloudCacheException()
        : base(CacheOnlyComponents.NewerToolMessage)
    {
    }

    internal static DefinitionBase? ThrowIfUnreadable(DefinitionBase? cloudCache) => CacheOnlyComponents.HasUnknownComponentKinds(cloudCache) ? throw new UnreadableCloudCacheException() : cloudCache;
}
