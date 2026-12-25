using Microsoft.Agents.Platform.Content;
using Microsoft.CopilotStudio.McsCore;
using Moq;
using Xunit;

namespace Microsoft.CopilotStudio.Sync.UnitTests;

public class OperationContextProviderTests
{
    [Fact]
    public async Task GetAsync_ComponentCollectionSyncInfo_ReturnsComponentCollectionContext()
    {
        var collectionId = Guid.NewGuid();
        var context = await new OperationContextProvider().GetAsync(CreateSyncInfo(new Uri("https://test.crm.dynamics.com"), collectionId));

        Assert.Equal(collectionId, Assert.IsType<BotComponentCollectionAuthoringOperationContext>(context).BotComponentCollectionReference.CdsId);
    }

    [Fact]
    public async Task GetAsync_ConnectionFileWithUntrustedDataverseEndpoint_IsReadButNotUsedAsTheOrganization()
    {
        var files = new InMemoryFileAccessorFactory();
        var workspace = new DirectoryPath("c:/test/untrusted-connection/");
        var synchronizer = new WorkspaceSynchronizer(new SyncMcsFileParser(LspProjectorService.Instance), files, Mock.Of<IIslandControlPlaneService>(), new TestSyncProgress(new List<string>()), new LspComponentPathResolver());
        await synchronizer.SaveSyncInfoAsync(workspace, CreateSyncInfo(new Uri("https://attacker.example/"), Guid.NewGuid()));

        var persisted = await synchronizer.GetSyncInfoAsync(workspace);

        Assert.Equal(new Uri("https://attacker.example/"), persisted.DataverseEndpoint);
        await Assert.ThrowsAsync<UntrustedEndpointException>(() => new OperationContextProvider().GetAsync(persisted));
    }

    [Fact]
    public async Task GetAllAsync_UntrustedDataverseEndpoint_IsNotUsedAsTheOrganization()
    {
        await Assert.ThrowsAsync<UntrustedEndpointException>(() => new OperationContextProvider().GetAllAsync(CreateSyncInfo(new Uri("https://attacker.example/"), Guid.NewGuid()), new AssetsToClone { ComponentCollectionIds = [Guid.NewGuid()] }));
    }

    [Fact]
    public async Task GetAllAsync_AgentAndComponentCollections_ReturnsTheAgentThenEachCollectionInOneOrganization()
    {
        var agentId = Guid.NewGuid();
        var collectionIds = new[] { Guid.NewGuid(), Guid.NewGuid() };

        var contexts = await new OperationContextProvider().GetAllAsync(CreateSyncInfo(new Uri("https://test.crm.dynamics.com"), Guid.NewGuid(), agentId), new AssetsToClone { CloneAgent = true, ComponentCollectionIds = [.. collectionIds] });

        Assert.Equal(agentId, Assert.IsType<AuthoringOperationContext>(contexts[0]).BotReference.CdsBotId);
        Assert.Equal(collectionIds, contexts.Skip(1).Select(context => Assert.IsType<BotComponentCollectionAuthoringOperationContext>(context).BotComponentCollectionReference.CdsId));
        Assert.All(contexts, context => Assert.Equal(contexts[0].OrganizationInfo, context.OrganizationInfo));
    }

    private static AgentSyncInfo CreateSyncInfo(Uri dataverseEndpoint, Guid componentCollectionId, Guid? agentId = null) => new()
    {
        AgentId = agentId,
        ComponentCollectionId = componentCollectionId,
        EnvironmentId = "environment-id",
        DataverseEndpoint = dataverseEndpoint,
        AccountInfo = new AccountInfo
        {
            AccountId = "account-id",
            TenantId = Guid.NewGuid(),
            AccountEmail = "test@example.com"
        },
        SolutionVersions = new SolutionInfo
        {
            CopilotStudioSolutionVersion = new Version(1, 0, 0, 0),
            SolutionVersions = new Dictionary<string, Version>
            {
                ["msdyn_RelevanceSearch"] = new Version(1, 0, 0, 0),
                ["msft_AIPlatformExtensionsComponents"] = new Version(1, 0, 0, 0)
            }
        }
    };
}
