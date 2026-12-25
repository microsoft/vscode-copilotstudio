// Copyright (C) Microsoft Corporation. All rights reserved.

using System.Text.RegularExpressions;

namespace Microsoft.CopilotStudio.Sync;

/// <summary>Decides whether an endpoint is a Microsoft service host that sync may send an access token to.</summary>
public static class SyncEndpointTrust
{
    private static readonly Regex DataverseHostPattern = new(@"\A(?:[a-z0-9-]+\.)+(?:crmtest\.dynamics\.com|crm[0-9]*\.(?:dynamics\.com|dynamics\.cn|microsoftdynamics\.us|appsplatform\.us|dynamics\.microsoft\.us|dynamics\.eaglex\.ic\.gov|dynamics\.microsoft\.scloud))\z", RegexOptions.CultureInvariant);

    private static readonly Regex AgentManagementHostPattern = new(@"\A(?:[a-z0-9-]+\.)*island\.(?:powerapps\.com|powerapps\.us|powerapps\.cn|appsplatform\.us)\z", RegexOptions.CultureInvariant);

    /// <summary>Returns the endpoint when it is a Dataverse organization host, and throws <see cref="UntrustedEndpointException"/> otherwise.</summary>
    public static Uri RequireTrustedDataverseEndpoint(Uri? endpoint) => endpoint is not null && IsTrusted(DataverseHostPattern, endpoint) ? endpoint : throw UntrustedEndpointException.ForDataverse();

    /// <summary>Returns the endpoint when it is a Copilot Studio agent management host, and throws <see cref="UntrustedEndpointException"/> otherwise.</summary>
    public static Uri RequireTrustedAgentManagementEndpoint(Uri? endpoint) => endpoint is not null && IsTrusted(AgentManagementHostPattern, endpoint) ? endpoint : throw UntrustedEndpointException.ForAgentManagement();

    /// <summary>Throws <see cref="UntrustedEndpointException"/> unless the Dataverse URL is trusted and the agent management URL is blank or trusted.</summary>
    public static void RequireTrustedConnectionEndpoints(string? dataverseUrl, string? agentManagementUrl)
    {
        RequireTrustedDataverseEndpoint(AbsoluteUriOf(dataverseUrl));
        if (!string.IsNullOrWhiteSpace(agentManagementUrl))
        {
            RequireTrustedAgentManagementEndpoint(AbsoluteUriOf(agentManagementUrl));
        }
    }

    /// <summary>Returns the request URI when it targets the Dataverse organization of the endpoint, and throws <see cref="UntrustedEndpointException"/> otherwise.</summary>
    public static Uri RequireDataverseOrigin(Uri? requestUri, Uri dataverseEndpoint) => requestUri is not null && IsTrusted(DataverseHostPattern, requestUri) && IsSameOrigin(requestUri, dataverseEndpoint) ? requestUri : throw UntrustedEndpointException.ForDataverse();

    /// <summary>Returns the URL as an absolute URI, or null when it is blank or not an absolute URI.</summary>
    public static Uri? AbsoluteUriOf(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null;

    internal static bool IsSameOrigin(Uri requestUri, Uri endpoint) => requestUri.IsAbsoluteUri && endpoint.IsAbsoluteUri && string.Equals(requestUri.Scheme, endpoint.Scheme, StringComparison.OrdinalIgnoreCase) && NormalizedHostOf(requestUri) == NormalizedHostOf(endpoint) && requestUri.Port == endpoint.Port;

    private static bool IsTrusted(Regex hostPattern, Uri endpoint) => TrustedHostOf(endpoint) is { } host && hostPattern.IsMatch(host);

    private static string? TrustedHostOf(Uri endpoint) => endpoint.IsAbsoluteUri && string.Equals(endpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && endpoint.UserInfo.Length == 0 && endpoint.IsDefaultPort ? NormalizedHostOf(endpoint) : null;

    private static string NormalizedHostOf(Uri endpoint) => endpoint.IdnHost.TrimEnd('.').ToLowerInvariant();
}
