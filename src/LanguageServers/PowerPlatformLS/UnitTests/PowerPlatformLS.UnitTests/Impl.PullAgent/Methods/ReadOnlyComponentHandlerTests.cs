namespace Microsoft.PowerPlatformLS.UnitTests.Impl.PullAgent.Methods
{
    using Microsoft.CommonLanguageServerProtocol.Framework;
    using Microsoft.CopilotStudio.McsCore;
    using Microsoft.CopilotStudio.Sync;
    using Microsoft.CopilotStudio.Sync.Dataverse;
    using Microsoft.PowerPlatformLS.Contracts.Internal.Common;
    using Microsoft.PowerPlatformLS.Contracts.Internal.Models;
    using Microsoft.PowerPlatformLS.Impl.PullAgent;
    using Microsoft.PowerPlatformLS.Impl.PullAgent.Auth;
    using Microsoft.PowerPlatformLS.UnitTests.Impl.Language.CopilotStudio;
    using Microsoft.PowerPlatformLS.UnitTests.TestUtilities;
    using Moq;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json.Nodes;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    public class ReadOnlyComponentHandlerTests : IDisposable
    {
        private readonly Guid _legacyId = Guid.NewGuid();
        private readonly Guid _futureToolId = Guid.NewGuid();
        private readonly string _root = Path.Combine(Path.GetTempPath(), "read-only-components-" + Guid.NewGuid().ToString("N"));
        private readonly WorkspaceSynchronizer _synchronizer = new(new SyncMcsFileParser(LspProjectorService.Instance), new FileAccessorFactory(), Mock.Of<IIslandControlPlaneService>(), Mock.Of<ISyncProgress>(), new LspComponentPathResolver());

        public ReadOnlyComponentHandlerTests()
        {
            Directory.CreateDirectory(Path.Combine(_root, ".mcs"));
            WriteCache(CloudCacheJson.CreateLegacyComponent(_legacyId, "cr123_agent.legacy.TransferCall"), CloudCacheJson.CreateDialogComponent(_futureToolId, "cr123_agent.tool.FutureThing", "kind: FutureTool\nmodelDescription: Future tool\n"));
            File.WriteAllText(Path.Combine(_root, "settings.mcs.yml"), "schemaName: cr123_agent\n");
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);

        [Fact]
        public async Task ListReadOnlyComponents_ListsComponentsWhoseFilePathCannotBeResolved()
        {
            var labelClient = CreateLabelClient();

            var response = await CreateListHandler(labelClient).HandleRequestAsync(
                new ListReadOnlyComponentsRequest
                {
                    WorkspaceUri = new Uri(_root),
                    Connection = new ReadOnlyComponentsConnection
                    {
                        AccountInfo = new AccountInfo(),
                        EnvironmentInfo = new EnvironmentInfo { DataverseUrl = "https://test.crm.dynamics.com", AgentManagementUrl = "https://test.gateway.prod.island.powerapps.com", EnvironmentId = "test-environment", DisplayName = "Test environment" },
                        SolutionVersions = new SolutionInfo(),
                        DataverseAccessToken = "test-dataverse-token",
                        CopilotStudioAccessToken = "test-copilot-token",
                    },
                },
                CreateRequestContext(),
                CancellationToken.None);

            Assert.Equal(200, response.Code);
            labelClient.Verify(client => client.SetDataverseUrl("https://test.crm.dynamics.com"));
            Assert.Equal(
                new[] { (_legacyId.ToString(), ReadOnlyComponentCause.Legacy, "Language generation"), (_futureToolId.ToString(), ReadOnlyComponentCause.Newer, "FutureTool") }.OrderBy(component => component.Item1),
                response.Components.Select(component => (component.Id, component.Cause, component.Label)).OrderBy(component => component.Id));
        }

        [Fact]
        public async Task ListReadOnlyComponents_WithoutAConnection_ListsTheLocalComponentsWithTheirTypeNumbers()
        {
            var labelClient = CreateLabelClient();

            var response = await CreateListHandler(labelClient).HandleRequestAsync(new ListReadOnlyComponentsRequest { WorkspaceUri = new Uri(_root) }, CreateRequestContext(), CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.Equal(
                new[] { (_legacyId.ToString(), "Component type 7"), (_futureToolId.ToString(), "FutureTool") }.OrderBy(component => component.Item1),
                response.Components.Select(component => (component.Id, component.Label)).OrderBy(component => component.Id));
            labelClient.Verify(client => client.SetDataverseUrl(It.IsAny<string>()), Times.Never);
            labelClient.As<IComponentTypeLabelOperations>().Verify(operations => operations.GetComponentTypeLabelsAsync(It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task GetReadOnlyComponent_ReturnsTheCachedContentWithoutResolvingAFilePath()
        {
            var handler = new GetReadOnlyComponentHandler(_synchronizer, Mock.Of<ILspLogger>());

            var legacy = await handler.HandleRequestAsync(new GetReadOnlyComponentRequest { WorkspaceUri = new Uri(_root), ComponentId = _legacyId.ToString() }, CreateRequestContext(), CancellationToken.None);
            var futureTool = await handler.HandleRequestAsync(new GetReadOnlyComponentRequest { WorkspaceUri = new Uri(_root), ComponentId = _futureToolId.ToString() }, CreateRequestContext(), CancellationToken.None);
            var missing = await handler.HandleRequestAsync(new GetReadOnlyComponentRequest { WorkspaceUri = new Uri(_root), ComponentId = Guid.NewGuid().ToString() }, CreateRequestContext(), CancellationToken.None);

            Assert.Equal(200, legacy.Code);
            Assert.Contains("kind: LegacyOrUnknownComponent", legacy.Content, StringComparison.Ordinal);
            Assert.Equal(200, futureTool.Code);
            Assert.Contains("kind: FutureTool", futureTool.Content, StringComparison.Ordinal);
            Assert.Equal(404, missing.Code);
        }

        [Fact]
        public async Task GetReadOnlyComponent_WithACacheFromANewerTool_AsksToUpdateTheTool()
        {
            WriteCache(CloudCacheJson.CreateUnknownKindComponent("cr123_agent.future.Component"));
            var handler = new GetReadOnlyComponentHandler(_synchronizer, Mock.Of<ILspLogger>());

            var response = await handler.HandleRequestAsync(new GetReadOnlyComponentRequest { WorkspaceUri = new Uri(_root), ComponentId = _legacyId.ToString() }, CreateRequestContext(), CancellationToken.None);

            Assert.Equal(400, response.Code);
            Assert.Equal(CacheOnlyComponents.NewerToolMessage, response.Message);
        }

        private void WriteCache(params JsonObject[] components) => File.WriteAllText(Path.Combine(_root, ".mcs", "botdefinition.json"), CloudCacheJson.CreateCache(components));

        private static Mock<ISyncDataverseClient> CreateLabelClient()
        {
            var labelClient = new Mock<ISyncDataverseClient>();
            labelClient.As<IComponentTypeLabelOperations>().Setup(operations => operations.GetComponentTypeLabelsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<long, string> { [7] = "Language generation" });
            return labelClient;
        }

        private ListReadOnlyComponentsHandler CreateListHandler(Mock<ISyncDataverseClient> labelClient) => new(_synchronizer, Mock.Of<IIslandControlPlaneService>(), _synchronizer, new TestTokenManager(), labelClient.Object, new LspDataverseHttpClientAccessor(Mock.Of<ISyncAuthProvider>()), Mock.Of<ILspLogger>());

        private RequestContext CreateRequestContext()
        {
            var world = new World(_root);
            return world.GetRequestContext(world.GetDocument(Path.Combine(_root, "settings.mcs.yml")) ?? throw new Xunit.Sdk.XunitException("Expected the settings document."), 0);
        }
    }
}
