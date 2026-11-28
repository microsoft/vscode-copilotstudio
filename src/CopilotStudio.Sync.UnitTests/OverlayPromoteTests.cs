// Copyright (C) Microsoft Corporation. All rights reserved.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.ObjectModel;
using Microsoft.Agents.Platform.Content;
using Microsoft.CopilotStudio.McsCore;
using Microsoft.CopilotStudio.Sync.Dataverse;
using Moq;
using Xunit;
using static Microsoft.CopilotStudio.Sync.Dataverse.SyncDataverseClient;

namespace Microsoft.CopilotStudio.Sync.UnitTests;

public sealed class OverlayPromoteTests : IDisposable
{
    private const string AgentSchemaName = "cr1_agent";
    private const string CollectionSchemaName = "cr1_sharedtools";
    private const string ConnectorName = "shared_office365";
    private const string ConnectorId = "/providers/Microsoft.PowerApps/apis/shared_office365";
    private const string ReferenceLogicalName = "cr1_agent.shared_office365.reference";
    private const string DevEnvironmentId = "env-dev";
    private const string TargetEnvironmentId = "env-test";
    private const string DevConnectionId = "dev-connection";
    private const string TargetConnectionId = "target-connection";
    private const string KnowledgeFileName = "Doc.txt";
    private const string KnowledgeContent = "Knowledge content kept on disk.";
    private const string CollectionGreeting = "Hello from the collection";
    private const string EditedCollectionGreeting = "Hello again from the collection";
    private const string TargetDescription = "Stored by the target environment.";
    private const string CollectionConfirmationToken = "collection-token-2";

    private readonly string _testPath;
    private readonly string _projectPath;
    private readonly string _workspacePath;
    private readonly string _collectionPath;
    private readonly DirectoryPath _workspace;
    private readonly DirectoryPath _collection;
    private readonly OverlayFileAccessorFactory _factory = new();
    private readonly Mock<IIslandControlPlaneService> _island = new();
    private readonly WorkspaceSynchronizer _synchronizer;
    private readonly Guid _workflowId = Guid.NewGuid();
    private readonly Guid _collectionId = Guid.NewGuid();
    private readonly FakeEnvironment _dev;
    private readonly FakeEnvironment _target;
    private PvaComponentChangeSet _agentRemote;
    private PvaComponentChangeSet _collectionRemote;
    private Guid _confirmedKnowledgeFileId;

