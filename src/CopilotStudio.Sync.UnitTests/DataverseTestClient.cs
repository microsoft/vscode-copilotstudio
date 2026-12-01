// Copyright (C) Microsoft Corporation. All rights reserved.

using Microsoft.Agents.Platform.Content.Abstractions;
using Microsoft.CopilotStudio.Sync.Dataverse;
using Moq;

namespace Microsoft.CopilotStudio.Sync.UnitTests;

internal static class DataverseTestClient
{
    internal static SyncDataverseClient Create(HttpMessageHandler handler, string dataverseUrl = "https://test.crm.dynamics.com")
    {
        var accessor = new Mock<IDataverseHttpClientAccessor>();
        accessor.Setup(a => a.CreateClient()).Returns(new HttpClient(handler));

        var client = new SyncDataverseClient(accessor.Object, "CopilotStudio.Sync", new DataverseRetryPolicy { Delay = (_, _) => Task.CompletedTask });
        client.SetDataverseUrl(dataverseUrl);

        return client;
    }
}
