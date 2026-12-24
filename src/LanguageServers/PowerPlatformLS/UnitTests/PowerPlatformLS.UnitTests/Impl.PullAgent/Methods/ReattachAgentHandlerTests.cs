namespace Microsoft.PowerPlatformLS.UnitTests.Impl.PullAgent.Methods
{
    using Microsoft.Agents.ObjectModel;
    using Microsoft.Agents.Platform.Content;
    using Microsoft.Agents.Platform.Content.Exceptions;
    using Microsoft.CommonLanguageServerProtocol.Framework;
    using Microsoft.CopilotStudio.Sync;
    using Microsoft.CopilotStudio.Sync.Dataverse;
    using Microsoft.PowerPlatformLS.Contracts.Internal.Models;
    using Microsoft.PowerPlatformLS.Impl.PullAgent;
    using Microsoft.PowerPlatformLS.Impl.PullAgent.Auth;
    using Microsoft.PowerPlatformLS.UnitTests.Impl.Language.CopilotStudio;
    using Moq;
    using System;
    using System.Collections.Generic;
    using System.Collections.Immutable;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;
    using static Microsoft.CopilotStudio.Sync.Dataverse.SyncDataverseClient;
    using Microsoft.CopilotStudio.McsCore;

    public class ReattachAgentHandlerTests
    {
        private const string TestDataPath = "TestData";
        private const string WorkspacePath = "Workspace/LocalWorkspace";
        private const string TopicsPath = "topics/Goodbye.mcs.yml";
        private const string EnvironmentId = "TestEnvironment";
        private const string AccountId = "testAccount";
        private const string AccountEmail = "testEmail";
        private const string DataverseUrl = "https://test.crm.dynamics.com";
        private const string AgentManagementUrl = "https://test.gateway.prod.island.powerapps.com";
        private const string SolutionName = "TestSolution";
        private const string CopilotStudioToken = "CopilotStudioToken";
        private const string DataverseToken = "DataverseToken";

        [Fact]
        public async Task ReattachAgentValidWorkspaceCreatesNewAgentTest()
        {
            var context = CreateTestSetup();
            var synchronizer = new TestWorkspaceSynchronizer();
            var handler = TestHandlerFactory.CreateHandler(new MockDataverseClient(), synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.NotNull(response.AgentSyncInfo);
            Assert.Equal(EnvironmentId, response.AgentSyncInfo!.EnvironmentId);
            Assert.True(response.IsNewAgent);
            Assert.True(synchronizer.ReattachCalled);
            Assert.Equal(1, synchronizer.SavedSyncInfoCount);
        }

        [Fact]
        public async Task ReattachAgentRemoteAgentExistsDoesNotCreateTest()
        {
            var context = CreateTestSetup();
            var existingAgentId = Guid.NewGuid();
            var dataverseClient = new MockDataverseClientWithExistingAgent(existingAgentId);
            var handler = TestHandlerFactory.CreateHandler(dataverseClient, new TestWorkspaceSynchronizer(), CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.False(response.IsNewAgent);
            Assert.Equal(existingAgentId, response.AgentSyncInfo!.AgentId);
            Assert.False(dataverseClient.CreateNewAgentCalled);
        }

        [Fact]
        public async Task ReattachAgentRemoteCheckFindsExistingAgentWithoutChangingWorkspaceTest()
        {
            var context = CreateTestSetup();
            context.Request.AllowRetarget = true;
            context.Request.CheckRemoteAgentOnly = true;
            var dataverseClient = new MockDataverseClient();
            var synchronizer = new TestWorkspaceSynchronizerSyncInfoExists();
            var handler = TestHandlerFactory.CreateHandler(dataverseClient, synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.True(response.RemoteAgentExists);
            Assert.False(dataverseClient.CreateNewAgentCalled);
            Assert.False(synchronizer.ReattachCalled);
            Assert.Equal(0, synchronizer.SavedSyncInfoCount);
        }

        [Fact]
        public async Task ReattachAgentRemoteCheckReportsMissingAgentWithoutCreatingItTest()
        {
            var context = CreateTestSetup();
            context.Request.AllowRetarget = true;
            context.Request.CheckRemoteAgentOnly = true;
            var dataverseClient = new MockDataverseClientWithMissingAgent();
            var synchronizer = new TestWorkspaceSynchronizerSyncInfoExists();
            var handler = TestHandlerFactory.CreateHandler(dataverseClient, synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.False(response.RemoteAgentExists);
            Assert.False(dataverseClient.CreateNewAgentCalled);
            Assert.False(synchronizer.ReattachCalled);
            Assert.Equal(0, synchronizer.SavedSyncInfoCount);
        }

        [Fact]
        public async Task ReattachAgentRemoteCheckFindsAStandaloneWorkflowTheEnvironmentStillHoldsTest()
        {
            var context = CreateTestSetup();
            context.Request.AllowRetarget = true;
            context.Request.CheckRemoteAgentOnly = true;
            var workflowId = Guid.NewGuid();
            var standalone = new Mock<IStandaloneWorkflowSynchronizer>();
            standalone
                .Setup(service => service.ReadMetadataAsync(workflowId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new WorkflowMetadata { WorkflowId = workflowId, Name = "Flow" });
            var synchronizer = new TestWorkspaceSynchronizerSyncInfoExists();
            var dataverseClient = new MockDataverseClient();

            var handler = TestHandlerFactory.CreateHandler(
                dataverseClient,
                synchronizer,
                CreateOperationProvider(),
                standaloneSynchronizer: standalone.Object,
                fileAccessorFactory: CreateStandaloneWorkflowFactory(context.Request.WorkspaceUri.ToDirectoryPath(), workflowId));

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.True(response.RemoteAgentExists);
            Assert.False(synchronizer.ReattachCalled);
            Assert.Equal(0, synchronizer.SavedSyncInfoCount);
        }

        [Fact]
        public async Task ReattachAgentRemoteCheckReportsAStandaloneWorkflowTheEnvironmentNoLongerHoldsTest()
        {
            var context = CreateTestSetup();
            context.Request.AllowRetarget = true;
            context.Request.CheckRemoteAgentOnly = true;
            var workflowId = Guid.NewGuid();
            var standalone = new Mock<IStandaloneWorkflowSynchronizer>();
            standalone
                .Setup(service => service.ReadMetadataAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((WorkflowMetadata?)null);

            var handler = TestHandlerFactory.CreateHandler(
                new MockDataverseClient(),
                new TestWorkspaceSynchronizerSyncInfoExists(),
                CreateOperationProvider(),
                standaloneSynchronizer: standalone.Object,
                fileAccessorFactory: CreateStandaloneWorkflowFactory(context.Request.WorkspaceUri.ToDirectoryPath(), workflowId));

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.False(response.RemoteAgentExists);
        }

        [Fact]
        public async Task ReattachAgentRemoteCheckDoesNotProbeTheAgentRecordForAStandaloneWorkflowTest()
        {
            var context = CreateTestSetup();
            context.Request.AllowRetarget = true;
            context.Request.CheckRemoteAgentOnly = true;
            var workflowId = Guid.NewGuid();
            var standalone = new Mock<IStandaloneWorkflowSynchronizer>();
            standalone
                .Setup(service => service.ReadMetadataAsync(workflowId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new WorkflowMetadata { WorkflowId = workflowId, Name = "Flow" });
            var dataverseClient = new MockDataverseClient();

            var handler = TestHandlerFactory.CreateHandler(
                dataverseClient,
                new TestWorkspaceSynchronizerSyncInfoExists(),
                CreateOperationProvider(),
                standaloneSynchronizer: standalone.Object,
                fileAccessorFactory: CreateStandaloneWorkflowFactory(context.Request.WorkspaceUri.ToDirectoryPath(), workflowId));

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.True(response.RemoteAgentExists);
            Assert.False(dataverseClient.GetAgentInfoCalled);
        }

        private static Microsoft.CopilotStudio.McsCore.InMemoryFileAccessorFactory CreateStandaloneWorkflowFactory(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, Guid workflowId)
        {
            var factory = new Microsoft.CopilotStudio.McsCore.InMemoryFileAccessorFactory();
            var accessor = factory.Create(workspaceFolder);

            Write(accessor, WorkflowWorkspace.ProjectFileName, "workflowProjectVersion: 1\n");
            Write(accessor, $"workflows/Flow-{workflowId:D}/workflow.json", "{}");
            Write(accessor, $"workflows/Flow-{workflowId:D}/metadata.yml", $"workflowId: {workflowId:D}\nname: Flow\n");

            return factory;
        }

        private static void Write(Microsoft.CopilotStudio.McsCore.IFileAccessor accessor, string path, string content)
        {
            using var stream = accessor.OpenWrite(new Microsoft.CopilotStudio.McsCore.AgentFilePath(path));
            using var writer = new StreamWriter(stream);
            writer.Write(content);
        }

        [Fact]
        public async Task ReattachAgentRemoteCheckIgnoresInvalidLocalSchemaTest()
        {
            var source = Path.GetFullPath(Path.Combine(TestDataPath, WorkspacePath));
            var temporaryWorkspace = Path.Combine(Path.GetTempPath(), $"reattach-remote-check-{Guid.NewGuid()}");
            CopyDirectory(source, temporaryWorkspace);
            try
            {
                var settingsPath = Path.Combine(temporaryWorkspace, "settings.mcs.yml");
                var settings = await File.ReadAllTextAsync(settingsPath);
                await File.WriteAllTextAsync(settingsPath, settings.Replace("schemaName: cree9_agent", "schemaName: invalid schema"));

                var context = CreateTestSetup(temporaryWorkspace);
                context.Request.AllowRetarget = true;
                context.Request.CheckRemoteAgentOnly = true;
                var dataverseClient = new MockDataverseClient();
                var synchronizer = new TestWorkspaceSynchronizerSyncInfoExists();
                var handler = TestHandlerFactory.CreateHandler(dataverseClient, synchronizer, CreateOperationProvider());

                var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

                Assert.Equal(200, response.Code);
                Assert.True(response.RemoteAgentExists);
                Assert.False(dataverseClient.CreateNewAgentCalled);
                Assert.Equal(0, synchronizer.SavedSyncInfoCount);
            }
            finally
            {
                Directory.Delete(temporaryWorkspace, recursive: true);
            }
        }

        [Fact]
        public async Task ReattachAgentAlreadyConnectedReturns400Test()
        {
            var context = CreateTestSetup();
            var handler = TestHandlerFactory.CreateHandler(new MockDataverseClient(), new TestWorkspaceSynchronizerSyncInfoExists(), CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(400, response.Code);
            Assert.Contains("already connected", response.Message);
            Assert.Equal(Guid.Empty, response.AgentSyncInfo?.AgentId);
            Assert.False(response.IsNewAgent);
        }

        [Fact]
        public async Task ReattachAgentAlreadyConnectedMessageDoesNotLeakUrlTest()
        {
            var context = CreateTestSetup();
            var handler = TestHandlerFactory.CreateHandler(new MockDataverseClient(), new TestWorkspaceSynchronizerSyncInfoExists(), CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(400, response.Code);
            Assert.DoesNotContain(DataverseUrl, response.Message);
            Assert.DoesNotContain(AgentManagementUrl, response.Message);
        }

        [Fact]
        public async Task ReattachAgentInvalidDirectoryReturns400Test()
        {
            var context = CreateTestSetup("Workspace/InvalidWorkspace");
            var dataverseClient = new MockDataverseClient();
            var synchronizer = new TestWorkspaceSynchronizer();
            var handler = TestHandlerFactory.CreateHandler(dataverseClient, synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.NotEqual(200, response.Code);
            Assert.Equal(Guid.Empty, response.AgentSyncInfo?.AgentId);
            Assert.NotNull(response.Message);
        }

        [Fact]
        public async Task ReattachAgentCreateAgentFailureTest()
        {
            var context = CreateTestSetup();
            var failingClient = new Mock<ISyncDataverseClient>();
            failingClient.Setup(c => c.GetAgentIdBySchemaNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Guid.Empty);
            failingClient.Setup(c => c.CreateNewAgentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<AuthoringShape>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("Dataverse failure!"));
            var synchronizer = new TestWorkspaceSynchronizer();
            var handler = TestHandlerFactory.CreateHandler(failingClient.Object, synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.NotEqual(200, response.Code);
            Assert.Equal(Guid.Empty, response.AgentSyncInfo?.AgentId);
            Assert.Equal(0, synchronizer.SavedSyncInfoCount);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ReattachAgentMissingEnvironmentVariablesReturns400BeforeChangingAnythingTest(bool retarget)
        {
            var context = CreateTestSetup();
            context.Request.AllowRetarget = retarget;
            context.Request.ConflictResolution = RetargetConflictResolution.ReuseExisting;
            var dataverseClient = new MockDataverseClient();
            var synchronizer = retarget ? new TestWorkspaceSynchronizerSyncInfoExists() : new TestWorkspaceSynchronizer();
            var validator = new Mock<IEnvironmentVariableDependencyValidator>();
            validator
                .Setup(v => v.ValidateEnvironmentVariableDependenciesAsync(It.IsAny<Microsoft.CopilotStudio.McsCore.DirectoryPath>(), It.IsAny<DefinitionBase>(), retarget, dataverseClient, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new EnvironmentVariableDependencyCheck(ImmutableArray.Create(new WorkspaceDiagnostic(TopicsPath, "Environment variable 'cr9f2_shared' does not exist in the target environment.", 0, 0, WorkspaceDiagnosticKind.MissingDependency)), ImmutableArray<string>.Empty));
            var handler = TestHandlerFactory.CreateHandler(dataverseClient, synchronizer, CreateOperationProvider(), environmentVariableDependencyValidator: validator.Object);

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(400, response.Code);
            Assert.StartsWith("1 workspace file uses environment variables that are missing in the target environment:", response.Message, StringComparison.Ordinal);
            Assert.Contains($"<pii type=\"WORKSPACE FILE DETAILS\" encoded=\"true\">{TopicsPath}</pii>", response.Message, StringComparison.Ordinal);
            validator.Verify(v => v.ValidateEnvironmentVariableDependenciesAsync(It.IsAny<Microsoft.CopilotStudio.McsCore.DirectoryPath>(), It.IsAny<DefinitionBase>(), retarget, dataverseClient, It.IsAny<CancellationToken>()), Times.Once);
            Assert.False(dataverseClient.CreateNewAgentCalled);
            Assert.False(synchronizer.ReattachCalled);
            Assert.Equal(0, synchronizer.ResetRemoteBindingStateCount);
            Assert.Equal(0, synchronizer.PersistRetargetBackupCount);
            Assert.Equal(0, synchronizer.SavedSyncInfoCount);
        }

        [Theory]
        [InlineData(false, new string[0])]
        [InlineData(true, new string[0])]
        [InlineData(false, new[] { "cr9f2_one" })]
        public async Task ReattachAgentUnapprovedEnvironmentVariableOverwritesAskForApprovalBeforeChangingAnythingTest(bool retarget, string[] approvedOverwrites)
        {
            var context = CreateTestSetup();
            context.Request.AllowRetarget = retarget;
            context.Request.ConflictResolution = RetargetConflictResolution.ReuseExisting;
            context.Request.ApprovedEnvironmentVariableOverwrites = [.. approvedOverwrites];
            var dataverseClient = new MockDataverseClient();
            var synchronizer = retarget ? new TestWorkspaceSynchronizerSyncInfoExists() : new TestWorkspaceSynchronizer();
            var handler = TestHandlerFactory.CreateHandler(dataverseClient, synchronizer, CreateOperationProvider(), environmentVariableDependencyValidator: CreateOverwritingValidator(dataverseClient, "cr9f2_one", "cr9f2_two"));

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.Equal(new[] { "cr9f2_one", "cr9f2_two" }, response.EnvironmentVariableOverwrites);
            Assert.False(dataverseClient.CreateNewAgentCalled);
            Assert.False(synchronizer.ReattachCalled);
            Assert.Equal(0, synchronizer.ResetRemoteBindingStateCount);
            Assert.Equal(0, synchronizer.PersistRetargetBackupCount);
            Assert.Equal(0, synchronizer.SavedSyncInfoCount);
        }

        [Fact]
        public async Task ReattachAgentApprovedEnvironmentVariableOverwritesProceedTest()
        {
            var context = CreateTestSetup();
            context.Request.ApprovedEnvironmentVariableOverwrites = ["CR9F2_ONE", "cr9f2_two"];
            var dataverseClient = new MockDataverseClient();
            var synchronizer = new TestWorkspaceSynchronizer();
            var handler = TestHandlerFactory.CreateHandler(dataverseClient, synchronizer, CreateOperationProvider(), environmentVariableDependencyValidator: CreateOverwritingValidator(dataverseClient, "cr9f2_one", "cr9f2_two"));

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.Empty(response.EnvironmentVariableOverwrites);
            Assert.True(dataverseClient.CreateNewAgentCalled);
            Assert.True(synchronizer.ReattachCalled);
            Assert.Equal(1, synchronizer.SavedSyncInfoCount);
        }

        private static IEnvironmentVariableDependencyValidator CreateOverwritingValidator(ISyncDataverseClient dataverseClient, params string[] overwrittenSchemaNames)
        {
            var validator = new Mock<IEnvironmentVariableDependencyValidator>();
            validator
                .Setup(v => v.ValidateEnvironmentVariableDependenciesAsync(It.IsAny<Microsoft.CopilotStudio.McsCore.DirectoryPath>(), It.IsAny<DefinitionBase>(), It.IsAny<bool>(), dataverseClient, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new EnvironmentVariableDependencyCheck(ImmutableArray<WorkspaceDiagnostic>.Empty, [.. overwrittenSchemaNames]));
            return validator.Object;
        }

        [Fact]
        public async Task ReattachAgentDoesNotBindConnectionsTest()
        {
            var context = CreateTestSetup();
            var dataverseClient = new MockDataverseClient();
            var handler = TestHandlerFactory.CreateHandler(dataverseClient, new TestWorkspaceSynchronizer(), CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.Empty(dataverseClient.BindConnectionReferenceCalls);
        }

        [Fact]
        public async Task ReattachAgentClearsComponentSyncBaselinesTest()
        {
            var context = CreateTestSetup();
            var synchronizer = new TestWorkspaceSynchronizer();
            var handler = TestHandlerFactory.CreateHandler(new MockDataverseClient(), synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.Equal(1, synchronizer.ClearComponentSyncBaselinesCount);
        }

        [Fact]
        public async Task ReattachAgentUploadsWorkflowsWithDraftWhenConnectionReferencesExistModeTest()
        {
            var context = CreateTestSetup();
            var synchronizer = new TestWorkspaceSynchronizerRecordingActivation();
            var handler = TestHandlerFactory.CreateHandler(new MockDataverseClient(), synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.Equal(WorkflowActivationMode.DraftWhenConnectionReferencesExist, synchronizer.CapturedActivationMode);
        }

        [Fact]
        public async Task ReattachAgentUploadsLocalConnectorsAndProvisionsConnectionReferencesTest()
        {
            var context = CreateTestSetup();
            var synchronizer = new TestWorkspaceSynchronizerProvisionTracking();
            var handler = TestHandlerFactory.CreateHandler(new MockDataverseClient(), synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.True(synchronizer.ConnectorPushOverwroteRemoteChanges);
            Assert.True(synchronizer.ProvisionConnectionReferencesCalled);
        }

        [Theory]
        [InlineData("https://attacker.example", AgentManagementUrl)]
        [InlineData("not a url", AgentManagementUrl)]
        [InlineData(DataverseUrl, "https://attacker.example")]
        [InlineData(DataverseUrl, "not a url")]
        public async Task ReattachAgentUntrustedEndpointChangesNothingTest(string dataverseUrl, string agentManagementUrl)
        {
            var context = CreateTestSetup();
            context.Request.EnvironmentInfo.DataverseUrl = dataverseUrl;
            context.Request.EnvironmentInfo.AgentManagementUrl = agentManagementUrl;
            var dataverseClient = new MockDataverseClient();
            var synchronizer = new TestWorkspaceSynchronizerProvisionTracking();
            var handler = TestHandlerFactory.CreateHandler(dataverseClient, synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(400, response.Code);
            Assert.False(dataverseClient.CreateNewAgentCalled);
            Assert.False(dataverseClient.CreateComponentCollectionCalled);
            Assert.False(dataverseClient.GetAgentInfoCalled);
            Assert.Empty(dataverseClient.WorkflowCalls);
            Assert.Null(synchronizer.ConnectorPushOverwroteRemoteChanges);
            Assert.False(synchronizer.ProvisionConnectionReferencesCalled);
            Assert.Equal(0, synchronizer.UpsertWorkflowCallCount);
            Assert.Equal(0, synchronizer.UpsertAIPromptCallCount);
            Assert.Equal(0, synchronizer.ClearComponentSyncBaselinesCount);
            Assert.False(synchronizer.ReattachCalled);
            Assert.Equal(0, synchronizer.SavedSyncInfoCount);
        }

        [Theory]
        [InlineData("")]
        [InlineData(" ")]
        public async Task ReattachAgentWithoutAnAgentManagementEndpointBindsTheWorkspaceWithoutOneTest(string agentManagementUrl)
        {
            var context = CreateTestSetup();
            context.Request.EnvironmentInfo.AgentManagementUrl = agentManagementUrl;
            var synchronizer = new TestWorkspaceSynchronizer();
            var handler = TestHandlerFactory.CreateHandler(new MockDataverseClient(), synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.Null(response.AgentSyncInfo!.AgentManagementEndpoint);
            Assert.Equal(1, synchronizer.SavedSyncInfoCount);
        }

        [Fact]
        public async Task ReattachAgentPublishesLocalPromptsOverTheCloudCopyTest()
        {
            var context = CreateTestSetup();
            var synchronizer = new TestWorkspaceSynchronizer();
            var handler = TestHandlerFactory.CreateHandler(new MockDataverseClient(), synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.True(synchronizer.PromptUpsertOverwroteRemoteChanges);
        }

        [Fact]
        public async Task ReattachAgentDataverseBadRequestTest()
        {
            var context = CreateTestSetup();
            var mockLogger = new Mock<ILspLogger>();
            var synchronizer = new TestWorkspaceSynchronizerThrowingWorkflow(
                new DataverseBadRequestException("BadRequest", "400", Guid.NewGuid().ToString(), "Invalid workflow", null));
            var handler = TestHandlerFactory.CreateHandler(new MockDataverseClient(), synchronizer, CreateOperationProvider(), mockLogger.Object);

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(400, response.Code);
            Assert.Contains("BadRequest", response.Message);
            mockLogger.Verify(l => l.LogException(It.IsAny<Exception>(), It.IsAny<string>()), Times.Once);
        }

        [Fact]
        public async Task ReattachAgentWithExceptionTest()
        {
            var context = CreateTestSetup();
            var synchronizer = new TestWorkspaceSynchronizerThrowingWorkflow(new InvalidOperationException("invalid operation exception"));
            var handler = TestHandlerFactory.CreateHandler(new MockDataverseClient(), synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(400, response.Code);
            Assert.Contains("exception", response.Message);
        }

        [Fact]
        public async Task ReattachAgent_NonCliTemplate_ProceedsAsClassicTest()
        {
            // Issue #292: a classic agent created from a non-default gallery template has no native
            // CLI evidence, so it is Classic/Supported. Reattach proceeds and creates the new agent
            // instead of failing closed - the template is a template, not an authoring shape.
            var context = CreateTestSetup("Workspace/UnrecognizedTemplateWorkspace");
            var handler = TestHandlerFactory.CreateHandler(new MockDataverseClient(), new TestWorkspaceSynchronizer(), CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.True(response.IsNewAgent);
        }

        [Fact]
        public async Task ReattachAgent_ComponentCollectionRoot_NotBlockedByGateTest()
        {
            var dir = Path.GetFullPath(Path.Combine(TestDataPath, "WorkspaceWithCC"));
            var world = new World(dir);
            var ccDir = Path.Combine(dir, "MyCC333");
            var workspace = world.GetWorkspace(ccDir);
            var doc = workspace.GetDocumentOrThrow(new AgentFilePath("collection.mcs.yml"));
            var requestContext = world.GetRequestContext(doc, 0);

            var request = new ReattachAgentRequest
            {
                WorkspaceUri = new Uri(ccDir),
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

            var dataverseClient = new MockDataverseClient();
            var synchronizer = new TestWorkspaceSynchronizer();
            var handler = TestHandlerFactory.CreateHandler(dataverseClient, synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(request, requestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.True(response.IsNewAgent);
            Assert.True(dataverseClient.CreateComponentCollectionCalled);
            Assert.False(dataverseClient.CreateNewAgentCalled);
            Assert.Null(response.AgentSyncInfo!.AgentId);
            Assert.NotNull(response.AgentSyncInfo.ComponentCollectionId);
            Assert.Equal(0, synchronizer.UpsertWorkflowCallCount);
            Assert.Equal(0, synchronizer.UpsertAIPromptCallCount);
        }

        [Fact]
        public async Task ReattachAgent_ComponentCollectionReusesExistingCloudCollection_StillRequiresLocalPush()
        {
            var dir = Path.GetFullPath(Path.Combine(TestDataPath, "WorkspaceWithCC"));
            var world = new World(dir);
            var ccDir = Path.Combine(dir, "MyCC333");
            var workspace = world.GetWorkspace(ccDir);
            var doc = workspace.GetDocumentOrThrow(new AgentFilePath("collection.mcs.yml"));
            var requestContext = world.GetRequestContext(doc, 0);

            var request = new ReattachAgentRequest
            {
                WorkspaceUri = new Uri(ccDir),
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

            var dataverseClient = new ReusedComponentCollectionMockDataverseClient(Guid.NewGuid());
            var synchronizer = new TestWorkspaceSynchronizer();
            var handler = TestHandlerFactory.CreateHandler(dataverseClient, synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(request, requestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.False(response.IsNewAgent);
            Assert.False(dataverseClient.CreateComponentCollectionCalled);
            Assert.True(response.RequiresLocalPush);
            Assert.NotNull(response.AgentSyncInfo!.ComponentCollectionId);
        }

        private sealed class ReusedComponentCollectionMockDataverseClient : MockDataverseClient
        {
            private readonly Guid _existingComponentCollectionId;

            public ReusedComponentCollectionMockDataverseClient(Guid existingComponentCollectionId)
            {
                _existingComponentCollectionId = existingComponentCollectionId;
            }

            public override Task<Guid> GetComponentCollectionIdBySchemaNameAsync(string schemaName, CancellationToken cancellationToken)
                => Task.FromResult(_existingComponentCollectionId);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SyncWorkspaceAsyncTest(bool updateWorkspaceDirectory)
        {
            var context = CreateTestSetup();
            var synchronizer = new TestWorkspaceSynchronizer();

            var operationContext = await CreateOperationProvider().GetAsync(new AgentSyncInfo
            {
                AgentId = Guid.NewGuid(),
                EnvironmentId = EnvironmentId,
                DataverseEndpoint = new Uri(DataverseUrl),
                AgentManagementEndpoint = new Uri(AgentManagementUrl),
                AccountInfo = new AccountInfo
                {
                    AccountId = AccountId,
                    TenantId = Guid.NewGuid(),
                    AccountEmail = AccountEmail
                },
                SolutionVersions = new SolutionInfo
                {
                    CopilotStudioSolutionVersion = new Version(1, 0, 0, 0)
                },
            });

            var syncInfo = await synchronizer.SyncWorkspaceAsync(
                new Microsoft.CopilotStudio.McsCore.DirectoryPath(WorkspacePath),
                operationContext,
                changeToken: "token",
                updateWorkspaceDirectory: updateWorkspaceDirectory,
                new MockDataverseClient(),
                new AgentSyncInfo { AgentId = Guid.NewGuid() },
                null,
                cancellationToken: CancellationToken.None
            );

            Assert.NotNull(syncInfo);
            Assert.NotNull(syncInfo.Definition);
            Assert.NotNull(syncInfo.Changeset);
            Assert.True(synchronizer.ReattachCalled);
        }

        [Fact]
        public async Task ReattachAgentRetargetReuseExistingPushesAndResetsTest()
        {
            var context = CreateTestSetup();
            context.Request.AllowRetarget = true;
            context.Request.ConflictResolution = RetargetConflictResolution.ReuseExisting;
            var existingAgentId = Guid.NewGuid();
            var dataverseClient = new MockDataverseClientWithExistingAgent(existingAgentId);
            var synchronizer = new TestWorkspaceSynchronizerSyncInfoExists();
            var handler = TestHandlerFactory.CreateHandler(dataverseClient, synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.False(response.IsNewAgent);
            Assert.True(response.RequiresLocalPush);
            Assert.Equal(existingAgentId, response.AgentSyncInfo!.AgentId);
            Assert.False(dataverseClient.CreateNewAgentCalled);
            Assert.Equal(1, synchronizer.ResetRemoteBindingStateCount);
            Assert.Equal(1, synchronizer.PersistRetargetBackupCount);
        }

        [Fact]
        public async Task ReattachAgentRetargetSchemaConflictReturnsConflictTest()
        {
            var context = CreateTestSetup();
            context.Request.AllowRetarget = true;
            context.Request.ConflictResolution = RetargetConflictResolution.Prompt;
            var dataverseClient = new MockDataverseClientWithExistingAgent(Guid.NewGuid());
            var synchronizer = new TestWorkspaceSynchronizerSyncInfoExists();
            var handler = TestHandlerFactory.CreateHandler(dataverseClient, synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.True(response.SchemaConflict);
            Assert.False(dataverseClient.CreateNewAgentCalled);
            Assert.Equal(0, synchronizer.SavedSyncInfoCount);
            Assert.Equal(0, synchronizer.ResetRemoteBindingStateCount);
        }

        [Fact]
        public async Task ReattachAgentUnattachedDoesNotResetTest()
        {
            var context = CreateTestSetup();
            var synchronizer = new TestWorkspaceSynchronizer();
            var handler = TestHandlerFactory.CreateHandler(new MockDataverseClient(), synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.Equal(0, synchronizer.ResetRemoteBindingStateCount);
            Assert.True(response.RequiresLocalPush);
        }

        [Fact]
        public async Task ReattachAgentRetargetFailureRestoresBindingTest()
        {
            var context = CreateTestSetup();
            context.Request.AllowRetarget = true;
            var synchronizer = new TestWorkspaceSynchronizerThrowingRetarget(new InvalidOperationException("retarget step failed"));
            var handler = TestHandlerFactory.CreateHandler(new MockDataverseClient(), synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.NotEqual(200, response.Code);
            Assert.Equal(1, synchronizer.ResetRemoteBindingStateCount);
            Assert.Equal(1, synchronizer.RestoreRemoteBindingStateCount);
            Assert.Equal(1, synchronizer.ClearRetargetBackupCount);
            Assert.Equal(0, synchronizer.SavedSyncInfoCount);
        }

        [Fact]
        public async Task ReattachAgentRetargetPersistBackupFailureRestoresBindingTest()
        {
            var context = CreateTestSetup();
            context.Request.AllowRetarget = true;
            var synchronizer = new TestWorkspaceSynchronizerThrowingPersistBackup(new InvalidOperationException("persist backup failed"));
            var handler = TestHandlerFactory.CreateHandler(new MockDataverseClient(), synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.NotEqual(200, response.Code);
            Assert.Equal(1, synchronizer.ResetRemoteBindingStateCount);
            Assert.Equal(1, synchronizer.RestoreRemoteBindingStateCount);
            Assert.Equal(1, synchronizer.ClearRetargetBackupCount);
            Assert.Equal(0, synchronizer.SavedSyncInfoCount);
        }

        [Fact]
        public async Task ReattachAgentRetargetConnectorNotSavedRestoresBindingAndReportsWhyTest()
        {
            var context = CreateTestSetup();
            context.Request.AllowRetarget = true;
            var synchronizer = new TestWorkspaceSynchronizerFailingConnector();
            var handler = TestHandlerFactory.CreateHandler(new MockDataverseClient(), synchronizer, CreateOperationProvider());

            var response = await handler.HandleRequestAsync(context.Request, context.RequestContext, CancellationToken.None);

            Assert.Equal(400, response.Code);
            Assert.Equal("<pii type=\"CONNECTOR ERROR DETAILS\" encoded=\"true\">Failed to push custom connector 'Contoso': Bad request.</pii>", response.Message);
            Assert.Equal(1, synchronizer.RestoreRemoteBindingStateCount);
            Assert.Equal(1, synchronizer.ClearRetargetBackupCount);
            Assert.Equal(0, synchronizer.UpsertWorkflowCallCount);
            Assert.Equal(0, synchronizer.UpsertAIPromptCallCount);
            Assert.False(synchronizer.ReattachCalled);
            Assert.Equal(0, synchronizer.SavedSyncInfoCount);
        }

        [Fact]
        public async Task FinalizeRetarget_WhenPushFailedAndBackupRestored_ReportsRolledBack()
        {
            var context = CreateTestSetup();
            var retarget = new Mock<IWorkspaceRetargetService>();
            retarget.Setup(r => r.FinalizeRetarget(It.IsAny<DirectoryPath>(), It.IsAny<bool>())).Returns(true);
            var handler = new FinalizeRetargetHandler(retarget.Object, new Mock<ILspLogger>().Object);

            var request = new FinalizeRetargetRequest { WorkspaceUri = context.Request.WorkspaceUri, PushSucceeded = false };
            var response = await handler.HandleRequestAsync(request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.True(response.RolledBack);
            retarget.Verify(r => r.FinalizeRetarget(It.IsAny<DirectoryPath>(), false), Times.Once);
        }

        [Fact]
        public async Task FinalizeRetarget_WhenPushSucceeded_DoesNotReportRolledBack()
        {
            var context = CreateTestSetup();
            var retarget = new Mock<IWorkspaceRetargetService>();
            retarget.Setup(r => r.FinalizeRetarget(It.IsAny<DirectoryPath>(), It.IsAny<bool>())).Returns(true);
            var handler = new FinalizeRetargetHandler(retarget.Object, new Mock<ILspLogger>().Object);

            var request = new FinalizeRetargetRequest { WorkspaceUri = context.Request.WorkspaceUri, PushSucceeded = true };
            var response = await handler.HandleRequestAsync(request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.False(response.RolledBack);
            retarget.Verify(r => r.FinalizeRetarget(It.IsAny<DirectoryPath>(), true), Times.Once);
        }

        [Fact]
        public async Task FinalizeRetarget_WhenNoBackupExists_DoesNotReportRolledBack()
        {
            var context = CreateTestSetup();
            var retarget = new Mock<IWorkspaceRetargetService>();
            retarget.Setup(r => r.FinalizeRetarget(It.IsAny<DirectoryPath>(), It.IsAny<bool>())).Returns(false);
            var handler = new FinalizeRetargetHandler(retarget.Object, new Mock<ILspLogger>().Object);

            var request = new FinalizeRetargetRequest { WorkspaceUri = context.Request.WorkspaceUri, PushSucceeded = false };
            var response = await handler.HandleRequestAsync(request, context.RequestContext, CancellationToken.None);

            Assert.Equal(200, response.Code);
            Assert.False(response.RolledBack);
        }

        [Fact]
        public async Task FinalizeRetarget_WhenServiceThrows_ReturnsErrorResponse()
        {
            var context = CreateTestSetup();
            var retarget = new Mock<IWorkspaceRetargetService>();
            retarget.Setup(r => r.FinalizeRetarget(It.IsAny<DirectoryPath>(), It.IsAny<bool>())).Throws(new InvalidOperationException("finalize failed"));
            var handler = new FinalizeRetargetHandler(retarget.Object, new Mock<ILspLogger>().Object);

            var request = new FinalizeRetargetRequest { WorkspaceUri = context.Request.WorkspaceUri, PushSucceeded = false };
            var response = await handler.HandleRequestAsync(request, context.RequestContext, CancellationToken.None);

            Assert.NotEqual(200, response.Code);
            Assert.False(response.RolledBack);
        }

        private ReattachAgentTestContext CreateTestSetup(string? customWorkspace = null)
        {
            var workspacePath = Path.GetFullPath(Path.Combine(TestDataPath, customWorkspace ?? WorkspacePath));
            World world;
            RequestContext requestContext;

            if (Directory.Exists(workspacePath) && File.Exists(Path.Combine(workspacePath, TopicsPath)))
            {
                world = new World(workspacePath);
                var path = Path.Combine(workspacePath, TopicsPath);
                var doc = world.GetDocument(path);
                Assert.NotNull(doc);
                requestContext = world.GetRequestContext(doc, 0);
            }
            else
            {
                world = new World();
                var doc = world.AddFile("topic2.mcs.yml");
                requestContext = world.GetRequestContext(doc, 0);
            }

            var request = new ReattachAgentRequest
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

            return new ReattachAgentTestContext
            {
                World = world,
                RequestContext = requestContext,
                Request = request
            };
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(source))
            {
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
            }

            foreach (var directory in Directory.GetDirectories(source))
            {
                CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
            }
        }

        private static IOperationContextProvider CreateOperationProvider()
        {
            var orgInfo = new CdsOrganizationInfo(
                tenantId: Guid.NewGuid(),
                cdsEndpoint: new Uri(DataverseUrl),
                pvaSolutionVersion: new Version(1, 0, 0, 0),
                dvTableSearchGlossaryAndSynonymsSolutionVersion: new Version(1, 0, 0, 0),
                dvTableSearchSolutionVersion: new Version(1, 0, 0, 0)
            );

            var reference = new BotComponentCollectionReference(
                environmentId: EnvironmentId,
                cdsId: Guid.NewGuid()
            );

            return new TestOperationContextProvider(
                new BotComponentCollectionAuthoringOperationContext(
                    impersonatedUser: null,
                    organizationInfo: orgInfo,
                    reference: reference,
                    solutionUniqueName: SolutionName
                )
            );
        }


    }

    /// <summary>
    /// Create mock Dataverse client that simulates agent creation
    /// </summary>
    internal class MockDataverseClient : ISyncDataverseClient, ISyncComponentCollectionDataverseClient, IStreamingKnowledgeFileClient
    {
        private WorkflowMetadata[]? _workflowsForAgent;

        public List<(Guid? AgentId, WorkflowMetadata Metadata, string Operation)> WorkflowCalls { get; } = new();

        public List<(Stream Content, Guid BotComponentId, string FileName)> UploadKnowledgeFileCalls { get; } = new();
        
        private Dictionary<string, ConnectionReferenceInfo> _connectionReferencesByLogicalName = new(StringComparer.OrdinalIgnoreCase);

        public void SetDataverseUrl(string dataverseUrl) { }

        public void SetWorkflowsForAgent(WorkflowMetadata[] workflows)
        {
            _workflowsForAgent = workflows;
        }

        public bool CreateNewAgentCalled { get; private set; }

        public bool CreateComponentCollectionCalled { get; private set; }

        public string? LastCreatedSchemaName { get; private set; }

        public string? LastCreatedComponentCollectionSchemaName { get; private set; }

        public virtual Task<AgentInfo> CreateNewAgentAsync(string newAgentName, string schemaName, AuthoringShape authoringShape, CancellationToken cancellationToken)
        {
            CreateNewAgentCalled = true;
            LastCreatedSchemaName = schemaName;
            var fakeAgent = new AgentInfo
            {
                AgentId = Guid.NewGuid(),
                DisplayName = newAgentName,
                IconBase64 = "icon"
            };
            return Task.FromResult(fakeAgent);
        }

        public virtual Task<ComponentCollectionInfo> CreateComponentCollectionAsync(string displayName, string schemaName, CancellationToken cancellationToken)
        {
            CreateComponentCollectionCalled = true;
            LastCreatedComponentCollectionSchemaName = schemaName;
            return Task.FromResult(new ComponentCollectionInfo
            {
                Id = Guid.NewGuid(),
                DisplayName = displayName,
                SchemaName = schemaName
            });
        }

        public virtual Task<Guid> GetAgentIdBySchemaNameAsync(string schemaName, CancellationToken cancellationToken)
        {
            return Task.FromResult(Guid.Empty);
        }

        public virtual Task<Guid> GetComponentCollectionIdBySchemaNameAsync(string schemaName, CancellationToken cancellationToken)
        {
            return Task.FromResult(Guid.Empty);
        }

        public virtual Task InstallComponentCollectionOnAgentAsync(Guid agentId, Guid componentCollectionId, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public virtual Task UninstallComponentCollectionFromAgentAsync(Guid agentId, Guid componentCollectionId, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public virtual Task<IReadOnlyList<Guid>> GetAgentIdsForComponentCollectionAsync(Guid componentCollectionId, CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<Guid>>(new List<Guid>());
        }

        public virtual Task<WorkflowMetadata[]> DownloadAllWorkflowsForAgentAsync(AgentSyncInfo syncInfo, CancellationToken cancellationToken)
        {
            return Task.FromResult(_workflowsForAgent ?? Array.Empty<WorkflowMetadata>());
        }

        public virtual Task<WorkflowResponse> InsertWorkflowAsync(Guid? agentId, WorkflowMetadata? workflowMetadata, CancellationToken cancellationToken)
        {
            if (workflowMetadata != null)
            {
                WorkflowCalls.Add((agentId, workflowMetadata, "Insert"));
            }
            return Task.FromResult(new WorkflowResponse
            {
                IsDisabled = false,
                StoredWorkflow = workflowMetadata
            });
        }

        public virtual Task<WorkflowResponse> InsertWorkflowAsync(WorkflowMetadata? workflowMetadata, CancellationToken cancellationToken) =>
            InsertWorkflowAsync(null, workflowMetadata, cancellationToken);

        public virtual Task<WorkflowMetadata?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken) => Task.FromResult<WorkflowMetadata?>(null);

        public virtual Task<SyncDataverseClient.WorkflowSummary[]> ListWorkflowsAsync(string? nameFilter, int? maximumCount, CancellationToken cancellationToken) =>
            Task.FromResult(Array.Empty<SyncDataverseClient.WorkflowSummary>());

        public virtual Task<bool> DeleteWorkflowAsync(Guid workflowId, CancellationToken cancellationToken) => Task.FromResult(false);

        public virtual Task<WorkflowResponse> UpdateWorkflowDefinitionAsync(WorkflowMetadata? workflowMetadata, CancellationToken cancellationToken) =>
            Task.FromResult(new WorkflowResponse { IsDisabled = false });

        public virtual Task<WorkflowResponse> UpdateWorkflowAsync(Guid? agentId, WorkflowMetadata? workflowMetadata, CancellationToken cancellationToken)
        {
            if (workflowMetadata != null)
            {
                WorkflowCalls.Add((agentId, workflowMetadata, "Update"));
            }
            return Task.FromResult(new WorkflowResponse
            {
                IsDisabled = false,
                StoredWorkflow = workflowMetadata
            });
        }

        public virtual Task<bool> ConnectionReferenceExistsAsync(string connectionReferenceLogicalName, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public virtual Task CreateConnectionReferenceAsync(string connectionReferenceLogicalName, string connectorId, CancellationToken cancellationToken, Guid? customConnectorRowId = null)
            => Task.CompletedTask;

        public virtual Task EnsureConnectionReferenceExistsAsync(string connectionReferenceLogicalName, string connectorId, CancellationToken cancellationToken, Guid? customConnectorRowId = null)
            => Task.CompletedTask;

        public List<(string ConnectionReferenceLogicalName, string ConnectionLogicalName, string? ConnectionDisplayName)> BindConnectionReferenceCalls { get; } = new();

        public virtual Task BindConnectionReferenceAsync(string connectionReferenceLogicalName, string connectionLogicalName, CancellationToken cancellationToken, string? connectionReferenceDisplayName = null)
        {
            BindConnectionReferenceCalls.Add((connectionReferenceLogicalName, connectionLogicalName, connectionReferenceDisplayName));
            return Task.CompletedTask;
        }

        public List<(Guid WorkflowId, bool Activate)> SetWorkflowStateCalls { get; } = new();

        public virtual Task SetWorkflowStateAsync(Guid workflowId, bool activate, CancellationToken cancellationToken)
        {
            SetWorkflowStateCalls.Add((workflowId, activate));
            return Task.CompletedTask;
        }

        public void SetConnectionReferences(ConnectionReferenceInfo[] connectionReferences)
        {
            _connectionReferencesByLogicalName = connectionReferences.ToDictionary(x => x.ConnectionReferenceLogicalName, StringComparer.OrdinalIgnoreCase);
        }

        public virtual Task<ConnectionReferenceInfo[]> GetConnectionReferencesByLogicalNamesAsync(IEnumerable<string> logicalNames, CancellationToken cancellationToken)
        {
            var result = logicalNames
                .Where(l => _connectionReferencesByLogicalName.ContainsKey(l))
                .Select(l => _connectionReferencesByLogicalName[l])
                .ToList();

            return Task.FromResult(result.ToArray());
        }

        public virtual Task<SolutionInfo> GetSolutionVersionsAsync(CancellationToken cancellationToken)
            => Task.FromResult(new SolutionInfo { CopilotStudioSolutionVersion = new Version(1, 0, 0, 0) });

        public bool GetAgentInfoCalled { get; private set; }

        public virtual Task<AgentInfo> GetAgentInfoAsync(Guid agentId, CancellationToken cancellationToken)
        {
            GetAgentInfoCalled = true;

            return Task.FromResult(new AgentInfo { AgentId = agentId });
        }

        public virtual Task DownloadKnowledgeFileAsync(string knowledgeFileFolder, BotComponentId botComponentId, string fileName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public virtual Task DownloadKnowledgeFileAsync(Stream destination, BotComponentId botComponentId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public virtual async Task UploadKnowledgeFileAsync(string knowledgeFileFolder, Guid botComponentId, string fileName, CancellationToken cancellationToken = default)
        {
            using var content = new FileStream(Path.Combine(knowledgeFileFolder, fileName), FileMode.Open, FileAccess.Read, FileShare.Read);
            await UploadKnowledgeFileAsync(content, botComponentId, fileName, cancellationToken);
        }

        public virtual Task UploadKnowledgeFileAsync(Stream content, Guid botComponentId, string fileName, CancellationToken cancellationToken = default)
        {
            UploadKnowledgeFileCalls.Add((content, botComponentId, fileName));
            return Task.CompletedTask;
        }

        public virtual Task<CustomConnectorMetadata[]> DownloadConnectorsByInternalIdsAsync(
            IEnumerable<string> connectorInternalIds,
            bool isManaged,
            CancellationToken cancellationToken)
            => Task.FromResult(Array.Empty<CustomConnectorMetadata>());

        public virtual Task<CustomConnectorMetadata[]> GetConnectorVersionsByInternalIdsAsync(
            IEnumerable<string> connectorInternalIds,
            bool isManaged,
            CancellationToken cancellationToken)
            => Task.FromResult(Array.Empty<CustomConnectorMetadata>());

        public virtual Task<CustomConnectorMetadata[]> GetConnectorsByInternalIdPrefixAsync(
            string connectorInternalIdPrefix,
            CancellationToken cancellationToken)
            => Task.FromResult(Array.Empty<CustomConnectorMetadata>());

        public virtual Task<bool> UpsertConnectorAsync(CustomConnectorMetadata connector, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public virtual Task<AIPromptMetadata[]> DownloadAllAIPromptsForAgentAsync(AgentSyncInfo syncInfo, CancellationToken cancellationToken)
            => Task.FromResult(Array.Empty<AIPromptMetadata>());

        public virtual Task<AIPromptMetadata[]> DownloadAIPromptsByModelIdsAsync(IReadOnlyCollection<Guid> aiModelIds, CancellationToken cancellationToken)
            => Task.FromResult(Array.Empty<AIPromptMetadata>());

        public virtual Task<AIPromptResponse> UpsertAIPromptAsync(Guid? agentId, AIPromptMetadata? promptMetadata, CancellationToken cancellationToken)
            => Task.FromResult(new AIPromptResponse { PromptName = promptMetadata?.Name });
    }

    internal static class TestHandlerFactory
    {
        public static ReattachAgentHandler CreateHandler(ISyncDataverseClient dataverseClient, IWorkspaceSynchronizer workspace, IOperationContextProvider opProvider, ILspLogger? logger = null, ISyncComponentCollectionDataverseClient? componentCollectionDataverseClient = null, IStandaloneWorkflowSynchronizer? standaloneSynchronizer = null, Microsoft.CopilotStudio.McsCore.IFileAccessorFactory? fileAccessorFactory = null, IEnvironmentVariableDependencyValidator? environmentVariableDependencyValidator = null)
        {
            var mockAuthProvider = new Mock<ISyncAuthProvider>();
            mockAuthProvider.Setup(a => a.AcquireTokenAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>())).ReturnsAsync("mock-token");
            var accessor = new LspDataverseHttpClientAccessor(mockAuthProvider.Object);
            return new ReattachAgentHandler(
                new Mock<IIslandControlPlaneService>().Object,
                workspace,
                (IWorkspaceRetargetService)workspace,
                environmentVariableDependencyValidator ?? Mock.Of<IEnvironmentVariableDependencyValidator>(),
                new TestTokenManager(),
                dataverseClient,
                componentCollectionDataverseClient ?? dataverseClient as ISyncComponentCollectionDataverseClient ?? Mock.Of<ISyncComponentCollectionDataverseClient>(),
                accessor,
                standaloneSynchronizer ?? Mock.Of<IStandaloneWorkflowSynchronizer>(),
                fileAccessorFactory ?? new Microsoft.CopilotStudio.McsCore.FileAccessorFactory(),
                opProvider,
                logger ?? new Mock<ILspLogger>().Object);
        }
    }

    internal class TestTokenManager : ITokenManager
    {
        public void SetTokens(string dataverseToken, string copilotStudioToken)
        {
        }
    }

    internal class TestWorkspaceSynchronizer : IWorkspaceSynchronizer, IConnectionManagementService, IWorkflowActivationService, IWorkspaceRetargetService
    {
        public bool ReattachCalled { get; private set; } = false;

        public int SavedSyncInfoCount { get; private set; }

        public virtual bool IsSyncInfoAvailable(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder) => false;

        public Task<AgentSyncInfo> GetSyncInfoAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder)
        {
            return Task.FromResult(new AgentSyncInfo
            {
                AgentId = Guid.NewGuid(),
                EnvironmentId = "TestEnv",
                DataverseEndpoint = new Uri("https://test.crm.dynamics.com"),
                AgentManagementEndpoint = new Uri("https://test.gateway.prod.island.powerapps.com"),
                AccountInfo = new AccountInfo
                {
                    AccountId = "testAccount",
                    TenantId = Guid.NewGuid(),
                    AccountEmail = "test@test.com"
                },
                SolutionVersions = new SolutionInfo
                {
                    CopilotStudioSolutionVersion = new Version(1, 0, 0, 0)
                },
            });
        }

        public virtual Task SaveSyncInfoAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, AgentSyncInfo connectionDetails)
        {
            SavedSyncInfoCount++;
            return Task.CompletedTask;
        }

        public int ClearComponentSyncBaselinesCount { get; private set; }

        public virtual void ClearComponentSyncBaselines(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder)
        {
            ClearComponentSyncBaselinesCount++;
        }

        public int ResetRemoteBindingStateCount { get; private set; }

        public virtual RemoteBindingSnapshot ResetRemoteBindingState(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder)
        {
            ResetRemoteBindingStateCount++;
            return RemoteBindingSnapshot.Empty;
        }

        public int RestoreRemoteBindingStateCount { get; private set; }

        public virtual void RestoreRemoteBindingState(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, RemoteBindingSnapshot snapshot)
        {
            RestoreRemoteBindingStateCount++;
        }

        public int PersistRetargetBackupCount { get; private set; }

        public virtual void PersistRetargetBackup(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, RemoteBindingSnapshot snapshot)
        {
            PersistRetargetBackupCount++;
        }

        public int FinalizeRetargetCount { get; private set; }

        public bool? LastFinalizePushSucceeded { get; private set; }

        public virtual bool FinalizeRetarget(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, bool pushSucceeded)
        {
            FinalizeRetargetCount++;
            LastFinalizePushSucceeded = pushSucceeded;
            return true;
        }

        public int ClearRetargetBackupCount { get; private set; }

        public virtual void ClearRetargetBackup(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder)
        {
            ClearRetargetBackupCount++;
        }

        public Task<(PvaComponentChangeSet, ImmutableArray<Change>)> GetLocalChangesAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, DefinitionBase workspaceDefinition, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, CancellationToken cancellationToken)
        {
            return Task.FromResult((new PvaComponentChangeSet(Enumerable.Empty<BotComponentChange>(), null, "token"), ImmutableArray<Change>.Empty));
        }

        public Task<(PvaComponentChangeSet, ImmutableArray<Change>)> GetLocalChangesAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, DefinitionBase workspaceDefinition, CancellationToken cancellationToken)
        {
            return Task.FromResult((new PvaComponentChangeSet(Enumerable.Empty<BotComponentChange>(), null, "token"), ImmutableArray<Change>.Empty));
        }

        public Task<(PvaComponentChangeSet, ImmutableArray<Change>)> GetStandaloneWorkflowRemoteChangesAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, Func<Guid, CancellationToken, Task<Microsoft.CopilotStudio.Sync.Dataverse.SyncDataverseClient.WorkflowMetadata?>> readWorkflow, CancellationToken cancellationToken)
        {
            return Task.FromResult((new PvaComponentChangeSet(Enumerable.Empty<BotComponentChange>(), null, "token"), ImmutableArray<Change>.Empty));
        }

        public DiscardResult DiscardStandaloneWorkflowChanges(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, IReadOnlyCollection<Change> changes) => new();

        public Task<(ImmutableArray<Change> Changes, ImmutableArray<Change> UnreadableChanges)> GetStandaloneWorkflowChangesForDiscardAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, CancellationToken cancellationToken)
        {
            return Task.FromResult((ImmutableArray<Change>.Empty, ImmutableArray<Change>.Empty));
        }

        public DiscardResult DiscardLocalChanges(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, IReadOnlyCollection<Change> changes)
        {
            return new DiscardResult();
        }

        public DiscardResult DiscardLocalChanges(
            Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder,
            DefinitionBase workspaceDefinition,
            IReadOnlyCollection<Change> changes)
        {
            return new DiscardResult();
        }

        public Task<(PvaComponentChangeSet, ImmutableArray<Change>)> GetRemoteChangesAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, AuthoringOperationContextBase operationContext, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, CancellationToken cancellationToken)
        {
            return Task.FromResult((new PvaComponentChangeSet(Enumerable.Empty<BotComponentChange>(), null, "token"), ImmutableArray<Change>.Empty));
        }

        public Task CloneChangesAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, ReferenceTracker referenceTracker, AuthoringOperationContextBase operationContext, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task ApplyTouchupsAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, ReferenceTracker referenceTracker, CancellationToken cancellation)
            => Task.CompletedTask;

        public Task<DefinitionBase> PullExistingChangesAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, AuthoringOperationContextBase operationContext, DefinitionBase localWorkspaceDefinition, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, CancellationToken cancellationToken, bool downloadAllKnowledgeFiles = false, ICollection<WorkspaceDiagnostic>? conflicts = null, DeletedKnowledgeFileEdits deletedKnowledgeFileEdits = DeletedKnowledgeFileEdits.Keep, ImmutableArray<string>? approvedKnowledgeFileDeletions = null)
            => Task.FromResult(localWorkspaceDefinition);

        public Task<PushChangesetResult> PushChangesetAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, AuthoringOperationContextBase operationContext, PvaComponentChangeSet localWorkspaceDefinition, ISyncDataverseClient dataverseClient, Guid? agentId, CloudFlowMetadata? cloudFlowMetadata, ImmutableArray<AIPromptMetadata> aiPrompts, CancellationToken cancellationToken, bool uploadAllKnowledgeFiles = false)
            => Task.FromResult(new PushChangesetResult());

        public Task ThrowIfWorkspaceInvalidAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, DefinitionBase workspaceDefinition, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public virtual Task PushLocalChangesAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, AuthoringOperationContextBase operationContext, DefinitionBase workspaceDefinition, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, CloudFlowMetadata? cloudFlowMetadata, ImmutableArray<AIPromptMetadata> aiPrompts, CancellationToken cancellationToken, AuthoringOperationContextBase? contentSaveContextOverride = null, bool overwriteRemoteChanges = false, ImmutableArray<string>? approvedEnvironmentVariableOverwrites = null)
            => Task.CompletedTask;

        public Task<ImmutableArray<KnowledgeFileInfo>> ListKnowledgeFilesAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, CancellationToken cancellationToken)
            => Task.FromResult(ImmutableArray<KnowledgeFileInfo>.Empty);

        public Task<ImmutableArray<KnowledgeFileInfo>> DownloadKnowledgeFilesAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, IReadOnlyCollection<string>? schemaNames, CancellationToken cancellationToken)
            => Task.FromResult(ImmutableArray<KnowledgeFileInfo>.Empty);

        public Task<ImmutableArray<string>> UploadKnowledgeFilesAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
            => Task.FromResult(ImmutableArray<string>.Empty);

        public Task<WorkspaceSyncInfo> SyncWorkspaceAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, AuthoringOperationContextBase operationContext, string? changeToken, bool updateWorkspaceDirectory, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, CloudFlowMetadata? cloudFlowMetadata, CancellationToken cancellationToken)
            => SyncWorkspaceAsync(workspaceFolder, operationContext, changeToken, updateWorkspaceDirectory, dataverseClient, syncInfo, cloudFlowMetadata, cancellationToken, default);

        public Task<WorkspaceSyncInfo> SyncWorkspaceAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, AuthoringOperationContextBase operationContext, string? changeToken, bool updateWorkspaceDirectory, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, CloudFlowMetadata? cloudFlowMetadata, CancellationToken cancellationToken, ImmutableArray<AIPromptMetadata> aiPromptMetadata, bool syncCustomConnectors = true, bool syncWorkflowsAndPrompts = true, bool preserveLocalConnectorAndPromptChanges = false)
        {
            ReattachCalled = true;
            return Task.FromResult(new WorkspaceSyncInfo
            {
                Changeset = new PvaComponentChangeSet(Enumerable.Empty<BotComponentChange>(), null, "token"),
                Definition = new BotDefinition()
            });
        }

        public virtual Task<(ImmutableArray<WorkflowResponse>, CloudFlowMetadata)> UpsertWorkflowForAgentAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, Guid? agentId, CancellationToken cancellationToken, WorkflowActivationMode activationMode = WorkflowActivationMode.PreserveSavedState)
        {
            UpsertWorkflowCallCount++;
            var emptyMetadata = new CloudFlowMetadata
            {
                Workflows = ImmutableArray<CloudFlowDefinition>.Empty,
                ConnectionReferences = ImmutableArray<ConnectionReference>.Empty
            };

            return Task.FromResult<(ImmutableArray<WorkflowResponse>, CloudFlowMetadata)>(
                (ImmutableArray<WorkflowResponse>.Empty, emptyMetadata)
            );
        }

        public Task<CloudFlowMetadata> GetWorkflowsAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, Microsoft.CopilotStudio.McsCore.IFileAccessor fileAccessor, CancellationToken cancellationToken)
        {
            return Task.FromResult(new CloudFlowMetadata
            {
                Workflows = ImmutableArray<CloudFlowDefinition>.Empty,
                ConnectionReferences = ImmutableArray<ConnectionReference>.Empty
            });
        }

        public Task ProvisionConnectionReferencesAsync(DefinitionBase definition, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken, IReadOnlyDictionary<string, Guid>? pushedConnectorIds = null)
            => Task.CompletedTask;

        public virtual Task ProvisionConnectionReferencesAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, DefinitionBase definition, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken, IReadOnlyDictionary<string, Guid>? pushedConnectorIds = null)
            => Task.CompletedTask;

        public virtual Task<IReadOnlyList<ConnectionNeeded>> GetAgentConnectionReferencesAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, DefinitionBase definition, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ConnectionNeeded>>(Array.Empty<ConnectionNeeded>());

        public virtual Task<IReadOnlyList<ConnectionNeeded>> GetNewAgentConnectionReferencesAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, DefinitionBase definition, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ConnectionNeeded>>(Array.Empty<ConnectionNeeded>());

        public virtual Task<CustomConnectorPushResult> PushCustomConnectorsAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken, bool overwriteRemoteChanges = false)
            => Task.FromResult(new CustomConnectorPushResult());

        public virtual Task<ImmutableArray<AIPromptMetadata>> GetAIPromptsAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, Microsoft.CopilotStudio.McsCore.IFileAccessor fileAccessor, CancellationToken cancellationToken)
            => Task.FromResult(ImmutableArray<AIPromptMetadata>.Empty);

        public virtual Task<(ImmutableArray<AIPromptResponse>, ImmutableArray<AIPromptMetadata>)> UpsertAIPromptsForAgentAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, Guid? agentId, CancellationToken cancellationToken, bool overwriteRemoteChanges = false)
        {
            UpsertAIPromptCallCount++;
            PromptUpsertOverwroteRemoteChanges = overwriteRemoteChanges;
            return Task.FromResult((ImmutableArray<AIPromptResponse>.Empty, ImmutableArray<AIPromptMetadata>.Empty));
        }

        public bool? PromptUpsertOverwroteRemoteChanges { get; private set; }

        public int UpsertWorkflowCallCount { get; private set; }

        public int UpsertAIPromptCallCount { get; private set; }

        public Task<DefinitionBase> ReadWorkspaceDefinitionAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, CancellationToken cancellationToken, bool checkKnowledgeFiles = false)
            => Task.FromResult<DefinitionBase>(new BotDefinition());

        public Task<(DefinitionBase Definition, ImmutableArray<Change> UnreadableChanges)> ReadWorkspaceDefinitionForDiscardAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, CancellationToken cancellationToken)
            => Task.FromResult(((DefinitionBase)new BotDefinition(), ImmutableArray<Change>.Empty));

        public Task<ImmutableArray<Microsoft.CopilotStudio.McsCore.DirectoryPath>> CloneAllAssetsAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath rootFolder, AgentSyncInfo syncInfo, AssetsToClone assetsToClone, AgentInfo agentInfo, IOperationContextProvider operationContextProvider, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
            => Task.FromResult(ImmutableArray<Microsoft.CopilotStudio.McsCore.DirectoryPath>.Empty);

        public virtual Task<IReadOnlyList<AgentConnectionView>> GetAgentConnectionViewsAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, DefinitionBase definition, ISyncDataverseClient dataverseClient, IConnectionCatalogClient catalogClient, PowerAppsContext catalogContext, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<AgentConnectionView>>(Array.Empty<AgentConnectionView>());

        public virtual Task<IReadOnlyList<AgentConnectionView>> ManageDeploymentConnectionsAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, DefinitionBase definition, AuthoringOperationContextBase operationContext, AgentSyncInfo syncInfo, ISyncDataverseClient dataverseClient, IConnectionCatalogClient catalogClient, PowerAppsContext catalogContext, IReadOnlyList<ConnectionBindingRequest> bindings, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public virtual Task<IReadOnlyList<AgentConnectionView>> ApplyConnectionBindingsAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, DefinitionBase definition, ISyncDataverseClient dataverseClient, IConnectionCatalogClient catalogClient, PowerAppsContext catalogContext, IReadOnlyList<ConnectionBindingRequest> bindings, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<AgentConnectionView>>(Array.Empty<AgentConnectionView>());

        public virtual void WriteConnectionsCache(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, IReadOnlyList<AgentConnectionView> views)
        {
        }

        public virtual long GetConnectionsCacheGeneration(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder) => 0;

        public virtual bool TryWriteConnectionsCache(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, IReadOnlyList<AgentConnectionView> views, long expectedGeneration) => true;

        public virtual IReadOnlyList<WorkflowStatusView> GetWorkflowStatusViews(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, IReadOnlyList<AgentConnectionView> views)
            => Array.Empty<WorkflowStatusView>();

        public virtual Task<WorkflowActivationResult> SetWorkflowActivationsAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, IReadOnlyList<WorkflowActivationRequest> requests, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
            => Task.FromResult(new WorkflowActivationResult { Succeeded = true });

        public virtual Task<DeclareConnectionReferencesResult> DeclareConnectionReferencesAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, DefinitionBase definition, IReadOnlyList<string> logicalNames, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
            => Task.FromResult(new DeclareConnectionReferencesResult());

        public virtual Task<string> CreateConnectionReferenceForConnectorAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, DefinitionBase definition, string connectorInternalId, CancellationToken cancellationToken)
            => Task.FromResult(string.Empty);

        public virtual Task<ConnectionReferenceRemovalResult> RemoveConnectionReferenceAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, DefinitionBase definition, string logicalName, bool confirmed, CancellationToken cancellationToken)
            => Task.FromResult(new ConnectionReferenceRemovalResult { Removed = true });

        public virtual ConnectionsCacheFile? ReadConnectionsCache(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder) => null;
    }

    internal class TestWorkspaceSynchronizerSyncInfoExists : TestWorkspaceSynchronizer
    {
        public override bool IsSyncInfoAvailable(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder) => true;
    }

    internal class TestWorkspaceSynchronizerRecordingActivation : TestWorkspaceSynchronizer
    {
        public WorkflowActivationMode? CapturedActivationMode { get; private set; }

        public override Task<(ImmutableArray<WorkflowResponse>, CloudFlowMetadata)> UpsertWorkflowForAgentAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, Guid? agentId, CancellationToken cancellationToken, WorkflowActivationMode activationMode = WorkflowActivationMode.PreserveSavedState)
        {
            CapturedActivationMode = activationMode;
            return base.UpsertWorkflowForAgentAsync(workspaceFolder, dataverseClient, agentId, cancellationToken, activationMode);
        }
    }

    internal class TestWorkspaceSynchronizerProvisionTracking : TestWorkspaceSynchronizer
    {
        public bool? ConnectorPushOverwroteRemoteChanges { get; private set; }

        public bool ProvisionConnectionReferencesCalled { get; private set; }

        public override Task<CustomConnectorPushResult> PushCustomConnectorsAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken, bool overwriteRemoteChanges = false)
        {
            ConnectorPushOverwroteRemoteChanges = overwriteRemoteChanges;
            return base.PushCustomConnectorsAsync(workspaceFolder, dataverseClient, cancellationToken, overwriteRemoteChanges);
        }

        public override Task ProvisionConnectionReferencesAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, DefinitionBase definition, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken, IReadOnlyDictionary<string, Guid>? pushedConnectorIds = null)
        {
            ProvisionConnectionReferencesCalled = true;
            return Task.CompletedTask;
        }
    }

    internal class TestWorkspaceSynchronizerThrowingWorkflow : TestWorkspaceSynchronizer
    {
        private readonly Exception _exception;

        public TestWorkspaceSynchronizerThrowingWorkflow(Exception exception)
        {
            _exception = exception;
        }

        public override Task<(ImmutableArray<WorkflowResponse>, CloudFlowMetadata)> UpsertWorkflowForAgentAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, Guid? agentId, CancellationToken cancellationToken, WorkflowActivationMode activationMode = WorkflowActivationMode.PreserveSavedState)
            => throw _exception;
    }

    internal class TestWorkspaceSynchronizerThrowingRetarget : TestWorkspaceSynchronizerSyncInfoExists
    {
        private readonly Exception _exception;

        public TestWorkspaceSynchronizerThrowingRetarget(Exception exception)
        {
            _exception = exception;
        }

        public override Task<(ImmutableArray<WorkflowResponse>, CloudFlowMetadata)> UpsertWorkflowForAgentAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, Guid? agentId, CancellationToken cancellationToken, WorkflowActivationMode activationMode = WorkflowActivationMode.PreserveSavedState)
            => throw _exception;
    }

    internal class TestWorkspaceSynchronizerThrowingPersistBackup : TestWorkspaceSynchronizerSyncInfoExists
    {
        private readonly Exception _exception;

        public TestWorkspaceSynchronizerThrowingPersistBackup(Exception exception)
        {
            _exception = exception;
        }

        public override void PersistRetargetBackup(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, RemoteBindingSnapshot snapshot)
            => throw _exception;
    }

    internal class TestWorkspaceSynchronizerFailingConnector : TestWorkspaceSynchronizerSyncInfoExists
    {
        public override Task<CustomConnectorPushResult> PushCustomConnectorsAsync(Microsoft.CopilotStudio.McsCore.DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken, bool overwriteRemoteChanges = false)
            => Task.FromResult(new CustomConnectorPushResult { Failed = new[] { new Change { Name = "Contoso" } }, FailureReasons = new[] { "Failed to push custom connector 'Contoso': Bad request." } });
    }

    internal class TestOperationContextProvider : IOperationContextProvider
    {
        private readonly BotComponentCollectionAuthoringOperationContext _context;

        public TestOperationContextProvider(BotComponentCollectionAuthoringOperationContext context)
        {
            _context = context;
        }

        public Task<ImmutableArray<AuthoringOperationContextBase>> GetAllAsync(AgentSyncInfo agentInfo, AssetsToClone assetsToClone)
        {
            return Task.FromResult(ImmutableArray<AuthoringOperationContextBase>.Empty);
        }

        public Task<AuthoringOperationContextBase> GetAsync(AgentSyncInfo syncInfo)
        {
            return Task.FromResult<AuthoringOperationContextBase>(_context);
        }
    }

    internal class ReattachAgentTestContext
    {
        public required World World { get; set; }

        public required RequestContext RequestContext { get; set; }

        public required ReattachAgentRequest Request { get; set; }
    }

    internal class MockDataverseClientWithConnectionTracking : MockDataverseClient
    {
        private readonly object _provisionLock = new();

        public List<(string name, string connectorId)> ProvisionedConnections { get; } = new();

        public override Task<bool> ConnectionReferenceExistsAsync(string connectionReferenceLogicalName, CancellationToken cancellationToken)
        {
            return Task.FromResult(false); // Always return false to trigger creation
        }

        public override Task CreateConnectionReferenceAsync(string connectionReferenceLogicalName, string connectorId, CancellationToken cancellationToken, Guid? customConnectorRowId = null)
        {
            lock (_provisionLock)
            {
                ProvisionedConnections.Add((connectionReferenceLogicalName, connectorId));
            }
            return Task.CompletedTask;
        }

        public override Task EnsureConnectionReferenceExistsAsync(string connectionReferenceLogicalName, string connectorId, CancellationToken cancellationToken, Guid? customConnectorRowId = null)
        {
            lock (_provisionLock)
            {
                ProvisionedConnections.Add((connectionReferenceLogicalName, connectorId));
            }
            return Task.CompletedTask;
        }
    }

    internal class MockDataverseClientWithExistingAgent : MockDataverseClient
    {
        private readonly Guid _existingAgentId;

        public MockDataverseClientWithExistingAgent(Guid existingAgentId)
        {
            _existingAgentId = existingAgentId;
        }

        public override Task<Guid> GetAgentIdBySchemaNameAsync(string schemaName, CancellationToken cancellationToken)
            => Task.FromResult(_existingAgentId);
    }

    internal class MockDataverseClientWithMissingAgent : MockDataverseClient
    {
        public override Task<AgentInfo> GetAgentInfoAsync(Guid agentId, CancellationToken cancellationToken)
            => throw new DataverseRequestException(HttpStatusCode.NotFound, """{"error":{"code":"0x80040217","message":"Entity 'bot' does not exist"}}""");
    }
}
