namespace Microsoft.PowerPlatformLS.UnitTests.Impl.PullAgent.Methods
{
    using Microsoft.Agents.ObjectModel;
    using Microsoft.CopilotStudio.McsCore;
    using Microsoft.CopilotStudio.Sync;
    using Microsoft.CopilotStudio.Sync.Dataverse;
    using Microsoft.PowerPlatformLS.Impl.PullAgent;
    using Microsoft.PowerPlatformLS.Impl.PullAgent.Auth;
    using Moq;
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    public class ConnectionHelperTests
    {
        private const string EnvironmentId = "TestEnvironment";
        private const string DataverseUrl = "https://test.crm.dynamics.com";
        private const string AgentManagementUrl = "https://test.gateway.prod.island.powerapps.com";
        private const string DataverseAccessToken = "dv-token";

        [Theory]
        [InlineData("https://attacker.example", AgentManagementUrl)]
        [InlineData("", AgentManagementUrl)]
        [InlineData(DataverseUrl, "https://attacker.example")]
        public void ApplyConnectionContextRefusesAnUntrustedEndpointBeforeConnectingTest(string dataverseUrl, string agentManagementUrl)
        {
            var island = new Mock<IIslandControlPlaneService>();
            var tokenManager = new TokenManager();
            var accessor = new LspDataverseHttpClientAccessor(Mock.Of<ISyncAuthProvider>());
            var dataverse = new Mock<ISyncDataverseClient>();

            Assert.Throws<UntrustedEndpointException>(() => { _ = ConnectionHelper.ApplyConnectionContext(island.Object, tokenManager, accessor, dataverse.Object, CreateSyncRequest(dataverseUrl, agentManagementUrl), Mock.Of<IWorkspaceSynchronizer>()); });

            island.VerifyNoOtherCalls();
            dataverse.VerifyNoOtherCalls();
            Assert.Throws<InvalidOperationException>(() => tokenManager.GetDataverseToken());
            Assert.Throws<InvalidOperationException>(() => accessor.CreateClient());
        }

        [Theory]
        [InlineData(AgentManagementUrl)]
        [InlineData("")]
        public async Task ApplyConnectionContextConnectsToTrustedEndpointsTest(string agentManagementUrl)
        {
            var island = new Mock<IIslandControlPlaneService>();
            var tokenManager = new TokenManager();
            var accessor = new LspDataverseHttpClientAccessor(Mock.Of<ISyncAuthProvider>());
            var dataverse = new Mock<ISyncDataverseClient>();

            await ConnectionHelper.ApplyConnectionContext(island.Object, tokenManager, accessor, dataverse.Object, CreateSyncRequest(DataverseUrl, agentManagementUrl), Mock.Of<IWorkspaceSynchronizer>());

            island.Verify(service => service.SetConnectionContext(agentManagementUrl, It.IsAny<CoreServicesClusterCategory>()), Times.Once);
            dataverse.Verify(client => client.SetDataverseUrl(DataverseUrl), Times.Once);
            Assert.Equal(DataverseAccessToken, tokenManager.GetDataverseToken());
            using var client = accessor.CreateClient();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ResolveDeploymentSyncInfo_ResolvesIdentityInSelectedEnvironmentOrFails(bool exists)
        {
            var agentId = exists ? Guid.NewGuid() : Guid.Empty;
            var dataverse = new Mock<ISyncDataverseClient>();
            dataverse.Setup(client => client.GetAgentIdBySchemaNameAsync("agent_schema", It.IsAny<CancellationToken>()))
                .ReturnsAsync(agentId);
            var request = new ListAgentConnectionsRequest
            {
                WorkspaceUri = new Uri("file:///c:/workspace"),
                AccountInfo = new AccountInfo { TenantId = Guid.NewGuid() },
                EnvironmentInfo = new EnvironmentInfo
                {
                    EnvironmentId = "selected-environment",
                    DisplayName = "Selected Environment",
                    DataverseUrl = DataverseUrl,
                    AgentManagementUrl = AgentManagementUrl,
                },
                SolutionVersions = new SolutionInfo(),
                CopilotStudioAccessToken = "cs-token",
                DataverseAccessToken = "dv-token",
            };

            if (!exists)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ConnectionHelper.ResolveDeploymentSyncInfoAsync(request, "agent_schema", dataverse.Object, CancellationToken.None));
                return;
            }

            var target = await ConnectionHelper.ResolveDeploymentSyncInfoAsync(request, "agent_schema", dataverse.Object, CancellationToken.None);
            Assert.Equal(agentId, target.AgentId);
            Assert.Equal("selected-environment", target.EnvironmentId);
            Assert.Equal("Selected Environment", target.EnvironmentDisplayName);
            Assert.Equal(new Uri(DataverseUrl), target.DataverseEndpoint);
        }

