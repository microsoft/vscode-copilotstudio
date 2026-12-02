// Copyright (C) Microsoft Corporation. All rights reserved.

using Microsoft.Agents.ObjectModel;
using Microsoft.Agents.ObjectModel.Yaml;
using Microsoft.Agents.Platform.Content;
using Microsoft.CopilotStudio.McsCore;
using Microsoft.CopilotStudio.Sync.Dataverse;
using Moq;
using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using static Microsoft.CopilotStudio.Sync.Dataverse.SyncDataverseClient;
using static Microsoft.CopilotStudio.Sync.UnitTests.EnvironmentVariableTestFixtures;

namespace Microsoft.CopilotStudio.Sync.UnitTests;

public class LegacyOrUnknownComponentSyncTests
{
    private const string LegacySchemaName = "msdyn_bot_4aa1e92f62524ba19a0a94922940f529.TransferCall.dialog.fr_FR.lg";
    private const string InsertedLegacySchemaName = "msdyn_bot_4aa1e92f62524ba19a0a94922940f529.HangUp.dialog.fr_FR.lg";
    private const string FutureKind = "FutureTool";
    private const string FutureSchemaName = AgentSchemaName + ".topic.FutureThing";
    private const string InsertedFutureSchemaName = AgentSchemaName + ".topic.FutureOther";
    private const string FutureToolSchemaName = AgentSchemaName + ".tool.FutureThing";
    private const string FutureFileText = "kind: " + FutureKind + "\nmodelDescription: Future tool\n";
    private const string ReadableTopicText = "kind: AdaptiveDialog\nbeginDialog:\n  kind: OnRecognizedIntent\n  id: main\n  intent: {}\n  actions:\n    - kind: SendActivity\n      id: sendMessage\n      activity: Future is here\n";
    private const string FutureActionSetting = "futureSetting: keep-me";
    private const string TopicWithFutureActionText = ReadableTopicText + "    - kind: FutureAction\n      id: futureAction\n      " + FutureActionSetting + "\n";
    private const string FutureTopicSchemaName = AgentSchemaName + ".topic.WithFutureAction";
    private const string HelperToolName = "Helper";
    private const string ConnectedAgentToolSchemaName = AgentSchemaName + ".tool.connected-agent." + HelperToolName;
    private const string RealToolSchemaName = AgentSchemaName + ".tool.connected-agent.Real";
    private const string ConnectedAgentToolText = "kind: ConnectedAgentTool\nhistoryType:\n  kind: ConversationHistory\nbotSchemaName: cr123_helper\n";
    private const string ExpensesSkillName = "Expenses";
    private const string ExpensesSkillSchemaName = AgentSchemaName + ".skill.Expenses_x9Z";
    private const string TravelSkillName = "Travel";
    private const string TravelSkillSchemaName = AgentSchemaName + ".skill." + TravelSkillName;
    private const string SkillText = "kind: InlineAgentSkill\ncontent: Submit receipts within 30 days.\n";
    private const string SkillFileDisplayName = "./scripts/check.py";
    private const string SkillFileSchemaName = AgentSchemaName + ".file.checkpy_1";
    private const string SkillFileDescription = "Checks receipts";
    private const string SkillFileText = "print('receipts')";
    private const string TypedKnowledgeFileText = "mcs.metadata:\n  componentName: Foo\nkind: FileAttachmentComponentMetadata\n";
    private const string ParentFolderSchemaName = AgentSchemaName + ".knowledge.Foo";
    private const string UnreadableRecordText = "{\"truncated";

    private static readonly BotComponentReusePolicy[] ReusePolicies = [BotComponentReusePolicy.Public, BotComponentReusePolicy.None];

    public enum UnreadableComponent
    {
        LegacyRow,
        UnknownTopLevelKind,
    }

    public enum SyncOperation
    {
        Read,
        ChangeDetection,
        Preview,
        Pull,
        Push,
    }

    public enum LabelReadFailure
    {
        Denied,
        TimedOut,
    }

    public enum StaleLayout
    {
        ToolFile,
        SkillFolder,
        SkillFolderWithoutAnchor,
    }

    public static IEnumerable<object[]> KindsPoliciesAndShapes => from kind in Enum.GetValues<UnreadableComponent>() from reusePolicy in ReusePolicies from isCliAgent in new[] { false, true } select new object[] { kind, reusePolicy, isCliAgent };

    public static IEnumerable<object[]> KindsPoliciesAndRemoteChanges => from kind in Enum.GetValues<UnreadableComponent>() from reusePolicy in ReusePolicies from remoteChangeType in new[] { ChangeType.Create, ChangeType.Update, ChangeType.Delete } select new object[] { kind, reusePolicy, remoteChangeType };

    public static IEnumerable<object[]> KindsAndPolicies => from kind in Enum.GetValues<UnreadableComponent>() from reusePolicy in ReusePolicies select new object[] { kind, reusePolicy };

    [Theory]
    [MemberData(nameof(KindsPoliciesAndShapes))]
    public async Task Clone_WithUnreadableComponent_KeepsItOnlyInTheCloudCache(UnreadableComponent kind, BotComponentReusePolicy reusePolicy, bool isCliAgent)
    {
        var unreadable = CreateUnreadableComponent(kind, reusePolicy);

        var (_, fileAccessor, _, _) = await CloneWithUnreadableComponentAsync(unreadable, isCliAgent, CreateDataverse().Dataverse);

        Assert.Contains(ReadCache(fileAccessor).Components, component => component.Id == unreadable.Id);
        AssertNotProjected(fileAccessor, unreadable);
    }

    [Theory]
    [MemberData(nameof(KindsPoliciesAndShapes))]
    public async Task GetLocalChanges_AfterCloneWithUnreadableComponent_ReportsNoChanges(UnreadableComponent kind, BotComponentReusePolicy reusePolicy, bool isCliAgent)
    {
        var (synchronizer, _, _, workspace) = await CloneWithUnreadableComponentAsync(CreateUnreadableComponent(kind, reusePolicy), isCliAgent, CreateDataverse().Dataverse);

        var (changeSet, changes) = await synchronizer.GetLocalChangesAsync(workspace, await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None), CancellationToken.None);