    public OverlayPromoteTests()
    {
        _testPath = Path.Combine(Path.GetTempPath(), "mcs-overlay-promote-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        _projectPath = Path.Combine(_testPath, "project");
        _workspacePath = Path.Combine(_projectPath, "agent");
        _collectionPath = Path.Combine(_projectPath, "collection");
        Directory.CreateDirectory(_workspacePath);
        Directory.CreateDirectory(_collectionPath);
        _workspace = new DirectoryPath(_workspacePath.Replace('\\', '/') + "/");
        _collection = new DirectoryPath(_collectionPath.Replace('\\', '/') + "/");
        _synchronizer = new WorkspaceSynchronizer(new SyncMcsFileParser(LspProjectorService.Instance), _factory, _island.Object, new TestSyncProgress(new List<string>()), new LspComponentPathResolver());
        _dev = new FakeEnvironment(DevEnvironmentId, Guid.NewGuid(), DevConnectionId);
        _target = new FakeEnvironment(TargetEnvironmentId, Guid.NewGuid(), TargetConnectionId);
        _dev.Store(new WorkflowMetadata { WorkflowId = _workflowId, Name = "Notify", Type = 1, Category = 5, StateCode = 1, StatusCode = 2, ClientData = $"{{\"properties\":{{\"connectionReferences\":{{\"{ConnectorName}\":{{\"connection\":{{\"connectionReferenceLogicalName\":\"{ReferenceLogicalName}\"}}}}}},\"definition\":{{}}}}}}" });
        _agentRemote = CreateChangeSet("dev-token-1", Bot(_dev.AgentId), [Topic($"{AgentSchemaName}.topic.Greeting", "Greeting", "Hello", parentCollectionId: null), KnowledgeFileTestFixtures.CreateFileComponent($"{AgentSchemaName}.file.Doc", KnowledgeFileName, Guid.NewGuid())], [new ConnectionReferenceInsert(new ConnectionReference.Builder { Id = new ConnectionReferenceId(Guid.NewGuid()), ConnectionReferenceLogicalName = ReferenceLogicalName, ConnectorId = ConnectorId }.Build())], []);
        _collectionRemote = CreateChangeSet("collection-token-1", null, [Topic($"{CollectionSchemaName}.topic.Shared", "Shared", CollectionGreeting, _collectionId)], [], [new BotComponentCollectionInsert(new BotComponentCollection.Builder { Id = new BotComponentCollectionId(_collectionId), SchemaName = CollectionSchemaName, DisplayName = "Shared tools" }.Build())]);
        _island
            .Setup(service => service.GetComponentsAsync(It.IsAny<AuthoringOperationContextBase>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AuthoringOperationContextBase context, string? _, CancellationToken _) => context is BotComponentCollectionAuthoringOperationContext ? _collectionRemote : _agentRemote);
        _island
            .Setup(service => service.SaveChangesAsync(It.IsAny<AuthoringOperationContextBase>(), It.IsAny<PvaComponentChangeSet>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AuthoringOperationContextBase context, PvaComponentChangeSet changeSet, CancellationToken _) => Confirm(changeSet, context is BotComponentCollectionAuthoringOperationContext ? CollectionConfirmationToken : "target-token-2"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_testPath, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task RetargetPushBindAndActivate_UnderAnOverlay_ChangeNoFileOnDisk()
    {
        await CloneAgentAsync();
        var topicPath = FindRelativePath(_workspacePath, "topics", "*.mcs.yml");
        var diskBefore = HashDisk();

        using (var overlay = _factory.Begin())
        {
            await RetargetAsync();
            await PushAsync();
            var activation = await BindAndActivateAsync();

            Assert.True(activation.Succeeded, activation.Message);
            Assert.Contains(TargetDescription, await _factory.Create(_workspace).ReadStringAsync(new AgentFilePath(topicPath), CancellationToken.None), StringComparison.Ordinal);
            Assert.Equal(diskBefore, HashDisk());
        }

        Assert.Equal(diskBefore, HashDisk());
        Assert.DoesNotContain(TargetDescription, File.ReadAllText(Path.Combine(_workspacePath, topicPath)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RetargetPushBindAndActivate_UnderAnOverlay_SeeTheirOwnWrites()
    {
        await CloneAgentAsync();

        using var overlay = _factory.Begin();
        await RetargetAsync();
        var connection = await _synchronizer.GetSyncInfoAsync(_workspace);
        await PushAsync();
        var activationBeforeBinding = await ActivateAsync();
        var activation = await BindAndActivateAsync();

        Assert.Equal(TargetEnvironmentId, connection.EnvironmentId);
        Assert.Equal(_target.AgentId, connection.AgentId);
        Assert.Equal(DevEnvironmentId, ReadSyncInfoFromDisk().EnvironmentId);
        Assert.False(activationBeforeBinding.Succeeded);
        Assert.True(activation.Succeeded, activation.Message);
        Assert.Equal([(_workflowId, true)], _target.Activations);
        Assert.Equal(TargetConnectionId, Assert.Single((_synchronizer.ReadConnectionsCache(_workspace) ?? throw new Xunit.Sdk.XunitException("Expected the overlay's connections cache.")).Connections).BoundConnectionId);
        Assert.Contains(DevConnectionId, File.ReadAllText(Path.Combine(_workspacePath, ".mcs", ".connections-cache.json")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Push_UnderAnOverlay_UploadsKnowledgeFilesFromTheDisk()
    {
        await CloneAgentAsync();
        var content = File.ReadAllBytes(Path.Combine(_workspacePath, FindRelativePath(_workspacePath, string.Empty, KnowledgeFileName)));
        var diskBefore = HashDisk();

        using var overlay = _factory.Begin();
        await RetargetAsync();
        await PushAsync();

        Assert.Equal(diskBefore, HashDisk());
        var upload = Assert.Single(_target.Uploads);
        Assert.Equal(KnowledgeFileName, upload.FileName);
        Assert.Equal(_confirmedKnowledgeFileId, upload.ComponentId);
        Assert.Equal(Encoding.UTF8.GetBytes(KnowledgeContent), content);
        Assert.Equal(content, upload.Content);
    }

    [Fact]
    public async Task CollectionPush_WrittenThrough_ChangesOnlyItsFolder()
    {
        await CloneAgentAsync();
        await CloneCollectionAsync();
        var collectionTopicPath = Path.Combine(_collectionPath, FindRelativePath(_collectionPath, "topics", "*.mcs.yml"));
        File.WriteAllText(collectionTopicPath, File.ReadAllText(collectionTopicPath).Replace(CollectionGreeting, EditedCollectionGreeting, StringComparison.Ordinal));
        var diskBefore = HashDisk();

        using (var overlay = _factory.Begin())
        {
            overlay.WriteThrough(_collection);
            await PushCollectionAsync();
            await RetargetAsync();
            await PushAsync();
        }

        var diskAfter = HashDisk();
        var changed = diskBefore.Keys.Union(diskAfter.Keys).Where(path => !diskBefore.TryGetValue(path, out var before) || !diskAfter.TryGetValue(path, out var after) || before != after).ToList();
        Assert.Contains("collection/.mcs/botdefinition.json", changed);
        Assert.All(changed, path => Assert.StartsWith("collection/", path, StringComparison.Ordinal));
        Assert.Equal(CollectionConfirmationToken, File.ReadAllText(Path.Combine(_collectionPath, ".mcs", "changetoken.txt")));
        Assert.Contains(TargetDescription, File.ReadAllText(collectionTopicPath), StringComparison.Ordinal);
    }

    private static BotEntity Bot(Guid agentId) => new BotEntity.Builder { SchemaName = new BotEntitySchemaName(AgentSchemaName), CdsBotId = agentId }.Build();

    private static DialogComponent Topic(string schemaName, string displayName, string greeting, Guid? parentCollectionId)
    {
        var dialog = CodeSerializer.Deserialize<BotElement>($"kind: AdaptiveDialog\nbeginDialog:\n  kind: OnRecognizedIntent\n  id: main\n  intent: {{}}\n  actions:\n    - kind: SendActivity\n      id: sendMessage\n      activity: {greeting}\n") as DialogBase ?? throw new Xunit.Sdk.XunitException("Expected a dialog.");
        var builder = new DialogComponent(schemaName: schemaName, displayName: displayName, description: string.Empty, id: Guid.NewGuid(), parentBotComponentId: default, dialog: dialog).ToBuilder();
        if (parentCollectionId is { } collectionId)
        {
            builder.ParentBotComponentCollectionId = new BotComponentCollectionId(collectionId);
        }

        return builder.Build();
    }

    private static PvaComponentChangeSet CreateChangeSet(string changeToken, BotEntity? bot, IEnumerable<BotComponentBase> components, IEnumerable<ConnectionReferenceChange> connectionReferenceChanges, IEnumerable<BotComponentCollectionChange> componentCollectionChanges) => new(
        botComponentChanges: components.Select(component => new BotComponentInsert(component)),
        connectorDefinitionChanges: null,
        environmentVariableChanges: null,
        connectionReferenceChanges: connectionReferenceChanges,
        aIPluginOperationChanges: null,
        componentCollectionChanges: componentCollectionChanges,
        dataverseTableSearchChanges: null,
        dataverseTableSearchEntityConfigurationChanges: null,
        connectedAgentDefinitionChanges: null,
        bot: bot,
        changeToken: changeToken);

    private static BotComponentCollectionAuthoringOperationContext CollectionContext(Guid collectionId) => new(impersonatedUser: null, organizationInfo: new CdsOrganizationInfo(), reference: new BotComponentCollectionReference(environmentId: TargetEnvironmentId, cdsId: collectionId), solutionUniqueName: null);

    private static string FindRelativePath(string rootPath, string folder, string filePattern) => Path.GetRelativePath(rootPath, Assert.Single(Directory.EnumerateFiles(Path.Combine(rootPath, folder), filePattern, SearchOption.AllDirectories))).Replace('\\', '/');

    private PvaComponentChangeSet Confirm(PvaComponentChangeSet changeSet, string changeToken)
    {
        var confirmed = changeSet.BotComponentChanges.Select(change => change switch
        {
            BotComponentInsert { Component: { } component } => new BotComponentInsert(Stored(component.WithId(Guid.NewGuid()))),
            BotComponentUpdate { Component: { } component } => new BotComponentUpdate(Stored(component)),
            _ => change,
        }).ToList();
        return new PvaComponentChangeSet(
            botComponentChanges: confirmed,
            connectorDefinitionChanges: null,
            environmentVariableChanges: null,
            connectionReferenceChanges: changeSet.ConnectionReferenceChanges,
            aIPluginOperationChanges: null,
            componentCollectionChanges: null,
            dataverseTableSearchChanges: null,
            dataverseTableSearchEntityConfigurationChanges: null,
            connectedAgentDefinitionChanges: null,
            bot: null,
            changeToken: changeToken);
    }

    private BotComponentBase Stored(BotComponentBase component)
    {
        if (component is FileAttachmentComponent)
        {
            _confirmedKnowledgeFileId = component.Id.Value;
            return component;
        }

        return component.WithDescription(TargetDescription);
    }

    private async Task CloneAgentAsync()
    {
        await _synchronizer.SaveSyncInfoAsync(_workspace, _dev.SyncInfo);
        await _synchronizer.CloneChangesAsync(_workspace, new ReferenceTracker(), ComponentWriterDefensiveTests.CreateMockOperationContext(), _dev.Dataverse.Object, _dev.SyncInfo, CancellationToken.None);
        var definition = await _synchronizer.ReadWorkspaceDefinitionAsync(_workspace, CancellationToken.None);
        await _synchronizer.ApplyConnectionBindingsAsync(_workspace, definition, _dev.Dataverse.Object, _dev.Catalog.Object, _dev.CatalogContext, [new ConnectionBindingRequest { ConnectionReferenceLogicalName = ReferenceLogicalName, ConnectionId = DevConnectionId }], CancellationToken.None);
    }

    private async Task CloneCollectionAsync()
    {
        var syncInfo = new AgentSyncInfo { EnvironmentId = TargetEnvironmentId, ComponentCollectionId = _collectionId, DataverseEndpoint = _target.SyncInfo.DataverseEndpoint };
        await _synchronizer.SaveSyncInfoAsync(_collection, syncInfo);
        await _synchronizer.CloneChangesAsync(_collection, new ReferenceTracker(), CollectionContext(_collectionId), _target.Dataverse.Object, syncInfo, CancellationToken.None);
    }

    private async Task RetargetAsync()
    {
        Assert.True(_synchronizer.IsSyncInfoAvailable(_workspace));
        var definition = await _synchronizer.ReadWorkspaceDefinitionAsync(_workspace, CancellationToken.None, checkKnowledgeFiles: false);
        await _synchronizer.ThrowIfWorkspaceInvalidAsync(_workspace, definition, CancellationToken.None);
        _agentRemote = CreateChangeSet("target-token-1", Bot(_target.AgentId), [], [], []);
        _synchronizer.PersistRetargetBackup(_workspace, _synchronizer.ResetRemoteBindingState(_workspace));
        var connectors = await _synchronizer.PushCustomConnectorsAsync(_workspace, _target.Dataverse.Object, CancellationToken.None, overwriteRemoteChanges: true);
        await _synchronizer.ProvisionConnectionReferencesAsync(BotDefinition.Empty.WithConnectionReferences(definition.ConnectionReferences), _target.Dataverse.Object, CancellationToken.None, connectors.PushedRowIds);
        var (_, cloudFlowMetadata) = await _synchronizer.UpsertWorkflowForAgentAsync(_workspace, _target.Dataverse.Object, _target.AgentId, CancellationToken.None, WorkflowActivationMode.DraftWhenConnectionReferencesExist);
        var (_, aiPromptMetadata) = await _synchronizer.UpsertAIPromptsForAgentAsync(_workspace, _target.Dataverse.Object, _target.AgentId, CancellationToken.None, overwriteRemoteChanges: true);
        await _synchronizer.SyncWorkspaceAsync(_workspace, ComponentWriterDefensiveTests.CreateMockOperationContext(), null, false, _target.Dataverse.Object, _target.SyncInfo, cloudFlowMetadata, CancellationToken.None, aiPromptMetadata, syncCustomConnectors: false, syncWorkflowsAndPrompts: false);
        await _synchronizer.SaveSyncInfoAsync(_workspace, _target.SyncInfo);
        Assert.True(_synchronizer.FinalizeRetarget(_workspace, pushSucceeded: true));
    }

    private async Task PushAsync()
    {
        var syncInfo = await _synchronizer.GetSyncInfoAsync(_workspace);
        var definition = await _synchronizer.ReadWorkspaceDefinitionAsync(_workspace, CancellationToken.None, checkKnowledgeFiles: true);
        await _synchronizer.ThrowIfWorkspaceInvalidAsync(_workspace, definition, CancellationToken.None);
        await _synchronizer.GetLocalChangesAsync(_workspace, definition, _target.Dataverse.Object, syncInfo, CancellationToken.None);
        var connectors = await _synchronizer.PushCustomConnectorsAsync(_workspace, _target.Dataverse.Object, CancellationToken.None, overwriteRemoteChanges: true);
        await _synchronizer.ProvisionConnectionReferencesAsync(BotDefinition.Empty.WithConnectionReferences(definition.ConnectionReferences), _target.Dataverse.Object, CancellationToken.None, connectors.PushedRowIds);
        var (_, cloudFlowMetadata) = await _synchronizer.UpsertWorkflowForAgentAsync(_workspace, _target.Dataverse.Object, syncInfo.AgentId, CancellationToken.None, WorkflowActivationMode.DraftWhenConnectionsUnbound);
        var (_, aiPrompts) = await _synchronizer.UpsertAIPromptsForAgentAsync(_workspace, _target.Dataverse.Object, syncInfo.AgentId, CancellationToken.None, overwriteRemoteChanges: true);
        await _synchronizer.PushLocalChangesAsync(_workspace, ComponentWriterDefensiveTests.CreateMockOperationContext(), definition, _target.Dataverse.Object, syncInfo, cloudFlowMetadata, aiPrompts, CancellationToken.None, overwriteRemoteChanges: true);
        await _synchronizer.UploadKnowledgeFilesAsync(_workspace, _target.Dataverse.Object, CancellationToken.None);
    }

    private async Task PushCollectionAsync()
    {
        var syncInfo = await _synchronizer.GetSyncInfoAsync(_collection);
        var definition = await _synchronizer.ReadWorkspaceDefinitionAsync(_collection, CancellationToken.None, checkKnowledgeFiles: true);
        await _synchronizer.ThrowIfWorkspaceInvalidAsync(_collection, definition, CancellationToken.None);
        await _synchronizer.GetLocalChangesAsync(_collection, definition, _target.Dataverse.Object, syncInfo, CancellationToken.None);
        await _synchronizer.PushCustomConnectorsAsync(_collection, _target.Dataverse.Object, CancellationToken.None, overwriteRemoteChanges: true);
        await _synchronizer.PushLocalChangesAsync(_collection, CollectionContext(_collectionId), definition, _target.Dataverse.Object, syncInfo, cloudFlowMetadata: null, ImmutableArray<AIPromptMetadata>.Empty, CancellationToken.None, overwriteRemoteChanges: true);
        await _synchronizer.UploadKnowledgeFilesAsync(_collection, _target.Dataverse.Object, CancellationToken.None);
    }

    private async Task<WorkflowActivationResult> BindAndActivateAsync()
    {
        var definition = await _synchronizer.ReadWorkspaceDefinitionAsync(_workspace, CancellationToken.None);
        await _synchronizer.ApplyConnectionBindingsAsync(_workspace, definition, _target.Dataverse.Object, _target.Catalog.Object, _target.CatalogContext, [new ConnectionBindingRequest { ConnectionReferenceLogicalName = ReferenceLogicalName, ConnectionId = TargetConnectionId }], CancellationToken.None);
        return await ActivateAsync();
    }

    private Task<WorkflowActivationResult> ActivateAsync() => _synchronizer.SetWorkflowActivationsAsync(_workspace, [new WorkflowActivationRequest { WorkflowId = _workflowId, Activate = true }], _target.Dataverse.Object, CancellationToken.None);

    private AgentSyncInfo ReadSyncInfoFromDisk() => JsonSerializer.Deserialize<AgentSyncInfo>(File.ReadAllText(Path.Combine(_workspacePath, ".mcs", "conn.json"))) ?? throw new Xunit.Sdk.XunitException("Expected the connection on disk.");

    private SortedDictionary<string, string> HashDisk()
    {
        var disk = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var directory in Directory.EnumerateDirectories(_projectPath, "*", SearchOption.AllDirectories))
        {
            disk[Path.GetRelativePath(_projectPath, directory).Replace('\\', '/') + "/"] = string.Empty;
        }

        foreach (var file in Directory.EnumerateFiles(_projectPath, "*", SearchOption.AllDirectories))
        {
            disk[Path.GetRelativePath(_projectPath, file).Replace('\\', '/')] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        }

        return disk;
    }

    private sealed class FakeEnvironment
    {
        private readonly ConcurrentDictionary<Guid, WorkflowMetadata> _workflows = new();
        private string _boundConnectionId = string.Empty;

        public FakeEnvironment(string environmentId, Guid agentId, string connectionId)
        {
            AgentId = agentId;
            SyncInfo = new AgentSyncInfo { EnvironmentId = environmentId, AgentId = agentId, DataverseEndpoint = new Uri($"https://{environmentId}.crm.dynamics.com/") };
            CatalogContext = new PowerAppsContext { AccessToken = "token", EnvironmentId = environmentId };
            var knowledgeFiles = Dataverse.As<IStreamingKnowledgeFileClient>();
            knowledgeFiles
                .Setup(client => client.DownloadKnowledgeFileAsync(It.IsAny<Stream>(), It.IsAny<BotComponentId>(), It.IsAny<CancellationToken>()))
                .Returns<Stream, BotComponentId, CancellationToken>((destination, _, _) => KnowledgeFileTestFixtures.SeedContent(destination, KnowledgeContent));
            knowledgeFiles
                .Setup(client => client.UploadKnowledgeFileAsync(It.IsAny<Stream>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<Stream, Guid, string, CancellationToken>(async (content, componentId, fileName, cancellationToken) =>
                {
                    using var copy = new MemoryStream();
                    await content.CopyToAsync(copy, cancellationToken);
                    Uploads.Enqueue((componentId, fileName, copy.ToArray()));
                });
            Dataverse
                .Setup(client => client.DownloadAllWorkflowsForAgentAsync(It.IsAny<AgentSyncInfo>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => _workflows.Values.ToArray());
            Dataverse
                .Setup(client => client.DownloadAllAIPromptsForAgentAsync(It.IsAny<AgentSyncInfo>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<AIPromptMetadata>());
            Dataverse
                .Setup(client => client.GetConnectionReferencesByLogicalNamesAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new[] { new ConnectionReferenceInfo { ConnectionReferenceLogicalName = ReferenceLogicalName, ConnectorId = ConnectorId, ConnectionId = _boundConnectionId, ConnectionReferenceId = ReferenceId } });
            Dataverse
                .Setup(client => client.BindConnectionReferenceAsync(ReferenceLogicalName, It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
                .Callback<string, string, CancellationToken, string?>((_, connection, _, _) => _boundConnectionId = connection)
                .Returns(Task.CompletedTask);
            Dataverse
                .Setup(client => client.UpdateWorkflowAsync(It.IsAny<Guid?>(), It.IsAny<WorkflowMetadata>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid? _, WorkflowMetadata workflow, CancellationToken _) =>
                {
                    Store(workflow);
                    return new WorkflowResponse { WorkflowId = workflow.WorkflowId, StoredWorkflow = workflow };
                });
            Dataverse
                .Setup(client => client.SetWorkflowStateAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, bool, CancellationToken>((workflowId, activate, _) => Activations.Add((workflowId, activate)))
                .Returns(Task.CompletedTask);
            Catalog
                .Setup(client => client.ListConnectionsAsync(CatalogContext, ConnectorName, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new[] { new ConnectionInstance { Name = connectionId, Status = "Connected" } });
        }

        public Mock<ISyncDataverseClient> Dataverse { get; } = new();

        public Mock<IConnectionCatalogClient> Catalog { get; } = new();

        public Guid AgentId { get; }

        public AgentSyncInfo SyncInfo { get; }

        public PowerAppsContext CatalogContext { get; }

        public Guid ReferenceId { get; } = Guid.NewGuid();

        public ConcurrentQueue<(Guid ComponentId, string FileName, byte[] Content)> Uploads { get; } = new();

        public List<(Guid WorkflowId, bool Activate)> Activations { get; } = new();

        public void Store(WorkflowMetadata workflow) => _workflows[workflow.WorkflowId] = workflow;
    }
}
