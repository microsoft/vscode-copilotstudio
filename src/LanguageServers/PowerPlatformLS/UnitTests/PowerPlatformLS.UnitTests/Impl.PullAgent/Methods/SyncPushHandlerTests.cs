namespace Microsoft.PowerPlatformLS.UnitTests.Impl.PullAgent.Methods
{
    using Microsoft.Agents.Platform.Content;
    using Microsoft.CopilotStudio.Sync;
    using Microsoft.CopilotStudio.Sync.Dataverse;
    using Microsoft.PowerPlatformLS.Contracts.Internal;
    using Microsoft.PowerPlatformLS.Contracts.Internal.Models;
    using Microsoft.PowerPlatformLS.Impl.PullAgent;
    using Microsoft.PowerPlatformLS.Impl.PullAgent.Auth;
    using Microsoft.PowerPlatformLS.UnitTests.Impl.Language.CopilotStudio;
    using Moq;
    using System;
    using System.Collections.Immutable;
    using System.IO;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;
    using DirectoryPath = Microsoft.CopilotStudio.McsCore.DirectoryPath;

    public class SyncPushHandlerTests
    {
        private const string TestDataPath = "TestData";
        private const string EnvironmentId = "TestEnvironment";
        private const string AccountId = "testAccount";
        private const string AccountEmail = "testEmail";
        private const string DataverseUrl = "https://test.crm.dynamics.com";
        private const string AgentManagementUrl = "https://test.gateway.prod.island.powerapps.com";
        private const string SolutionName = "TestSolution";
        private const string CopilotStudioToken = "CopilotStudioToken";
        private const string DataverseToken = "DataverseToken";
        private const string TopicsPath = "topics/Goodbye.mcs.yml";

        [Fact]
        public async Task SyncPush_NonCliTemplate_ProceedsAsClassic()
        {
            // Issue #292: a classic agent created from a non-default gallery template (the
            // fixture's template: sdkagent-1.0.0) has no native CLI evidence, so it is
            // Classic/Supported. The push gate allows it and the synchronizer push runs - the
            // template is a template, not an authoring shape, and must not fail the agent closed.
            var (requestContext, request) = CreateSetup("Workspace/UnrecognizedTemplateWorkspace");
            var synchronizer = new PushTrackingSynchronizer();
            var handler = CreateHandler(new MockDataverseClient(), synchronizer);

            var response = await handler.HandleRequestAsync(request, requestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.True(synchronizer.PushAttempted);
        }

        [Fact]
        public async Task SyncPush_Retarget_DraftsConnectionReferenceWorkflows()
        {
            var (requestContext, request) = CreateSetup("Workspace/UnrecognizedTemplateWorkspace");
            request.DraftConnectionReferenceWorkflows = true;
            var synchronizer = new PushTrackingSynchronizer();
            var handler = CreateHandler(new MockDataverseClient(), synchronizer);

            var response = await handler.HandleRequestAsync(request, requestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.Equal(WorkflowActivationMode.DraftWhenConnectionReferencesExist, synchronizer.CapturedActivationMode);
        }

        [Fact]
        public async Task SyncPush_DefaultPush_UsesDraftWhenConnectionsUnbound()
        {
            var (requestContext, request) = CreateSetup("Workspace/UnrecognizedTemplateWorkspace");
            var synchronizer = new PushTrackingSynchronizer();
            var handler = CreateHandler(new MockDataverseClient(), synchronizer);

            var response = await handler.HandleRequestAsync(request, requestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.Equal(WorkflowActivationMode.DraftWhenConnectionsUnbound, synchronizer.CapturedActivationMode);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("cr9f2_shared,cr9f2_other")]
        public async Task SyncPush_ApprovedEnvironmentVariableOverwritesFromTheClient_ReachThePushAsSent(string? approvedOverwrites)
        {
            var (requestContext, request) = CreateSetup("Workspace/UnrecognizedTemplateWorkspace");
            request.ApprovedEnvironmentVariableOverwrites = approvedOverwrites?.Split(',', StringSplitOptions.RemoveEmptyEntries).ToImmutableArray();
            var synchronizer = new PushTrackingSynchronizer();
            var handler = CreateHandler(new MockDataverseClient(), synchronizer);

            var response = await handler.HandleRequestAsync(JsonSerializer.Deserialize<SyncAgentRequest>(JsonSerializer.Serialize(request, Constants.DefaultSerializationOptions), Constants.DefaultSerializationOptions) ?? throw new Xunit.Sdk.XunitException("Expected a request."), requestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.Equal(request.ApprovedEnvironmentVariableOverwrites, synchronizer.CapturedApprovedEnvironmentVariableOverwrites);
        }

        [Fact]
        public async Task SyncPush_StandaloneWorkflowWorkspace_ReportsTheWarningTheUpsertRaised()
        {
            var (requestContext, request) = CreateSetup("Workspace/UnrecognizedTemplateWorkspace");
            var synchronizer = new PushTrackingSynchronizer();
            var standalone = new Mock<IStandaloneWorkflowSynchronizer>();
            standalone
                .Setup(service => service.UpsertAsync(It.IsAny<Microsoft.CopilotStudio.McsCore.IFileAccessor>(), EnvironmentId, It.IsAny<CancellationToken>(), It.IsAny<StandaloneWorkflowUpsertOptions?>()))
                .ReturnsAsync(new StandaloneWorkflowUpsert { Warning = "kept as a draft" });

            var handler = CreateHandler(
                new MockDataverseClient(),
                synchronizer,
                standalone.Object,
                CreateStandaloneWorkflowFactory(((Microsoft.PowerPlatformLS.Contracts.FileLayout.IMcsWorkspace)requestContext.Workspace).FolderPath));

            var response = await handler.HandleRequestAsync(request, requestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.Equal("kept as a draft", response.Message);
            Assert.False(synchronizer.PushAttempted);
        }

        [Theory]
        [InlineData(true, WorkflowActivationMode.DraftWhenConnectionReferencesExist)]
        [InlineData(false, WorkflowActivationMode.DraftWhenConnectionsUnbound)]
        public async Task SyncPush_StandaloneWorkflowWorkspace_PropagatesTheActivationMode(bool draftConnectionReferenceWorkflows, WorkflowActivationMode expected)
        {
            var (requestContext, request) = CreateSetup("Workspace/UnrecognizedTemplateWorkspace");
            request.DraftConnectionReferenceWorkflows = draftConnectionReferenceWorkflows;
            var standalone = new Mock<IStandaloneWorkflowSynchronizer>();
            StandaloneWorkflowUpsertOptions? captured = null;
            standalone
                .Setup(service => service.UpsertAsync(It.IsAny<Microsoft.CopilotStudio.McsCore.IFileAccessor>(), EnvironmentId, It.IsAny<CancellationToken>(), It.IsAny<StandaloneWorkflowUpsertOptions?>()))
                .Callback((Microsoft.CopilotStudio.McsCore.IFileAccessor _, string? _, CancellationToken _, StandaloneWorkflowUpsertOptions? options) => captured = options)
                .ReturnsAsync(new StandaloneWorkflowUpsert());

            var handler = CreateHandler(
                new MockDataverseClient(),
                new PushTrackingSynchronizer(),
                standalone.Object,
                CreateStandaloneWorkflowFactory(((Microsoft.PowerPlatformLS.Contracts.FileLayout.IMcsWorkspace)requestContext.Workspace).FolderPath));

            var response = await handler.HandleRequestAsync(request, requestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.Equal(expected, captured!.ActivationMode);
            Assert.False(captured.AllowDestructiveReplace);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SyncPush_StandaloneWorkflowWorkspace_ChecksForUnpulledChangesBeforeUploadingOnlyWhenAsked(bool requireNoUnpulledChanges)
        {
            var (requestContext, request) = CreateSetup("Workspace/UnrecognizedTemplateWorkspace");
            request.RequireNoUnpulledChanges = requireNoUnpulledChanges;
            var calls = new System.Collections.Generic.List<string>();
            var standalone = new Mock<IStandaloneWorkflowSynchronizer>();
            standalone
                .Setup(service => service.RequireNoUnpulledChangesAsync(It.IsAny<Microsoft.CopilotStudio.McsCore.IFileAccessor>(), EnvironmentId, It.IsAny<CancellationToken>()))
                .Callback(() => calls.Add("check"))
                .Returns(Task.CompletedTask);
            standalone
                .Setup(service => service.UpsertAsync(It.IsAny<Microsoft.CopilotStudio.McsCore.IFileAccessor>(), EnvironmentId, It.IsAny<CancellationToken>(), It.IsAny<StandaloneWorkflowUpsertOptions?>()))
                .Callback(() => calls.Add("upsert"))
                .ReturnsAsync(new StandaloneWorkflowUpsert());

            var handler = CreateHandler(
                new MockDataverseClient(),
                new PushTrackingSynchronizer(),
                standalone.Object,
                CreateStandaloneWorkflowFactory(((Microsoft.PowerPlatformLS.Contracts.FileLayout.IMcsWorkspace)requestContext.Workspace).FolderPath));

            var response = await handler.HandleRequestAsync(request, requestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.Equal(requireNoUnpulledChanges ? new[] { "check", "upsert" } : new[] { "upsert" }, calls);
        }

        [Fact]
        public async Task SyncPush_WhenTheEnvironmentHoldsUnpulledChanges_IsRefusedForTheUserWithoutUploading()
        {
            var (requestContext, request) = CreateSetup("Workspace/UnrecognizedTemplateWorkspace");
            request.RequireNoUnpulledChanges = true;
            var standalone = new Mock<IStandaloneWorkflowSynchronizer>();
            standalone
                .Setup(service => service.RequireNoUnpulledChangesAsync(It.IsAny<Microsoft.CopilotStudio.McsCore.IFileAccessor>(), EnvironmentId, It.IsAny<CancellationToken>()))
                .ThrowsAsync(StandaloneWorkflowException.EnvironmentHoldsUnpulledChanges("MyFlow-1", EnvironmentId));

            var handler = CreateHandler(
                new MockDataverseClient(),
                new PushTrackingSynchronizer(),
                standalone.Object,
                CreateStandaloneWorkflowFactory(((Microsoft.PowerPlatformLS.Contracts.FileLayout.IMcsWorkspace)requestContext.Workspace).FolderPath));

            var response = await handler.HandleRequestAsync(request, requestContext, CancellationToken.None);

            Assert.Equal(400, response.Code);
            Assert.Contains("<pii type=\"WORKFLOW NAMES\" encoded=\"true\">MyFlow-1</pii>", response.Message, StringComparison.Ordinal);
            standalone.Verify(service => service.UpsertAsync(It.IsAny<Microsoft.CopilotStudio.McsCore.IFileAccessor>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<StandaloneWorkflowUpsertOptions?>()), Times.Never);
        }

        private static Microsoft.CopilotStudio.McsCore.InMemoryFileAccessorFactory CreateStandaloneWorkflowFactory(DirectoryPath workspaceFolder)
        {
            var factory = new Microsoft.CopilotStudio.McsCore.InMemoryFileAccessorFactory();
            using var stream = factory.Create(workspaceFolder).OpenWrite(new Microsoft.CopilotStudio.McsCore.AgentFilePath(WorkflowWorkspace.ProjectFileName));
            using var writer = new StreamWriter(stream);
            writer.Write("workflowProjectVersion: 1\n");
            return factory;
        }

        private (RequestContext, SyncAgentRequest) CreateSetup(string workspaceRelativePath)
        {
            var workspacePath = Path.GetFullPath(Path.Combine(TestDataPath, workspaceRelativePath));
            var world = new World(workspacePath);
            var doc = world.GetDocument(Path.Combine(workspacePath, TopicsPath));
            var requestContext = world.GetRequestContext(doc!, 0);

            var request = new SyncAgentRequest
            {
                WorkspaceUri = new Uri(workspacePath),
                AccountInfo = new AccountInfo
                {
                    AccountId = AccountId,
                    TenantId = Guid.NewGuid(),
                    AccountEmail = AccountEmail
                },
                EnvironmentInfo = new EnvironmentInfo
                {
                    DataverseUrl = DataverseUrl,
                    AgentManagementUrl = AgentManagementUrl,
                    EnvironmentId = EnvironmentId,
                    DisplayName = "Test Environment"
                },
                SolutionVersions = new SolutionInfo
                {
                    CopilotStudioSolutionVersion = new Version(1, 0, 0, 0)
                },
                CopilotStudioAccessToken = CopilotStudioToken,
                DataverseAccessToken = DataverseToken
            };

            return (requestContext, request);
        }

        private static SyncPushHandler CreateHandler(ISyncDataverseClient dataverseClient, IWorkspaceSynchronizer synchronizer) =>
            CreateHandler(dataverseClient, synchronizer, Mock.Of<IStandaloneWorkflowSynchronizer>(), new Microsoft.CopilotStudio.McsCore.FileAccessorFactory());

        private static SyncPushHandler CreateHandler(
            ISyncDataverseClient dataverseClient,
            IWorkspaceSynchronizer synchronizer,
            IStandaloneWorkflowSynchronizer standaloneSynchronizer,
            Microsoft.CopilotStudio.McsCore.IFileAccessorFactory fileAccessorFactory)
        {
            var mockAuthProvider = new Mock<ISyncAuthProvider>();
            mockAuthProvider.Setup(a => a.AcquireTokenAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>())).ReturnsAsync("mock-token");
            var accessor = new LspDataverseHttpClientAccessor(mockAuthProvider.Object);

            return new SyncPushHandler(
                new Mock<IIslandControlPlaneService>().Object,
                synchronizer,
                new TestTokenManager(),
                dataverseClient,
                accessor,
                CreateOperationProvider(),
                standaloneSynchronizer,
                fileAccessorFactory,
                new Mock<Microsoft.CommonLanguageServerProtocol.Framework.ILspLogger>().Object);
        }

        private static IOperationContextProvider CreateOperationProvider()
        {
            var orgInfo = new CdsOrganizationInfo(
                tenantId: Guid.NewGuid(),
                cdsEndpoint: new Uri(DataverseUrl),
                pvaSolutionVersion: new Version(1, 0, 0, 0),
                dvTableSearchGlossaryAndSynonymsSolutionVersion: new Version(1, 0, 0, 0),
                dvTableSearchSolutionVersion: new Version(1, 0, 0, 0));

            var reference = new BotComponentCollectionReference(
                environmentId: EnvironmentId,
                cdsId: Guid.NewGuid());

            return new TestOperationContextProvider(
                new BotComponentCollectionAuthoringOperationContext(
                    impersonatedUser: null,
                    organizationInfo: orgInfo,
                    reference: reference,
                    solutionUniqueName: SolutionName));
        }
    }

    internal sealed class PushTrackingSynchronizer : TestWorkspaceSynchronizer
    {
        public bool PushAttempted { get; private set; }

        public WorkflowActivationMode? CapturedActivationMode { get; private set; }

        public ImmutableArray<string>? CapturedApprovedEnvironmentVariableOverwrites { get; private set; }

        public override Task<(ImmutableArray<WorkflowResponse>, CloudFlowMetadata)> UpsertWorkflowForAgentAsync(
            DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, Guid? agentId, CancellationToken cancellationToken, WorkflowActivationMode activationMode = WorkflowActivationMode.PreserveSavedState)
        {
            PushAttempted = true;
            CapturedActivationMode = activationMode;
            return base.UpsertWorkflowForAgentAsync(workspaceFolder, dataverseClient, agentId, cancellationToken, activationMode);
        }

        public override Task PushLocalChangesAsync(DirectoryPath workspaceFolder, AuthoringOperationContextBase operationContext, Microsoft.Agents.ObjectModel.DefinitionBase workspaceDefinition, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, CloudFlowMetadata? cloudFlowMetadata, ImmutableArray<SyncDataverseClient.AIPromptMetadata> aiPrompts, CancellationToken cancellationToken, AuthoringOperationContextBase? contentSaveContextOverride = null, bool overwriteRemoteChanges = false, ImmutableArray<string>? approvedEnvironmentVariableOverwrites = null)
        {
            CapturedApprovedEnvironmentVariableOverwrites = approvedEnvironmentVariableOverwrites;
            return base.PushLocalChangesAsync(workspaceFolder, operationContext, workspaceDefinition, dataverseClient, syncInfo, cloudFlowMetadata, aiPrompts, cancellationToken, contentSaveContextOverride, overwriteRemoteChanges, approvedEnvironmentVariableOverwrites);
        }
    }
}