        [Theory]
        [InlineData(AgentManagementUrl, AgentManagementUrl)]
        [InlineData("", null)]
        [InlineData(" ", null)]
        public void BuildSyncInfoMapsRequestFieldsTest(string agentManagementUrl, string? expectedAgentManagementEndpoint)
        {
            var collectionId = Guid.NewGuid();
            var request = CreateSyncRequest(DataverseUrl, agentManagementUrl);

            var syncInfo = request.BuildSyncInfo(null, collectionId);

            Assert.Null(syncInfo.AgentId);
            Assert.Equal(collectionId, syncInfo.ComponentCollectionId);
            Assert.Equal(EnvironmentId, syncInfo.EnvironmentId);
            Assert.Equal("Test Environment", syncInfo.EnvironmentDisplayName);
            Assert.Equal(new Uri(DataverseUrl), syncInfo.DataverseEndpoint);
            Assert.Equal(expectedAgentManagementEndpoint is null ? null : new Uri(expectedAgentManagementEndpoint), syncInfo.AgentManagementEndpoint);
            Assert.Same(request.AccountInfo, syncInfo.AccountInfo);
            Assert.Same(request.SolutionVersions, syncInfo.SolutionVersions);
        }

        [Fact]
        public async Task ProvisionConnectionsAsyncProvisionsConnectionReferencesWithTheConnectorsItPushedAndReturnsThePushResultTest()
        {
            var pushedRowIds = new Dictionary<string, Guid> { ["shared_contoso"] = Guid.NewGuid() };
            var pushResult = new CustomConnectorPushResult { PushedRowIds = pushedRowIds };
            var synchronizer = new Mock<IWorkspaceSynchronizer>();
            synchronizer
                .Setup(service => service.PushCustomConnectorsAsync(It.IsAny<DirectoryPath>(), It.IsAny<ISyncDataverseClient>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
                .ReturnsAsync(pushResult);
            var workspaceFolder = new DirectoryPath("c:/agent/");
            var definition = new BotDefinition();
            var dataverse = Mock.Of<ISyncDataverseClient>();

            var result = await ConnectionHelper.ProvisionConnectionsAsync(synchronizer.Object, workspaceFolder, definition, dataverse, CancellationToken.None);

            Assert.Same(pushResult, result);
            synchronizer.Verify(service => service.PushCustomConnectorsAsync(workspaceFolder, dataverse, It.IsAny<CancellationToken>(), false), Times.Once);
            synchronizer.Verify(service => service.ProvisionConnectionReferencesAsync(workspaceFolder, definition, dataverse, It.IsAny<CancellationToken>(), pushedRowIds), Times.Once);
        }

        private static SyncAgentRequest CreateSyncRequest(string dataverseUrl, string agentManagementUrl) => new()
        {
            WorkspaceUri = new Uri("file:///c:/agent"),
            AccountInfo = new AccountInfo { AccountId = "account", TenantId = Guid.NewGuid(), AccountEmail = "email" },
            EnvironmentInfo = new EnvironmentInfo { DataverseUrl = dataverseUrl, AgentManagementUrl = agentManagementUrl, EnvironmentId = EnvironmentId, DisplayName = "Test Environment" },
            SolutionVersions = new SolutionInfo { CopilotStudioSolutionVersion = new Version(1, 0, 0, 0) },
            CopilotStudioAccessToken = "cs-token",
            DataverseAccessToken = DataverseAccessToken
        };
    }
}