        Assert.Empty(changes);
        Assert.Empty(changeSet.BotComponentChanges);
    }

    [Theory]
    [MemberData(nameof(KindsPoliciesAndRemoteChanges))]
    public async Task GetRemoteChanges_WhenTheCloudChangesUnreadableComponent_ReportsNoChange(UnreadableComponent kind, BotComponentReusePolicy reusePolicy, ChangeType remoteChangeType)
    {
        var unreadable = CreateUnreadableComponent(kind, reusePolicy);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, _, island, workspace) = await CloneWithUnreadableComponentAsync(unreadable, isCliAgent: false, dataverse);
        SetupRemoteChanges(island, CreateChangeSet("token-2", new[] { CreateRemoteChange(unreadable, kind, reusePolicy, remoteChangeType).Change }));

        var (_, changes) = await synchronizer.GetRemoteChangesAsync(workspace, ComponentWriterDefensiveTests.CreateMockOperationContext(), dataverse.Object, new AgentSyncInfo { AgentId = Guid.NewGuid() }, CancellationToken.None);

        Assert.Empty(changes);
    }

    [Theory]
    [MemberData(nameof(KindsPoliciesAndRemoteChanges))]
    public async Task Pull_WhenTheCloudChangesUnreadableComponent_UpdatesOnlyTheCloudCache(UnreadableComponent kind, BotComponentReusePolicy reusePolicy, ChangeType remoteChangeType)
    {
        var unreadable = CreateUnreadableComponent(kind, reusePolicy);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneWithUnreadableComponentAsync(unreadable, isCliAgent: false, dataverse);
        var workspaceFilesBeforePull = GetWorkspaceFiles(fileAccessor);
        var remoteChange = CreateRemoteChange(unreadable, kind, reusePolicy, remoteChangeType);

        await PullAsync(synchronizer, island, workspace, dataverse, CreateChangeSet("token-2", new[] { remoteChange.Change }));

        Assert.Equal(workspaceFilesBeforePull, GetWorkspaceFiles(fileAccessor));
        Assert.Equal(remoteChange.CachedVersion, ReadCache(fileAccessor).Components.SingleOrDefault(component => component.Id == remoteChange.ComponentId)?.Version);
    }

    [Theory]
    [MemberData(nameof(KindsAndPolicies))]
    public async Task PushLocalChanges_WithUnreadableComponentInTheCloudCache_PushesOnlyTheEditedTopic(UnreadableComponent kind, BotComponentReusePolicy reusePolicy)
    {
        var unreadable = CreateUnreadableComponent(kind, reusePolicy);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneWithUnreadableComponentAsync(unreadable, isCliAgent: false, dataverse);
        ReplaceText(fileAccessor, FindTopicPath(fileAccessor), "Topic.unused", "Topic.edited");
        var saves = CaptureSaves(island);

        await PushAsync(synchronizer, workspace, dataverse, await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None));

        var pushedChange = Assert.IsType<BotComponentUpdate>(Assert.Single(Assert.Single(saves).BotComponentChanges));
        Assert.Equal($"{AgentSchemaName}.topic.Greeting", pushedChange.Component?.SchemaNameString);
        Assert.Contains(ReadCache(fileAccessor).Components, component => component.Id == unreadable.Id);
    }

    [Theory]
    [InlineData(SyncOperation.Read)]
    [InlineData(SyncOperation.ChangeDetection)]
    [InlineData(SyncOperation.Preview)]
    [InlineData(SyncOperation.Pull)]
    [InlineData(SyncOperation.Push)]
    public async Task CacheWithUnknownComponentKind_StopsWithTheUpdateMessageAndKeepsTheCache(SyncOperation operation)
    {
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneAsync(dataverse, new BotComponentBase[] { CreateTopic("Greeting", UnreferencedActivity) });
        var localDefinition = await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None);
        UpdateCache(fileAccessor, components => components.Add(new JsonObject { ["$kind"] = "FutureComponent", ["id"] = Guid.NewGuid().ToString(), ["schemaName"] = AgentSchemaName + ".future.Component" }));
        var cacheBeforeOperation = ReadText(fileAccessor, CachePath);
        SetupRemoteChanges(island, CreateChangeSet("token-2"));

        var failure = await Assert.ThrowsAsync<UnreadableCloudCacheException>(() => RunAsync(operation, synchronizer, workspace, dataverse, localDefinition));

        Assert.Equal(CacheOnlyComponents.NewerToolMessage, failure.Message);
        Assert.Equal(cacheBeforeOperation, ReadText(fileAccessor, CachePath));
    }

    [Fact]
    public async Task Clone_RecordsOnlyTheComponentsThisVersionCannotRead()
    {
        var legacy = CreateUnreadableComponent(UnreadableComponent.LegacyRow, BotComponentReusePolicy.Public);
        var unknownKind = CreateUnreadableComponent(UnreadableComponent.UnknownTopLevelKind, BotComponentReusePolicy.None);

        var (_, fileAccessor, _, _) = await CloneAsync(CreateDataverse().Dataverse, new BotComponentBase[] { CreateTopic("Greeting", UnreferencedActivity), legacy, unknownKind });

        Assert.Equal(new[] { legacy.Id.Value.ToString(), unknownKind.Id.Value.ToString() }.Order(), ReadRecordedComponentIds(fileAccessor).Order());
    }

    [Fact]
    public async Task Pull_RewritesTheRecordFromTheServerData()
    {
        var legacy = CreateUnreadableComponent(UnreadableComponent.LegacyRow, BotComponentReusePolicy.None);
        var insertedUnknownKind = CreateDialogComponent(InsertedFutureSchemaName, FutureFileText);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneWithUnreadableComponentAsync(legacy, isCliAgent: false, dataverse);

        await PullAsync(synchronizer, island, workspace, dataverse, CreateChangeSet("token-2", new BotComponentChange[] { new BotComponentInsert(insertedUnknownKind), new BotComponentDelete(legacy.Id, legacy.Version) }));

        Assert.Equal(new[] { insertedUnknownKind.Id.Value.ToString() }, ReadRecordedComponentIds(fileAccessor));
    }

    [Fact]
    public async Task RecordThatCannotBeRead_KeepsEveryComponentWithoutAFileAndSaysWhy()
    {
        var progress = new List<string>();
        var unknownKind = CreateUnreadableComponent(UnreadableComponent.UnknownTopLevelKind, BotComponentReusePolicy.None);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneAsync(dataverse, CreateBotEntity(), new BotComponentBase[] { CreateTopic("Greeting", UnreferencedActivity), unknownKind }, new TestSyncProgress(progress));
        MakeReadableInTheCache(fileAccessor, unknownKind);
        WriteText(fileAccessor, ReadOnlyComponentRecord.RecordPath, UnreadableRecordText);
        var localDefinition = await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None);
        var saves = CaptureSaves(island);

        var (_, changes) = await synchronizer.GetLocalChangesAsync(workspace, localDefinition, CancellationToken.None);
        await PushAsync(synchronizer, workspace, dataverse, localDefinition);

        Assert.Empty(changes);
        Assert.DoesNotContain(saves.SelectMany(save => save.BotComponentChanges), change => change is BotComponentDelete);
        Assert.Contains(ReadOnlyComponentRecord.UnreadableMessage, progress);
    }

    [Fact]
    public async Task Pull_WithARecordThatCannotBeRead_RestoresMissingFilesExceptCollectionCopiesAndRebuildsTheRecord()
    {
        var progress = new List<string>();
        var unknownKind = CreateUnreadableComponent(UnreadableComponent.UnknownTopLevelKind, BotComponentReusePolicy.None);
        var collectionCopy = CreateTopic("Collected", UnreferencedActivity).ToBuilder();
        collectionCopy.ParentBotComponentCollectionId = new BotComponentCollectionId(Guid.NewGuid());
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneAsync(dataverse, CreateBotEntity(), new BotComponentBase[] { CreateTopic("Greeting", UnreferencedActivity), unknownKind, collectionCopy.Build() }, new TestSyncProgress(progress));
        MakeReadableInTheCache(fileAccessor, unknownKind);
        WriteText(fileAccessor, ReadOnlyComponentRecord.RecordPath, UnreadableRecordText);
        var localDefinition = await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None);
        progress.Clear();

        await PullAsync(synchronizer, island, workspace, dataverse, CreateChangeSet("token-2"), localDefinition: localDefinition);

        Assert.Contains(GetWorkspaceFiles(fileAccessor), file => file.Key.StartsWith("topics/", StringComparison.Ordinal) && file.Value.Contains("Future is here", StringComparison.Ordinal));
        Assert.DoesNotContain(GetWorkspaceFiles(fileAccessor).Keys, path => path.Contains("Collected", StringComparison.Ordinal));
        Assert.False(fileAccessor.Exists(ReadOnlyComponentRecord.RecordPath));
        Assert.Contains(ReadOnlyComponentRecord.UnreadableMessage, progress);
    }

    [Fact]
    public void RecordWrite_WhenReplacingTheRecordFails_SurfacesTheFailureAndKeepsThePreviousRecord()
    {
        var fileAccessor = new InMemoryFileAccessor(new DirectoryPath("c:/test/read-only-record/"));
        ReadOnlyComponentRecord.Write(fileAccessor, new BotDefinition().WithComponents(new BotComponentBase[] { CreateLegacyComponent(LegacySchemaName, BotComponentReusePolicy.None) }));
        var previousRecord = ReadText(fileAccessor, ReadOnlyComponentRecord.RecordPath);

        Assert.Throws<IOException>(() => ReadOnlyComponentRecord.Write(new FailingFileAccessor(fileAccessor, failsReplace: true), new BotDefinition().WithComponents(new BotComponentBase[] { CreateLegacyComponent(InsertedLegacySchemaName, BotComponentReusePolicy.None) })));

        Assert.Equal(previousRecord, ReadText(fileAccessor, ReadOnlyComponentRecord.RecordPath));
    }

    [Fact]
    public async Task Push_WhenTheSaveResponseBringsAnUnreadableComponent_RecordsItWithTheEarlierOnesSoAnUpdateNeverPushesTheirDeletes()
    {
        var recorded = CreateUnreadableComponent(UnreadableComponent.UnknownTopLevelKind, BotComponentReusePolicy.None);
        var returned = CreateUnreadableComponent(UnreadableComponent.UnknownTopLevelKind, BotComponentReusePolicy.None, inserted: true);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneWithUnreadableComponentAsync(recorded, isCliAgent: false, dataverse);
        MakeReadableInTheCache(fileAccessor, recorded);

        await PushAnEditWhoseSaveResponseAddsAsync(synchronizer, fileAccessor, island, workspace, dataverse, returned);

        await AssertAPushAfterAnUpdateDeletesNothingAsync(synchronizer, fileAccessor, island, workspace, dataverse, returned);
    }

    [Fact]
    public async Task Push_WhenARefreshBringsAnUnreadableComponentAndTheRetryFails_RecordsItSoAnUpdateNeverPushesItsDelete()
    {
        var returned = CreateUnreadableComponent(UnreadableComponent.UnknownTopLevelKind, BotComponentReusePolicy.None, inserted: true);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneAsync(dataverse, new BotComponentBase[] { CreateTopic("Greeting", UnreferencedActivity) });
        ReplaceText(fileAccessor, FindTopicPath(fileAccessor), "Topic.unused", "Topic.edited");
        island.SetupSequence(service => service.SaveChangesAsync(It.IsAny<AuthoringOperationContextBase>(), It.IsAny<PvaComponentChangeSet>(), It.IsAny<CancellationToken>())).ThrowsAsync(PushConcurrencyRetryTests.MakeConcurrencyException()).ThrowsAsync(new IOException("The connection dropped."));
        SetupRemoteChanges(island, CreateChangeSet("token-2", new[] { new BotComponentInsert(returned) }));

        await Assert.ThrowsAsync<IOException>(async () => await PushAsync(synchronizer, workspace, dataverse, await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None)));

        await AssertAPushAfterAnUpdateDeletesNothingAsync(synchronizer, fileAccessor, island, workspace, dataverse, returned);
    }

    [Fact]
    public async Task Push_WithARecordThatCannotBeRead_LeavesItForTheNextPullToRebuild()
    {
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneWithUnreadableComponentAsync(CreateUnreadableComponent(UnreadableComponent.UnknownTopLevelKind, BotComponentReusePolicy.None), isCliAgent: false, dataverse);
        WriteText(fileAccessor, ReadOnlyComponentRecord.RecordPath, UnreadableRecordText);

        await PushAnEditWhoseSaveResponseAddsAsync(synchronizer, fileAccessor, island, workspace, dataverse, CreateUnreadableComponent(UnreadableComponent.UnknownTopLevelKind, BotComponentReusePolicy.None, inserted: true));

        Assert.Equal(UnreadableRecordText, ReadText(fileAccessor, ReadOnlyComponentRecord.RecordPath));
    }

    [Fact]
    public async Task RecordedComponentThatBecomesReadable_IsNeverReportedOrPushedAsADelete()
    {
        var unknownKind = CreateUnreadableComponent(UnreadableComponent.UnknownTopLevelKind, BotComponentReusePolicy.None);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneWithUnreadableComponentAsync(unknownKind, isCliAgent: false, dataverse);
        MakeReadableInTheCache(fileAccessor, unknownKind);
        var localDefinition = await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None);
        var saves = CaptureSaves(island);

        var (_, changes) = await synchronizer.GetLocalChangesAsync(workspace, localDefinition, CancellationToken.None);
        await PushAsync(synchronizer, workspace, dataverse, localDefinition);

        Assert.Empty(changes);
        Assert.DoesNotContain(saves.SelectMany(save => save.BotComponentChanges), change => change is BotComponentDelete);
    }

    [Fact]
    public async Task Pull_WritesTheFileOfARecordedComponentThatBecameReadable()
    {
        var unknownKind = CreateUnreadableComponent(UnreadableComponent.UnknownTopLevelKind, BotComponentReusePolicy.None);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneWithUnreadableComponentAsync(unknownKind, isCliAgent: false, dataverse);
        MakeReadableInTheCache(fileAccessor, unknownKind);

        await PullAsync(synchronizer, island, workspace, dataverse, CreateChangeSet("token-2"));

        Assert.Contains(GetWorkspaceFiles(fileAccessor), file => file.Key.StartsWith("topics/", StringComparison.Ordinal) && file.Value.Contains("Future is here", StringComparison.Ordinal));
        Assert.False(fileAccessor.Exists(ReadOnlyComponentRecord.RecordPath));
    }

    [Fact]
    public async Task ReattachWithoutWritingFiles_RecordsTheComponentsThisVersionCannotReadSoAnUpdateNeverPushesTheirDeletes()
    {
        var topic = CreateTopic("Greeting", UnreferencedActivity);
        var unknownKind = CreateUnreadableComponent(UnreadableComponent.UnknownTopLevelKind, BotComponentReusePolicy.None);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneAsync(dataverse, new BotComponentBase[] { topic });

        await ReattachAsync(synchronizer, island, workspace, dataverse, updateWorkspaceDirectory: false, topic, unknownKind);

        await AssertAPushAfterAnUpdateDeletesNothingAsync(synchronizer, fileAccessor, island, workspace, dataverse, unknownKind);
    }

    [Fact]
    public async Task FailedRetarget_RestoresTheRecordWithTheCloudCacheSoAnUpdateNeverPushesTheirDeletes()
    {
        var unknownKind = CreateUnreadableComponent(UnreadableComponent.UnknownTopLevelKind, BotComponentReusePolicy.None);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneWithUnreadableComponentAsync(unknownKind, isCliAgent: false, dataverse);
        var sourceBinding = synchronizer.ResetRemoteBindingState(workspace);
        await ReattachAsync(synchronizer, island, workspace, dataverse, updateWorkspaceDirectory: true);

        synchronizer.RestoreRemoteBindingState(workspace, sourceBinding);

        await AssertAPushAfterAnUpdateDeletesNothingAsync(synchronizer, fileAccessor, island, workspace, dataverse, unknownKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalFileWhoseCloudCopyBecameUnreadable_IsKeptNeverPushedAndReported(bool compiledByLanguageServer)
    {
        var progress = new List<string>();
        var topic = CreateTopic("Greeting", UnreferencedActivity);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneAsync(dataverse, CreateBotEntity(), new BotComponentBase[] { topic }, new TestSyncProgress(progress));
        var topicPath = FindTopicPath(fileAccessor);
        var definitionWithTheFile = await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None);
        await PullAsync(synchronizer, island, workspace, dataverse, CreateChangeSet("token-2", new[] { new BotComponentUpdate(CreateUnreadableCopy(topic)) }));
        ReplaceText(fileAccessor, topicPath, "Topic.unused", "Topic.edited");
        var saves = CaptureSaves(island);

        await PushAsync(synchronizer, workspace, dataverse, compiledByLanguageServer ? definitionWithTheFile : await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None));

        Assert.True(fileAccessor.Exists(topicPath));
        Assert.DoesNotContain(saves.SelectMany(save => save.BotComponentChanges), change => change is BotComponentUpsert);
        Assert.Contains(CacheOnlyComponents.DescribeReadOnlyFile(topicPath.ToString()), progress);
    }

    [Theory]
    [InlineData(StaleLayout.ToolFile, false)]
    [InlineData(StaleLayout.ToolFile, true)]
    [InlineData(StaleLayout.SkillFolder, true)]
    [InlineData(StaleLayout.SkillFolderWithoutAnchor, true)]
    public async Task LocalFilesWhoseUnreadableCloudCopyIsDeletedInTheCloud_AreDeletedAndNeverRecreated(StaleLayout layout, bool isCliAgent)
    {
        var (component, componentName) = layout == StaleLayout.ToolFile ? (CreateDialogComponent(ConnectedAgentToolSchemaName, ConnectedAgentToolText), HelperToolName) : (CreateExpensesSkill(), ExpensesSkillName);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneAsync(dataverse, CreateAgentEntity(isCliAgent), new BotComponentBase[] { CreateTopic("Greeting", UnreferencedActivity), component });
        var componentPaths = GetWorkspaceFiles(fileAccessor).Keys.Where(path => path.Contains(componentName, StringComparison.Ordinal)).ToHashSet();
        var unreadableCopy = CreateUnreadableCopy(component);
        await PullAsync(synchronizer, island, workspace, dataverse, CreateChangeSet("token-2", new[] { new BotComponentUpdate(unreadableCopy) }));
        var filesBeforeTheDelete = GetWorkspaceFiles(fileAccessor);
        if (layout == StaleLayout.SkillFolderWithoutAnchor)
        {
            fileAccessor.Delete(SkillLayout.GetAnchorPath(ExpensesSkillName));
        }

        await PullAsync(synchronizer, island, workspace, dataverse, CreateChangeSet("token-3", new[] { new BotComponentDelete(unreadableCopy.Id, unreadableCopy.Version) }));
        var saves = CaptureSaves(island);

        await PushAsync(synchronizer, workspace, dataverse, await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None));

        Assert.NotEmpty(componentPaths);
        Assert.Subset(filesBeforeTheDelete.Keys.ToHashSet(), componentPaths);
        Assert.Equal(filesBeforeTheDelete.Where(file => !componentPaths.Contains(file.Key)).ToDictionary(file => file.Key, file => file.Value), GetWorkspaceFiles(fileAccessor));
        Assert.Empty(saves.SelectMany(save => save.BotComponentChanges));
    }

    [Fact]
    public async Task Push_WhenTheFilesOfAReadOnlyComponentItDeletesCannotBeRemoved_KeepsTheComponentCachedSoTheyAreNeverPushed()
    {
        var skill = CreateExpensesSkill();
        var unreadableSkill = CreateUnreadableCopy(skill);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneAsync(dataverse, CreateAgentEntity(isCliAgent: true), new BotComponentBase[] { CreateTopic("Greeting", UnreferencedActivity), skill });
        await PullAsync(synchronizer, island, workspace, dataverse, CreateChangeSet("token-2", new[] { new BotComponentUpdate(unreadableSkill) }));
        ReplaceText(fileAccessor, FindTopicPath(fileAccessor), "Topic.unused", "Topic.edited");
        CaptureSaves(island, save => CreateChangeSet("token-3", ConfirmComponentChanges(save).Append(new BotComponentDelete(unreadableSkill.Id, unreadableSkill.Version))));
        var failingSynchronizer = CreateSynchronizer(island, new FailingFileAccessor(fileAccessor, failsDirectoryDeletes: true));
        await Assert.ThrowsAsync<IOException>(async () => await PushAsync(failingSynchronizer, workspace, dataverse, await failingSynchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None)));
        var stillCached = ReadCache(fileAccessor).Components.Any(component => component.Id == unreadableSkill.Id);
        var saves = CaptureSaves(island);

        await PushAsync(synchronizer, workspace, dataverse, await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None));

        Assert.True(stillCached);
        Assert.True(fileAccessor.Exists(SkillLayout.GetAnchorPath(ExpensesSkillName)));
        Assert.DoesNotContain(saves.SelectMany(save => save.BotComponentChanges), change => change is BotComponentInsert);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SkillFolderWhoseCloudCopyBecameUnreadable_IsReportedOnceAndNeverPushedNextToAReadableSkill(bool withSkillFile)
    {
        var progress = new List<string>();
        var skill = CreateExpensesSkill();
        var dataverse = CreateDataverseThatDownloadsSkillFiles();
        var (synchronizer, fileAccessor, island, workspace) = await CloneSkillsAsync(dataverse, withSkillFile ? [skill, CreateSkillFile(skill), CreateTravelSkill()] : [skill, CreateTravelSkill()], new TestSyncProgress(progress));
        await PullAsync(synchronizer, island, workspace, dataverse, CreateChangeSet("token-2", new[] { new BotComponentUpdate(CreateUnreadableCopy(skill)) }));
        var filesBeforePush = GetWorkspaceFiles(fileAccessor);
        var saves = CaptureSaves(island);
        progress.Clear();

        await PushAsync(synchronizer, workspace, dataverse, await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None));

        Assert.Equal(filesBeforePush, GetWorkspaceFiles(fileAccessor));
        Assert.Empty(saves.SelectMany(save => save.BotComponentChanges));
        Assert.Single(progress, message => message == CacheOnlyComponents.DescribeReadOnlyFile(SkillLayout.GetAnchorPath(ExpensesSkillName).ToString()));
    }

    [Fact]
    public async Task SkillFolderWhoseCloudCopyBecameUnreadable_IsNeverPushedFromADefinitionCompiledBeforeThat()
    {
        var skill = CreateExpensesSkill();
        var dataverse = CreateDataverseThatDownloadsSkillFiles();
        var (synchronizer, fileAccessor, island, workspace) = await CloneSkillsAsync(dataverse, [skill, CreateSkillFile(skill)]);
        ReplaceText(fileAccessor, SkillLayout.GetAssetSidecarPath(ExpensesSkillName, SkillFileDisplayName), SkillFileDescription, "Checks every receipt");
        var definitionWithTheFolder = await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None);
        await PullAsync(synchronizer, island, workspace, dataverse, CreateChangeSet("token-2", new[] { new BotComponentUpdate(CreateUnreadableCopy(skill)) }), localDefinition: definitionWithTheFolder);
        WriteText(fileAccessor, SkillLayout.GetAssetPath(ExpensesSkillName, "scripts/added.py"), SkillFileText);
        var saves = CaptureSaves(island);

        await PushAsync(synchronizer, workspace, dataverse, definitionWithTheFolder);

        Assert.Empty(saves.SelectMany(save => save.BotComponentChanges));
    }

    [Theory]
    [InlineData(AgentSchemaName + ".skill." + ExpensesSkillName)]
    [InlineData(ExpensesSkillSchemaName)]
    public async Task SkillFolderWithoutAnAnchorWhoseCloudCopyBecameUnreadable_IsReportedByItsFolderAndNeverPushed(string schemaName)
    {
        var progress = new List<string>();
        var skill = CreateDialogComponent(schemaName, SkillText, displayName: ExpensesSkillName);
        var dataverse = CreateDataverseThatDownloadsSkillFiles();
        var (synchronizer, fileAccessor, island, workspace) = await CloneSkillsAsync(dataverse, [skill], new TestSyncProgress(progress));
        await PullAsync(synchronizer, island, workspace, dataverse, CreateChangeSet("token-2", new[] { new BotComponentUpdate(CreateUnreadableCopy(skill)) }));
        fileAccessor.Delete(SkillLayout.GetAnchorPath(ExpensesSkillName));
        var saves = CaptureSaves(island);
        progress.Clear();

        await PushAsync(synchronizer, workspace, dataverse, await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None));

        Assert.Empty(saves.SelectMany(save => save.BotComponentChanges));
        Assert.Single(progress, message => message == CacheOnlyComponents.DescribeReadOnlyFile(SkillLayout.GetSkillFolderPath(ExpensesSkillName)));
    }

    [Theory]
    [InlineData(TypedKnowledgeFileText)]
    [InlineData(FutureFileText)]
    public async Task FileInANestedFolder_IsNeverTakenForTheUnreadableComponentItsParentFolderSuggests(string fileText)
    {
        var progress = new List<string>();
        var unrelated = CreateDialogComponent(ParentFolderSchemaName, FutureFileText);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneAsync(dataverse, CreateBotEntity(), new BotComponentBase[] { CreateTopic("Greeting", UnreferencedActivity), unrelated }, new TestSyncProgress(progress));
        var path = new AgentFilePath("knowledge/files/Foo.mcs.yml");
        WriteText(fileAccessor, path, fileText);

        await PullAsync(synchronizer, island, workspace, dataverse, CreateChangeSet("token-2", new[] { new BotComponentDelete(unrelated.Id, unrelated.Version) }));

        Assert.Equal(fileText, ReadText(fileAccessor, path));
        Assert.DoesNotContain(CacheOnlyComponents.DescribeReadOnlyFile(path.ToString()), progress);
    }

    [Theory]
    [InlineData("mcs.metadata:\n  schemaName: " + RealToolSchemaName + "\n" + ConnectedAgentToolText, RealToolSchemaName)]
    [InlineData(ConnectedAgentToolText, AgentSchemaName + ".tool.connected-agent.FutureThing")]
    public async Task FileWhoseOwnSchemaIsKnown_IsNeverTakenForTheUnreadableComponentItsFileNameSuggests(string fileText, string expectedSchemaName)
    {
        var unreadable = CreateDialogComponent(FutureToolSchemaName, FutureFileText);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneAsync(dataverse, CreateAgentEntity(isCliAgent: true), new BotComponentBase[] { CreateTopic("Greeting", UnreferencedActivity), unreadable });
        var path = new AgentFilePath("capabilities/tools/FutureThing.mcs.yml");
        WriteText(fileAccessor, path, fileText);
        await PullAsync(synchronizer, island, workspace, dataverse, CreateChangeSet("token-2", new[] { new BotComponentDelete(unreadable.Id, unreadable.Version) }));
        var saves = CaptureSaves(island);

        await PushAsync(synchronizer, workspace, dataverse, await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None));

        Assert.True(fileAccessor.Exists(path));
        Assert.Equal(expectedSchemaName, Assert.IsType<BotComponentInsert>(Assert.Single(Assert.Single(saves).BotComponentChanges)).Component?.SchemaNameString);
    }

    [Theory]
    [InlineData("dialogs/" + FutureSchemaName + ".mcs.yml", FutureSchemaName)]
    [InlineData("tools/FutureThing.mcs.yml", FutureToolSchemaName)]
    public async Task FileWithUnknownKindWhoseCloudCopyIsUnreadable_IsKeptNeverPushedAndReported(string path, string schemaName)
    {
        var progress = new List<string>();
        var unknownKind = CreateDialogComponent(schemaName, FutureFileText);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneAsync(dataverse, CreateBotEntity(), new BotComponentBase[] { CreateTopic("Greeting", UnreferencedActivity), unknownKind }, new TestSyncProgress(progress));
        WriteText(fileAccessor, new AgentFilePath(path), FutureFileText);
        var saves = CaptureSaves(island);

        await PushAsync(synchronizer, workspace, dataverse, await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None));
        await PullAsync(synchronizer, island, workspace, dataverse, CreateChangeSet("token-3", new[] { new BotComponentUpdate(unknownKind.WithVersion(2)) }));

        Assert.Empty(saves.SelectMany(save => save.BotComponentChanges));
        Assert.Equal(FutureFileText, ReadText(fileAccessor, new AgentFilePath(path)));
        Assert.Contains(CacheOnlyComponents.DescribeReadOnlyFile(path), progress);
    }

    [Fact]
    public async Task ListReadOnlyComponents_DescribesEachCauseWithItsLabel()
    {
        var legacy = CreateLegacyComponent(LegacySchemaName, BotComponentReusePolicy.None);
        var unreadable = CreateLegacyComponent(AgentSchemaName + ".gpt.Broken", BotComponentReusePolicy.None, componentType: 15);
        var newerType = CreateLegacyComponent(AgentSchemaName + ".future.Type", BotComponentReusePolicy.None, componentType: 21);
        var newerKind = CreateDialogComponent(FutureSchemaName, FutureFileText);
        var (synchronizer, _, _, workspace) = await CloneAsync(CreateDataverse().Dataverse, new BotComponentBase[] { CreateTopic("Greeting", UnreferencedActivity), legacy, unreadable, newerType, newerKind });

        var listed = await synchronizer.ListReadOnlyComponentsAsync(workspace, CreateLabelClient().Object, CancellationToken.None);

        Assert.Equal(
            new[]
            {
                (legacy.Id.Value.ToString(), LegacySchemaName, ReadOnlyComponentCause.Legacy, "Language generation"),
                (unreadable.Id.Value.ToString(), AgentSchemaName + ".gpt.Broken", ReadOnlyComponentCause.Unreadable, "Custom GPT"),
                (newerType.Id.Value.ToString(), AgentSchemaName + ".future.Type", ReadOnlyComponentCause.Newer, "Agent skill"),
                (newerKind.Id.Value.ToString(), "FutureThing", ReadOnlyComponentCause.Newer, FutureKind),
            }.OrderBy(component => component.Item1),
            listed.Select(component => (component.Id, component.DisplayName, component.Cause, component.Label)).OrderBy(component => component.Id));
    }

    [Fact]
    public async Task ListReadOnlyComponents_LeavesOutSharedAndLockedComponents()
    {
        var customizable = CreateLegacyComponent(AgentSchemaName + ".legacy.Customizable", BotComponentReusePolicy.None).WithManagedProperties(new ManagedProperties.Builder { IsManaged = true, IsCustomizable = true }.Build());
        var locked = CreateLegacyComponent(InsertedLegacySchemaName, BotComponentReusePolicy.None).WithManagedProperties(new ManagedProperties.Builder { IsManaged = true, IsCustomizable = false }.Build());
        var (synchronizer, _, _, workspace) = await CloneAsync(CreateDataverse().Dataverse, new BotComponentBase[] { CreateTopic("Greeting", UnreferencedActivity), CreateLegacyComponent(LegacySchemaName, BotComponentReusePolicy.Public), locked, customizable });

        var listed = await synchronizer.ListReadOnlyComponentsAsync(workspace, dataverseClient: null, CancellationToken.None);

        var shown = Assert.Single(listed);
        Assert.Equal(customizable.Id.Value.ToString(), shown.Id);
        Assert.Equal("Component type 7", shown.Label);
    }

    [Theory]
    [InlineData(UnreadableComponent.LegacyRow, 1)]
    [InlineData(UnreadableComponent.UnknownTopLevelKind, 0)]
    public async Task ListReadOnlyComponents_ReadsTypeLabelsOnlyWhenALegacyRowNeedsThem(UnreadableComponent kind, int expectedReads)
    {
        var (synchronizer, _, _, workspace) = await CloneWithUnreadableComponentAsync(CreateUnreadableComponent(kind, BotComponentReusePolicy.None), isCliAgent: false, CreateDataverse().Dataverse);
        var labelClient = CreateLabelClient();

        await synchronizer.ListReadOnlyComponentsAsync(workspace, labelClient.Object, CancellationToken.None);

        labelClient.As<IComponentTypeLabelOperations>().Verify(operations => operations.GetComponentTypeLabelsAsync(It.IsAny<CancellationToken>()), Times.Exactly(expectedReads));
    }

    [Theory]
    [InlineData(LabelReadFailure.Denied)]
    [InlineData(LabelReadFailure.TimedOut)]
    public async Task ListReadOnlyComponents_WhenTypeLabelsCannotBeRead_ShowsTheTypeNumberAndSaysWhy(LabelReadFailure failure)
    {
        var progress = new List<string>();
        var (synchronizer, workspace) = await CloneWithLegacyRowAsync(progress);

        var listed = await synchronizer.ListReadOnlyComponentsAsync(workspace, CreateFailingLabelClient(failure == LabelReadFailure.Denied ? new DataverseRequestException(HttpStatusCode.Forbidden, "denied") : new TaskCanceledException("The request timed out.")).Object, CancellationToken.None);

        Assert.Equal("Component type 7", Assert.Single(listed).Label);
        Assert.Contains(ReadOnlyComponents.TypeNumbersMessage, progress);
    }

    [Fact]
    public async Task ListReadOnlyComponents_WhenTheCallerCancels_StopsWithoutShowingTypeNumbers()
    {
        var progress = new List<string>();
        var (synchronizer, workspace) = await CloneWithLegacyRowAsync(progress);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => synchronizer.ListReadOnlyComponentsAsync(workspace, CreateFailingLabelClient(new OperationCanceledException(cancellation.Token)).Object, cancellation.Token));

        Assert.DoesNotContain(ReadOnlyComponents.TypeNumbersMessage, progress);
    }

    [Fact]
    public async Task GetCloudComponentContent_SerializesReadOnlyComponentsWithoutAFilePath()
    {
        var legacy = CreateLegacyComponent(LegacySchemaName, BotComponentReusePolicy.None);
        var newerKind = CreateDialogComponent(FutureSchemaName, FutureFileText);
        var (synchronizer, _, _, workspace) = await CloneAsync(CreateDataverse().Dataverse, new BotComponentBase[] { CreateTopic("Greeting", UnreferencedActivity), legacy, newerKind });

        var legacyContent = synchronizer.GetCloudComponentContent(workspace, legacy.Id.Value.ToString());
        var newerKindContent = synchronizer.GetCloudComponentContent(workspace, newerKind.Id.Value.ToString());

        Assert.Contains("kind: LegacyOrUnknownComponent", legacyContent, StringComparison.Ordinal);
        Assert.Contains("# TransferCall", legacyContent, StringComparison.Ordinal);
        Assert.StartsWith("mcs.metadata:", newerKindContent, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(DialogComponent), newerKindContent, StringComparison.Ordinal);
        Assert.Contains("kind: " + FutureKind, newerKindContent, StringComparison.Ordinal);
        Assert.Contains("modelDescription: Future tool", newerKindContent, StringComparison.Ordinal);
        Assert.Null(synchronizer.GetCloudComponentContent(workspace, Guid.NewGuid().ToString()));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, "Read-only components: 1 can't be edited in this tool; edit it in Copilot Studio.")]
    [InlineData(2, "Read-only components: 2 can't be edited in this tool; edit them in Copilot Studio.")]
    public async Task CloneAndPull_EachReportTheReadOnlySummaryOnceWithoutSharedComponents(int listedCount, string? expectedSummary)
    {
        var progress = new List<string>();
        var dataverse = CreateDataverse().Dataverse;
        var components = new BotComponentBase[] { CreateTopic("Greeting", UnreferencedActivity), CreateLegacyComponent(LegacySchemaName, BotComponentReusePolicy.Public) }.Concat(Enumerable.Range(0, listedCount).Select(index => CreateLegacyComponent($"{AgentSchemaName}.legacy.Listed{index}", BotComponentReusePolicy.None)));
        var (synchronizer, _, island, workspace) = await CloneAsync(dataverse, CreateBotEntity(), components, new TestSyncProgress(progress));
        var summariesAfterClone = progress.Where(IsReadOnlySummary).ToList();

        await PullAsync(synchronizer, island, workspace, dataverse, CreateChangeSet("token-2"));

        var expectedSummaries = expectedSummary is null ? Array.Empty<string>() : new[] { expectedSummary };
        Assert.Equal(expectedSummaries, summariesAfterClone);
        Assert.Equal(expectedSummaries.Concat(expectedSummaries), progress.Where(IsReadOnlySummary));
    }

    [Fact]
    public async Task TopicWithUnknownElement_ClonesTheElementVerbatimAndReportsNoChanges()
    {
        var (synchronizer, fileAccessor, _, workspace) = await CloneAsync(CreateDataverse().Dataverse, new BotComponentBase[] { CreateDialogComponent(FutureTopicSchemaName, TopicWithFutureActionText) });

        var (_, changes) = await synchronizer.GetLocalChangesAsync(workspace, await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None), CancellationToken.None);

        Assert.Contains(FutureActionSetting, ReadText(fileAccessor, FindTopicPath(fileAccessor)), StringComparison.Ordinal);
        Assert.Empty(changes);
    }

    [Fact]
    public async Task TopicWithUnknownElement_PushesTheElementUnchangedWithAnotherEdit()
    {
        var topic = CreateDialogComponent(FutureTopicSchemaName, TopicWithFutureActionText);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneAsync(dataverse, new BotComponentBase[] { topic });
        ReplaceText(fileAccessor, FindTopicPath(fileAccessor), "Future is here", "Future is now");
        var saves = CaptureSaves(island);

        await PushAsync(synchronizer, workspace, dataverse, await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None));

        var pushed = Assert.IsType<BotComponentUpdate>(Assert.Single(Assert.Single(saves).BotComponentChanges));
        var cloudUnknownElement = Assert.Single(Assert.IsType<AdaptiveDialog>(topic.RootElement).DescendantsAndSelf(), element => element is IUnknownBotElement);
        Assert.Contains(Assert.IsType<AdaptiveDialog>(pushed.Component?.RootElement).DescendantsAndSelf(), element => element.Equals(cloudUnknownElement, NodeComparison.Structural));
    }

    [Fact]
    public async Task TopicWithUnknownElement_PreviewAndPullTakeTheRemoteEdit()
    {
        var topic = CreateDialogComponent(FutureTopicSchemaName, TopicWithFutureActionText);
        var dataverse = CreateDataverse().Dataverse;
        var (synchronizer, fileAccessor, island, workspace) = await CloneAsync(dataverse, new BotComponentBase[] { topic });
        var remoteEdit = CreateChangeSet("token-2", new[] { new BotComponentUpdate(CreateDialogComponent(FutureTopicSchemaName, TopicWithFutureActionText.Replace("Future is here", "Remote edit", StringComparison.Ordinal)).WithId(topic.Id).WithVersion(2)) });
        SetupRemoteChanges(island, remoteEdit);

        var (_, remoteChanges) = await synchronizer.GetRemoteChangesAsync(workspace, ComponentWriterDefensiveTests.CreateMockOperationContext(), dataverse.Object, new AgentSyncInfo { AgentId = Guid.NewGuid() }, CancellationToken.None);
        await PullAsync(synchronizer, island, workspace, dataverse, remoteEdit);

        Assert.Equal(ChangeType.Update, Assert.Single(remoteChanges).ChangeType);
        Assert.Contains("Remote edit", ReadText(fileAccessor, FindTopicPath(fileAccessor)), StringComparison.Ordinal);
        Assert.Contains(FutureActionSetting, ReadText(fileAccessor, FindTopicPath(fileAccessor)), StringComparison.Ordinal);
    }

    private static Task RunAsync(SyncOperation operation, WorkspaceSynchronizer synchronizer, DirectoryPath workspace, Mock<ISyncDataverseClient> dataverse, DefinitionBase localDefinition) => operation switch
    {
        SyncOperation.Read => synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None),
        SyncOperation.ChangeDetection => synchronizer.GetLocalChangesAsync(workspace, localDefinition, CancellationToken.None),
        SyncOperation.Preview => synchronizer.GetRemoteChangesAsync(workspace, ComponentWriterDefensiveTests.CreateMockOperationContext(), dataverse.Object, new AgentSyncInfo { AgentId = Guid.NewGuid() }, CancellationToken.None),
        SyncOperation.Pull => synchronizer.PullExistingChangesAsync(workspace, ComponentWriterDefensiveTests.CreateMockOperationContext(), localDefinition, dataverse.Object, new AgentSyncInfo { AgentId = Guid.NewGuid() }, CancellationToken.None),
        _ => PushAsync(synchronizer, workspace, dataverse, localDefinition),
    };

    private static Task PushAsync(WorkspaceSynchronizer synchronizer, DirectoryPath workspace, Mock<ISyncDataverseClient> dataverse, DefinitionBase localDefinition)
        => synchronizer.PushLocalChangesAsync(
            workspace,
            ComponentWriterDefensiveTests.CreateMockOperationContext(),
            localDefinition,
            dataverse.Object,
            new AgentSyncInfo { AgentId = Guid.NewGuid() },
            cloudFlowMetadata: null,
            ImmutableArray<AIPromptMetadata>.Empty,
            CancellationToken.None);

    private static Task<(WorkspaceSynchronizer Synchronizer, InMemoryFileAccessor FileAccessor, Mock<IIslandControlPlaneService> Island, DirectoryPath Workspace)> CloneWithUnreadableComponentAsync(BotComponentBase unreadable, bool isCliAgent, Mock<ISyncDataverseClient> dataverse)
        => CloneAsync(
            dataverse,
            CreateAgentEntity(isCliAgent),
            new BotComponentBase[] { CreateTopic("Greeting", UnreferencedActivity), unreadable });

    private static async Task<(WorkspaceSynchronizer Synchronizer, DirectoryPath Workspace)> CloneWithLegacyRowAsync(List<string> progress)
    {
        var (synchronizer, _, _, workspace) = await CloneAsync(CreateDataverse().Dataverse, CreateBotEntity(), new BotComponentBase[] { CreateTopic("Greeting", UnreferencedActivity), CreateLegacyComponent(LegacySchemaName, BotComponentReusePolicy.None) }, new TestSyncProgress(progress));
        return (synchronizer, workspace);
    }

    private static BotEntity CreateAgentEntity(bool isCliAgent) => new BotEntity.Builder { SchemaName = new BotEntitySchemaName(AgentSchemaName), Template = isCliAgent ? "cliagent-1.0.0" : null }.Build();

    private static async Task PushAnEditWhoseSaveResponseAddsAsync(WorkspaceSynchronizer synchronizer, InMemoryFileAccessor fileAccessor, Mock<IIslandControlPlaneService> island, DirectoryPath workspace, Mock<ISyncDataverseClient> dataverse, BotComponentBase addedInTheCloud)
    {
        ReplaceText(fileAccessor, FindTopicPath(fileAccessor), "Topic.unused", "Topic.edited");
        CaptureSaves(island, save => CreateChangeSet("token-2", ConfirmComponentChanges(save).Append(new BotComponentInsert(addedInTheCloud))));
        await PushAsync(synchronizer, workspace, dataverse, await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None));
    }

    private static Task ReattachAsync(WorkspaceSynchronizer synchronizer, Mock<IIslandControlPlaneService> island, DirectoryPath workspace, Mock<ISyncDataverseClient> dataverse, bool updateWorkspaceDirectory, params BotComponentBase[] cloudComponents)
    {
        SetupRemoteChanges(island, CreateChangeSet("token-2", cloudComponents.Select(component => new BotComponentInsert(component)), bot: CreateBotEntity()));
        return RetargetSyncAsync(synchronizer, workspace, dataverse, updateWorkspaceDirectory);
    }

    private static async Task AssertAPushAfterAnUpdateDeletesNothingAsync(WorkspaceSynchronizer synchronizer, InMemoryFileAccessor fileAccessor, Mock<IIslandControlPlaneService> island, DirectoryPath workspace, Mock<ISyncDataverseClient> dataverse, BotComponentBase becameReadable)
    {
        MakeReadableInTheCache(fileAccessor, becameReadable);
        var saves = CaptureSaves(island);

        await PushAsync(synchronizer, workspace, dataverse, await synchronizer.ReadWorkspaceDefinitionAsync(workspace, CancellationToken.None));

        Assert.DoesNotContain(saves.SelectMany(save => save.BotComponentChanges), change => change is BotComponentDelete);
    }

    private static BotComponentBase CreateUnreadableComponent(UnreadableComponent kind, BotComponentReusePolicy reusePolicy, bool inserted = false)
        => kind == UnreadableComponent.LegacyRow
            ? CreateLegacyComponent(inserted ? InsertedLegacySchemaName : LegacySchemaName, reusePolicy)
            : CreateDialogComponent(inserted ? InsertedFutureSchemaName : FutureSchemaName, FutureFileText, reusePolicy);

    private static LegacyOrUnknownComponent CreateLegacyComponent(string schemaName, BotComponentReusePolicy reusePolicy, long componentType = 7)
        => new LegacyOrUnknownComponent.Builder
        {
            Id = Guid.NewGuid(),
            Version = 1,
            SchemaName = schemaName,
            ComponentTypeInt = componentType,
            Content = "# TransferCall\n- Transfert de l'appel",
            ShareContext = new ContentShareContext.Builder { ReusePolicy = reusePolicy },
        }.Build();

    private static Mock<ISyncDataverseClient> CreateLabelClient()
    {
        var labelClient = new Mock<ISyncDataverseClient>();
        labelClient.As<IComponentTypeLabelOperations>().Setup(operations => operations.GetComponentTypeLabelsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<long, string> { [7] = "Language generation", [15] = "Custom GPT", [21] = "Agent skill" });
        return labelClient;
    }

    private static Mock<ISyncDataverseClient> CreateFailingLabelClient(Exception failure)
    {
        var labelClient = new Mock<ISyncDataverseClient>();
        labelClient.As<IComponentTypeLabelOperations>().Setup(operations => operations.GetComponentTypeLabelsAsync(It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        return labelClient;
    }

    private static bool IsReadOnlySummary(string message) => message.StartsWith(ReadOnlyComponents.SummaryPrefix, StringComparison.Ordinal);

    private static BotComponentBase CreateDialogComponent(string schemaName, string dialogText, BotComponentReusePolicy reusePolicy = BotComponentReusePolicy.None, string? displayName = null)
    {
        using var yamlPassThroughScope = YamlSerializationContext.UseYamlPassThroughSerializationContext();
        var component = JsonSerializer.Deserialize<BotComponentBase>(new JsonObject { ["$kind"] = "DialogComponent", ["id"] = Guid.NewGuid().ToString(), ["version"] = 1, ["schemaName"] = schemaName, ["displayName"] = displayName ?? schemaName.Split('.').Last(), ["dialog"] = dialogText }.ToJsonString(), ElementSerializer.CreateOptions()) ?? throw new Xunit.Sdk.XunitException("Expected a component.");
        return component.WithShareContext(new ContentShareContext.Builder { ReusePolicy = reusePolicy }.Build());
    }

    private static BotComponentBase CreateExpensesSkill() => CreateDialogComponent(ExpensesSkillSchemaName, SkillText, displayName: ExpensesSkillName);

    private static FileAttachmentComponent CreateSkillFile(BotComponentBase skill)
    {
        var builder = new FileAttachmentComponent().WithSchemaName(SkillFileSchemaName).WithDisplayName(SkillFileDisplayName).WithDescription(SkillFileDescription).ToBuilder();
        builder.Id = Guid.NewGuid();
        builder.ParentBotComponentId = skill.Id;
        return builder.Build();
    }

    private static BotComponentBase CreateTravelSkill() => CreateDialogComponent(TravelSkillSchemaName, SkillText, displayName: TravelSkillName);

    private static Task<(WorkspaceSynchronizer Synchronizer, InMemoryFileAccessor FileAccessor, Mock<IIslandControlPlaneService> Island, DirectoryPath Workspace)> CloneSkillsAsync(Mock<ISyncDataverseClient> dataverse, IEnumerable<BotComponentBase> skillComponents, ISyncProgress? progress = null)
        => CloneAsync(dataverse, CreateAgentEntity(isCliAgent: true), skillComponents.Prepend(CreateTopic("Greeting", UnreferencedActivity)), progress);

    private static Mock<ISyncDataverseClient> CreateDataverseThatDownloadsSkillFiles()
    {
        var dataverse = CreateDataverse().Dataverse;
        dataverse.As<IStreamingKnowledgeFileClient>().Setup(client => client.DownloadKnowledgeFileAsync(It.IsAny<Stream>(), It.IsAny<BotComponentId>(), It.IsAny<CancellationToken>())).Returns<Stream, BotComponentId, CancellationToken>((destination, _, _) => destination.WriteAsync(Encoding.UTF8.GetBytes(SkillFileText), 0, SkillFileText.Length));
        return dataverse;
    }

    private static LegacyOrUnknownComponent CreateUnreadableCopy(BotComponentBase component)
        => new LegacyOrUnknownComponent.Builder
        {
            Id = component.Id,
            Version = component.Version + 1,
            SchemaName = component.SchemaNameString,
            DisplayName = component.DisplayName,
            ComponentTypeInt = 9,
            Content = "unreadable",
        }.Build();

    private static (BotComponentChange Change, BotComponentId ComponentId, long? CachedVersion) CreateRemoteChange(BotComponentBase cloned, UnreadableComponent kind, BotComponentReusePolicy reusePolicy, ChangeType changeType)
    {
        var inserted = CreateUnreadableComponent(kind, reusePolicy, inserted: true);
        return changeType switch
        {
            ChangeType.Create => (new BotComponentInsert(inserted), inserted.Id, inserted.Version),
            ChangeType.Update => (new BotComponentUpdate(cloned.WithVersion(2)), cloned.Id, 2),
            _ => (new BotComponentDelete(cloned.Id, cloned.Version), cloned.Id, null),
        };
    }

    private static void MakeReadableInTheCache(InMemoryFileAccessor fileAccessor, BotComponentBase component)
        => UpdateCache(fileAccessor, components =>
        {
            var cached = Assert.IsType<JsonObject>(Assert.Single(components, node => node?["id"]?.GetValue<string>() == component.Id.Value.ToString()));
            cached["dialog"] = ReadableTopicText;
        });

    private static void UpdateCache(InMemoryFileAccessor fileAccessor, Action<JsonArray> update)
    {
        var cache = Assert.IsType<JsonObject>(JsonNode.Parse(ReadText(fileAccessor, CachePath)));
        update(Assert.IsType<JsonArray>(cache["components"]));
        WriteText(fileAccessor, CachePath, cache.ToJsonString());
    }

    private static void AssertNotProjected(InMemoryFileAccessor fileAccessor, BotComponentBase component)
    {
        var schemaName = Assert.IsType<string>(component.SchemaNameString);
        Assert.DoesNotContain(GetWorkspaceFiles(fileAccessor), file => file.Key.Contains(schemaName, StringComparison.Ordinal) || file.Value.Contains(schemaName, StringComparison.Ordinal) || file.Value.Contains(FutureKind, StringComparison.Ordinal));
    }

    private static Dictionary<string, string> GetWorkspaceFiles(InMemoryFileAccessor fileAccessor)
        => fileAccessor.Files.Where(file => !file.Key.StartsWith(".mcs/", StringComparison.Ordinal)).ToDictionary(file => file.Key, file => Encoding.UTF8.GetString(file.Value));

    private static IEnumerable<string> ReadRecordedComponentIds(InMemoryFileAccessor fileAccessor)
        => Assert.IsType<JsonObject>(JsonNode.Parse(ReadText(fileAccessor, ReadOnlyComponentRecord.RecordPath))).Select(property => property.Key);

    private static WorkspaceSynchronizer CreateSynchronizer(Mock<IIslandControlPlaneService> island, IFileAccessor fileAccessor) => new(new SyncMcsFileParser(LspProjectorService.Instance), new SingleFileAccessorFactory(fileAccessor), island.Object, new TestSyncProgress(new List<string>()), new LspComponentPathResolver());

    private sealed class SingleFileAccessorFactory(IFileAccessor fileAccessor) : IFileAccessorFactory
    {
        public bool IsMemoryBacked => false;

        public IFileAccessor Create(DirectoryPath root) => fileAccessor;

        public void Release(DirectoryPath root)
        {
        }
    }

    private sealed class FailingFileAccessor(IFileAccessor inner, bool failsReplace = false, bool failsDirectoryDeletes = false) : IFileAccessor
    {
        public bool Exists(AgentFilePath path) => inner.Exists(path);

        public void CreateHiddenDirectory(AgentFilePath path) => inner.CreateHiddenDirectory(path);

        public Stream OpenWrite(AgentFilePath path) => inner.OpenWrite(path);

        public Stream OpenRead(AgentFilePath path) => inner.OpenRead(path);

        public void Delete(AgentFilePath path) => inner.Delete(path);

        public void DeleteDirectory(AgentFilePath path)
        {
            if (failsDirectoryDeletes)
            {
                throw new IOException($"Couldn't delete {path}.");
            }

            inner.DeleteDirectory(path);
        }

        public void Replace(AgentFilePath sourcePath, AgentFilePath targetPath)
        {
            if (failsReplace)
            {
                throw new IOException($"Couldn't replace {targetPath}.");
            }

            inner.Replace(sourcePath, targetPath);
        }

        public IEnumerable<AgentFilePath> ListFiles(string? relativeFolder = null, string filePattern = "*.*") => inner.ListFiles(relativeFolder, filePattern);
    }
}
