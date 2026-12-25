// Copyright (C) Microsoft Corporation. All rights reserved.

namespace Microsoft.CopilotStudio.Sync;

/// <summary>Thrown when sync refuses to send an access token to an endpoint that is not a trusted Microsoft service host.</summary>
public sealed class UntrustedEndpointException : InvalidOperationException
{
    private const string Remedy = "Connect the agent to its environment again to repair .mcs/conn.json.";

    private UntrustedEndpointException(string message)
        : base(message)
    {
    }

    internal static UntrustedEndpointException ForDataverse() => new($"The Dataverse endpoint is not a trusted Microsoft Dataverse host, so no access token was sent to it. {Remedy}");

    internal static UntrustedEndpointException ForAgentManagement() => new($"The Copilot Studio agent management endpoint is not a trusted Copilot Studio host, so no access token was sent to it. {Remedy}");
}
