// Copyright (C) Microsoft Corporation. All rights reserved.
// Ported from om/src/vscode/LanguageServers/PowerPlatformLS/Impl.PullAgent/IOperationContextProvider.cs

using Microsoft.Agents.Platform.Content;
using System.Collections.Immutable;

namespace Microsoft.CopilotStudio.Sync;

/// <summary>
/// Get an operation context that is needed to pass to a <see cref="IContentAuthoringService"/>.
/// </summary>
public interface IOperationContextProvider
{
    Task<AuthoringOperationContextBase> GetAsync(AgentSyncInfo agentInfo);

    Task<ImmutableArray<AuthoringOperationContextBase>> GetAllAsync(AgentSyncInfo agentInfo, AssetsToClone assetsToClone);
}

internal class OperationContextProvider : IOperationContextProvider
{
    public Task<ImmutableArray<AuthoringOperationContextBase>> GetAllAsync(AgentSyncInfo agentInfo, AssetsToClone assetsToClone)
    {
        var (principal, organizationInfo) = GetPrincipalAndOrganization(agentInfo);
        var result = ImmutableArray.CreateBuilder<AuthoringOperationContextBase>();
        if (assetsToClone.CloneAgent)
        {
            result.Add(CreateContext(agentInfo, principal, organizationInfo));
        }

        foreach (var item in assetsToClone.ComponentCollectionIds)
        {
            var reference = new BotComponentCollectionReference(agentInfo.EnvironmentId, item);
            result.Add(new BotComponentCollectionAuthoringOperationContext(principal, organizationInfo, reference, null));
        }

        return Task.FromResult(result.ToImmutable());
    }

    public Task<AuthoringOperationContextBase> GetAsync(AgentSyncInfo agentInfo)
    {
        var (principal, organizationInfo) = GetPrincipalAndOrganization(agentInfo);
        return Task.FromResult(CreateContext(agentInfo, principal, organizationInfo));
    }

    private static AuthoringOperationContextBase CreateContext(AgentSyncInfo agentInfo, PrincipalObjectReference principal, CdsOrganizationInfo organizationInfo)
    {
        if (agentInfo.AgentId != null)
        {
            return new AuthoringOperationContext(principal, organizationInfo, agentInfo.BotReference, null, false);
        }

        if (agentInfo.ComponentCollectionId != null)
        {
            var reference = new BotComponentCollectionReference(agentInfo.EnvironmentId, agentInfo.ComponentCollectionId.Value);
            return new BotComponentCollectionAuthoringOperationContext(principal, organizationInfo, reference, null);
        }

        throw new InvalidOperationException($"Sync info is missing Id");
    }

    private static (PrincipalObjectReference Principal, CdsOrganizationInfo OrganizationInfo) GetPrincipalAndOrganization(AgentSyncInfo agentInfo)
    {
        var accountInfo = agentInfo.AccountInfo ?? throw new InvalidOperationException($"Missing AccountInfo");
        var solutionVersions = agentInfo.SolutionVersions ?? throw new InvalidOperationException($"Missing SolutionVersions");
        var organizationInfo = new CdsOrganizationInfo(
            accountInfo.TenantId,
            SyncEndpointTrust.RequireTrustedDataverseEndpoint(agentInfo.DataverseEndpoint),
            pvaSolutionVersion: solutionVersions.CopilotStudioSolutionVersion,
            dvTableSearchGlossaryAndSynonymsSolutionVersion: solutionVersions.GetRelevanceSearchSolutionVersion(),
            dvTableSearchSolutionVersion: solutionVersions.GetDataverseTableSearchSolutionUniqueName());

        return (new PrincipalObjectReference(accountInfo.TenantId, Guid.Empty), organizationInfo);
    }
}
