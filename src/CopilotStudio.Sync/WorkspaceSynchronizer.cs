// Copyright (C) Microsoft Corporation. All rights reserved.
// Ported from om/src/vscode/LanguageServers/PowerPlatformLS/Impl.PullAgent/Sync/WorkspaceSynchronizer.cs
// Key changes: ILspLogger → ISyncProgress, DataverseClient → ISyncDataverseClient

using Microsoft.CopilotStudio.Sync.Dataverse;
using Microsoft.Agents.ObjectModel;
using Microsoft.Agents.ObjectModel.Expressions;
using Microsoft.Agents.ObjectModel.FileProjection;
using Microsoft.Agents.ObjectModel.Merge;
using Microsoft.Agents.ObjectModel.Yaml;
using Microsoft.Agents.Platform.Content;
using Microsoft.Agents.Platform.Content.Exceptions;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.CopilotStudio.McsCore.Yaml;
using static Microsoft.CopilotStudio.Sync.Dataverse.SyncDataverseClient;

using Microsoft.CopilotStudio.McsCore;
namespace Microsoft.CopilotStudio.Sync;

/// <summary>
/// Helpers to write a <see cref="BotDefinition"/> to a file system via a
/// <see cref="IFileAccessor"/>.
/// Handles components, change tokens, etc. 
/// </summary>
internal class WorkspaceSynchronizer : IWorkspaceSynchronizer, IConnectionManagementService, IWorkflowActivationService, IWorkspaceRetargetService, IEnvironmentVariableDependencyValidator, IAuthoredWorkspaceReader, IReadOnlyComponentReader
{
    // We write internal state to our own hidden folder.
    // We can version this later by appending a version number subdir.
    private const string HiddenRoot = ".mcs";

    // Folder where workflows are stored.
    private const string WorkflowFolder = WorkflowWorkspace.WorkflowsFolderName;

    // Maximum allowed size for a workflow upload 125 MB (workflow.json + metadata.yml).
    private const long MaxWorkflowUploadSizeBytes = 125L * 1024 * 1024;

    private const int MaxParallelSyncOperations = 5;

    // Folder where environment variables are projected.
    private const string EnvironmentVariablesFolder = "environmentvariables";

    private const string EnvironmentVariableFileSuffix = ".mcs.yml";

    private static readonly Encoding Utf8WithoutByteOrderMark = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly AgentFilePath ChangeTokenPath = new AgentFilePath(HiddenRoot + "/changetoken.txt");

    /// <summary>
    /// Save a <see cref="AgentSyncInfo"/> in the hidden folder for future sync operations. 
    /// Client reads this path too, 
    /// </summary>
    private static readonly AgentFilePath ConnectionDetailsPath = new AgentFilePath(HiddenRoot + "/conn.json");

    private static readonly AgentFilePath GitIgnorePath = new AgentFilePath(HiddenRoot + "/.gitignore");

    // Capture the full BotDefinition.
    // This includes key information like:
    // - BotComponentId, Version (for later upload)
    // - original contents  - for providing diff; and reverting. 
    private static readonly AgentFilePath BotCachePath = new AgentFilePath(HiddenRoot + "/botdefinition.json");

    private static readonly AgentFilePath ReferencesBaselinePath = new AgentFilePath(HiddenRoot + "/.references-cache.yml");

    private static readonly AgentFilePath ConnectionsCachePath = new AgentFilePath(HiddenRoot + "/.connections-cache.json");

    private static readonly AgentFilePath ConnectorsSyncStatePath = new AgentFilePath(HiddenRoot + "/.connectors-sync.json");

    private static readonly AgentFilePath ConnectorsDownloadStatePath = new AgentFilePath(HiddenRoot + "/.connectors-download.json");

    private static readonly AgentFilePath KnowledgeSyncStatePath = new AgentFilePath(HiddenRoot + "/.knowledge-sync.json");

    private static readonly AgentFilePath AiPromptsSyncStatePath = new AgentFilePath(HiddenRoot + "/.aiprompts-sync.json");

    private static readonly AgentFilePath EnvironmentVariablesSyncStatePath = new AgentFilePath(HiddenRoot + "/.environmentvariables-sync.json");

    // Capture the full BotDefinition.
    // This includes key information like:
    // - BotComponentId, Version (for later upload)
    // - original contents  - for providing diff; and reverting. 
    private static readonly AgentFilePath OldBotCachePath = new AgentFilePath(HiddenRoot + "/botdefinition.yml");

    private static readonly AgentFilePath[] RemoteBindingFilePaths =
    {
        BotCachePath,
        OldBotCachePath,
        ReadOnlyComponentRecord.RecordPath,
        ChangeTokenPath,
        ReferencesBaselinePath,
        ConnectionsCachePath,
        ConnectorsSyncStatePath,
        ConnectorsDownloadStatePath,
        KnowledgeSyncStatePath,
        AiPromptsSyncStatePath,
        EnvironmentVariablesSyncStatePath,
        SyncedAssetKind.CustomConnector.CloudCopyPath,
        SyncedAssetKind.AiPrompt.CloudCopyPath,
    };

    private static readonly string EmptyGuidString = Guid.Empty.ToString();

    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    private static readonly JsonSerializerOptions LocalConnectorJsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static readonly Task<ImmutableArray<Change>> NoChangesTask = Task.FromResult(ImmutableArray<Change>.Empty);

    private static readonly Regex AiModelIdReferenceRegex = new Regex(@"aIModelId\s*:\s*([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})", RegexOptions.Compiled);

    private static readonly AgentFilePath RetargetBackupPath = new AgentFilePath(HiddenRoot + "/.retarget-backup.json");

    private static readonly AgentFilePath RetargetUploadedEnvironmentVariablesPath = new AgentFilePath(HiddenRoot + "/.retarget-uploaded-environmentvariables.json");

    /// <summary>
    /// Write the top-level <see cref="BotEntity"/>.
    /// </summary>
    private static readonly AgentFilePath SettingsPath = new AgentFilePath("settings.mcs.yml");

    /// <summary>
    /// Forward-looking workspace layout marker (TDD D29). Sync overlay, generic YAML
    /// (never MCS-parsed); CLI-only; layout-only (no identity/shape echo).
    /// </summary>
    private static readonly AgentFilePath AgentSyncMarkerPath = new AgentFilePath(AgentClassifier.WorkspaceLayoutMarkerFileName);

    /// <summary>
    /// Write connection references for provisioning.
    /// </summary>
    private static readonly AgentFilePath ConnectionReferencesPath = new AgentFilePath("connectionreferences.mcs.yml");

    /// <summary>
    /// Write the top-level <see cref="GptComponentMetadata"/>. This is different than the agent files for sub agents. 
    /// </summary>
    private static readonly AgentFilePath TopAgentPath = new AgentFilePath("agent.mcs.yml");

    /// <summary>
    /// Write the top-level <see cref="BotComponentCollection"/>.
    /// </summary>
    private static readonly AgentFilePath ComponentCollectionPath = new AgentFilePath("collection.mcs.yml");

    private static readonly AgentFilePath ReferencesCollectionPath = new AgentFilePath("references.mcs.yml");

    // Knowledge-file content folders (TDD D34). Shape-keyed, NOT a migration: classic stays
    // at knowledge/files/ byte-identical; only CLI uses capabilities/knowledge/files/, mirroring
    // the projection (LspProjection.FolderToElementTypes, D21/D30). Forward slashes match the
    // projection folder and the AgentFilePath key form (IFileAccessor.ListFiles normalizes
    // separators, so this is byte-equivalent to the prior Path.Combine value in production).
    private const string KnowledgeFilesSubPath = "knowledge/files";
    private const string CliKnowledgeFilesSubPath = "capabilities/knowledge/files";

    /// <summary>
    /// Icon path within the agent.
    /// </summary>
    private static readonly AgentFilePath IconPath = new AgentFilePath("icon.png");

    private const string KnowledgeDownloadStagingSuffix = ".download.tmp";

    private const string KeptKnowledgeFileMessage = "The environment deleted it after it was edited locally, so it is kept as a new local file. Delete it and its .mcs.yml metadata file to accept the deletion.";

    private const string BotComponentEntityName = "botcomponent";

    private const int KnowledgeDownloadStagingTokenLength = 32;

    private const long MaxKnowledgeFileSizeBytes = 125L * 1024 * 1024;

    private const int MaxParallelMemoryBackedKnowledgeDownloads = 2;

    private const int DefaultCopyBufferSize = 81920;

    private readonly IMcsFileParser _fileParser;
    private readonly IComponentPathResolver _pathResolver;
    private readonly IFileAccessorFactory _fileAccessorFactory;

    private int MaxParallelKnowledgeDownloads => _fileAccessorFactory.IsMemoryBacked ? MaxParallelMemoryBackedKnowledgeDownloads : MaxParallelSyncOperations;

    private IFileAccessor OpenWorkspace(DirectoryPath root) => _fileAccessorFactory.Create(root);

    private readonly IIslandControlPlaneService _islandControlPlaneService;
    private readonly ISyncProgress _syncProgress;
    private readonly IExpressionSyntaxAnalyzer _expressionSyntaxAnalyzer;

    private readonly object _connectionsCacheGate = new object();
    private readonly Dictionary<string, long> _connectionsCacheGeneration = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
    private const string FileAttachmentProjectionProbeComponentName = "__projection_probe";

    public WorkspaceSynchronizer(IMcsFileParser fileParser, IFileAccessorFactory writer, IIslandControlPlaneService islandControlPlanService, ISyncProgress syncProgress, IComponentPathResolver pathResolver, IExpressionSyntaxAnalyzer? expressionSyntaxAnalyzer = null)
    {
        _fileParser = fileParser;
        _fileAccessorFactory = writer;
        _islandControlPlaneService = islandControlPlanService;
        _syncProgress = syncProgress;
        _pathResolver = pathResolver;
        _expressionSyntaxAnalyzer = expressionSyntaxAnalyzer ?? EnvironmentVariableDependencies.DefaultAnalyzer;
    }

    public async Task CloneChangesAsync(
        DirectoryPath workspaceFolder,
        ReferenceTracker referenceTracker,
        AuthoringOperationContextBase operationContext,
        ISyncDataverseClient dataverseClient,
        AgentSyncInfo syncInfo,
        CancellationToken cancellationToken)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var changeToken = await GetChangeTokenOrNullAsync(fileAccessor, cancellationToken).ConfigureAwait(false);

        var result = await SyncWorkspaceAsync(
            workspaceFolder,
            operationContext,
            changeToken,
            updateWorkspaceDirectory: true,
            dataverseClient,
            syncInfo,
            null,
            cancellationToken).ConfigureAwait(false);

        if (result.Definition is BotComponentCollectionDefinition collection && collection.ComponentCollection is not null)
        {
            referenceTracker.MarkDeclaration(collection.GetRootSchemaName(), workspaceFolder);
        }

        await DownloadKnowledgeFilesAsync(workspaceFolder, dataverseClient, schemaNames: null, cancellationToken).ConfigureAwait(false);

        // On clone, if there is no GptComponentMetadata (Agent.mcs.yml), write a default one.
        // Skip for CLI agents: agent.mcs.yml is the classic GptComponentMetadata file, and
        // fabricating a default for a CLI agent creates a phantom GptComponent (TDD D22).
        var isAgent = result.Definition is BotDefinition;
        var isCliAgentClone = result.Definition is BotDefinition bd && bd.Entity != null && IsCliAgentEntity(bd.Entity);
        if (isAgent && !isCliAgentClone && !HasGptComponentMetadata(result.Changeset))
        {
            WriteDefaultGptComponentMetadata(fileAccessor, cancellationToken);
        }
    }

    // After we clone, we'll write references.mcs.yml which can map from one workspace to another.
    // Do this in 2 passes (rather than 1) because we don't know what order the workspaces will be written in. 
    // Need to fill in the file paths for where we actually cloned to. 
    public async Task ApplyTouchupsAsync(
        DirectoryPath workspaceFolder,
        ReferenceTracker referenceTracker,
        CancellationToken cancellation)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);

        // Do we have a references.mcs.yml?
        if (fileAccessor.Exists(ReferencesCollectionPath))
        {
            ReferencesSourceFile refs2;
            {
                using var file = fileAccessor.OpenRead(ReferencesCollectionPath);
                using var sr = new StreamReader(file);
                // No #if: small references file; boundary cancellation matches net10
                // ReadToEndAsync(CT) for our use case.
                cancellation.ThrowIfCancellationRequested();
                var yaml = await sr.ReadToEndAsync().ConfigureAwait(false);
                var refs = CodeSerializer.Deserialize<ReferencesSourceFile>(yaml);

                if (refs == null)
                {
                    return; // nop
                }
                var b1 = refs.ToBuilder();

                foreach (var item in b1.ComponentCollections)
                {
                    if (referenceTracker.TryGetComponentCollection(item.SchemaName, out var targetDirectory))
                    {
                        var relative = targetDirectory.GetRelativeFrom(workspaceFolder);

                        // Don't need both directory and schema name. 
                        item.SchemaName = new BotComponentCollectionSchemaName(string.Empty);
                        item.Directory = relative.ToString();
                    }
                }

                refs2 = b1.Build();
            } // dispose readers, release file lock so we can write. 

            {
                using var file = fileAccessor.OpenWrite(ReferencesCollectionPath);
                using var textWriter = new StreamWriter(file, Encoding.UTF8);
                CodeSerializer.SerializeWithoutKind(textWriter, refs2);
            }
        }

        WriteReferenceBaseline(
            fileAccessor,
            workspaceFolder,
            ReadCloudCacheSnapshot(fileAccessor, allowMissing: true));
    }

    private static void WriteDefaultGptComponentMetadata(IFileAccessor fileAccessor, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var file = fileAccessor.OpenWrite(TopAgentPath);
        using var sw = new StreamWriter(file, Encoding.UTF8);

        // This will create empty file, but at least still have kind marker.
        var elemement = new GptComponentMetadata();

        YamlSerializer.Serialize(sw, elemement);
    }

    private static bool HasGptComponentMetadata(PvaComponentChangeSet changeSet)
    {
        // This can happen on a newly created Agent without any of the metadata properties set.
        var hasGptComponentMetadata = changeSet.BotComponentChanges.Any(change =>
            change is BotComponentInsert insert &&
            insert.Component is not null &&
            insert.Component is GptComponent);
        return hasGptComponentMetadata;
    }

    // Pull incremental changes from cloud and write to disk.
    // Return resulting new bot definition with changes applied. 
    public async Task<DefinitionBase> PullExistingChangesAsync(
        DirectoryPath workspaceFolder,
        AuthoringOperationContextBase operationContext, // includes login info
        DefinitionBase previousDefinition, // user's view
        ISyncDataverseClient dataverseClient,
        AgentSyncInfo syncInfo,
        CancellationToken cancellationToken,
        bool downloadAllKnowledgeFiles = false,
        ICollection<WorkspaceDiagnostic>? conflicts = null,
        DeletedKnowledgeFileEdits deletedKnowledgeFileEdits = DeletedKnowledgeFileEdits.Keep,
        ImmutableArray<string>? approvedKnowledgeFileDeletions = null)
    {
        if (operationContext is BotComponentCollectionAuthoringOperationContext collectionContext)
        {
            downloadAllKnowledgeFiles = true;
        }

        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var originalSnapshot = ReadCloudCacheSnapshot(fileAccessor);
        var remoteComponentChanges = await GetRemoteComponentChangesAsync(fileAccessor, operationContext, cancellationToken).ConfigureAwait(false);
        var knowledgeFilesAtRisk = ResolveKnowledgeFilesAtRisk(fileAccessor, remoteComponentChanges.Changeset, previousDefinition, originalSnapshot, deletedKnowledgeFileEdits, approvedKnowledgeFileDeletions, cancellationToken);
        var keptKnowledgeFiles = deletedKnowledgeFileEdits == DeletedKnowledgeFileEdits.Discard ? [] : knowledgeFilesAtRisk;

        var workflows = await GetWorkflowsAsync(workspaceFolder, dataverseClient, syncInfo, fileAccessor, cancellationToken).ConfigureAwait(false);
        if (workflows.Succeeded)
        {
            var mergedConnectionReferences = previousDefinition.ConnectionReferences.Concat(workflows.ConnectionReferences)
                   .Where(cr => !string.IsNullOrEmpty(cr.ConnectionReferenceLogicalName.Value))
                   .GroupBy(cr => cr.ConnectionReferenceLogicalName.Value, StringComparer.OrdinalIgnoreCase)
                   .Select(g => g.Last())
                   .ToList();
            previousDefinition = previousDefinition.WithFlows(workflows.Workflows).WithConnectionReferences(mergedConnectionReferences);

            if (previousDefinition is BotComponentCollectionDefinition)
            {
                previousDefinition = OverrideConnectionReferencesWithUsed(previousDefinition);
            }
        }

        // Collect change conflicts
        var localChanges = await GetLocalChangesAsync(workspaceFolder, previousDefinition, originalSnapshot, includeSyncedAssets: false, cancellationToken).ConfigureAwait(false);
        var remoteChanges = await GetRemoteChangesAsync(fileAccessor, remoteComponentChanges, dataverseClient, syncInfo, originalSnapshot, includeSyncedAssets: false, cancellationToken).ConfigureAwait(false);

        var remoteChangeset = remoteChanges.Item1;

        var postPullSnapshotImage = (originalSnapshot ?? BotDefinition.Empty).ApplyChanges(remoteChangeset);
        var discoveredAiModelIds = ExtractAiModelIds(postPullSnapshotImage);
        var aiPrompts = await GetAIPromptsCoreAsync(workspaceFolder, dataverseClient, syncInfo, fileAccessor, discoveredAiModelIds.Count > 0 ? discoveredAiModelIds : null, cancellationToken).ConfigureAwait(false);
        if (!aiPrompts.IsDefaultOrEmpty)
        {
            previousDefinition = previousDefinition.WithAIModelDefinitions(BuildAIModelDefinitions(aiPrompts));
        }

        var currentWorkflowIds = workflows.Workflows.IsDefaultOrEmpty ? new HashSet<Guid>() : new HashSet<Guid>(workflows.Workflows.Select(f => f.WorkflowId.Value));
        var workflowRemoved = workflows.Succeeded && originalSnapshot != null && !originalSnapshot.Flows.IsDefaultOrEmpty && originalSnapshot.Flows.Any(f => !currentWorkflowIds.Contains(f.WorkflowId.Value));
        var connectionReferencesNeedOverride = workflowRemoved || remoteChangeset.BotComponentChanges.OfType<BotComponentDelete>().Any();

        // Apply raw changeSet on cloud cache
        var (newSnapshot, _) = BuildUpdatedCloudCache(fileAccessor, remoteChangeset, workflows.Succeeded ? workflows : null, aiPrompts, agentId: syncInfo.AgentId, overrideConnectionReferences: connectionReferencesNeedOverride, cachedSnapshot: originalSnapshot);

        // Resolve conflicting component / bot-entity edits via the shared
        // 3-way merge. CliAgentSyncSupport / Node G: this seam is identity
        // (schema-name) based and path-agnostic, so the CLI layered shape
        // flows through it unchanged — the layered files were already read
        // back into schema-name-keyed components by the Node E/F readers.
        var updatedChangeSet = WithoutDeletesOf(ApplyThreeWayMerge(localChanges, remoteChanges, originalSnapshot, out var mergeConflicts), keptKnowledgeFiles);

        var deletedComponents = GetDeletedComponents(originalSnapshot, updatedChangeSet);
        foreach (var newLocalFilePath in knowledgeFilesAtRisk.SelectMany(knowledgeFile => knowledgeFile.NewLocalFilePaths))
        {
            fileAccessor.Delete(newLocalFilePath);
        }

        await DownloadAndRecordKnowledgeFilesAsync(fileAccessor, dataverseClient, newSnapshot, SelectNamedKnowledgeFiles(downloadAllKnowledgeFiles ? newSnapshot.Components : GetUpsertedComponents(remoteChangeset.BotComponentChanges)), skipMissingAttachments: true, cancellationToken).ConfigureAwait(false);

        var updatedDefinition = await UpdateWorkspaceDirectoryAsync(fileAccessor, workspaceFolder, updatedChangeSet, previousDefinition, deletedComponents, dataverseClient, cancellationToken: cancellationToken, pathGroundingDefinition: GroundPreservedComponents(newSnapshot, mergeConflicts), overrideConnectionReferences: connectionReferencesNeedOverride || deletedComponents.Length > 0, previousCloudSnapshot: originalSnapshot, restorableReadOnlyComponents: ReadReadOnlyComponentRecord(fileAccessor)).ConfigureAwait(false);

        var reportedConflicts = conflicts != null ? new List<WorkspaceDiagnostic>() : null;
        reportedConflicts?.AddRange(keptKnowledgeFiles.Select(kept => new WorkspaceDiagnostic(kept.FilePath.ToString(), KeptKnowledgeFileMessage, 0, 0, WorkspaceDiagnosticKind.DeletedInEnvironment)));
        if (mergeConflicts.SettingsYaml != null)
        {
            await fileAccessor.WriteAsync(SettingsPath, new UTF8Encoding(false).GetBytes(mergeConflicts.SettingsYaml), cancellationToken).ConfigureAwait(false);
            reportedConflicts?.Add(CreateConflictDiagnostic(SettingsPath.ToString(), mergeConflicts.SettingsYaml));
        }

        await WriteConflictedComponentsAsync(fileAccessor, mergeConflicts, newSnapshot, reportedConflicts, cancellationToken).ConfigureAwait(false);
        WriteMergedEnvironmentVariables(fileAccessor, mergeConflicts, reportedConflicts);
        updatedDefinition = WithMergedEnvironmentVariables(updatedDefinition, mergeConflicts);

        if (conflicts != null && reportedConflicts != null)
        {
            CollectSkillManifestConflicts(fileAccessor, updatedDefinition, updatedDefinition.Components.ToList(), BuildComponentFolderOverrides(fileAccessor, updatedDefinition), reportedConflicts);
            foreach (var diagnostic in WorkspaceDiagnostic.GetDistinct(reportedConflicts))
            {
                conflicts.Add(diagnostic);
            }
        }

        WriteCloudCache(fileAccessor, newSnapshot);
        RecordReadOnlyComponents(fileAccessor, newSnapshot);
        await WriteChangeTokenAsync(fileAccessor, remoteChangeset, cancellationToken).ConfigureAwait(false);

        var connectorResolvedDefinition = await ResolveConnectionReferenceConnectorIdsAsync(updatedDefinition, dataverseClient, cancellationToken).ConfigureAwait(false);
        await WriteCustomConnectorsAsync(fileAccessor, workspaceFolder, connectorResolvedDefinition, dataverseClient, cancellationToken).ConfigureAwait(false);

        return updatedDefinition;
    }

    private static ImmutableArray<BotComponentBase> GetDeletedComponents(DefinitionBase? snapshot, PvaComponentChangeSet changeset)
    {
        var deletedComponents = ImmutableArray.CreateBuilder<BotComponentBase>();
        foreach (var delete in changeset.BotComponentChanges.OfType<BotComponentDelete>())
        {
            if (snapshot?.TryGetBotComponentById(delete.BotComponentId, out var component) == true)
            {
                deletedComponents.Add(component);
            }
        }

        return deletedComponents.ToImmutable();
    }

    private List<KnowledgeFileAtRisk> ResolveKnowledgeFilesAtRisk(IFileAccessor fileAccessor, PvaComponentChangeSet remoteChangeset, DefinitionBase localDefinition, DefinitionBase? cloudSnapshot, DeletedKnowledgeFileEdits deletedKnowledgeFileEdits, ImmutableArray<string>? approvedKnowledgeFileDeletions, CancellationToken cancellationToken)
    {
        var knowledgeFilesAtRisk = cloudSnapshot is null ? [] : FindKnowledgeFilesAtRisk(fileAccessor, remoteChangeset, localDefinition, cloudSnapshot, cancellationToken);
        var canBeKept = knowledgeFilesAtRisk.All(knowledgeFile => knowledgeFile.CanBeKept);
        if (knowledgeFilesAtRisk.Count > 0 && deletedKnowledgeFileEdits switch
        {
            DeletedKnowledgeFileEdits.Keep => !canBeKept,
            DeletedKnowledgeFileEdits.Discard => approvedKnowledgeFileDeletions is { } approved && !knowledgeFilesAtRisk.All(knowledgeFile => approved.Contains(knowledgeFile.FilePath.ToString())),
            _ => true,
        })
        {
            throw new DeletedKnowledgeFileEditsException(knowledgeFilesAtRisk.Select(knowledgeFile => knowledgeFile.FilePath.ToString()).ToList(), canBeKept);
        }

        return knowledgeFilesAtRisk;
    }

    private List<KnowledgeFileAtRisk> FindKnowledgeFilesAtRisk(IFileAccessor fileAccessor, PvaComponentChangeSet remoteChangeset, DefinitionBase localDefinition, DefinitionBase cloudSnapshot, CancellationToken cancellationToken)
    {
        var deletedIds = GetDeletedComponentIds(remoteChangeset);
        var upsertedKnowledgeFiles = GetUpsertedComponents(remoteChangeset.BotComponentChanges).OfType<FileAttachmentComponent>().ToList();
        if (deletedIds.Count == 0 && upsertedKnowledgeFiles.Count == 0)
        {
            return [];
        }

        var folderOverrides = BuildComponentFolderOverrides(fileAccessor, cloudSnapshot);
        var baseline = ReadKnowledgeSyncState(fileAccessor);
        var knowledgeFilesAtRisk = new List<KnowledgeFileAtRisk>();
        foreach (var cached in cloudSnapshot.Components.OfType<FileAttachmentComponent>())
        {
            var displaced = IsDisplacedInTheEnvironment(cached, deletedIds, upsertedKnowledgeFiles);
            if ((displaced || deletedIds.Contains(cached.Id)) && localDefinition.TryGetComponentBySchemaName(cached.SchemaNameString, out var local) && (!HasSameMetadata(local, cached, isRemoteChange: false) || IsPayloadEditedSinceLastSync(fileAccessor, cloudSnapshot, cached, baseline, folderOverrides)))
            {
                AgentFilePath? payloadPath = GetPayloadPath(cloudSnapshot, cached, folderOverrides) is { } path && fileAccessor.Exists(path) ? path : null;
                knowledgeFilesAtRisk.Add(new KnowledgeFileAtRisk(cached, payloadPath ?? GetStickyComponentPath(cached, cloudSnapshot, folderOverrides), payloadPath is not null && !displaced, []));
            }
        }

        foreach (var created in ScanForNewKnowledgeFiles(fileAccessor, cloudSnapshot, cloudSnapshot.Components.Select(component => component.SchemaNameString).ToHashSet(StringComparer.OrdinalIgnoreCase), new HashSet<string>(), cancellationToken).OfType<FileAttachmentComponent>().Where(created => IsDisplacedInTheEnvironment(created, deletedIds, upsertedKnowledgeFiles)))
        {
            var localFilePaths = GetKnowledgeFilePaths(GetStickyComponentPath(created, cloudSnapshot, folderOverrides), created).ToList();
            knowledgeFilesAtRisk.Add(new KnowledgeFileAtRisk(created, localFilePaths.Last(), CanBeKept: false, localFilePaths));
        }

        return knowledgeFilesAtRisk;
    }

    private static bool IsDisplacedInTheEnvironment(FileAttachmentComponent knowledgeFile, HashSet<BotComponentId> deletedIds, List<FileAttachmentComponent> upsertedKnowledgeFiles) => (knowledgeFile.ParentBotComponentId.HasValue && deletedIds.Contains(knowledgeFile.ParentBotComponentId.Value)) || upsertedKnowledgeFiles.Any(upserted => upserted.Id != knowledgeFile.Id && IsSameKnowledgeFile(upserted, knowledgeFile));

    private static PvaComponentChangeSet WithoutDeletesOf(PvaComponentChangeSet changeSet, IReadOnlyCollection<KnowledgeFileAtRisk> keptKnowledgeFiles)
    {
        if (keptKnowledgeFiles.Count == 0)
        {
            return changeSet;
        }

        var keptIds = keptKnowledgeFiles.Select(kept => kept.Component.Id).ToHashSet();
        var builder = changeSet.ToBuilder();
        RemoveChanges(builder.BotComponentChanges, change => change is BotComponentDelete delete && keptIds.Contains(delete.BotComponentId));
        return builder.Build();
    }

    private sealed record KnowledgeFileAtRisk(FileAttachmentComponent Component, AgentFilePath FilePath, bool CanBeKept, IReadOnlyList<AgentFilePath> NewLocalFilePaths);

    private static bool IsSameKnowledgeFile(FileAttachmentComponent first, FileAttachmentComponent second) => first.ParentBotComponentId == second.ParentBotComponentId && first.DisplayName is { Length: > 0 } firstName && second.DisplayName is { Length: > 0 } secondName && string.Equals(KnowledgeFilePath.NormalizeDisplayName(firstName), KnowledgeFilePath.NormalizeDisplayName(secondName), StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<BotComponentBase?> GetUpsertedComponents(IEnumerable<BotComponentChange> changes) => changes.OfType<BotComponentUpsert>().Select(change => change.Component);

    private static List<FileAttachmentComponent> SelectNamedKnowledgeFiles(IEnumerable<BotComponentBase?> components) => components.OfType<FileAttachmentComponent>().Where(component => !string.IsNullOrEmpty(component.DisplayName)).GroupBy(component => component.SchemaNameString, StringComparer.Ordinal).Select(group => group.Last()).ToList();

    private async Task<ImmutableArray<KnowledgeFileInfo>> DownloadAndRecordKnowledgeFilesAsync(IFileAccessor fileAccessor, ISyncDataverseClient dataverseClient, DefinitionBase snapshot, IReadOnlyCollection<FileAttachmentComponent> fileComponents, bool skipMissingAttachments, CancellationToken cancellationToken, bool keepFilesEditedSinceLastSync = false)
    {
        var folderOverrides = BuildComponentFolderOverrides(fileAccessor, snapshot);
        var componentsToDownload = keepFilesEditedSinceLastSync ? ExceptKnowledgeFilesEditedLocally(fileAccessor, snapshot, fileComponents, folderOverrides) : fileComponents;
        var downloaded = await DownloadKnowledgeComponentsAsync(fileAccessor, dataverseClient, snapshot, componentsToDownload, folderOverrides, skipMissingAttachments, cancellationToken).ConfigureAwait(false);
        RecordKnowledgeFilesBaseline(fileAccessor, snapshot, SelectDownloadedComponents(componentsToDownload, downloaded), folderOverrides);
        return downloaded;
    }

    private async Task<ImmutableArray<KnowledgeFileInfo>> DownloadKnowledgeComponentsAsync(
        IFileAccessor fileAccessor,
        ISyncDataverseClient dataverseClient,
        DefinitionBase snapshot,
        IReadOnlyCollection<FileAttachmentComponent> fileComponents,
        IReadOnlyDictionary<string, string> folderOverrides,
        bool skipMissingAttachments,
        CancellationToken cancellationToken)
    {
        var downloaded = new ConcurrentBag<KnowledgeFileInfo>();

        // #if kept: net10 uses Parallel.ForEachAsync with a memory-aware degree of
        // parallelism for concurrent knowledge-file downloads. netstandard2.0 has no
        // equivalent and the LCD foreach loses ~5x throughput when the agent has many
        // knowledge files. The cost is real, so we preserve the per-TFM behavior.
#if NETSTANDARD2_0
        foreach (var component in fileComponents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                downloaded.Add(await DownloadSingleKnowledgeFileAsync(fileAccessor, dataverseClient, component, snapshot, folderOverrides, cancellationToken).ConfigureAwait(false));
            }
            catch (DataverseRequestException ex) when (skipMissingAttachments && IsMissingFileAttachment(ex))
            {
                continue;
            }
            catch (KnowledgeFileTooLargeException tooLarge)
            {
                _syncProgress.Report(tooLarge.Message);
                continue;
            }
        }
#else
        await Parallel.ForEachAsync(fileComponents, new ParallelOptions
        {
            MaxDegreeOfParallelism = this.MaxParallelKnowledgeDownloads,
            CancellationToken = cancellationToken
        }, async (component, token) =>
        {
            try
            {
                downloaded.Add(await DownloadSingleKnowledgeFileAsync(fileAccessor, dataverseClient, component, snapshot, folderOverrides, token).ConfigureAwait(false));
            }
            catch (DataverseRequestException ex) when (skipMissingAttachments && IsMissingFileAttachment(ex))
            {
                return;
            }
            catch (KnowledgeFileTooLargeException tooLarge)
            {
                _syncProgress.Report(tooLarge.Message);
                return;
            }
        }).ConfigureAwait(false);
#endif

        return downloaded.ToImmutableArray();
    }

    private static List<FileAttachmentComponent> SelectDownloadedComponents(IReadOnlyCollection<FileAttachmentComponent> components, ImmutableArray<KnowledgeFileInfo> downloaded)
    {
        var downloadedSchemaNames = new HashSet<string>(downloaded.Select(info => info.SchemaName), StringComparer.Ordinal);
        return components.Where(component => downloadedSchemaNames.Contains(component.SchemaNameString)).ToList();
    }

    /// <summary>
    /// Removes BotComponentUpsert entries from the changeset when the component is structurally
    /// identical to the pre-pull cloud cache snapshot. Also clears the Bot entity if it hasn't
    /// changed, preventing unconditional settings.mcs.yml overwrites.
    /// </summary>
    private static PvaComponentChangeSet FilterUnchangedComponents(PvaComponentChangeSet changeSet, DefinitionBase? originalSnapshot)
    {
        if (originalSnapshot == null)
        {
            return changeSet;
        }

        var filteredChanges = ImmutableArray.CreateBuilder<BotComponentChange>();
        var anyRemoved = false;

        foreach (var change in changeSet.BotComponentChanges)
        {
            if (change is BotComponentUpsert upsert && upsert.Component is BotComponentBase component)
            {
                if (originalSnapshot.TryGetComponentBySchemaName(component.SchemaNameString, out var originalComponent) && IsSameContent(component, originalComponent))
                {
                    anyRemoved = true;
                    continue;
                }
            }

            filteredChanges.Add(change);
        }

        // Filter out the Bot entity if it hasn't changed from the snapshot.
        // Compare both settings properties AND IconBase64 — an icon-only change
        // must not be filtered out, or WriteBotEntityAsync will write the old icon.
        var filteredBot = changeSet.Bot;
        if (filteredBot != null && originalSnapshot is BotDefinition originalBotDef && originalBotDef.Entity != null)
        {
            var originalSettings = originalBotDef.Entity.WithOnlySettingsYamlProperties();
            var newSettings = filteredBot.WithOnlySettingsYamlProperties();
            if (originalSettings.Equals(newSettings, NodeComparison.Structural)
                && originalBotDef.Entity.IconBase64 == filteredBot.IconBase64)
            {
                filteredBot = null;
                anyRemoved = true;
            }
        }

        if (!anyRemoved)
        {
            return changeSet;
        }

        var builder = changeSet.ToBuilder();
        builder.BotComponentChanges.Clear();
        foreach (var change in filteredChanges)
        {
            builder.BotComponentChanges.Add(change);
        }
        var result = builder.Build();
        if (filteredBot == null)
        {
            result = result.WithBot(null);
        }
        return result;
    }

    private static bool IsSameContent(BotComponentBase component, BotComponentBase originalComponent)
    {
        var root = component.RootElement?.WithoutMcsMetadata();
        var originalRoot = originalComponent.RootElement?.WithoutMcsMetadata();
        if (root is null || originalRoot is null || !root.Equals(originalRoot, NodeComparison.Structural))
        {
            return false;
        }

        return HasSameMetadata(component, originalComponent, isRemoteChange: true);
    }

    /// <summary>
    /// CliAgentSyncSupport / Node G: the 3-way merge orchestration extracted
    /// from <see cref="PullExistingChangesAsync"/> so it is testable in
    /// isolation (the pull entry point mixes real-filesystem workflow / AI
    /// prompt handling with the in-memory accessor, which makes it
    /// impractical to drive end-to-end in a unit test).
    /// </summary>
    /// <remarks>
    /// This is a behaviour-preserving extraction: it computes the same
    /// conflict set and applies the same per-component and bot-entity merges
    /// the inline block did, then runs <see cref="FilterUnchangedComponents"/>.
    /// It is a pure transform over (local changes, remote changes, original
    /// snapshot) — it performs no I/O, does not touch the cloud cache or
    /// change token, and does not handle workflows / AI prompts / knowledge
    /// downloads (those stay in the caller). The merge is identity (schema
    /// name) based: environment variables edited locally are merged into the
    /// conflict report, while connection references and other
    /// non-<c>BotComponent</c> changes are NOT 3-way merged here (the remote
    /// changeset's entries pass through), matching the classic-shape behaviour.
    /// </remarks>
    internal PvaComponentChangeSet ApplyThreeWayMerge(
        (PvaComponentChangeSet ChangeSet, ImmutableArray<Change> Changes) localChanges,
        (PvaComponentChangeSet ChangeSet, ImmutableArray<Change> Changes) remoteChanges,
        DefinitionBase? originalSnapshot)
    {
        return ApplyThreeWayMerge(localChanges, remoteChanges, originalSnapshot, out _);
    }

    internal PvaComponentChangeSet ApplyThreeWayMerge(
        (PvaComponentChangeSet ChangeSet, ImmutableArray<Change> Changes) localChanges,
        (PvaComponentChangeSet ChangeSet, ImmutableArray<Change> Changes) remoteChanges,
        DefinitionBase? originalSnapshot,
        out MergeConflictReport conflicts)
    {
        conflicts = new MergeConflictReport();
        var localChangesWithoutKnowledgeFiles = localChanges.Changes
            .Where(c => c.ChangeKind != BotElementKind.FileAttachmentComponent.ToString())
            .ToImmutableArray();

        var conflictingChanges = GetConflicts(localChangesWithoutKnowledgeFiles, remoteChanges.Changes);

        var remoteChangeset = remoteChanges.ChangeSet;
        var updatedChangeSetBuilder = remoteChangeset.ToBuilder();
        MergeEnvironmentVariableChanges(localChanges.ChangeSet, updatedChangeSetBuilder.EnvironmentVariableChanges, originalSnapshot, conflicts);
        MergeKnowledgeFileDescriptions(updatedChangeSetBuilder.BotComponentChanges, originalSnapshot ?? BotDefinition.Empty, localChanges.ChangeSet, conflicts);
        if (conflictingChanges.Length != 0)
        {
            //  Apply 3-way diff on conflicting items and update changeSet
            foreach (var schemaName in conflictingChanges)
            {
                var localChange = localChanges.ChangeSet.BotComponentChanges.OfType<BotComponentUpsert>().FirstOrDefault(c => c.Component?.SchemaNameString == schemaName)?.Component;

                var remoteChange = remoteChangeset.BotComponentChanges.OfType<BotComponentUpsert>().FirstOrDefault(c => c.Component?.SchemaNameString == schemaName);
                var remoteChangeComponent = remoteChange?.Component;
                BotComponentBase? originalComponent = null;
                if (originalSnapshot?.TryGetComponentBySchemaName(schemaName, out var component) == true)
                {
                    originalComponent = component;
                }


                // If both are deletes, there is nothing to merge
                if (localChange == null && remoteChange == null)
                {
                    continue;
                }

                // Merge changes into a new component
                var updatedComponent = MergeComponent(schemaName, originalComponent, localChange, remoteChangeComponent, out var conflict);
                var conflicted = conflict.Conflicted;

                if (conflicted && updatedComponent != null)
                {
                    conflicts.ComponentsBySchemaName[schemaName] = new MergeConflictComponent(conflict.Yaml, updatedComponent, conflict.DisplayName, conflict.Description);
                }

                // Update change set with new component
                if (remoteChange != null)
                {
                    updatedChangeSetBuilder.BotComponentChanges.Remove(remoteChange);
                }
                else if (conflicted && localChange != null && originalComponent != null)
                {
                    var remoteDelete = updatedChangeSetBuilder.BotComponentChanges.OfType<BotComponentDelete>().FirstOrDefault(change => change.BotComponentId == originalComponent.Id);
                    if (remoteDelete != null)
                    {
                        updatedChangeSetBuilder.BotComponentChanges.Remove(remoteDelete);
                    }
                }

                if (localChange == null)
                {
                    updatedChangeSetBuilder.BotComponentChanges.Add(new BotComponentInsert(updatedComponent));
                }
                else
                {
                    updatedChangeSetBuilder.BotComponentChanges.Add(new BotComponentUpdate(updatedComponent));
                }
            }
        }

        PvaComponentChangeSet updatedChangeSet;

        // Conflict on Bot Entity
        if (localChanges.ChangeSet.Bot != null
            && remoteChanges.ChangeSet.Bot != null
            && localChanges.ChangeSet.Bot.Version != remoteChanges.ChangeSet.Bot.Version)
        {
            var remoteBot = remoteChanges.ChangeSet.Bot;
            var bot = MergeBotEntitySettings((originalSnapshot as BotDefinition)?.Entity, localChanges.ChangeSet.Bot, remoteBot, out var conflictedSettingsYaml);
            conflicts.SettingsYaml = conflictedSettingsYaml;
            // The 3-way merge operates on settings YAML only (WithOnlySettingsYamlProperties
            // strips IconBase64 and other metadata from original/remote). Restore non-settings
            // properties — including IconBase64 — from the remote bot.
            bot = remoteBot.ApplySettingsYamlProperties(bot).WithPublishStateFrom(remoteBot);
            updatedChangeSetBuilder.Bot = bot;
            updatedChangeSet = updatedChangeSetBuilder.Build();
        }
        else
        {
            updatedChangeSet = updatedChangeSetBuilder.Build().WithBot(remoteChanges.ChangeSet.Bot);
        }

        // Filter out components that are identical to the pre-pull cloud cache snapshot.
        // This prevents silently overwriting local edits when the server returns a full
        // component set (non-delta) instead of just the changed components.
        updatedChangeSet = FilterUnchangedComponents(updatedChangeSet, originalSnapshot);

        return updatedChangeSet;
    }

    private void MergeEnvironmentVariableChanges(PvaComponentChangeSet localChangeSet, IList<EnvironmentVariableChange> remoteChanges, DefinitionBase? originalSnapshot, MergeConflictReport conflicts)
    {
        var baseline = originalSnapshot ?? BotDefinition.Empty;
        var originalEnvironmentVariables = GetEnvironmentVariablesBySchemaName(baseline.EnvironmentVariables);
        var localEnvironmentVariables = GetEnvironmentVariablesBySchemaName(GetUpsertedEnvironmentVariables(localChangeSet));
        var locallyDeletedSchemaNames = new HashSet<string>(localChangeSet.EnvironmentVariableChanges.OfType<EnvironmentVariableDelete>().Select(delete => GetChangedName(delete, baseline)).OfType<string>(), StringComparer.OrdinalIgnoreCase);
        var locallyResolvedSchemaNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var remoteChangesForSchemaName in remoteChanges.GroupBy(change => GetChangedName(change, baseline) ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            var schemaName = remoteChangesForSchemaName.Key;
            var remoteEnvironmentVariable = remoteChangesForSchemaName.OfType<EnvironmentVariableUpsert>().Select(upsert => upsert.EnvironmentVariable).LastOrDefault(environmentVariable => environmentVariable != null);
            originalEnvironmentVariables.TryGetValue(schemaName, out var originalEnvironmentVariable);
            if (remoteEnvironmentVariable != null && originalEnvironmentVariable != null && HasSameContent(remoteEnvironmentVariable, originalEnvironmentVariable))
            {
                locallyResolvedSchemaNames.Add(schemaName);
            }
            else if (localEnvironmentVariables.TryGetValue(schemaName, out var localEnvironmentVariable) || remoteEnvironmentVariable != null && locallyDeletedSchemaNames.Contains(schemaName))
            {
                locallyResolvedSchemaNames.Add(schemaName);
                conflicts.EnvironmentVariablesBySchemaName[schemaName] = MergeEnvironmentVariable(originalEnvironmentVariable, localEnvironmentVariable, remoteEnvironmentVariable);
            }
        }

        RemoveConflictingChanges(remoteChanges, change => locallyResolvedSchemaNames.Contains(GetChangedName(change, baseline) ?? string.Empty));
    }

    private MergedEnvironmentVariable MergeEnvironmentVariable(EnvironmentVariableDefinition? originalEnvironmentVariable, EnvironmentVariableDefinition? localEnvironmentVariable, EnvironmentVariableDefinition? remoteEnvironmentVariable)
    {
        var mergedYaml = localEnvironmentVariable is null || remoteEnvironmentVariable is null ? McsConflictMarkers.Build(localEnvironmentVariable is null ? null : CodeSerializer.Serialize(localEnvironmentVariable), remoteEnvironmentVariable is null ? null : CodeSerializer.Serialize(remoteEnvironmentVariable)) : MergeStrings(originalEnvironmentVariable is null ? null : CodeSerializer.Serialize(WithEnvironmentVariableTargetMetadata(originalEnvironmentVariable, remoteEnvironmentVariable)), CodeSerializer.Serialize(WithEnvironmentVariableTargetMetadata(localEnvironmentVariable, remoteEnvironmentVariable)), CodeSerializer.Serialize(remoteEnvironmentVariable));
        return new MergedEnvironmentVariable(mergedYaml, ContainsConflictMarkers(mergedYaml) ? null : DeserializeEnvironmentVariable(mergedYaml));
    }

    internal string MergeStrings(string? original, string? local, string? remote)
    {
        var encoding = Encoding.UTF8;
        var diffOption = new DiffOptions();
        var originalFile = DiffFile.Create(new StringReader(original ?? string.Empty), encoding, diffOption);
        var localFile = DiffFile.Create(new StringReader(local ?? string.Empty), encoding, diffOption);
        var remoteDiff = DiffFile.Create(new StringReader(remote ?? string.Empty), encoding, diffOption);
        var mergeOptions = new MergeOptions();
        var mergeList = MergeFinder.Merge(originalFile, localFile, remoteDiff, new DiffLineComparer(mergeOptions), mergeOptions);
        using var writer = new StringWriter();
        new MergeOutput(mergeOptions, writer).Output(originalFile, localFile, remoteDiff, mergeList);
        return writer.ToString();
    }

    internal BotComponentBase? MergeComponent(string schemaName, BotComponentBase? originalComponent, BotComponentBase? localChange, BotComponentBase? remoteChange, out ComponentMergeConflict conflict)
    {
        var isInlineSkill = SkillBodyProjection.IsInlineSkill(originalComponent) || SkillBodyProjection.IsInlineSkill(localChange) || SkillBodyProjection.IsInlineSkill(remoteChange);
        var mergedSkillContent = isInlineSkill
            ? MergeStrings(SkillBodyProjection.GetContent(originalComponent), SkillBodyProjection.GetContent(localChange), SkillBodyProjection.GetContent(remoteChange))
            : null;

        var localAnchor = WithoutSkillContent(localChange);
        var mergedString = MergeStrings(GetMcsYaml(WithoutSkillContent(originalComponent)), SerializeAnchor(localAnchor), GetMcsYaml(WithoutSkillContent(remoteChange)));

        var descriptionConflicted = !TryMergeMetaInfo(originalComponent?.Description, localChange?.Description, remoteChange?.Description, out var description);
        var mergedMetaDescription = descriptionConflicted ? localChange?.Description : description;

        var displayNameConflicted = !TryMergeMetaInfo(originalComponent?.DisplayName, localChange?.DisplayName, remoteChange?.DisplayName, out var displayName);

        var bodyConflicted = ContainsConflictMarkers(mergedString);
        var remoteDeleted = localChange != null && remoteChange == null;
        var preserveComponent = bodyConflicted || remoteDeleted;

        conflict = new ComponentMergeConflict(
            preserveComponent || descriptionConflicted || displayNameConflicted,
            remoteDeleted
                ? McsConflictMarkers.Build(SerializeAnchor(localAnchor), null)
                : bodyConflicted || descriptionConflicted || displayNameConflicted ? mergedString : null,
            displayNameConflicted ? new McsMetadataConflict(localChange?.DisplayName, remoteChange?.DisplayName) : null,
            descriptionConflicted ? new McsMetadataConflict(localChange?.Description, remoteChange?.Description) : null);

        if (preserveComponent)
        {
            var conflictedComponent = WithSkillContent(localChange ?? remoteChange ?? originalComponent, isInlineSkill, mergedSkillContent);

            return localChange != null && remoteChange != null ? WithDescription(conflictedComponent, mergedMetaDescription) : conflictedComponent;
        }

        var mergedContent = CodeSerializer.Deserialize(mergedString, originalComponent?.RootElement?.GetType() ?? localChange?.RootElement?.GetType() ?? remoteChange?.RootElement?.GetType() ?? typeof(BotElement), null);
        var mergedMetaDisplayName = displayNameConflicted ? localChange?.DisplayName : displayName;

        var (component, error) = _fileParser.CompileFileModel(schemaName, mergedContent, mergedMetaDisplayName, mergedMetaDescription);

        if (error != null)
        {
            throw error;
        }

        if (component == null)
        {
            throw new ArgumentException($"Unable to merge local and remote changes");
        }

        var mergedComponent = component.WithId(
            remoteChange?.Id.HasValue == true
            ? remoteChange.Id
            : originalComponent?.Id.HasValue == true
                ? originalComponent.Id
                : Guid.Empty).WithVersion(remoteChange?.Version ?? localChange?.Version ?? 0);

        var mergedParentBotComponentId = remoteChange?.ParentBotComponentId ?? originalComponent?.ParentBotComponentId ?? localChange?.ParentBotComponentId;
        if (mergedParentBotComponentId.HasValue)
        {
            var mergedBuilder = mergedComponent.ToBuilder();
            mergedBuilder.ParentBotComponentId = mergedParentBotComponentId.Value;
            mergedComponent = mergedBuilder.Build();
        }

        return WithSkillContent(mergedComponent, isInlineSkill, mergedSkillContent);
    }

    private static BotComponentBase? WithoutSkillContent(BotComponentBase? component)
        => component == null ? null : SkillBodyProjection.WithContent(component, null);

    private static string? SerializeAnchor(BotComponentBase? anchor)
        => anchor?.RootElement == null ? null : CodeSerializer.Serialize(anchor.RootElement);

    private static BotComponentBase? WithSkillContent(BotComponentBase? component, bool isInlineSkill, string? content)
        => !isInlineSkill || component == null ? component : SkillBodyProjection.WithContent(component, string.IsNullOrEmpty(content) ? null : content);

    private static BotComponentBase? WithDescription(BotComponentBase? component, string? description)
    {
        if (component == null || string.Equals(component.Description, description, StringComparison.Ordinal))
        {
            return component;
        }

        var builder = component.ToBuilder();
        builder.Description = description;
        return builder.Build();
    }

    internal ImmutableArray<string> GetConflicts(ImmutableArray<Change> local, ImmutableArray<Change> remote)
    {
        return local.Select(m => m.SchemaName).Intersect(remote.Select(r => r.SchemaName)).ToImmutableArray();
    }

    /// <summary>Resolves a three-way metadata merge, returning false only when both sides are present and changed the value differently.</summary>
    private static bool TryMergeMetaInfo(string? originalMeta, string? localMeta, string? remoteMeta, out string? merged) => TryMergeMetaInfo(originalMeta, localMeta, remoteMeta, string.Equals, out merged) || localMeta == null || remoteMeta == null;

    private static bool TryMergeMetaInfo(string? originalMeta, string? localMeta, string? remoteMeta, Func<string?, string?, bool> isSameMeta, out string? merged)
    {
        merged = localMeta;

        if (isSameMeta(localMeta, remoteMeta))
        {
            return true;
        }

        if (isSameMeta(originalMeta, localMeta))
        {
            merged = remoteMeta;
            return true;
        }

        if (isSameMeta(originalMeta, remoteMeta))
        {
            return true;
        }

        merged = remoteMeta;
        return false;
    }

    public async Task<PushChangesetResult> PushChangesetAsync(
        DirectoryPath workspaceFolder,
        AuthoringOperationContextBase operationContext, // includes login info
        PvaComponentChangeSet pushChangeset, // local changes to push up.
        ISyncDataverseClient dataverseClient,
        Guid? agentId,
        CloudFlowMetadata? cloudFlowMetadata,
        ImmutableArray<AIPromptMetadata> aiPrompts,
        CancellationToken cancellationToken,
        bool uploadAllKnowledgeFiles = false)
        => await PushChangesetAsync(workspaceFolder, operationContext, RemoveComponentCollectionChanges(pushChangeset), dataverseClient, agentId, cloudFlowMetadata, aiPrompts, cancellationToken, GetComponentCollectionChanges(pushChangeset), uploadAllKnowledgeFiles).ConfigureAwait(false);

    private async Task<PushChangesetResult> PushChangesetAsync(DirectoryPath workspaceFolder, AuthoringOperationContextBase operationContext, PvaComponentChangeSet pushChangeset, ISyncDataverseClient dataverseClient, Guid? agentId, CloudFlowMetadata? cloudFlowMetadata, ImmutableArray<AIPromptMetadata> aiPrompts, CancellationToken cancellationToken, ImmutableArray<BotComponentCollectionChange> componentCollectionChanges, bool uploadAllKnowledgeFiles = false, AuthoringOperationContextBase? contentSaveContextOverride = null, DefinitionBase? cloudSnapshot = null, ImmutableArray<string>? approvedEnvironmentVariableOverwrites = null)
    {
        // CliAgentSyncSupport / Node Q2 (TDD D29 evolution contract): fail closed if the
        // workspace declares an UNKNOWN-higher layoutVersion than this tooling supports.
        // Packing/pushing a newer layout we cannot interpret could relocate or drop files,
        // so refuse rather than risk corruption (best-effort at most on read, never on write).
        var layoutGateAccessor = this.OpenWorkspace(workspaceFolder);
        CliAgentBotEntityReader.ThrowIfUnsupportedHigherLayoutVersion(layoutGateAccessor, "push");

        if (operationContext is BotComponentCollectionAuthoringOperationContext collectionContext)
        {
            uploadAllKnowledgeFiles = true;
        }

        var contentSaveContext = contentSaveContextOverride ?? operationContext;
        pushChangeset = await ResolveExistingConnectionReferenceInsertsAsync(pushChangeset, dataverseClient, cancellationToken).ConfigureAwait(false);
        pushChangeset = await ResolveEnvironmentVariableDependenciesAsync(layoutGateAccessor, pushChangeset, cloudSnapshot, dataverseClient, approvedEnvironmentVariableOverwrites, cancellationToken).ConfigureAwait(false);
        RecordRetargetUploadedEnvironmentVariables(layoutGateAccessor, pushChangeset);

        // Upload will atomically:
        //  - send up changes,
        //  - receive new changes - including "confirmation" changes for the *files we just updated*
        // - This will include new version numbers (especially for newly created components) and new changetoken.
        var hasContentAuthoringChanges = HasContentAuthoringChanges(pushChangeset);
        var changeset = hasContentAuthoringChanges ? await _islandControlPlaneService.SaveChangesAsync(contentSaveContext, pushChangeset, cancellationToken).ConfigureAwait(false) : new PvaComponentChangeSet(Enumerable.Empty<BotComponentChange>(), null, pushChangeset.ChangeToken);

        Dictionary<string, Guid> resolvedComponentCollectionIds;
        try
        {
            resolvedComponentCollectionIds = await ApplyComponentCollectionLinkChangesAsync(dataverseClient, agentId, componentCollectionChanges, cancellationToken).ConfigureAwait(false);
        }
        catch when (hasContentAuthoringChanges)
        {
            await WriteChangeSetAsync(workspaceFolder, changeset, cloudFlowMetadata, aiPrompts, agentId, dataverseClient, cancellationToken).ConfigureAwait(false);
            throw;
        }

        changeset = AddComponentCollectionChanges(changeset, ApplyResolvedComponentCollectionIds(componentCollectionChanges, resolvedComponentCollectionIds));

        var postPushSnapshot = await WriteChangeSetAsync(workspaceFolder, changeset, cloudFlowMetadata, aiPrompts, agentId, dataverseClient, cancellationToken).ConfigureAwait(false);

        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        await WriteCustomConnectorsAsync(fileAccessor, workspaceFolder, postPushSnapshot, dataverseClient, cancellationToken, preserveLocalChanges: true).ConfigureAwait(false);

        var numberOfUploadedFiles = 0;
        if (uploadAllKnowledgeFiles && postPushSnapshot != null)
        {
            var newFileComponents = postPushSnapshot.Components.OfType<FileAttachmentComponent>().ToList();
            if (newFileComponents.Count > 0)
            {
                var baseline = ReadKnowledgeSyncState(fileAccessor);
                var folderOverrides = BuildComponentFolderOverrides(fileAccessor, postPushSnapshot);
                var newHashes = new ConcurrentDictionary<string, string>(baseline, StringComparer.OrdinalIgnoreCase);
                var uploaded = new ConcurrentBag<string>();

                // #if kept: net10 uses Parallel.ForEachAsync with MaxDegreeOfParallelism=5
                // for concurrent knowledge-file uploads; netstandard2.0 has no equivalent
                // and the LCD foreach loses ~5x throughput. Cost is real, so we preserve
                // per-TFM behavior.
#if NETSTANDARD2_0
                foreach (var newFileComponent in newFileComponents)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await UploadKnowledgeFileIfChangedAsync(fileAccessor, postPushSnapshot, newFileComponent, baseline, newHashes, uploaded, dataverseClient, folderOverrides, cancellationToken).ConfigureAwait(false);
                }
#else
                await Parallel.ForEachAsync(newFileComponents, new ParallelOptions
                {
                    MaxDegreeOfParallelism = MaxParallelSyncOperations,
                    CancellationToken = cancellationToken
                },
                async (newFileComponent, cancellationToken) =>
                {
                    await UploadKnowledgeFileIfChangedAsync(fileAccessor, postPushSnapshot, newFileComponent, baseline, newHashes, uploaded, dataverseClient, folderOverrides, cancellationToken).ConfigureAwait(false);
                }).ConfigureAwait(false);
#endif

                numberOfUploadedFiles = uploaded.Count;
                if (numberOfUploadedFiles > 0)
                {
                    WriteKnowledgeSyncState(fileAccessor, newHashes);
                }
            }
        }

        var result = new PushChangesetResult
        {
            UploadedKnowledgeFileCount = numberOfUploadedFiles,
        };

        return result;
    }

    private static ImmutableArray<BotComponentCollectionChange> GetComponentCollectionChanges(PvaComponentChangeSet changeSet) => changeSet.ComponentCollectionChanges.IsDefaultOrEmpty ? ImmutableArray<BotComponentCollectionChange>.Empty : changeSet.ComponentCollectionChanges.ToImmutableArray();

    private static PvaComponentChangeSet RemoveComponentCollectionChanges(PvaComponentChangeSet changeSet)
    {
        if (changeSet.ComponentCollectionChanges.IsDefaultOrEmpty)
        {
            return changeSet;
        }

        var builder = changeSet.ToBuilder();
        builder.ComponentCollectionChanges.Clear();
        return builder.Build();
    }

    private static PvaComponentChangeSet AddComponentCollectionChanges(PvaComponentChangeSet changeSet, ImmutableArray<BotComponentCollectionChange> componentCollectionChanges)
    {
        if (componentCollectionChanges.IsDefaultOrEmpty)
        {
            return changeSet;
        }

        var builder = changeSet.ToBuilder();
        foreach (var componentCollectionChange in componentCollectionChanges)
        {
            builder.ComponentCollectionChanges.Add(componentCollectionChange);
        }
        return builder.Build();
    }

    private static async Task<PvaComponentChangeSet> ResolveExistingConnectionReferenceInsertsAsync(
        PvaComponentChangeSet changeSet,
        ISyncDataverseClient dataverseClient,
        CancellationToken cancellationToken)
    {
        var inserts = changeSet.ConnectionReferenceChanges
            .OfType<ConnectionReferenceInsert>()
            .Where(insert => insert.ConnectionReference != null)
            .ToList();
        if (inserts.Count == 0)
        {
            return changeSet;
        }

        // Provisioning or an earlier partial push may already have created these global records.
        var existing = await dataverseClient.GetConnectionReferencesByLogicalNamesAsync(
            inserts.Select(insert => insert.ConnectionReference).OfType<ConnectionReference>().Select(reference => reference.ConnectionReferenceLogicalName.Value),
            cancellationToken).ConfigureAwait(false);
        var existingByName = existing.ToDictionary(reference => reference.ConnectionReferenceLogicalName, StringComparer.OrdinalIgnoreCase);
        var builder = changeSet.ToBuilder();
        builder.ConnectionReferenceChanges.Clear();
        foreach (var change in changeSet.ConnectionReferenceChanges)
        {
            if (change is ConnectionReferenceInsert insert &&
                insert.ConnectionReference is { } reference &&
                existingByName.TryGetValue(reference.ConnectionReferenceLogicalName.Value, out var cloud))
            {
                if (cloud.ConnectionReferenceId == Guid.Empty)
                {
                    throw new InvalidOperationException($"Existing connection reference '{cloud.ConnectionReferenceLogicalName}' has no cloud identifier.");
                }

                var referenceBuilder = reference.ToBuilder();
                referenceBuilder.Id = cloud.ConnectionReferenceId;
                referenceBuilder.Version = cloud.Version;
                referenceBuilder.ConnectionId = cloud.ConnectionId ?? string.Empty;
                builder.ConnectionReferenceChanges.Add(new ConnectionReferenceUpdate(referenceBuilder.Build()));
            }
            else
            {
                builder.ConnectionReferenceChanges.Add(change);
            }
        }

        return builder.Build();
    }

    private async Task<PvaComponentChangeSet> ResolveEnvironmentVariableDependenciesAsync(IFileAccessor fileAccessor, PvaComponentChangeSet changeSet, DefinitionBase? cloudSnapshot, ISyncDataverseClient dataverseClient, ImmutableArray<string>? approvedEnvironmentVariableOverwrites, CancellationToken cancellationToken)
    {
        if (dataverseClient is not IEnvironmentVariableOperations environmentVariableOperations)
        {
            return changeSet;
        }

        var referencingComponents = EnvironmentVariableDependencies.GetReferencingComponents(GetUpsertedComponents(changeSet.BotComponentChanges).OfType<BotComponentBase>(), _expressionSyntaxAnalyzer);
        var upsertedNames = GetUpsertedEnvironmentVariableNames(changeSet);
        if (referencingComponents.Count == 0 && upsertedNames.Count == 0)
        {
            return changeSet;
        }

        cloudSnapshot ??= ReadCloudCacheSnapshot(fileAccessor, allowMissing: true) ?? BotDefinition.Empty;
        var insertedNames = GetEnvironmentVariableNames(changeSet.EnvironmentVariableChanges.OfType<EnvironmentVariableInsert>().Select(insert => insert.EnvironmentVariable));
        var cachedNames = GetEnvironmentVariableNames(cloudSnapshot.EnvironmentVariables);
        var namesToCheck = referencingComponents.Select(group => group.Key).Concat(insertedNames.Where(schemaName => !EnvironmentVariableOwnership.IsOwnedBy(schemaName, cloudSnapshot))).Where(schemaName => !cachedNames.Contains(schemaName)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var sharedUpsertedNames = upsertedNames.Where(schemaName => !EnvironmentVariableOwnership.IsOwnedBy(schemaName, cloudSnapshot)).ToList();
        if (namesToCheck.Count == 0 && sharedUpsertedNames.Count == 0)
        {
            return changeSet;
        }

        var existingDefinitions = (await environmentVariableOperations.GetEnvironmentVariableDefinitionsBySchemaNamesAsync(namesToCheck.Concat(sharedUpsertedNames).Distinct(StringComparer.OrdinalIgnoreCase), cancellationToken).ConfigureAwait(false)).ToDictionary(definition => definition.SchemaName, StringComparer.OrdinalIgnoreCase);
        var projectedFiles = ListEnvironmentVariableFiles(fileAccessor);
        var builder = changeSet.ToBuilder();
        builder.EnvironmentVariableChanges.Clear();
        foreach (var change in changeSet.EnvironmentVariableChanges)
        {
            if (change is EnvironmentVariableInsert { EnvironmentVariable: { } environmentVariable } && !EnvironmentVariableOwnership.IsOwnedBy(environmentVariable.SchemaName.Value, cloudSnapshot) && existingDefinitions.TryGetValue(environmentVariable.SchemaName.Value, out var existingDefinition))
            {
                builder.EnvironmentVariableChanges.Add(CreateEnvironmentVariableUpdate(environmentVariable, existingDefinition, GetEnvironmentVariablePath(projectedFiles, environmentVariable.SchemaName.Value)));
            }
            else
            {
                builder.EnvironmentVariableChanges.Add(change);
            }
        }

        var missingNames = new List<string>();
        foreach (var schemaName in namesToCheck.Where(schemaName => !insertedNames.Contains(schemaName)))
        {
            if (projectedFiles.TryGetValue(schemaName, out var path) && await ReadEnvironmentVariableFileAsync(fileAccessor, path, cancellationToken).ConfigureAwait(false) is { } environmentVariable)
            {
                builder.EnvironmentVariableChanges.Add(existingDefinitions.TryGetValue(schemaName, out var existingDefinition) ? CreateEnvironmentVariableUpdate(environmentVariable, existingDefinition, path) : new EnvironmentVariableInsert(environmentVariable));
            }
            else if (!existingDefinitions.ContainsKey(schemaName))
            {
                missingNames.Add(schemaName);
            }
        }

        if (missingNames.Count > 0)
        {
            throw new WorkspaceValidationException(CreateMissingEnvironmentVariableDiagnostics(fileAccessor, cloudSnapshot.ApplyChanges(changeSet), referencingComponents, missingNames, static _ => false));
        }

        var resolvedChangeSet = builder.Build();
        var overwrittenNames = GetUpsertedEnvironmentVariableNames(resolvedChangeSet).Where(schemaName => !EnvironmentVariableOwnership.IsOwnedBy(schemaName, cloudSnapshot) && existingDefinitions.ContainsKey(schemaName)).ToList();
        ThrowIfAnyEnvironmentVariable(overwrittenNames.Where(schemaName => existingDefinitions[schemaName].IsManaged), projectedFiles, CreateManagedEnvironmentVariableDiagnostic);
        if (approvedEnvironmentVariableOverwrites is { } approvedNames)
        {
            ThrowIfAnyEnvironmentVariable(overwrittenNames.Where(schemaName => !approvedNames.Contains(schemaName, StringComparer.OrdinalIgnoreCase)), projectedFiles, CreateUnapprovedOverwriteDiagnostic);
        }

        return resolvedChangeSet;
    }

    private static void ThrowIfAnyEnvironmentVariable(IEnumerable<string> schemaNames, IReadOnlyDictionary<string, AgentFilePath> projectedFiles, Func<string, AgentFilePath, WorkspaceDiagnostic> createDiagnostic)
    {
        var diagnostics = schemaNames.Select(schemaName => createDiagnostic(schemaName, GetEnvironmentVariablePath(projectedFiles, schemaName))).ToImmutableArray();
        if (!diagnostics.IsEmpty)
        {
            throw new WorkspaceValidationException(diagnostics);
        }
    }

    private static WorkspaceDiagnostic CreateManagedEnvironmentVariableDiagnostic(string schemaName, AgentFilePath path) => new WorkspaceDiagnostic(path.ToString(), $"Environment variable '{schemaName}' is managed in the target environment, so it can't be changed. Discard the change to {path}, then try again.", 0, 0, WorkspaceDiagnosticKind.ManagedDependency);

    private static WorkspaceDiagnostic CreateUnapprovedOverwriteDiagnostic(string schemaName, AgentFilePath path) => new WorkspaceDiagnostic(path.ToString(), $"Environment variable '{schemaName}' already exists in the target environment, and overwriting it wasn't approved. Reattach again to approve the overwrite, or discard the change to {path}.", 0, 0, WorkspaceDiagnosticKind.UnapprovedOverwrite);

    private static EnvironmentVariableUpdate CreateEnvironmentVariableUpdate(EnvironmentVariableDefinition environmentVariable, SyncDataverseClient.EnvironmentVariableDefinitionInfo existingDefinition, AgentFilePath path)
    {
        if (existingDefinition.DefinitionId == Guid.Empty)
        {
            throw new WorkspaceValidationException([new WorkspaceDiagnostic(path.ToString(), $"Existing environment variable '{existingDefinition.SchemaName}' has no cloud identifier.", 0, 0)]);
        }

        var existingValue = existingDefinition.Values.FirstOrDefault();
        return new EnvironmentVariableUpdate(WithEnvironmentVariableTargetMetadata(environmentVariable, new EnvironmentVariableDefinitionId(existingDefinition.DefinitionId), existingDefinition.Version, existingValue is null ? default : new EnvironmentVariableValueId(existingValue.ValueId), existingValue?.Version ?? 0));
    }

    public async Task<EnvironmentVariableDependencyCheck> ValidateEnvironmentVariableDependenciesAsync(DirectoryPath workspaceFolder, DefinitionBase workspaceDefinition, bool isRetarget, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
    {
        if (dataverseClient is not IEnvironmentVariableOperations environmentVariableOperations)
        {
            return EnvironmentVariableDependencyCheck.None;
        }

        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var collectionComponentSchemaNames = await GetReferencedCollectionComponentSchemaNamesAsync(workspaceFolder, cancellationToken).ConfigureAwait(false);
        var referencingComponents = EnvironmentVariableDependencies.GetReferencingComponents(GetAuthoredComponents(workspaceDefinition).Where(component => !IsComponentCollectionOwned(workspaceDefinition, component) && !collectionComponentSchemaNames.Contains(component.SchemaNameString)), _expressionSyntaxAnalyzer);
        var projectedFiles = ListEnvironmentVariableFiles(fileAccessor);
        var namesToCheck = referencingComponents.Select(group => group.Key).Where(schemaName => !projectedFiles.ContainsKey(schemaName)).ToList();
        var cloudSnapshot = new Lazy<DefinitionBase?>(() => ReadCloudCacheSnapshot(fileAccessor, allowMissing: true));
        var changedSharedFiles = projectedFiles.Where(file => !EnvironmentVariableOwnership.IsOwnedBy(file.Key, workspaceDefinition) && !(isRetarget && IsUneditedCloudCopy(fileAccessor, cloudSnapshot.Value, file))).ToDictionary(file => file.Key, file => file.Value, StringComparer.OrdinalIgnoreCase);
        if (namesToCheck.Count == 0 && changedSharedFiles.Count == 0)
        {
            return EnvironmentVariableDependencyCheck.None;
        }

        var targetDefinitions = (await environmentVariableOperations.GetEnvironmentVariableDefinitionsBySchemaNamesAsync(namesToCheck.Concat(changedSharedFiles.Keys), cancellationToken).ConfigureAwait(false)).ToDictionary(definition => definition.SchemaName, StringComparer.OrdinalIgnoreCase);
        var missingNames = namesToCheck.Where(schemaName => !targetDefinitions.ContainsKey(schemaName)).ToList();
        if (missingNames.Count > 0)
        {
            return new EnvironmentVariableDependencyCheck(CreateMissingEnvironmentVariableDiagnostics(fileAccessor, workspaceDefinition, referencingComponents, missingNames, GetEnvironmentVariableNames(cloudSnapshot.Value?.EnvironmentVariables).Contains), ImmutableArray<string>.Empty);
        }

        var heldDefinitions = targetDefinitions.Values.Where(definition => changedSharedFiles.ContainsKey(definition.SchemaName)).ToList();
        return new EnvironmentVariableDependencyCheck(heldDefinitions.Where(definition => definition.IsManaged).Select(definition => CreateManagedEnvironmentVariableDiagnostic(definition.SchemaName, changedSharedFiles[definition.SchemaName])).ToImmutableArray(), heldDefinitions.Where(definition => !definition.IsManaged).Select(definition => definition.SchemaName).OrderBy(schemaName => schemaName, StringComparer.OrdinalIgnoreCase).ToImmutableArray());
    }

    private ImmutableArray<WorkspaceDiagnostic> CreateMissingEnvironmentVariableDiagnostics(IFileAccessor fileAccessor, DefinitionBase definition, ILookup<string, BotComponentBase> referencingComponents, IEnumerable<string> missingNames, Func<string, bool> isInWorkspaceCache)
    {
        var folderOverrides = BuildComponentFolderOverrides(fileAccessor, definition);
        return missingNames.SelectMany(schemaName => referencingComponents[schemaName].Select(component => new WorkspaceDiagnostic(GetChangeUri(fileAccessor, component, definition, folderOverrides), isInWorkspaceCache(schemaName) ? $"Environment variable '{schemaName}' is not in the workspace. Run Get to include it, or install the solution that provides it in the target environment, then try again." : $"Environment variable '{schemaName}' does not exist in the target environment. Create it there or install the solution that provides it, or remove the reference, then try again.", 0, 0, WorkspaceDiagnosticKind.MissingDependency))).ToImmutableArray();
    }

    private static bool HasContentAuthoringChanges(PvaComponentChangeSet changeSet)
        => changeSet.Bot != null
            || changeSet.BotComponentChanges.Any()
            || changeSet.ConnectorDefinitionChanges.Any()
            || changeSet.EnvironmentVariableChanges.Any()
            || changeSet.ConnectionReferenceChanges.Any()
            || changeSet.AIPluginOperationChanges.Any()
            || changeSet.DataverseTableSearchChanges.Any()
            || changeSet.DataverseTableSearchEntityConfigurationChanges.Any()
            || changeSet.ConnectedAgentDefinitionChanges.Any();

    private static async Task<Dictionary<string, Guid>> ApplyComponentCollectionLinkChangesAsync(ISyncDataverseClient dataverseClient, Guid? agentId, ImmutableArray<BotComponentCollectionChange> componentCollectionChanges, CancellationToken cancellationToken)
    {
        var resolvedComponentCollectionIds = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        if (componentCollectionChanges.IsDefaultOrEmpty)
        {
            return resolvedComponentCollectionIds;
        }

        if (!agentId.HasValue || agentId == Guid.Empty)
        {
            throw new InvalidOperationException("Cannot update component collection links without an agent id.");
        }

        if (dataverseClient is not ISyncComponentCollectionDataverseClient componentCollectionDataverseClient)
        {
            throw new InvalidOperationException("Dataverse client does not support component collection link updates.");
        }

        if (componentCollectionChanges.OfType<BotComponentCollectionDelete>().Any(delete => delete.BotComponentCollectionId.Value == Guid.Empty))
        {
            throw new InvalidOperationException("A component collection link is missing its cloud identifier and cannot be removed. Get the latest changes before pushing again.");
        }

        var componentCollectionIdsToInstall = new List<Guid>();
        var componentCollectionIdsToUninstall = new List<Guid>();
        var linkMutationFailed = false;
        foreach (var componentCollectionChange in componentCollectionChanges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (componentCollectionChange is BotComponentCollectionUpsert upsert && upsert.ComponentCollection is not null)
            {
                var resolvedComponentCollectionId = await ResolveComponentCollectionIdAsync(componentCollectionDataverseClient, upsert.ComponentCollection, cancellationToken).ConfigureAwait(false);
                componentCollectionIdsToInstall.Add(resolvedComponentCollectionId);
                resolvedComponentCollectionIds[upsert.ComponentCollection.SchemaName.Value] = resolvedComponentCollectionId;
            }
            else if (componentCollectionChange is BotComponentCollectionDelete delete)
            {
                componentCollectionIdsToUninstall.Add(delete.BotComponentCollectionId.Value);
            }
        }

        async Task ApplyLinkMutationsAsync(List<Guid> componentCollectionIds, Func<Guid, Guid, CancellationToken, Task> applyLinkMutationAsync)
        {
            foreach (var componentCollectionId in componentCollectionIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await applyLinkMutationAsync(agentId.Value, componentCollectionId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    linkMutationFailed = true;
                }
            }
        }

        await ApplyLinkMutationsAsync(componentCollectionIdsToInstall, componentCollectionDataverseClient.InstallComponentCollectionOnAgentAsync).ConfigureAwait(false);
        await ApplyLinkMutationsAsync(componentCollectionIdsToUninstall, componentCollectionDataverseClient.UninstallComponentCollectionFromAgentAsync).ConfigureAwait(false);

        if (linkMutationFailed)
        {
            throw new InvalidOperationException("Some component collection links could not be updated and may be partially applied in the cloud. Get the latest changes before pushing again.");
        }

        return resolvedComponentCollectionIds;
    }

    private static ImmutableArray<BotComponentCollectionChange> ApplyResolvedComponentCollectionIds(ImmutableArray<BotComponentCollectionChange> componentCollectionChanges, IReadOnlyDictionary<string, Guid> resolvedComponentCollectionIds)
    {
        if (componentCollectionChanges.IsDefaultOrEmpty || resolvedComponentCollectionIds.Count == 0)
        {
            return componentCollectionChanges;
        }

        var builder = ImmutableArray.CreateBuilder<BotComponentCollectionChange>(componentCollectionChanges.Length);
        foreach (var componentCollectionChange in componentCollectionChanges)
        {
            if (componentCollectionChange is BotComponentCollectionUpsert upsert
                && upsert.ComponentCollection is not null
                && resolvedComponentCollectionIds.TryGetValue(upsert.ComponentCollection.SchemaName.Value, out var resolvedComponentCollectionId))
            {
                var cloudProjectedComponentCollection = BuildCloudProjectedComponentCollection(upsert.ComponentCollection.SchemaName.Value, resolvedComponentCollectionId);
                builder.Add(componentCollectionChange is BotComponentCollectionInsert ? new BotComponentCollectionInsert(cloudProjectedComponentCollection) : new BotComponentCollectionUpdate(cloudProjectedComponentCollection));
            }
            else
            {
                builder.Add(componentCollectionChange);
            }
        }

        return builder.MoveToImmutable();
    }

    private static BotComponentCollection BuildCloudProjectedComponentCollection(string schemaName, Guid cloudId)
        => (CodeSerializer.Deserialize<BotComponentCollection>($"schemaName: {schemaName}")
            ?? throw new InvalidOperationException($"Could not create component collection '{schemaName}'."))
            .WithId(new BotComponentCollectionId(cloudId));

    private static async Task<Guid> ResolveComponentCollectionIdAsync(ISyncComponentCollectionDataverseClient dataverseClient, BotComponentCollection componentCollection, CancellationToken cancellationToken)
    {
        var componentCollectionId = await dataverseClient.GetComponentCollectionIdBySchemaNameAsync(componentCollection.SchemaName.Value, cancellationToken).ConfigureAwait(false);
        if (componentCollectionId != Guid.Empty)
        {
            return componentCollectionId;
        }

        var createdComponentCollection = await dataverseClient.CreateComponentCollectionAsync(componentCollection.DisplayName ?? componentCollection.SchemaName.Value, componentCollection.SchemaName.Value, cancellationToken).ConfigureAwait(false);
        return createdComponentCollection.Id;
    }

    public Task<ImmutableArray<KnowledgeFileInfo>> ListKnowledgeFilesAsync(DirectoryPath workspaceFolder, CancellationToken cancellationToken)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        return Task.FromResult(ReadCloudCacheSnapshot(fileAccessor, allowMissing: true) is { } snapshot ? ListKnowledgeFiles(fileAccessor, snapshot, cancellationToken) : ImmutableArray<KnowledgeFileInfo>.Empty);
    }

    public async Task<ImmutableArray<ReadOnlyComponentInfo>> ListReadOnlyComponentsAsync(DirectoryPath workspaceFolder, ISyncDataverseClient? dataverseClient, CancellationToken cancellationToken)
    {
        if (ReadCloudCacheSnapshot(this.OpenWorkspace(workspaceFolder), allowMissing: true) is not { } cloudCache)
        {
            return ImmutableArray<ReadOnlyComponentInfo>.Empty;
        }

        var components = ReadOnlyComponents.GetListed(cloudCache).ToList();
        var componentTypeLabels = ReadOnlyComponents.NeedsComponentTypeLabels(components) && dataverseClient is IComponentTypeLabelOperations labelOperations ? await GetComponentTypeLabelsAsync(labelOperations, cancellationToken).ConfigureAwait(false) : ImmutableDictionary<long, string>.Empty;
        return components.Select(component => ReadOnlyComponents.Describe(component, componentTypeLabels)).ToImmutableArray();
    }

    public string? GetCloudComponentContent(DirectoryPath workspaceFolder, string componentId) => Guid.TryParse(componentId, out var id) && ReadCloudCacheSnapshot(this.OpenWorkspace(workspaceFolder), allowMissing: true) is { } cloudCache && cloudCache.TryGetBotComponentById(new BotComponentId(id), out var component) ? ReadOnlyComponents.SerializeContent(component) : null;

    private async Task<IReadOnlyDictionary<long, string>> GetComponentTypeLabelsAsync(IComponentTypeLabelOperations labelOperations, CancellationToken cancellationToken)
    {
        try
        {
            return await labelOperations.GetComponentTypeLabelsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is DataverseRequestException or HttpRequestException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _syncProgress.Report(ReadOnlyComponents.TypeNumbersMessage);
            return ImmutableDictionary<long, string>.Empty;
        }
    }

    private void RecordReadOnlyComponents(IFileAccessor fileAccessor, DefinitionBase cloudCache)
    {
        ReadOnlyComponentRecord.Write(fileAccessor, cloudCache);
        if (ReadOnlyComponents.DescribeSummary(cloudCache) is { } summary)
        {
            _syncProgress.Report(summary);
        }
    }

    private ReadOnlyComponentRecord ReadReadOnlyComponentRecord(IFileAccessor fileAccessor)
    {
        var record = ReadOnlyComponentRecord.Read(fileAccessor);
        if (record.IsUnreadable)
        {
            _syncProgress.Report(ReadOnlyComponentRecord.UnreadableMessage);
        }

        return record;
    }

    private ImmutableArray<KnowledgeFileInfo> ListKnowledgeFiles(IFileAccessor fileAccessor, DefinitionBase definition, CancellationToken cancellationToken)
    {
        var folderOverrides = BuildComponentFolderOverrides(fileAccessor, definition);
        var builder = ImmutableArray.CreateBuilder<KnowledgeFileInfo>();
        foreach (var component in definition.Components.OfType<FileAttachmentComponent>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (component.DisplayName is not { Length: > 0 } displayName || IsComponentCollectionOwned(definition, component) || GetParentSkillSchema(component, definition) != null)
            {
                continue;
            }

            builder.Add(new KnowledgeFileInfo
            {
                SchemaName = component.SchemaNameString,
                FileName = KnowledgeFilePath.NormalizeDisplayName(displayName),
                RelativePath = PathHelper.ToInternalCanonicalPath(GetKnowledgeContentFilePath(GetStickyComponentPath(component, definition, folderOverrides), displayName).ToString()),
            });
        }

        return builder.ToImmutable();
    }

    public async Task<ImmutableArray<KnowledgeFileInfo>> DownloadKnowledgeFilesAsync(
        DirectoryPath workspaceFolder,
        ISyncDataverseClient dataverseClient,
        IReadOnlyCollection<string>? schemaNames,
        CancellationToken cancellationToken)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var snapshot = ReadCloudCacheSnapshot(fileAccessor, allowMissing: true);
        if (snapshot == null)
        {
            return ImmutableArray<KnowledgeFileInfo>.Empty;
        }

        var requestedSchemaNames = schemaNames != null && schemaNames.Count > 0 ? new HashSet<string>(schemaNames, StringComparer.OrdinalIgnoreCase) : null;
        return await DownloadAndRecordKnowledgeFilesAsync(fileAccessor, dataverseClient, snapshot, snapshot.Components.OfType<FileAttachmentComponent>().Where(c => !string.IsNullOrEmpty(c.DisplayName)).Where(c => !IsComponentCollectionOwned(snapshot, c)).Where(c => requestedSchemaNames == null || requestedSchemaNames.Contains(c.SchemaNameString)).ToList(), skipMissingAttachments: requestedSchemaNames == null, cancellationToken, keepFilesEditedSinceLastSync: requestedSchemaNames == null).ConfigureAwait(false);
    }

    public async Task<ImmutableArray<string>> UploadKnowledgeFilesAsync(DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var snapshot = ReadCloudCacheSnapshot(fileAccessor, allowMissing: true);
        if (snapshot == null)
        {
            return ImmutableArray<string>.Empty;
        }

        var fileComponents = snapshot.Components
            .OfType<FileAttachmentComponent>()
            .Where(c => !string.IsNullOrEmpty(c.DisplayName))
            .Where(c => !IsComponentCollectionOwned(snapshot, c))
            .ToList();

        var baseline = ReadKnowledgeSyncState(fileAccessor);
        var folderOverrides = BuildComponentFolderOverrides(fileAccessor, snapshot);
        var newHashes = new ConcurrentDictionary<string, string>(baseline, StringComparer.OrdinalIgnoreCase);
        var uploaded = new ConcurrentBag<string>();

        ThrowIfWorkspaceInvalid(fileAccessor, snapshot, folderOverrides);

#if NETSTANDARD2_0
        foreach (var component in fileComponents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await UploadKnowledgeFileIfChangedAsync(fileAccessor, snapshot, component, baseline, newHashes, uploaded, dataverseClient, folderOverrides, cancellationToken).ConfigureAwait(false);
        }
#else
        await Parallel.ForEachAsync(fileComponents, new ParallelOptions
        {
            MaxDegreeOfParallelism = MaxParallelSyncOperations,
            CancellationToken = cancellationToken
        }, async (component, ct) =>
        {
            await UploadKnowledgeFileIfChangedAsync(fileAccessor, snapshot, component, baseline, newHashes, uploaded, dataverseClient, folderOverrides, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);

#endif

        if (!uploaded.IsEmpty)
        {
            WriteKnowledgeSyncState(fileAccessor, newHashes);
        }

        return uploaded.ToImmutableArray();
    }

    private async Task UploadKnowledgeFileIfChangedAsync(
        IFileAccessor fileAccessor,
        DefinitionBase snapshot,
        FileAttachmentComponent component,
        IReadOnlyDictionary<string, string> baseline,
        ConcurrentDictionary<string, string> newHashes,
        ConcurrentBag<string> uploaded,
        ISyncDataverseClient dataverseClient,
        IReadOnlyDictionary<string, string> folderOverrides,
        CancellationToken cancellationToken)
    {
        if (component.DisplayName is not { Length: > 0 } displayName || GetEditedPayload(fileAccessor, snapshot, component, baseline, folderOverrides) is not { } payload)
        {
            return;
        }

        var (contentPath, hash) = payload;

        if (dataverseClient is IStreamingKnowledgeFileClient streamingClient)
        {
            using var contentStream = fileAccessor.OpenRead(contentPath);
            await streamingClient.UploadKnowledgeFileAsync(
                contentStream,
                component.Id.Value,
                displayName,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            EnsureDiskStagingAllowed();
            var stagingFolder = CreateTempFolder("mcs-knowledge-upload-");
            try
            {
                var stagedFile = KnowledgeFilePath.GetLocalPath(stagingFolder, displayName);
                Directory.CreateDirectory(Path.GetDirectoryName(stagedFile)
                    ?? throw new InvalidOperationException("A staged knowledge file must have a containing directory."));

                using (var source = fileAccessor.OpenRead(contentPath))
                using (var staged = new FileStream(stagedFile, FileMode.Create, FileAccess.Write, FileShare.None, DefaultCopyBufferSize, useAsync: true))
                {
                    await source.CopyToAsync(staged, DefaultCopyBufferSize, cancellationToken).ConfigureAwait(false);
                }

                await dataverseClient.UploadKnowledgeFileAsync(
                    stagingFolder,
                    component.Id.Value,
                    displayName,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                TryDeleteDirectory(stagingFolder);
            }
        }

        if (hash != null)
        {
            newHashes[GetKnowledgeSyncKey(component)] = hash;
        }

        uploaded.Add(displayName);
    }

    private (AgentFilePath ContentPath, string? Hash)? GetEditedPayload(IFileAccessor fileAccessor, DefinitionBase snapshot, FileAttachmentComponent component, IReadOnlyDictionary<string, string> baseline, IReadOnlyDictionary<string, string> folderOverrides)
    {
        if (GetPayloadPath(snapshot, component, folderOverrides) is not { } contentPath || !IsValidFileToUpload(fileAccessor, contentPath))
        {
            return null;
        }

        var hash = ComputeKnowledgeFileHash(fileAccessor, contentPath);
        return MatchesKnowledgeBaseline(component, hash, baseline) ? null : (contentPath, hash);
    }

    private bool HasEditedPayload(IFileAccessor fileAccessor, DefinitionBase snapshot, FileAttachmentComponent component, IReadOnlyDictionary<string, string> baseline, IReadOnlyDictionary<string, string> folderOverrides) => GetPayloadPath(snapshot, component, folderOverrides) is { } contentPath && fileAccessor.Exists(contentPath) && !MatchesKnowledgeBaseline(component, ComputeKnowledgeFileHash(fileAccessor, contentPath), baseline);

    private bool IsPayloadEditedSinceLastSync(IFileAccessor fileAccessor, DefinitionBase snapshot, FileAttachmentComponent component, IReadOnlyDictionary<string, string> baseline, IReadOnlyDictionary<string, string> folderOverrides) => baseline.ContainsKey(GetKnowledgeSyncKey(component)) && HasEditedPayload(fileAccessor, snapshot, component, baseline, folderOverrides);

    private AgentFilePath? GetPayloadPath(DefinitionBase snapshot, FileAttachmentComponent component, IReadOnlyDictionary<string, string> folderOverrides) => component.DisplayName is { Length: > 0 } displayName ? GetKnowledgeContentFilePath(GetStickyComponentPath(component, snapshot, folderOverrides), displayName) : null;

    private static bool MatchesKnowledgeBaseline(FileAttachmentComponent component, string? hash, IReadOnlyDictionary<string, string> baseline) => hash != null && baseline.TryGetValue(GetKnowledgeSyncKey(component), out var syncedHash) && string.Equals(syncedHash, hash, StringComparison.Ordinal);

    private async Task<KnowledgeFileInfo> DownloadSingleKnowledgeFileAsync(
        IFileAccessor fileAccessor,
        ISyncDataverseClient dataverseClient,
        FileAttachmentComponent component,
        DefinitionBase snapshot,
        IReadOnlyDictionary<string, string> folderOverrides,
        CancellationToken cancellationToken)
    {
        var componentPath = GetStickyComponentPath(component, snapshot, folderOverrides);
        var displayName = component.DisplayName
            ?? throw new InvalidOperationException("A knowledge attachment must have a file name.");
        var localDisplayName = KnowledgeFilePath.NormalizeDisplayName(displayName);
        var contentPath = GetKnowledgeContentFilePath(componentPath, displayName);

        var stagingPath = new AgentFilePath($"{contentPath}.{Guid.NewGuid():N}{KnowledgeDownloadStagingSuffix}");
        var staged = false;
        var promotionStarted = false;
        var destinationExistedBeforePromotion = false;
        try
        {
            if (dataverseClient is IStreamingKnowledgeFileClient streamingClient)
            {
                using (var destination = new BoundedWriteStream(fileAccessor.OpenWrite(stagingPath), MaxKnowledgeFileSizeBytes, displayName))
                {
                    await streamingClient.DownloadKnowledgeFileAsync(destination, component.Id, cancellationToken).ConfigureAwait(false);
                }

                staged = true;
            }
            else
            {
                EnsureDiskStagingAllowed();
                var downloadFolder = CreateTempFolder("mcs-knowledge-download-");
                try
                {
                    await dataverseClient.DownloadKnowledgeFileAsync(
                        downloadFolder,
                        component.Id,
                        localDisplayName,
                        cancellationToken).ConfigureAwait(false);

                    var downloadedFile = Path.Combine(downloadFolder, localDisplayName);
                    if (File.Exists(downloadedFile))
                    {
                        using (var source = new FileStream(downloadedFile, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultCopyBufferSize, useAsync: true))
                        using (var destination = new BoundedWriteStream(fileAccessor.OpenWrite(stagingPath), MaxKnowledgeFileSizeBytes, displayName))
                        {
                            await source.CopyToAsync(destination, DefaultCopyBufferSize, cancellationToken).ConfigureAwait(false);
                        }

                        staged = true;
                    }
                }
                finally
                {
                    TryDeleteDirectory(downloadFolder);
                }
            }

            if (staged)
            {
                destinationExistedBeforePromotion = fileAccessor.Exists(contentPath);
                promotionStarted = true;
                await PromoteStagedKnowledgeFileAsync(fileAccessor, stagingPath, contentPath, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            var destinationWasLost = promotionStarted && destinationExistedBeforePromotion && !fileAccessor.Exists(contentPath);
            if (!destinationWasLost)
            {
                TryDeleteKnowledgeContent(fileAccessor, stagingPath);
            }

            throw;
        }

        return new KnowledgeFileInfo
        {
            SchemaName = component.SchemaNameString,
            FileName = localDisplayName,
            RelativePath = PathHelper.ToInternalCanonicalPath(contentPath.ToString()),
        };
    }

    private static async Task PromoteStagedKnowledgeFileAsync(IFileAccessor fileAccessor, AgentFilePath stagingPath, AgentFilePath contentPath, CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        const int baseDelayMilliseconds = 100;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                fileAccessor.Replace(stagingPath, contentPath);
                return;
            }
            catch (IOException exception) when (attempt < maxAttempts && FileLockErrors.IsSharingViolation(exception))
            {
                await Task.Delay(baseDelayMilliseconds * attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal static bool IsKnowledgeDownloadStagingFile(AgentFilePath file)
    {
        var fileName = file.FileName;
        if (!fileName.EndsWith(KnowledgeDownloadStagingSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var tokenEnd = fileName.Length - KnowledgeDownloadStagingSuffix.Length;
        var tokenStart = tokenEnd - KnowledgeDownloadStagingTokenLength;
        if (tokenStart <= 0 || fileName[tokenStart - 1] != '.')
        {
            return false;
        }

        for (var index = tokenStart; index < tokenEnd; index++)
        {
            if (!Uri.IsHexDigit(fileName[index]))
            {
                return false;
            }
        }

        return true;
    }

    private static void TryDeleteKnowledgeContent(IFileAccessor fileAccessor, AgentFilePath contentPath)
    {
        try
        {
            fileAccessor.Delete(contentPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
        }
    }

    private void EnsureDiskStagingAllowed()
    {
        if (_fileAccessorFactory.IsMemoryBacked)
        {
            throw new InvalidOperationException("Knowledge file transfer requires a client implementing IStreamingKnowledgeFileClient when workspaces are held in memory, because the non-streaming path stages content on disk.");
        }
    }

    private static string CreateTempFolder(string prefix)
    {
        var folder = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static bool IsMissingFileAttachment(DataverseRequestException ex)
    {
        if (ex.StatusCode != System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }

        return GetDataverseErrorMessage(ex.ResponseBody)
            .IndexOf("No file attachment found", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static string GetDataverseErrorMessage(string responseBody)
    {
        if (string.IsNullOrEmpty(responseBody))
        {
            return string.Empty;
        }

        try
        {
            var node = JsonNode.Parse(responseBody);
            var message = node?["error"]?["message"]?.GetValue<string>();
            if (message is { Length: > 0 })
            {
                return message;
            }
        }
        catch (JsonException)
        {
        }

        return responseBody;
    }

    /// <summary>
    /// Pushes all local component changes to the cloud, creating newly added sub-agents if needed.
    /// </summary>
    /// <param name="workspaceFolder">The location of the root of the workspace.</param>
    /// <param name="operationContext">Information about the authoring operation.</param>
    /// <param name="workspaceDefinition">The current state of the workspace to push.</param>
    /// <param name="dataverseClient">The dataverse client used for communication with the service.</param>
    /// <param name="syncInfo">Synchronization information for the agent.</param>
    /// <param name="cloudFlowMetadata">Cloud flow metadata to project into the cloud cache.</param>
    /// <param name="aiPrompts">AI Builder prompt metadata to project into the cloud cache.</param>
    /// <param name="cancellationToken">Used to cancel the request.</param>
    /// <param name="contentSaveContextOverride">When set, the authoring context used for the content save.</param>
    /// <param name="overwriteRemoteChanges">When true, local edits replace components that were also changed in the cloud instead of failing the push.</param>
    /// <param name="approvedEnvironmentVariableOverwrites">When set, the only shared environment variables already in the target environment that the push may overwrite.</param>
    public async Task PushLocalChangesAsync(
        DirectoryPath workspaceFolder,
        AuthoringOperationContextBase operationContext,
        DefinitionBase workspaceDefinition,
        ISyncDataverseClient dataverseClient,
        AgentSyncInfo syncInfo,
        CloudFlowMetadata? cloudFlowMetadata,
        ImmutableArray<AIPromptMetadata> aiPrompts,
        CancellationToken cancellationToken,
        AuthoringOperationContextBase? contentSaveContextOverride = null,
        bool overwriteRemoteChanges = false,
        ImmutableArray<string>? approvedEnvironmentVariableOverwrites = null)
    {
        const int maxPasses = 32;
        const int maxConcurrencyRetries = 3;
        var concurrencyRetries = 0;
        var collectionOwnedComponentSchemaNames = await GetReferencedCollectionComponentSchemaNamesAsync(workspaceFolder, cancellationToken).ConfigureAwait(false);
        for (var pass = 0; pass < maxPasses; pass++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var fileAccessor = this.OpenWorkspace(workspaceFolder);
            var cloudSnapshot = ReadCloudCacheSnapshot(fileAccessor) ?? throw new InvalidOperationException("Unable to read cloud cache from .mcs/botdefinition.json");
            var changeToken = await GetChangeTokenOrNullAsync(fileAccessor, cancellationToken).ConfigureAwait(false);
            var effectiveDefinition = OverlayCliConnectionReferences(workspaceDefinition, fileAccessor, cancellationToken);
            effectiveDefinition = await ResolveConnectionReferenceConnectorIdsAsync(effectiveDefinition, dataverseClient, cancellationToken).ConfigureAwait(false);
            effectiveDefinition = DetectNewLocalSkills(fileAccessor, effectiveDefinition, cloudSnapshot, out _);
            effectiveDefinition = DetectNewKnowledgeFiles(workspaceFolder, effectiveDefinition, out var newKnowledgeComponents, cancellationToken);
            MaterializeNewKnowledgeFileMetadata(workspaceFolder, effectiveDefinition, newKnowledgeComponents, cancellationToken);

            ThrowIfWorkspaceInvalid(fileAccessor, effectiveDefinition, BuildComponentFolderOverrides(fileAccessor, effectiveDefinition));

            var (changeSet, changes) = GetLocalChanges(effectiveDefinition, cloudSnapshot, fileAccessor, changeToken, isRemoteChange: false, deferMissingParents: true, out var deferredMissingParent, collectionOwnedComponentSchemaNames, refuseRepeatedInserts: true);

            if (changes.IsEmpty)
            {
                if (deferredMissingParent)
                {
                    throw new InvalidOperationException("Unsupported sync operation. A component references a parent agent that could not be created on the cloud.");
                }

                if (cloudFlowMetadata != null || !aiPrompts.IsDefaultOrEmpty)
                {
                    UpdateCloudCache(fileAccessor, changeSet.WithBot(null), cloudFlowMetadata, aiPrompts, syncInfo.AgentId, preserveExistingAIModelDefinitions: true);
                }

                WriteReferenceBaseline(
                    fileAccessor,
                    workspaceFolder,
                    ReadCloudCacheSnapshot(fileAccessor, allowMissing: true));
                break;
            }

            if (!changes.Any(c => c.SchemaName == "entity" || c.SchemaName == "icon"))
            {
                changeSet = changeSet.WithBot(null);
            }
            else if (changeSet.Bot != null)
            {
                var cloudEntity = (cloudSnapshot as BotDefinition)?.Entity;
                if (cloudEntity != null && changeSet.Bot.Version != cloudEntity.Version)
                {
                    var entityBuilder = changeSet.Bot.ToBuilder();
                    entityBuilder.Version = cloudEntity.Version;
                    changeSet = changeSet.WithBot(entityBuilder.Build());
                }
            }

            var componentCollectionChanges = GetComponentCollectionChanges(changeSet);
            var pushChangeSetWithoutComponentCollections = RemoveComponentCollectionChanges(changeSet);
            try
            {
                await PushChangesetAsync(workspaceFolder, operationContext, pushChangeSetWithoutComponentCollections, dataverseClient, syncInfo.AgentId, cloudFlowMetadata, aiPrompts, cancellationToken, componentCollectionChanges, contentSaveContextOverride: contentSaveContextOverride, cloudSnapshot: cloudSnapshot, approvedEnvironmentVariableOverwrites: approvedEnvironmentVariableOverwrites).ConfigureAwait(false);
            }
            catch (Exception failure) when (concurrencyRetries < maxConcurrencyRetries && (failure is DataversePreconditionFailedException || DataverseFailureClassifier.IsMissingRow(failure, BotComponentEntityName)))
            {
                concurrencyRetries++;
                var remoteChangeset = await FetchRemoteChangesetAsync(workspaceFolder, operationContext, cancellationToken).ConfigureAwait(false);
                var (cloudOnlyChangeset, mergedKnowledgeFileChanges, hasConflicts) = SplitRemoteChanges(changeSet, remoteChangeset, cloudSnapshot, GetComponentIdsWithEditedPayloads(fileAccessor, cloudSnapshot, remoteChangeset));
                if ((hasConflicts && !overwriteRemoteChanges) || FindKnowledgeFilesAtRisk(fileAccessor, cloudOnlyChangeset, effectiveDefinition, cloudSnapshot, cancellationToken).Count > 0)
                {
                    throw new InvalidOperationException("The agent was changed in the cloud while you were editing it. Get the latest changes before pushing again.");
                }

                if (!hasConflicts && failure is not DataversePreconditionFailedException)
                {
                    throw;
                }

                workspaceDefinition = await AcceptRemoteChangesAsync(workspaceFolder, workspaceDefinition, dataverseClient, remoteChangeset, cloudOnlyChangeset, mergedKnowledgeFileChanges, cancellationToken).ConfigureAwait(false);
                pass--;
                continue;
            }

            if (!deferredMissingParent)
            {
                break;
            }

            if (pass == maxPasses - 1)
            {
                throw new InvalidOperationException("Unsupported sync operation. A component references a parent agent that could not be created on the cloud.");
            }
        }
    }

    private async Task<PvaComponentChangeSet> FetchRemoteChangesetAsync(DirectoryPath workspaceFolder, AuthoringOperationContextBase operationContext, CancellationToken cancellationToken)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var changeToken = await GetChangeTokenOrNullAsync(fileAccessor, cancellationToken).ConfigureAwait(false);
        return await _islandControlPlaneService.GetComponentsAsync(operationContext, changeToken, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DefinitionBase> AcceptRemoteChangesAsync(DirectoryPath workspaceFolder, DefinitionBase workspaceDefinition, ISyncDataverseClient dataverseClient, PvaComponentChangeSet remoteChangeset, PvaComponentChangeSet cloudOnlyChangeset, IEnumerable<BotComponentChange> mergedKnowledgeFileChanges, CancellationToken cancellationToken)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var cachedSnapshot = ReadCloudCacheSnapshot(fileAccessor);
        var (refreshedSnapshot, _) = BuildUpdatedCloudCache(fileAccessor, remoteChangeset, cachedSnapshot: cachedSnapshot);
        var knowledgeFilesToDownload = SelectNamedKnowledgeFiles(GetUpsertedComponents(cloudOnlyChangeset.BotComponentChanges.Concat(mergedKnowledgeFileChanges)));
        if (knowledgeFilesToDownload.Count > 0)
        {
            await DownloadAndRecordKnowledgeFilesAsync(fileAccessor, dataverseClient, refreshedSnapshot, knowledgeFilesToDownload, skipMissingAttachments: true, cancellationToken).ConfigureAwait(false);
        }

        if (HasContentAuthoringChanges(cloudOnlyChangeset) || !cloudOnlyChangeset.ComponentCollectionChanges.IsDefaultOrEmpty)
        {
            workspaceDefinition = await UpdateWorkspaceDirectoryAsync(fileAccessor, workspaceFolder, cloudOnlyChangeset, OverlayCliConnectionReferences(workspaceDefinition, fileAccessor, cancellationToken, dropReferencesMissingFromDisk: true), GetDeletedComponents(cachedSnapshot, cloudOnlyChangeset), dataverseClient, cancellationToken, pathGroundingDefinition: refreshedSnapshot, previousCloudSnapshot: cachedSnapshot).ConfigureAwait(false);
            if (cloudOnlyChangeset.Bot != null && workspaceDefinition is BotDefinition botDefinition)
            {
                workspaceDefinition = botDefinition.WithEntity(cloudOnlyChangeset.Bot);
            }
        }

        WriteCloudCache(fileAccessor, refreshedSnapshot);
        ReadOnlyComponentRecord.Merge(fileAccessor, refreshedSnapshot);
        await WriteChangeTokenAsync(fileAccessor, remoteChangeset, cancellationToken).ConfigureAwait(false);
        return WithFreshIdsForDeletedComponents(workspaceDefinition, remoteChangeset);
    }

    private static DefinitionBase WithFreshIdsForDeletedComponents(DefinitionBase definition, PvaComponentChangeSet remoteChangeset)
    {
        var deletedIds = GetDeletedComponentIds(remoteChangeset);
        var freshIdsByDeletedId = definition.Components.Select(component => component.Id).Where(deletedIds.Contains).Distinct().ToDictionary(deletedId => deletedId, _ => new BotComponentId(Guid.NewGuid()));
        return freshIdsByDeletedId.Count == 0 ? definition : definition.WithComponents(definition.Components.Select(component => WithFreshIds(component, freshIdsByDeletedId)));
    }

    private static BotComponentBase WithFreshIds(BotComponentBase component, Dictionary<BotComponentId, BotComponentId> freshIdsByDeletedId)
    {
        var renewed = freshIdsByDeletedId.TryGetValue(component.Id, out var freshId) ? component.WithId(freshId) : component;
        return freshIdsByDeletedId.TryGetValue(renewed.ParentBotComponentId, out var freshParentId) ? renewed.WithParentBotComponentId(freshParentId) : renewed;
    }

    private static HashSet<BotComponentId> GetDeletedComponentIds(PvaComponentChangeSet changeSet) => changeSet.BotComponentChanges.IsDefaultOrEmpty ? new HashSet<BotComponentId>() : changeSet.BotComponentChanges.OfType<BotComponentDelete>().Select(delete => delete.BotComponentId).ToHashSet();

    private static (PvaComponentChangeSet CloudOnly, List<BotComponentChange> MergedKnowledgeFileChanges, bool HasConflicts) SplitRemoteChanges(PvaComponentChangeSet localChanges, PvaComponentChangeSet remoteChanges, DefinitionBase cloudSnapshot, IReadOnlyCollection<string> componentIdsWithEditedPayloads)
    {
        var (localSchemaNames, localComponentIds) = GetChangedComponentIdentities(localChanges);
        var cloudOnly = remoteChanges.ToBuilder();
        var mergedKnowledgeFileChanges = RemoveMergeableKnowledgeFileChanges(cloudOnly.BotComponentChanges, cloudSnapshot, GetUpdatedKnowledgeFileIds(localChanges).Except(componentIdsWithEditedPayloads));
        localComponentIds.UnionWith(componentIdsWithEditedPayloads);
        var hasConflicts = RemoveConflictingChanges(cloudOnly.BotComponentChanges, change => IsConflictingComponentChange(change, localSchemaNames, localComponentIds, cloudSnapshot))
            | RemoveConflictingChanges(cloudOnly.EnvironmentVariableChanges, localChanges.EnvironmentVariableChanges, change => GetChangedName(change, cloudSnapshot))
            | RemoveConflictingChanges(cloudOnly.ConnectionReferenceChanges, localChanges.ConnectionReferenceChanges, change => GetChangedName(change, cloudSnapshot))
            | RemoveConflictingChanges(cloudOnly.ComponentCollectionChanges, localChanges.ComponentCollectionChanges, change => GetChangedName(change, cloudSnapshot))
            | HasConflictingBotEntityChange(localChanges, remoteChanges, cloudSnapshot);
        return (cloudOnly.Build().WithBot(localChanges.Bot == null ? remoteChanges.Bot : null), mergedKnowledgeFileChanges, hasConflicts);
    }

    private static bool RemoveConflictingChanges<TChange>(IList<TChange> remoteChanges, ImmutableArray<TChange> localChanges, Func<TChange, string?> getName)
    {
        var localNames = localChanges.Select(getName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return RemoveConflictingChanges(remoteChanges, change => getName(change) is { } name && localNames.Contains(name));
    }

    private static bool RemoveConflictingChanges<TChange>(IList<TChange> remoteChanges, Func<TChange, bool> isConflicting) => RemoveChanges(remoteChanges, isConflicting).Count > 0;

    private static List<TChange> RemoveChanges<TChange>(IList<TChange> changes, Func<TChange, bool> shouldRemove)
    {
        var removedChanges = changes.Where(shouldRemove).ToList();
        foreach (var change in removedChanges)
        {
            changes.Remove(change);
        }

        return removedChanges;
    }

    private static List<BotComponentChange> RemoveMergeableKnowledgeFileChanges(IList<BotComponentChange> remoteChanges, DefinitionBase cloudSnapshot, IEnumerable<string> metadataEditedKnowledgeFileIds)
    {
        var metadataEditedKnowledgeFileIdSet = metadataEditedKnowledgeFileIds.ToHashSet(StringComparer.Ordinal);
        return RemoveChanges(remoteChanges, change => IsMergeableKnowledgeFileChange(change, cloudSnapshot, metadataEditedKnowledgeFileIdSet));
    }

    private static void MergeKnowledgeFileDescriptions(IList<BotComponentChange> remoteChanges, DefinitionBase originalSnapshot, PvaComponentChangeSet localChangeSet, MergeConflictReport conflicts)
    {
        var locallyUpdatedKnowledgeFiles = new Dictionary<string, FileAttachmentComponent>(StringComparer.Ordinal);
        foreach (var knowledgeFile in GetUpdatedKnowledgeFiles(localChangeSet))
        {
            locallyUpdatedKnowledgeFiles[knowledgeFile.Id.ToString()] = knowledgeFile;
        }

        if (locallyUpdatedKnowledgeFiles.Count == 0)
        {
            return;
        }

        RemoveMergeableKnowledgeFileChanges(remoteChanges, originalSnapshot, locallyUpdatedKnowledgeFiles.Keys);
        for (var index = 0; index < remoteChanges.Count; index++)
        {
            if (remoteChanges[index] is not BotComponentUpsert { Component: FileAttachmentComponent remote } || !locallyUpdatedKnowledgeFiles.TryGetValue(remote.Id.ToString(), out var local) || !originalSnapshot.TryGetBotComponentById(remote.Id, out var original))
            {
                continue;
            }

            var descriptionConflicted = !TryMergeMetaInfo(original.Description, local.Description, remote.Description, (first, second) => IsMetadataUnchanged(first, second, isRemoteChange: true), out var description);
            var merged = remote.WithDescription(descriptionConflicted ? local.Description : description);
            remoteChanges[index] = new BotComponentUpdate(merged);
            if (descriptionConflicted)
            {
                conflicts.ComponentsBySchemaName[merged.SchemaNameString] = new MergeConflictComponent(string.Empty, merged, Description: new McsMetadataConflict(local.Description, remote.Description));
            }
        }
    }

    private static IEnumerable<FileAttachmentComponent> GetUpdatedKnowledgeFiles(PvaComponentChangeSet changeSet) => changeSet.BotComponentChanges.OfType<BotComponentUpdate>().Select(update => update.Component).OfType<FileAttachmentComponent>();

    private static IEnumerable<string> GetUpdatedKnowledgeFileIds(PvaComponentChangeSet changeSet) => GetUpdatedKnowledgeFiles(changeSet).Select(component => component.Id.ToString());

    private static bool IsMergeableKnowledgeFileChange(BotComponentChange change, DefinitionBase cloudSnapshot, HashSet<string> metadataEditedKnowledgeFileIds) => change is BotComponentUpsert { Component: FileAttachmentComponent remote } && metadataEditedKnowledgeFileIds.Contains(remote.Id.ToString()) && cloudSnapshot.TryGetBotComponentById(remote.Id, out var cached) && HasSameMetadata(remote, cached, isRemoteChange: true);

    private static string? GetChangedName(EnvironmentVariableChange change, DefinitionBase cloudSnapshot) => change switch
    {
        EnvironmentVariableUpsert { EnvironmentVariable: { } environmentVariable } => environmentVariable.SchemaName.Value,
        EnvironmentVariableDelete delete => cloudSnapshot.EnvironmentVariables.FirstOrDefault(environmentVariable => environmentVariable.Id.Value == delete.DefinitionId.Value)?.SchemaName.Value,
        _ => null,
    };

    private static string? GetChangedName(ConnectionReferenceChange change, DefinitionBase cloudSnapshot) => change switch
    {
        ConnectionReferenceUpsert { ConnectionReference: { } connectionReference } => connectionReference.ConnectionReferenceLogicalName.Value,
        ConnectionReferenceDelete delete => cloudSnapshot.ConnectionReferences.FirstOrDefault(connectionReference => connectionReference.Id.Value == delete.ConnectionReferenceId.Value)?.ConnectionReferenceLogicalName.Value,
        _ => null,
    };

    private static string? GetChangedName(BotComponentCollectionChange change, DefinitionBase cloudSnapshot) => change switch
    {
        BotComponentCollectionUpsert { ComponentCollection: { } componentCollection } => componentCollection.SchemaName.Value,
        BotComponentCollectionDelete delete => GetComponentCollectionsOrEmpty(cloudSnapshot as BotDefinition).FirstOrDefault(componentCollection => componentCollection.Id.Value == delete.BotComponentCollectionId.Value)?.SchemaName.Value,
        _ => null,
    };

    private static bool IsConflictingComponentChange(BotComponentChange change, HashSet<string> localSchemaNames, HashSet<string> localComponentIds, DefinitionBase cloudSnapshot) => change switch
    {
        BotComponentUpsert { Component: { } component } => (!string.IsNullOrEmpty(component.SchemaNameString) && localSchemaNames.Contains(component.SchemaNameString)) || (component.Id.HasValue && localComponentIds.Contains(component.Id.ToString())),
        BotComponentDelete delete => localComponentIds.Contains(delete.BotComponentId.ToString()) || (cloudSnapshot.TryGetBotComponentById(delete.BotComponentId, out var deleted) && deleted is DialogComponent { Dialog: AgentDialog }),
        _ => false,
    };

    private static bool HasConflictingBotEntityChange(PvaComponentChangeSet localChanges, PvaComponentChangeSet remoteChanges, DefinitionBase cloudSnapshot)
    {
        if (localChanges.Bot == null || remoteChanges.Bot == null)
        {
            return false;
        }

        if ((cloudSnapshot as BotDefinition)?.Entity is not { } baseline)
        {
            return localChanges.Bot.Version != remoteChanges.Bot.Version;
        }

        return !AuthoredSettingsMatch(baseline, remoteChanges.Bot) || baseline.IconBase64 != remoteChanges.Bot.IconBase64;
    }

    private static bool AuthoredSettingsMatch(BotEntity left, BotEntity right)
    {
        var leftComparison = left.WithOnlyAuthoredSettingsProperties();
        var rightComparison = right.WithOnlyAuthoredSettingsProperties();

        return leftComparison.Equals(rightComparison, NodeComparison.Structural) || SettingsProjectionsMatch(leftComparison, rightComparison);
    }

    private List<string> GetComponentIdsWithEditedPayloads(IFileAccessor fileAccessor, DefinitionBase cloudSnapshot, PvaComponentChangeSet remoteChanges)
    {
        var remoteComponentIds = GetChangedComponentIdentities(remoteChanges).ComponentIds;
        var attachments = cloudSnapshot.Components.OfType<FileAttachmentComponent>().Where(component => component.Id.HasValue && remoteComponentIds.Contains(component.Id.ToString())).ToList();
        if (attachments.Count == 0)
        {
            return new List<string>();
        }

        var baseline = ReadKnowledgeSyncState(fileAccessor);
        var folderOverrides = BuildComponentFolderOverrides(fileAccessor, cloudSnapshot);
        return attachments.Where(component => HasEditedPayload(fileAccessor, cloudSnapshot, component, baseline, folderOverrides)).Select(component => component.Id.ToString()).ToList();
    }

    private static (HashSet<string> SchemaNames, HashSet<string> ComponentIds) GetChangedComponentIdentities(PvaComponentChangeSet changeSet)
    {
        var schemaNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var componentIds = new HashSet<string>(StringComparer.Ordinal);
        if (changeSet.BotComponentChanges.IsDefaultOrEmpty)
        {
            return (schemaNames, componentIds);
        }

        foreach (var change in changeSet.BotComponentChanges)
        {
            switch (change)
            {
                case BotComponentUpsert upsert:
                    AddComponentIdentity(upsert.Component, schemaNames, componentIds);
                    break;
                case BotComponentDelete delete:
                    AddComponentId(delete.BotComponentId.ToString(), componentIds);
                    break;
            }
        }

        return (schemaNames, componentIds);
    }

    private static void AddComponentIdentity(BotComponentBase? component, HashSet<string> schemaNames, HashSet<string> componentIds)
    {
        if (component is null)
        {
            return;
        }

        if (!string.IsNullOrEmpty(component.SchemaNameString))
        {
            schemaNames.Add(component.SchemaNameString);
        }

        if (component.Id.HasValue)
        {
            AddComponentId(component.Id.ToString(), componentIds);
        }
    }

    private static void AddComponentId(string? componentId, HashSet<string> componentIds)
    {
        if (componentId is { Length: > 0 } && componentId != EmptyGuidString)
        {
            componentIds.Add(componentId);
        }
    }

    public virtual async Task ProvisionConnectionReferencesAsync(
        DirectoryPath workspaceFolder,
        DefinitionBase definition,
        ISyncDataverseClient dataverseClient,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, Guid>? pushedConnectorIds = null)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var cloudCache = ReadCloudCacheSnapshot(fileAccessor, allowMissing: true);
        var effectiveDefinition = OverlayCliConnectionReferences(definition, fileAccessor, cancellationToken);
        if (effectiveDefinition.ConnectionReferences.IsDefaultOrEmpty)
        {
            effectiveDefinition = effectiveDefinition.WithConnectionReferences(ReadDeclaredConnectionReferencesFromDisk(fileAccessor, effectiveDefinition));
        }

        var newRefs = FilterNewConnectionReferences(effectiveDefinition, cloudCache);
        if (newRefs.IsDefaultOrEmpty)
        {
            return;
        }

        await ProvisionConnectionReferencesInternalAsync(
            effectiveDefinition.WithConnectionReferences(newRefs),
            dataverseClient,
            cancellationToken,
            pushedConnectorIds).ConfigureAwait(false);
    }

    public virtual async Task ProvisionConnectionReferencesAsync(
        DefinitionBase definition,
        ISyncDataverseClient dataverseClient,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, Guid>? pushedConnectorIds = null)
    {
        await ProvisionConnectionReferencesInternalAsync(definition, dataverseClient, cancellationToken, pushedConnectorIds).ConfigureAwait(false);
    }

    private async Task ProvisionConnectionReferencesInternalAsync(
        DefinitionBase definition,
        ISyncDataverseClient dataverseClient,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, Guid>? pushedConnectorIds = null)
    {
        var connectionRefs = definition.ConnectionReferences;
        if (connectionRefs.IsDefaultOrEmpty)
        {
            return;
        }

        var prefixCache = new ConcurrentDictionary<string, CustomConnectorMetadata[]>(StringComparer.OrdinalIgnoreCase);

#if NETSTANDARD2_0
        foreach (var connRef in connectionRefs)
        {
            await ProvisionSingleConnectionReferenceAsync(connRef, dataverseClient, prefixCache, pushedConnectorIds, cancellationToken).ConfigureAwait(false);
        }
#else
        await Parallel.ForEachAsync(connectionRefs, new ParallelOptions
        {
            MaxDegreeOfParallelism = 10,
            CancellationToken = cancellationToken
        },
        async (connRef, ct) =>
        {
            await ProvisionSingleConnectionReferenceAsync(connRef, dataverseClient, prefixCache, pushedConnectorIds, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
#endif
    }

    private async Task ProvisionSingleConnectionReferenceAsync(
        ConnectionReference connRef,
        ISyncDataverseClient dataverseClient,
        ConcurrentDictionary<string, CustomConnectorMetadata[]> prefixCache,
        IReadOnlyDictionary<string, Guid>? pushedConnectorIds,
        CancellationToken cancellationToken)
    {
        try
        {
            var originalConnectorId = connRef.ConnectorId.ToString();
            var originalInternalId = SyncDataverseClient.ExtractConnectorInternalId(originalConnectorId);

            Guid? customConnectorRowId = null;
            if (pushedConnectorIds != null && originalInternalId is not null && !string.IsNullOrWhiteSpace(originalInternalId) && pushedConnectorIds.TryGetValue(originalInternalId, out var mapped))
            {
                customConnectorRowId = mapped;
            }

            var connectorId = await ResolveTargetConnectorIdAsync(originalConnectorId, dataverseClient, cancellationToken, prefixCache).ConfigureAwait(false);

            await dataverseClient.EnsureConnectionReferenceExistsAsync(
                connRef.ConnectionReferenceLogicalName.ToString(),
                connectorId,
                cancellationToken,
                customConnectorRowId).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _syncProgress.Report($"Failed to provision connection '{connRef.ConnectionReferenceLogicalName}': {ex.Message}");
            // Continue with other connections
        }
    }

    private DefinitionBase DetectNewKnowledgeFiles(DirectoryPath workspaceFolder, DefinitionBase definition, out List<BotComponentBase> newComponents, CancellationToken cancellationToken)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var existingSchemaNames = definition.Components.Select(c => c.SchemaNameString).ToHashSet(StringComparer.OrdinalIgnoreCase);

        newComponents = ScanForNewKnowledgeFiles(fileAccessor, definition, existingSchemaNames, droppedSchemaNames: new HashSet<string>(), cancellationToken);

        if (newComponents.Count == 0)
        {
            return definition;
        }

        return definition.WithComponents(definition.Components.Concat(newComponents).ToImmutableArray());
    }

    private DefinitionBase DetectNewLocalSkills(IFileAccessor fileAccessor, DefinitionBase definition, DefinitionBase cloudSnapshot, out List<BotComponentBase> newSkills)
    {
        newSkills = new List<BotComponentBase>();
        if (definition is not BotDefinition botDefinition || botDefinition.Entity == null || !IsCliAgentEntity(botDefinition.Entity))
        {
            return definition;
        }

        var botName = botDefinition.Entity.SchemaName.Value;
        if (botName is null || botName.Length == 0)
        {
            return definition;
        }

        var skillFolders = SkillLayout.ListSkillFolders(fileAccessor);
        if (!definition.Components.Any(component => component is DialogComponent { Dialog: InlineAgentSkill }) && skillFolders.Count == 0)
        {
            return definition;
        }

        var changed = false;
        var components = definition.Components.Where(component => component is not DialogComponent { Dialog: InlineAgentSkill } || !CacheOnlyComponents.HasUnreadableCloudCopy(component, cloudSnapshot)).Select(component =>
        {
            if (component is DialogComponent { Dialog: InlineAgentSkill } skillComponent && skillComponent.Id.Value == Guid.Empty)
            {
                changed = true;
                var builder = skillComponent.ToBuilder();
                builder.Id = Guid.NewGuid();
                return (BotComponentBase)builder.Build();
            }

            return component;
        }).ToList();
        changed |= components.Count < definition.Components.Length;

        var detectFolderOverrides = BuildComponentFolderOverrides(fileAccessor, definition);
        var skillByFolder = new Dictionary<string, BotComponentBase>(StringComparer.OrdinalIgnoreCase);
        foreach (var component in components)
        {
            if (component is DialogComponent { Dialog: InlineAgentSkill } && SkillLink.TryGetSkillName(GetStickyComponentPath(component, definition, detectFolderOverrides), out var existingFolder))
            {
                skillByFolder[existingFolder] = component;
            }
        }

        foreach (var folderName in skillFolders)
        {
            if (skillByFolder.ContainsKey(folderName))
            {
                continue;
            }

            var anchorMetadata = SkillLayout.ReadAnchorMetadata(fileAccessor, folderName);
            var schemaName = SkillLink.TryResolveSchemaName(fileAccessor, folderName, anchorMetadata.SchemaName, cloudSnapshot as BotDefinition, throwOnInvalidLink: false, out var resolvedSchemaName, out var cloudSkill) ? resolvedSchemaName : SkillLayout.GetFolderSchemaName(folderName, botName);
            if (CacheOnlyComponents.HasUnreadableCloudCopy(schemaName, cloudSnapshot))
            {
                continue;
            }

            if ((cloudSkill ?? SynthesizeLocalSkill(folderName, schemaName, anchorMetadata.Description)) is { } synthesized)
            {
                newSkills.Add(synthesized);
                skillByFolder[folderName] = synthesized;
                changed = true;
            }
        }

        var rootKnowledgeFolder = GetKnowledgeFilesFolder(definition, null, ImmutableDictionary<string, string>.Empty);
        HashSet<string>? existingRootKnowledgeSidecars = null;
        for (var index = components.Count - 1; index >= 0; index--)
        {
            if (components[index] is not FileAttachmentComponent fileAttachment || fileAttachment.ParentBotComponentId.HasValue || fileAttachment.DisplayName is not { Length: > 0 } displayName)
            {
                continue;
            }

            existingRootKnowledgeSidecars ??= new HashSet<string>(fileAccessor.ListFiles(rootKnowledgeFolder, "*.mcs.yml").Select(path => path.ToString()), StringComparer.OrdinalIgnoreCase);
            if (existingRootKnowledgeSidecars.Contains(new AgentFilePath(_pathResolver.GetComponentPath(fileAttachment, definition)).ToString()))
            {
                continue;
            }

            if (skillByFolder.Count > 0 && TryFindSkillOwningPayload(displayName, rootKnowledgeFolder, skillByFolder, fileAccessor, out var owningSkill))
            {
                var builder = fileAttachment.ToBuilder();
                builder.ParentBotComponentId = owningSkill.Id;
                components[index] = builder.Build();
                changed = true;
                continue;
            }

            components.RemoveAt(index);
            changed = true;
        }

        var resolvedDefinition = definition.WithComponents(components.Concat(newSkills).ToImmutableArray());
        var projectedDefinition = ResolveSkillsFromDisk(fileAccessor, resolvedDefinition, botName, cloudSnapshot, detectFolderOverrides);
        if (ReferenceEquals(projectedDefinition, resolvedDefinition))
        {
            return changed ? resolvedDefinition : definition;
        }

        var carriedSchemaNames = components.Select(component => component.SchemaNameString).ToHashSet(StringComparer.Ordinal);
        newSkills = projectedDefinition.Components.Where(component => !carriedSchemaNames.Contains(component.SchemaNameString)).ToList();
        return projectedDefinition;
    }


    private DefinitionBase ResolveSkillsFromDisk(IFileAccessor fileAccessor, DefinitionBase definition, string botName, DefinitionBase? cloudSnapshot, IReadOnlyDictionary<string, string> folderOverrides)
    {
        return SkillWorkspaceProjection.ResolveSkillsFromDisk(
            fileAccessor,
            definition,
            botName,
            cloudSnapshot,
            component => SkillLink.TryGetSkillName(GetStickyComponentPath(component, definition, folderOverrides), out var folderName) ? folderName : null,
            definition.Components.Select(component => component.SchemaNameString).Where(schemaName => !string.IsNullOrEmpty(schemaName)).ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    private static bool TryFindSkillOwningPayload(string displayName, string rootKnowledgeFolder, Dictionary<string, BotComponentBase> skillByFolder, IFileAccessor fileAccessor, out BotComponentBase owningSkill)
    {
        // ! The out value is read only when the Try method returns true.
        owningSkill = null!;
        string relativePath;
        try
        {
            relativePath = KnowledgeFilePath.NormalizeDisplayName(displayName);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(rootKnowledgeFolder) && fileAccessor.Exists(new AgentFilePath($"{rootKnowledgeFolder}/{relativePath}")))
        {
            return false;
        }

        foreach (var pair in skillByFolder)
        {
            if (fileAccessor.Exists(SkillLayout.GetAssetPath(pair.Key, relativePath)))
            {
                if (owningSkill != null)
                {
                    // ! Ambiguous ownership returns false, so the out value is not read.
                    owningSkill = null!;
                    return false;
                }

                owningSkill = pair.Value;
            }
        }

        return owningSkill != null;
    }

    private static BotComponentBase? SynthesizeLocalSkill(string folderName, string? schemaName, string? description)
    {
        if (schemaName is null || schemaName.Length == 0)
        {
            return null;
        }

        return new DialogComponent(
            schemaName: schemaName,
            displayName: folderName,
            description: description ?? string.Empty,
            id: Guid.NewGuid(),
            parentBotComponentId: default,
            dialog: new InlineAgentSkill.Builder().Build());
    }

    private List<BotComponentBase> ScanForNewKnowledgeFiles(IFileAccessor fileAccessor, DefinitionBase definition, HashSet<string> existingSchemaNames, HashSet<string> droppedSchemaNames, CancellationToken cancellationToken)
    {
        var newComponents = new List<BotComponentBase>();
        var folderOverrides = BuildComponentFolderOverrides(fileAccessor, definition);

        var existingNamesByFolder = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in definition.Components.OfType<FileAttachmentComponent>())
        {
            if (existing.DisplayName is not { Length: > 0 } displayName)
            {
                continue;
            }

            var folder = GetKnowledgeFilesFolder(definition, existing.ParentBotComponentId, folderOverrides);
            if (!existingNamesByFolder.TryGetValue(folder, out var names))
            {
                names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                existingNamesByFolder[folder] = names;
            }

            names.Add(KnowledgeFilePath.NormalizeDisplayName(displayName));
        }

        var scopes = GetKnowledgeFileScopes(definition, folderOverrides);

        var pendingByScope = new List<(BotComponentId? ParentId, string Folder, List<string> DisplayNames)>();
        var displayNameOccurrences = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var (parentId, folder) in scopes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var isSkillFolder = folder.StartsWith(LspProjection.BehaviorsFolder, StringComparison.OrdinalIgnoreCase);
            var knowledgeFiles = fileAccessor.ListFiles(folder, "*.*")
                .Where(f => !f.FileName.EndsWith(".mcs.yml", StringComparison.OrdinalIgnoreCase))
                .Where(f => !isSkillFolder || !string.Equals(f.FileName, SkillLayout.ManifestFileName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (knowledgeFiles.Count == 0)
            {
                continue;
            }

            existingNamesByFolder.TryGetValue(folder, out var existingNames);
            var pendingDisplayNames = new List<string>();

            foreach (var file in knowledgeFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var displayName = KnowledgeFilePath.NormalizeDisplayName(
                    KnowledgeFilePath.GetDisplayNameFromContentPath(folder, file));
                if (existingNames != null && existingNames.Contains(displayName))
                {
                    continue;
                }

                if (!IsValidFileToUpload(fileAccessor, file))
                {
                    continue;
                }

                pendingDisplayNames.Add(displayName);
                displayNameOccurrences[displayName] = displayNameOccurrences.TryGetValue(displayName, out var occurrenceCount) ? occurrenceCount + 1 : 1;
            }

            if (pendingDisplayNames.Count > 0)
            {
                pendingByScope.Add((parentId, folder, pendingDisplayNames));
            }
        }

        var botSchemaPrefix = GetSchemaName(definition);
        foreach (var (parentId, folder, pendingDisplayNames) in pendingByScope)
        {
            var isSkillScope = folder.StartsWith(LspProjection.BehaviorsFolder, StringComparison.OrdinalIgnoreCase);
            var sidecarsByDisplayName = BuildKnowledgeSidecarsByDisplayName(fileAccessor, folder, cancellationToken);

            var normalizedFolder = folder.Replace('\\', '/').TrimEnd('/');
            var lastSlash = normalizedFolder.LastIndexOf('/');
            var folderDisambiguator = lastSlash < 0 ? normalizedFolder : normalizedFolder.Substring(lastSlash + 1);

            foreach (var displayName in pendingDisplayNames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var skillAssetMetadata = isSkillScope ? SkillLayout.ReadMetadata(fileAccessor, new AgentFilePath($"{folder}/{displayName}{SkillLayout.SidecarExtension}")) : default;
                string schemaName;
                var sidecarDescription = skillAssetMetadata.Description;

                if (skillAssetMetadata.SchemaName is { Length: > 0 } authoredSchemaName)
                {
                    schemaName = authoredSchemaName;
                }
                else if (sidecarsByDisplayName.TryGetValue(displayName, out var sidecar))
                {
                    schemaName = $"{botSchemaPrefix}.file.{sidecar.Stem}";
                    sidecarDescription ??= sidecar.Description;
                }
                else
                {
                    var isColliding = displayNameOccurrences.TryGetValue(displayName, out var occurrences) && occurrences > 1;
                    var componentDisplayName = isColliding ? $"{folderDisambiguator}.{displayName}" : displayName;
                    schemaName = SchemaNameGenerator.GenerateSchemaNameForBotComponent(
                        botSchemaPrefix: botSchemaPrefix,
                        componentPrefix: "file",
                        componentDisplayName: componentDisplayName,
                        existingSchemaNames: existingSchemaNames
                    );
                }

                if (!ClaimSchemaName(existingSchemaNames, droppedSchemaNames, schemaName))
                {
                    continue;
                }

                var builder = new FileAttachmentComponent()
                    .WithSchemaName(schemaName)
                    .WithDisplayName(displayName)
                    .WithDescription(sidecarDescription is { Length: > 0 } ? sidecarDescription : $"This knowledge source searches information contained in {displayName}")
                    .ToBuilder();
                if (parentId.HasValue)
                {
                    builder.ParentBotComponentId = parentId.Value;
                }

                newComponents.Add(builder.Build());
            }
        }

        return newComponents;
    }

    private Dictionary<string, (string Stem, string? Description)> BuildKnowledgeSidecarsByDisplayName(IFileAccessor fileAccessor, string folder, CancellationToken cancellationToken)
    {
        const string sidecarExtension = ".mcs.yml";
        var sidecarsByDisplayName = new Dictionary<string, (string Stem, string? Description)>(StringComparer.OrdinalIgnoreCase);

        foreach (var sidecar in fileAccessor.ListFiles(folder, "*.mcs.yml"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!sidecar.FileName.EndsWith(sidecarExtension, StringComparison.OrdinalIgnoreCase) || ConnectionReferenceStore.ReadListedFileTextOrNull(fileAccessor, sidecar) is not { } sidecarText)
            {
                continue;
            }

            var metadata = SkillLayout.ParseMetadata(sidecarText);
            var sidecarDisplayName = metadata.ComponentName is { Length: > 0 } componentName ? componentName : ParseLegacyKnowledgeSidecarDisplayName(sidecarText);
            if (sidecarDisplayName is null || sidecarDisplayName.Length == 0)
            {
                continue;
            }

            string key;
            try
            {
                key = KnowledgeFilePath.NormalizeDisplayName(sidecarDisplayName);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                continue;
            }

            if (!sidecarsByDisplayName.ContainsKey(key))
            {
                sidecarsByDisplayName[key] = (sidecar.FileName.Substring(0, sidecar.FileName.Length - sidecarExtension.Length), metadata.Description);
            }
        }

        return sidecarsByDisplayName;
    }

    private static string? ParseLegacyKnowledgeSidecarDisplayName(string sidecarText)
    {
        try
        {
            return McsYamlReader.Parse(sidecarText) is { } root && root.TryGetValue("displayName", out var displayName) && displayName is string { Length: > 0 } displayNameText ? displayNameText : null;
        }
        catch (McsYamlFormatException)
        {
            return null;
        }
    }

    private List<(BotComponentId? ParentId, string Folder)> GetKnowledgeFileScopes(DefinitionBase definition, IReadOnlyDictionary<string, string> folderOverrides)
    {
        var scopes = new List<(BotComponentId? ParentId, string Folder)>();
        var seenFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var rootFolder = GetKnowledgeFilesFolder(definition, null, folderOverrides);
        scopes.Add((null, rootFolder));
        seenFolders.Add(rootFolder);

        foreach (var parent in definition.Components)
        {
            if (parent.Id.Value == Guid.Empty)
            {
                continue;
            }

            var folder = GetKnowledgeFilesFolder(definition, parent.Id, folderOverrides);
            if (!string.Equals(folder, rootFolder, StringComparison.OrdinalIgnoreCase) && seenFolders.Add(folder))
            {
                scopes.Add((parent.Id, folder));
            }
        }

        return scopes;
    }

    private string GetKnowledgeFilesFolder(DefinitionBase definition, BotComponentId? parentId, IReadOnlyDictionary<string, string> folderOverrides)
    {
        var builder = new FileAttachmentComponent()
            .WithSchemaName($"{GetSchemaName(definition)}{LspProjection.FileAttachmentInfix}{FileAttachmentProjectionProbeComponentName}")
            .WithDisplayName(FileAttachmentProjectionProbeComponentName)
            .ToBuilder();

        if (parentId.HasValue)
        {
            builder.ParentBotComponentId = parentId.Value;
        }

        var componentPath = GetStickyComponentPath(builder.Build(), definition, folderOverrides);
        return PathHelper.ToInternalCanonicalFolderPath(componentPath.ParentDirectoryName);
    }

    /// <summary>
    /// Resolves each on-disk child agent (<see cref="AgentDialog"/>) folder to its real cloud
    /// schema and remaps the local (LSP-compiled) schema accordingly, so a child agent correlates
    /// to the existing cloud agent instead of being flagged as new.
    /// </summary>
    private static DefinitionBase ResolveChildAgentSchemas(DefinitionBase localDefinition, DefinitionBase cloudSnapshot, IFileAccessor fileAccessor)
    {
        var folders = ChildAgentLinkFile.ListFolders(fileAccessor);
        if (folders.Count == 0)
        {
            return localDefinition;
        }

        var botName = (localDefinition as BotDefinition)?.Entity?.SchemaName.Value
            ?? (cloudSnapshot as BotDefinition)?.Entity?.SchemaName.Value;
        if (botName is null || botName.Length == 0)
        {
            return localDefinition;
        }

        var cloudAgentDialogs = cloudSnapshot.Components
            .OfType<DialogComponent>()
            .Where(c => c.RootElement is AgentDialog && !string.IsNullOrEmpty(c.SchemaNameString))
            .ToList();

        var identities = MatchChildAgentFoldersToCloudAgents(folders, cloudAgentDialogs, botName);
        foreach (var conflict in identities.Conflicts)
        {
            var folderNames = string.Join("', 'agents/", conflict.Value.OrderBy(f => f, StringComparer.Ordinal));
            throw new InvalidOperationException(
                $"The child agent folders 'agents/{folderNames}' all resolve to cloud child agent '{conflict.Key}'. " +
                "Rename one of the folders so each child agent has a distinct name before syncing.");
        }

        foreach (var folder in identities.AmbiguousFolders)
        {
            throw new InvalidOperationException($"The child agent folder 'agents/{folder.FolderName}' matches multiple cloud agents; cannot resolve its identity. " +
                $"Re-clone the agent to restore the '{ChildAgentLinkFile.LinkFileName}' link file.");
        }

        var resolvedByFolder = identities.ResolvedByFolder;
        var unclaimedCloudAgents = identities.UnclaimedCloudAgents;
        foreach (var folder in identities.UnresolvedFolders)
        {
            if (folder.Link != null && MatchUnclaimedCloudAgents(folder.FolderName, botName, identities).Count > 0)
            {
                throw new InvalidOperationException(
                    $"The child agent folder 'agents/{folder.FolderName}' has a '{ChildAgentLinkFile.LinkFileName}' link to '{folder.Link.SchemaName}', but no cloud child agent with that schema was found. Re-clone the agent to regenerate the link file.");
            }
        }

        var reservedSchemas = new HashSet<string>(
            cloudSnapshot.Components.Select(c => c.SchemaNameString).OfType<string>().Where(schema => schema.Length > 0),
            StringComparer.Ordinal);
        foreach (var folder in identities.UnresolvedFolders.OrderBy(f => f.FolderName, StringComparer.Ordinal))
        {
            var newSchema = ResolveNewChildAgentSchema(folder, botName, unclaimedCloudAgents, reservedSchemas);
            reservedSchemas.Add(newSchema);
            resolvedByFolder[folder.FolderName] = newSchema;
        }

        var realByFolderComponentId = new Dictionary<BotComponentId, string>();
        var ambiguousDerivedSchemas = new HashSet<string>(StringComparer.Ordinal);
        var derivedToReal = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var folder in folders.OrderBy(f => f.FolderName, StringComparer.Ordinal))
        {
            if (!resolvedByFolder.TryGetValue(folder.FolderName, out var real))
            {
                continue;
            }

            realByFolderComponentId[new BotComponentId(GetChildAgentFolderComponentId(folder.FolderName))] = real;

            var derived = LspProjection.GetSchemaName($"agents/{folder.FolderName}/agent", botName, typeof(AgentDialog));
            if (derived is null || derived.Length == 0 || ambiguousDerivedSchemas.Contains(derived))
            {
                continue;
            }

            if (derivedToReal.TryGetValue(derived, out var alreadyMapped))
            {
                if (!string.Equals(alreadyMapped, real, StringComparison.Ordinal))
                {
                    derivedToReal.Remove(derived);
                    ambiguousDerivedSchemas.Add(derived);
                }

                continue;
            }

            derivedToReal[derived] = real;
        }

        var resolvedSchemas = new HashSet<string>(resolvedByFolder.Values, StringComparer.Ordinal);
        var changed = false;
        var remappedComponents = localDefinition.Components.Select(component =>
        {
            if (component is not DialogComponent dialogComponent
                || dialogComponent.RootElement is not AgentDialog
                || string.IsNullOrEmpty(component.SchemaNameString))
            {
                return component;
            }

            if (!realByFolderComponentId.TryGetValue(component.Id, out var realSchema)
                && (resolvedSchemas.Contains(component.SchemaNameString)
                    || !derivedToReal.TryGetValue(component.SchemaNameString, out realSchema)))
            {
                return component;
            }

            if (string.Equals(realSchema, component.SchemaNameString, StringComparison.Ordinal))
            {
                return component;
            }

            changed = true;
            return (BotComponentBase)dialogComponent.WithSchemaName(new DialogSchemaName(realSchema));
        }).ToImmutableArray();

        return changed ? localDefinition.WithComponents(remappedComponents) : localDefinition;
    }

    private static Guid GetChildAgentFolderComponentId(string folderName)
        => McsFileParserCore.GetParentComponentId(GetChildAgentDefinitionPath(folderName));

    private static AgentFilePath GetChildAgentDefinitionPath(string folderName) => new($"{LspProjection.AgentsFolder}{folderName}/{ChildAgentLink.AgentDefinitionFileName}");

    private sealed class ChildAgentFolderIdentities
    {
        public Dictionary<string, string> ResolvedByFolder { get; } = new(StringComparer.Ordinal);

        public List<ChildAgentLinkFile.ChildAgentFolder> UnresolvedFolders { get; } = new();

        public List<ChildAgentLinkFile.ChildAgentFolder> AmbiguousFolders { get; } = new();

        public Dictionary<string, List<string>> Conflicts { get; } = new(StringComparer.Ordinal);

        public HashSet<string> UnclaimedCloudAgents { get; set; } = new(StringComparer.Ordinal);

        public Dictionary<string, HashSet<string>> CloudAgentSchemasByFolderName { get; set; } = new(StringComparer.Ordinal);
    }

    private static ChildAgentFolderIdentities MatchChildAgentFoldersToCloudAgents(
        IReadOnlyList<ChildAgentLinkFile.ChildAgentFolder> folders,
        IReadOnlyList<DialogComponent> cloudAgentDialogs,
        string? botName)
    {
        var identities = new ChildAgentFolderIdentities
        {
            CloudAgentSchemasByFolderName = BuildCloudAgentSchemasByFolderName(cloudAgentDialogs),
            UnclaimedCloudAgents = new HashSet<string>(cloudAgentDialogs.Select(c => c.SchemaNameString).OfType<string>(), StringComparer.Ordinal),
        };

        var unlinkedFolders = new List<ChildAgentLinkFile.ChildAgentFolder>();
        foreach (var folder in folders)
        {
            if (folder.Link == null)
            {
                unlinkedFolders.Add(folder);
                continue;
            }

            ValidateChildAgentLinkFolderName(folder);
            if (identities.UnclaimedCloudAgents.Remove(folder.Link.SchemaName))
            {
                identities.ResolvedByFolder[folder.FolderName] = folder.Link.SchemaName;
            }
            else
            {
                identities.UnresolvedFolders.Add(folder);
            }
        }

        var claims = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var folder in unlinkedFolders)
        {
            var matches = MatchUnclaimedCloudAgents(folder.FolderName, botName, identities);
            if (matches.Count > 1)
            {
                identities.AmbiguousFolders.Add(folder);
            }
            else if (matches.Count == 1)
            {
                AddChildAgentFolderClaim(claims, matches.First(), folder.FolderName);
            }
            else
            {
                identities.UnresolvedFolders.Add(folder);
            }
        }

        ApplyChildAgentFolderClaims(claims, identities);
        return identities;
    }

    private static DefinitionBase ResolveSkillSchemas(DefinitionBase localDefinition, DefinitionBase cloudSnapshot, IFileAccessor fileAccessor)
    {
        var skillLinks = SkillLink.ReadSchemaLinks(fileAccessor, cloudSnapshot as BotDefinition, throwOnInvalidLink: false);
        if (skillLinks.Count == 0)
        {
            return localDefinition;
        }

        var botName = (localDefinition as BotDefinition)?.Entity?.SchemaName.Value ?? (cloudSnapshot as BotDefinition)?.Entity?.SchemaName.Value;
        if (string.IsNullOrEmpty(botName))
        {
            return localDefinition;
        }

        var derivedToReal = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var skillLink in skillLinks)
        {
            var derived = SkillLayout.GetFolderSchemaName(skillLink.Key, botName);
            if (derived is { Length: > 0 } && !derivedToReal.ContainsKey(derived))
            {
                derivedToReal[derived] = skillLink.Value;
            }
        }

        if (derivedToReal.Count == 0)
        {
            return localDefinition;
        }

        var changed = false;
        var remappedComponents = localDefinition.Components.Select(component =>
        {
            if (component is DialogComponent dialogComponent && dialogComponent.Dialog is InlineAgentSkill && !string.IsNullOrEmpty(component.SchemaNameString)
                && derivedToReal.TryGetValue(component.SchemaNameString, out var realSchema) && !string.Equals(realSchema, component.SchemaNameString, StringComparison.Ordinal))
            {
                changed = true;
                return (BotComponentBase)dialogComponent.WithSchemaName(new DialogSchemaName(realSchema));
            }

            return component;
        }).ToImmutableArray();

        return changed ? localDefinition.WithComponents(remappedComponents) : localDefinition;
    }

    private static string ResolveNewChildAgentSchema(ChildAgentLinkFile.ChildAgentFolder folder, string botName, HashSet<string> unclaimedCloudAgents, HashSet<string> reservedSchemas)
    {
        var candidate = folder.Link?.SchemaName
            ?? LspProjection.GetSchemaName($"agents/{folder.FolderName}/agent", botName, typeof(AgentDialog));

        var expectedPrefix = $"{botName}{LspProjection.AgentInfix}";
        if (candidate is null || candidate.Length == 0
            || !candidate.StartsWith(expectedPrefix, StringComparison.Ordinal)
            || candidate.Length == expectedPrefix.Length)
        {
            throw new InvalidOperationException(
                $"The child agent folder 'agents/{folder.FolderName}' resolves to schema name '{candidate}', which is not a valid child agent schema for agent '{botName}'. " +
                $"Restore a schema name starting with '{expectedPrefix}' before syncing.");
        }

        if (reservedSchemas.Contains(candidate))
        {
            throw new InvalidOperationException(
                $"The child agent folder 'agents/{folder.FolderName}' resolves to schema name '{candidate}', which already belongs to a different cloud component. " +
                "Use a different schema name or folder name before syncing.");
        }

        if (folder.Link == null && unclaimedCloudAgents.Count > 0)
        {
            var orphan = unclaimedCloudAgents.OrderBy(schema => schema, StringComparer.Ordinal).First();
            throw new InvalidOperationException(
                $"The child agent folder 'agents/{folder.FolderName}' does not correspond to any cloud child agent, and cloud child agent '{orphan}' has no local folder. " +
                "Restore the original folder name if you renamed it, or get the latest changes before syncing.");
        }

        return candidate;
    }

    private static Dictionary<string, HashSet<string>> BuildCloudAgentSchemasByFolderName(IReadOnlyList<DialogComponent> cloudAgentDialogs)
    {
        var schemasByFolderName = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var dialog in cloudAgentDialogs)
        {
            if (dialog.SchemaNameString is { } schemaName)
            {
                AddCloudAgentFolderName(schemasByFolderName, SubAgentFolderNaming.FromDisplayName(dialog.DisplayName, keepSpaces: true), schemaName);
                AddCloudAgentFolderName(schemasByFolderName, SubAgentFolderNaming.FromDisplayName(dialog.DisplayName, keepSpaces: false), schemaName);
            }
        }

        return schemasByFolderName;
    }

    private static void AddCloudAgentFolderName(Dictionary<string, HashSet<string>> schemasByFolderName, string? folderName, string schemaName)
    {
        if (folderName is null || folderName.Length == 0)
        {
            return;
        }

        if (!schemasByFolderName.TryGetValue(folderName, out var schemas))
        {
            schemas = new HashSet<string>(StringComparer.Ordinal);
            schemasByFolderName[folderName] = schemas;
        }

        schemas.Add(schemaName);
    }

    private static HashSet<string> MatchUnclaimedCloudAgents(string folderName, string? botName, ChildAgentFolderIdentities identities)
    {
        var matches = new HashSet<string>(StringComparer.Ordinal);
        if (identities.CloudAgentSchemasByFolderName.TryGetValue(folderName, out var schemas))
        {
            foreach (var schema in schemas)
            {
                if (identities.UnclaimedCloudAgents.Contains(schema))
                {
                    matches.Add(schema);
                }
            }
        }

        var derived = LspProjection.GetSchemaName($"agents/{folderName}/agent", botName, typeof(AgentDialog));
        if (derived is { Length: > 0 } && identities.UnclaimedCloudAgents.Contains(derived))
        {
            matches.Add(derived);
        }

        return matches;
    }

    private static void AddChildAgentFolderClaim(Dictionary<string, List<string>> claims, string schemaName, string folderName)
    {
        if (!claims.TryGetValue(schemaName, out var claimants))
        {
            claimants = new List<string>();
            claims[schemaName] = claimants;
        }

        claimants.Add(folderName);
    }

    private static void ApplyChildAgentFolderClaims(Dictionary<string, List<string>> claims, ChildAgentFolderIdentities identities)
    {
        foreach (var claim in claims.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            if (claim.Value.Count > 1)
            {
                identities.Conflicts[claim.Key] = claim.Value;
                continue;
            }

            identities.UnclaimedCloudAgents.Remove(claim.Key);
            identities.ResolvedByFolder[claim.Value[0]] = claim.Key;
        }
    }

    private static IReadOnlyList<BotComponentBase> OrderDeletesDescendantsFirst(IReadOnlyList<BotComponentBase> components)
    {
        var pendingIds = new HashSet<BotComponentId>();
        foreach (var component in components)
        {
            if (component.ParentBotComponentId.HasValue && component.ParentBotComponentId.Value == component.Id)
            {
                throw CreateCircularParentRelationshipException(component);
            }

            pendingIds.Add(component.Id);
        }

        if (components.Count < 2)
        {
            return components;
        }

        var childrenByParent = new Dictionary<BotComponentId, List<BotComponentBase>>();
        var roots = new List<BotComponentBase>();
        foreach (var component in components)
        {
            if (component.ParentBotComponentId.HasValue
                && pendingIds.Contains(component.ParentBotComponentId.Value))
            {
                if (!childrenByParent.TryGetValue(component.ParentBotComponentId.Value, out var siblings))
                {
                    siblings = new List<BotComponentBase>();
                    childrenByParent[component.ParentBotComponentId.Value] = siblings;
                }

                siblings.Add(component);
            }
            else
            {
                roots.Add(component);
            }
        }

        if (childrenByParent.Count == 0)
        {
            return components;
        }

        var ordered = new List<BotComponentBase>(components.Count);
        var visited = new HashSet<BotComponentId>();
        var traversal = new Stack<(BotComponentBase Component, bool ChildrenExpanded)>();
        foreach (var root in roots)
        {
            traversal.Push((root, false));
            while (traversal.Count > 0)
            {
                var (component, childrenExpanded) = traversal.Pop();
                if (childrenExpanded)
                {
                    ordered.Add(component);
                    continue;
                }

                if (!visited.Add(component.Id))
                {
                    continue;
                }

                traversal.Push((component, true));
                if (childrenByParent.TryGetValue(component.Id, out var children))
                {
                    for (var index = children.Count - 1; index >= 0; index--)
                    {
                        traversal.Push((children[index], false));
                    }
                }
            }
        }

        foreach (var component in components)
        {
            if (!visited.Contains(component.Id))
            {
                throw CreateCircularParentRelationshipException(component);
            }
        }

        return ordered;
    }

    private static InvalidOperationException CreateCircularParentRelationshipException(BotComponentBase component)
        => new(
            $"The cloud cache describes a circular parent relationship involving component '{component.SchemaNameString}', so its delete order cannot be determined safely. " +
            "Get the latest changes before syncing.");

    private static void ValidateChildAgentLinkFolderName(ChildAgentLinkFile.ChildAgentFolder folder)
    {
        if (folder.Link != null && !string.Equals(folder.FolderName, folder.Link.FolderName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The child agent folder name '{folder.FolderName}' does not match the expected name '{folder.Link.FolderName}'. " +
                $"Rename the folder back to '{folder.Link.FolderName}' before syncing.");
        }
    }

    private List<ChildAgentFolderCorrelation> CorrelateChildAgentFolders(IFileAccessor fileAccessor, BotDefinition botDefinition)
    {
        var result = new List<ChildAgentFolderCorrelation>();
        var botName = botDefinition.Entity?.SchemaName.Value;
        if (string.IsNullOrEmpty(botName))
        {
            return result;
        }

        var folders = ChildAgentLinkFile.ListFolders(fileAccessor);
        if (folders.Count == 0)
        {
            return result;
        }

        var cloudAgentDialogs = botDefinition.Components.OfType<DialogComponent>().Where(c => c.RootElement is AgentDialog && !string.IsNullOrEmpty(c.SchemaNameString)).ToList();
        if (cloudAgentDialogs.Count == 0)
        {
            return result;
        }

        var targetFolderBySchema = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var dialog in cloudAgentDialogs)
        {
            var agentPath = new AgentFilePath(_pathResolver.GetComponentPath(dialog, botDefinition));
            if (dialog.SchemaNameString is { } schemaName)
            {
                targetFolderBySchema[schemaName] = PathHelper.ToInternalCanonicalFolderPath(agentPath.ParentDirectoryName);
            }
        }

        var ambiguousTargetFolders = targetFolderBySchema.Values.GroupBy(f => f, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var identities = MatchChildAgentFoldersToCloudAgents(folders, cloudAgentDialogs, botName);
        foreach (var folder in folders)
        {
            if (!identities.ResolvedByFolder.TryGetValue(folder.FolderName, out var schema)
                || !targetFolderBySchema.TryGetValue(schema, out var targetFolder))
            {
                continue;
            }

            result.Add(new ChildAgentFolderCorrelation
            {
                FolderName = folder.FolderName,
                Schema = schema,
                CurrentFolder = $"{LspProjection.AgentsFolder}{folder.FolderName}",
                TargetFolder = targetFolder,
                AmbiguousTarget = ambiguousTargetFolders.Contains(targetFolder),
            });
        }

        return result;
    }

    private Dictionary<string, string> BuildComponentFolderOverrides(IFileAccessor fileAccessor, DefinitionBase definition, StringComparison childAgentFolderComparison = StringComparison.OrdinalIgnoreCase)
    {
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
        if (definition is not BotDefinition botDefinition || botDefinition.Entity == null)
        {
            return overrides;
        }

        foreach (var correlation in CorrelateChildAgentFolders(fileAccessor, botDefinition))
        {
            if (!correlation.AmbiguousTarget && !string.Equals(correlation.CurrentFolder, correlation.TargetFolder, childAgentFolderComparison))
            {
                overrides[correlation.Schema] = correlation.FolderName;
            }
        }

        AddSkillFolderOverrides(overrides, fileAccessor, botDefinition);
        return overrides;
    }

    private static void AddSkillFolderOverrides(Dictionary<string, string> overrides, IFileAccessor fileAccessor, BotDefinition botDefinition)
    {
        var botName = botDefinition.Entity?.SchemaName.Value;
        if (string.IsNullOrEmpty(botName))
        {
            return;
        }

        var targetFolderBySchema = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var skill in botDefinition.Components.OfType<DialogComponent>())
        {
            if (skill.Dialog is not InlineAgentSkill || skill.SchemaNameString is not { Length: > 0 } skillSchemaName)
            {
                continue;
            }

            var targetFolder = LspProjection.GetPreferredInlineAgentSkillFolder(skill, botName);
            if (targetFolder != null)
            {
                targetFolderBySchema[skillSchemaName] = targetFolder;
            }
        }

        if (targetFolderBySchema.Count == 0)
        {
            return;
        }

        var skillFolders = SkillLayout.ListSkillFolders(fileAccessor);
        var skillLinks = SkillLink.ReadSchemaLinks(fileAccessor, botDefinition, throwOnInvalidLink: false, skillFolders);
        foreach (var onDiskName in skillFolders)
        {
            var schema = skillLinks.TryGetValue(onDiskName, out var linkedSchema) ? linkedSchema : SkillLayout.GetFolderSchemaName(onDiskName, botName);
            if (schema is null || schema.Length == 0 || !targetFolderBySchema.ContainsKey(schema))
            {
                var displayNameMatchedSchemas = botDefinition.Components.OfType<DialogComponent>()
                    .Where(component => component.Dialog is InlineAgentSkill && string.Equals(component.DisplayName, onDiskName, StringComparison.OrdinalIgnoreCase))
                    .Select(component => component.SchemaNameString)
                    .Where(schemaName => !string.IsNullOrEmpty(schemaName))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                schema = displayNameMatchedSchemas.Count == 1 ? displayNameMatchedSchemas[0] : null;
            }

            if (schema is { Length: > 0 } && !overrides.ContainsKey(schema) && targetFolderBySchema.TryGetValue(schema, out var targetFolder) && !string.Equals(onDiskName, targetFolder, StringComparison.OrdinalIgnoreCase))
            {
                overrides[schema] = onDiskName;
            }
        }
    }

    private static string? GetParentSubAgentSchema(BotComponentBase component, DefinitionBase definition)
    {
        if (component is DialogComponent { RootElement: AgentDialog } && !string.IsNullOrEmpty(component.SchemaNameString))
        {
            return component.SchemaNameString;
        }

        if (component.ParentBotComponentId.HasValue
            && definition.TryGetBotComponentById(component.ParentBotComponentId.Value, out var parent)
            && parent is DialogComponent { RootElement: AgentDialog }
            && !string.IsNullOrEmpty(parent.SchemaNameString))
        {
            return parent.SchemaNameString;
        }

        return null;
    }

    private static AgentFilePath ApplyComponentFolderOverride(AgentFilePath path, BotComponentBase component, DefinitionBase definition, IReadOnlyDictionary<string, string> folderOverrides)
    {
        if (folderOverrides.Count == 0)
        {
            return path;
        }

        var subAgentSchema = GetParentSubAgentSchema(component, definition);
        if (subAgentSchema != null && folderOverrides.TryGetValue(subAgentSchema, out var actualAgentFolder) && path.TryGetSubAgentName(out _, out var subPath))
        {
            return new AgentFilePath($"{LspProjection.AgentsFolder}{actualAgentFolder}/{subPath}");
        }

        var skillSchema = GetParentSkillSchema(component, definition);
        if (skillSchema != null && folderOverrides.TryGetValue(skillSchema, out var actualSkillFolder))
        {
            return ApplySkillFolderName(path, actualSkillFolder);
        }

        return path;
    }

    private static string? GetParentSkillSchema(BotComponentBase component, DefinitionBase definition)
    {
        if (component is DialogComponent { Dialog: InlineAgentSkill } && !string.IsNullOrEmpty(component.SchemaNameString))
        {
            return component.SchemaNameString;
        }

        if (component.ParentBotComponentId.HasValue
            && definition.TryGetBotComponentById(component.ParentBotComponentId.Value, out var parent)
            && parent is DialogComponent { Dialog: InlineAgentSkill }
            && !string.IsNullOrEmpty(parent.SchemaNameString))
        {
            return parent.SchemaNameString;
        }

        return null;
    }

    private static AgentFilePath ApplySkillFolderName(AgentFilePath path, string actualFolder)
    {
        var pathValue = path.ToString();
        if (!pathValue.StartsWith(LspProjection.BehaviorsFolder, StringComparison.Ordinal))
        {
            return path;
        }

        var rest = pathValue.Substring(LspProjection.BehaviorsFolder.Length);
        var slash = rest.IndexOf('/');
        return slash < 0 ? SkillLayout.GetLegacyAnchorPath(actualFolder) : new AgentFilePath($"{LspProjection.BehaviorsFolder}{actualFolder}/{rest.Substring(slash + 1)}");
    }

    private AgentFilePath GetStickyComponentPath(BotComponentBase component, DefinitionBase definition, IReadOnlyDictionary<string, string> folderOverrides)
        => ApplyComponentFolderOverride(new AgentFilePath(_pathResolver.GetComponentPath(component, definition)), component, definition, folderOverrides);

    private string GetChangeUri(IFileAccessor fileAccessor, BotComponentBase component, DefinitionBase definition, IReadOnlyDictionary<string, string> folderOverrides)
        => ResolveOnDiskComponentPath(fileAccessor, GetStickyComponentPath(component, definition, folderOverrides), component, definition).ToString();


    private static AgentFilePath ResolveOnDiskComponentPath(IFileAccessor fileAccessor, AgentFilePath projectedPath, BotComponentBase component, DefinitionBase definition)
    {
        if (fileAccessor.Exists(projectedPath))
        {
            return projectedPath;
        }

        var botName = GetSchemaName(definition);
        foreach (var legacyPath in EnumerateLegacySkillPaths(projectedPath, component, botName))
        {
            if (fileAccessor.Exists(legacyPath))
            {
                return legacyPath;
            }
        }

        return TranslationsFolderMigration.TryGetLegacyPath(projectedPath, component, botName, out var translationsPath) && fileAccessor.Exists(translationsPath) ? translationsPath : projectedPath;
    }

    private static IEnumerable<AgentFilePath> EnumerateLegacySkillPaths(AgentFilePath projectedPath, BotComponentBase component, string? botName)
    {
        if (!projectedPath.ToString().StartsWith(LspProjection.BehaviorsFolder, StringComparison.Ordinal))
        {
            yield break;
        }

        if (SkillLink.TryGetSkillName(projectedPath, out var anchorFolder))
        {
            yield return SkillLayout.GetLegacyAnchorPath(anchorFolder);
            yield break;
        }

        if (!projectedPath.TryGetSkillFolderName(out var folderName, out _) || string.IsNullOrEmpty(component.SchemaNameString))
        {
            yield break;
        }

        yield return new AgentFilePath($"{LspProjection.BehaviorsFolder}{folderName}/{LspProjection.GetSchemaLeaf(component.SchemaNameString, LspProjection.FileAttachmentInfix, botName)}{SkillLayout.SidecarExtension}");
        yield return new AgentFilePath($"{LspProjection.BehaviorsFolder}{folderName}/{component.SchemaNameString}{SkillLayout.SidecarExtension}");
    }

    private static string? FindChildAgentFolderBySchema(IFileAccessor fileAccessor, string schema, string botName)
    {
        foreach (var folder in ChildAgentLinkFile.ListFolders(fileAccessor))
        {
            if (folder.Link != null && string.Equals(folder.Link.SchemaName, schema, StringComparison.Ordinal))
            {
                return $"{LspProjection.AgentsFolder}{folder.FolderName}";
            }

            var derived = LspProjection.GetSchemaName($"agents/{folder.FolderName}/agent", botName, typeof(AgentDialog));
            if (string.Equals(derived, schema, StringComparison.Ordinal))
            {
                return $"{LspProjection.AgentsFolder}{folder.FolderName}";
            }
        }

        return null;
    }

    private void MaterializeNewKnowledgeFileMetadata(DirectoryPath workspaceFolder, DefinitionBase definition, IReadOnlyList<BotComponentBase> newComponents, CancellationToken cancellationToken)
    {
        if (newComponents.Count == 0)
        {
            return;
        }

        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var folderOverrides = BuildComponentFolderOverrides(fileAccessor, definition);
        foreach (var newComponent in newComponents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var componentPath = GetStickyComponentPath(newComponent, definition, folderOverrides);
            if (fileAccessor.Exists(componentPath))
            {
                continue;
            }

            try
            {
                using var stream = fileAccessor.OpenWrite(componentPath);
                using var textWriter = new StreamWriter(stream);
                textWriter.Write(McsComponentBodyWriter.Serialize(newComponent, SkillBodyProjection.GetBodyMetadata(newComponent, definition, componentPath)));
            }
            catch (IOException) when (fileAccessor.Exists(componentPath))
            {
            }
        }
    }

    private static ImmutableArray<ConnectionReference> FilterNewConnectionReferences(DefinitionBase currentDefinition, DefinitionBase? cloudCache)
    {
        var currentRefs = currentDefinition.ConnectionReferences;
        if (currentRefs.IsDefaultOrEmpty)
        {
            return ImmutableArray<ConnectionReference>.Empty;
        }

        if (cloudCache == null)
        {
            return currentRefs;
        }

        var cloudRefsByLogicalName = cloudCache.ConnectionReferences
            .Where(cr => !string.IsNullOrWhiteSpace(cr.ConnectionReferenceLogicalName.Value))
            .ToLookup(cr => cr.ConnectionReferenceLogicalName.Value, StringComparer.OrdinalIgnoreCase);

        var newRefs = currentRefs
            .Where(cr => !string.IsNullOrWhiteSpace(cr.ConnectionReferenceLogicalName.Value) &&
                         !cloudRefsByLogicalName.Contains(cr.ConnectionReferenceLogicalName.Value))
            .ToImmutableArray();

        return newRefs;
    }

    /// <summary>
    /// Returns connection reference the agent declares, annotated with the connection it is currently bound to in Dataverse (if any).
    /// </summary>
    public virtual async Task<IReadOnlyList<ConnectionNeeded>> GetAgentConnectionReferencesAsync(DirectoryPath workspaceFolder, DefinitionBase definition, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var effectiveDefinition = OverlayCliConnectionReferences(definition, fileAccessor, cancellationToken);
        return await GetAgentConnectionReferencesAsync(effectiveDefinition, dataverseClient, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns only the connection references that are new to the cloud cache.
    /// </summary>
    /// <param name="workspaceFolder">Workspace folder used to read the on-disk overlay and cloud cache.</param>
    /// <param name="definition">The bot definition declaring connection references.</param>
    /// <param name="dataverseClient">Dataverse client.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The newly added connection references with their current binding state.</returns>
    public virtual async Task<IReadOnlyList<ConnectionNeeded>> GetNewAgentConnectionReferencesAsync(DirectoryPath workspaceFolder, DefinitionBase definition, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var cloudCache = ReadCloudCacheSnapshot(fileAccessor, allowMissing: true);
        var effectiveDefinition = OverlayCliConnectionReferences(definition, fileAccessor, cancellationToken);

        var newRefs = FilterNewConnectionReferences(effectiveDefinition, cloudCache);
        if (newRefs.IsDefaultOrEmpty)
        {
            return Array.Empty<ConnectionNeeded>();
        }

        var newDefinition = effectiveDefinition.WithConnectionReferences(newRefs);
        return await GetAgentConnectionReferencesAsync(newDefinition, dataverseClient, cancellationToken).ConfigureAwait(false);
    }

    public virtual async Task<IReadOnlyList<AgentConnectionView>> GetAgentConnectionViewsAsync(
        DirectoryPath workspaceFolder,
        DefinitionBase definition,
        ISyncDataverseClient dataverseClient,
        IConnectionCatalogClient catalogClient,
        PowerAppsContext catalogContext,
        CancellationToken cancellationToken)
        => (await GetAgentConnectionViewsCoreAsync(workspaceFolder, definition, dataverseClient, catalogClient, catalogContext, cancellationToken).ConfigureAwait(false)).Views;

    public virtual async Task<IReadOnlyList<AgentConnectionView>> ManageDeploymentConnectionsAsync(
        DirectoryPath workspaceFolder,
        DefinitionBase definition,
        AuthoringOperationContextBase operationContext,
        AgentSyncInfo syncInfo,
        ISyncDataverseClient dataverseClient,
        IConnectionCatalogClient catalogClient,
        PowerAppsContext catalogContext,
        IReadOnlyList<ConnectionBindingRequest> bindings,
        CancellationToken cancellationToken)
    {
        var changes = await _islandControlPlaneService.GetComponentsAsync(operationContext, null, cancellationToken).ConfigureAwait(false);
        var workflows = await GetRemoteWorkflowContentAsync(dataverseClient, syncInfo, cancellationToken).ConfigureAwait(false);
        var remoteDefinition = new BotDefinition(flows: workflows.Workflows, connectionReferences: workflows.ConnectionReferences).ApplyChanges(changes);
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var localReferences = ReadDeclaredConnectionReferencesFromDisk(fileAccessor, definition);
        var combinedDefinition = remoteDefinition.WithConnectionReferences(
            remoteDefinition.ConnectionReferences.Concat(localReferences)
                .GroupBy(reference => reference.ConnectionReferenceLogicalName.Value, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First()).ToImmutableArray());
        var scan = new ConnectionReferenceUsageScan(
            ImmutableDictionary<string, ImmutableArray<ConnectionReferenceUsage>>.Empty,
            ImmutableArray<string>.Empty,
            ImmutableArray<ScannedWorkflow>.Empty);
        var references = await GetAgentConnectionReferencesAsync(combinedDefinition, dataverseClient, cancellationToken).ConfigureAwait(false);
        var views = await BuildConnectionViewsAsync(references, scan, catalogClient, catalogContext, cancellationToken).ConfigureAwait(false);

        // Validate the entire batch against the selected deployment before writing any binding.
        foreach (var binding in bindings)
        {
            var view = views.FirstOrDefault(view => string.Equals(view.ConnectionReferenceLogicalName, binding.ConnectionReferenceLogicalName, StringComparison.OrdinalIgnoreCase));
            if (view == null || !view.Candidates.Any(candidate =>
                string.Equals(candidate.Name, binding.ConnectionId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.Status, "Connected", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("The selected connection reference is not available in this deployment.");
            }
        }

        foreach (var binding in bindings)
        {
            var reference = references.First(reference => string.Equals(
                reference.ConnectionReferenceLogicalName, binding.ConnectionReferenceLogicalName, StringComparison.OrdinalIgnoreCase));
            await dataverseClient.EnsureConnectionReferenceExistsAsync(
                reference.ConnectionReferenceLogicalName, reference.ConnectorId, cancellationToken).ConfigureAwait(false);
            await dataverseClient.BindConnectionReferenceAsync(binding.ConnectionReferenceLogicalName, binding.ConnectionId, cancellationToken, binding.ConnectionDisplayName).ConfigureAwait(false);
        }

        if (bindings.Count == 0)
        {
            return views;
        }

        references = await GetAgentConnectionReferencesAsync(combinedDefinition, dataverseClient, cancellationToken).ConfigureAwait(false);
        return await BuildConnectionViewsAsync(references, scan, catalogClient, catalogContext, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(IReadOnlyList<AgentConnectionView> Views, ConnectionReferenceUsageScan Scan)> GetAgentConnectionViewsCoreAsync(
        DirectoryPath workspaceFolder,
        DefinitionBase definition,
        ISyncDataverseClient dataverseClient,
        IConnectionCatalogClient catalogClient,
        PowerAppsContext catalogContext,
        CancellationToken cancellationToken)
    {
        var viewFileAccessor = this.OpenWorkspace(workspaceFolder);
        var declaredDefinition = definition.WithConnectionReferences(ReadDeclaredConnectionReferencesFromDisk(viewFileAccessor, definition));
        var references = await GetAgentConnectionReferencesAsync(declaredDefinition, dataverseClient, cancellationToken).ConfigureAwait(false);
        var scan = ScanConnectionReferenceUsages(workspaceFolder, references);
        return (await BuildConnectionViewsAsync(references, scan, catalogClient, catalogContext, cancellationToken).ConfigureAwait(false), scan);
    }

    private async Task<IReadOnlyList<AgentConnectionView>> BuildConnectionViewsAsync(
        IReadOnlyList<ConnectionNeeded> references,
        ConnectionReferenceUsageScan scan,
        IConnectionCatalogClient catalogClient,
        PowerAppsContext catalogContext,
        CancellationToken cancellationToken)
    {
        var declaredLogicalNames = new HashSet<string>(references.Select(r => r.ConnectionReferenceLogicalName), StringComparer.OrdinalIgnoreCase);
        var authoredLogicalNames = scan.AuthoredLogicalNames
            .Concat(scan.Workflows.SelectMany(w => w.ConnectionReferenceLogicalNames))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var undeclared = authoredLogicalNames.Where(name => !declaredLogicalNames.Contains(name)).Select(name => new { LogicalName = name, ConnectorName = ParseConnectorInternalId(name) }).ToList();

        if (references.Count == 0 && undeclared.Count == 0)
        {
            return Array.Empty<AgentConnectionView>();
        }

        var candidatesByConnector = new ConcurrentDictionary<string, ImmutableArray<ConnectionInstance>>(StringComparer.OrdinalIgnoreCase);
        var catalogAttempted = catalogClient != null && !string.IsNullOrWhiteSpace(catalogContext?.AccessToken);
        if (catalogAttempted && catalogClient is not null && catalogContext is not null)
        {
            var distinctConnectors = references.Select(r => r.ConnectorName).Concat(undeclared.Select(u => u.ConnectorName)).OfType<string>().Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            using var throttler = new SemaphoreSlim(MaxParallelSyncOperations);
            var listTasks = distinctConnectors.Select(async connectorName =>
            {
                await throttler.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var connections = await catalogClient.ListConnectionsAsync(catalogContext, connectorName, cancellationToken).ConfigureAwait(false);
                    candidatesByConnector[connectorName] = connections.ToImmutableArray();
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _syncProgress.Report($"Could not list connections for connector '{connectorName}': {ex.Message}");
                }
                finally
                {
                    throttler.Release();
                }
            });

            await Task.WhenAll(listTasks).ConfigureAwait(false);
        }

        var result = new List<AgentConnectionView>(references.Count + undeclared.Count);
        foreach (var reference in references)
        {
            var catalogKnown = candidatesByConnector.TryGetValue(reference.ConnectorName, out var found);
            var candidates = catalogKnown ? found : ImmutableArray<ConnectionInstance>.Empty;
            var boundExists = !string.IsNullOrWhiteSpace(reference.BoundConnectionId) && (!catalogKnown || candidates.Any(c => string.Equals(c.Name, reference.BoundConnectionId, StringComparison.OrdinalIgnoreCase)));

            result.Add(new AgentConnectionView
            {
                ConnectionReferenceLogicalName = reference.ConnectionReferenceLogicalName,
                ConnectorId = reference.ConnectorId,
                ConnectorName = reference.ConnectorName,
                BoundConnectionId = reference.BoundConnectionId,
                BoundConnectionExists = boundExists,
                Candidates = candidates,
                Usages = scan.GetUsages(reference.ConnectionReferenceLogicalName),
                IsDeclared = true,
                CatalogUnavailable = catalogAttempted && !string.IsNullOrWhiteSpace(reference.ConnectorName) && !catalogKnown,
            });
        }

        foreach (var item in undeclared)
        {
            var catalogKnown = item.ConnectorName != null && candidatesByConnector.TryGetValue(item.ConnectorName, out _);
            var candidates = item.ConnectorName != null && candidatesByConnector.TryGetValue(item.ConnectorName, out var found)
                ? found : ImmutableArray<ConnectionInstance>.Empty;

            result.Add(new AgentConnectionView
            {
                ConnectionReferenceLogicalName = item.LogicalName,
                ConnectorId = string.Empty,
                ConnectorName = item.ConnectorName ?? string.Empty,
                BoundConnectionId = string.Empty,
                BoundConnectionExists = false,
                Candidates = candidates,
                Usages = scan.GetUsages(item.LogicalName),
                IsDeclared = false,
                CatalogUnavailable = catalogAttempted && !string.IsNullOrWhiteSpace(item.ConnectorName) && !catalogKnown,
            });
        }

        return result;
    }

    private static string? ParseConnectorInternalId(string connectionReferenceLogicalName)
    {
        if (string.IsNullOrWhiteSpace(connectionReferenceLogicalName))
        {
            return null;
        }

        foreach (var segment in connectionReferenceLogicalName.Split('.'))
        {
            if (segment.StartsWith("shared_", StringComparison.OrdinalIgnoreCase))
            {
                return segment;
            }
        }

        return null;
    }

    public virtual ConnectionReferenceUsageScan ScanConnectionReferenceUsages(DirectoryPath workspaceFolder, IReadOnlyList<ConnectionNeeded> references)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var connectorInternalIdByLogicalName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (references != null)
        {
            foreach (var reference in references)
            {
                if (!string.IsNullOrWhiteSpace(reference.ConnectionReferenceLogicalName) && !string.IsNullOrWhiteSpace(reference.ConnectorName))
                {
                    connectorInternalIdByLogicalName[reference.ConnectionReferenceLogicalName] = reference.ConnectorName;
                }
            }
        }

        var scanner = new ConnectionReferenceUsageScanner();
        return scanner.Scan(fileAccessor, connectorInternalIdByLogicalName, CancellationToken.None);
    }

    public virtual IReadOnlyList<WorkflowStatusView> GetWorkflowStatusViews(DirectoryPath workspaceFolder, IReadOnlyList<AgentConnectionView> views)
    {
        var scan = ScanConnectionReferenceUsages(workspaceFolder, Array.Empty<ConnectionNeeded>());
        return BuildWorkflowStatusViews(scan, views);
    }

    private static IReadOnlyList<WorkflowStatusView> BuildWorkflowStatusViews(ConnectionReferenceUsageScan scan, IReadOnlyList<AgentConnectionView> views)
    {
        var boundByLogicalName = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (views != null)
        {
            foreach (var view in views)
            {
                boundByLogicalName[view.ConnectionReferenceLogicalName] = view.BoundConnectionExists;
            }
        }

        var result = new List<WorkflowStatusView>(scan.Workflows.Length);
        foreach (var workflow in scan.Workflows)
        {
            var canEnable = workflow.ConnectionReferenceLogicalNames.Length == 0
                || workflow.ConnectionReferenceLogicalNames.All(n => boundByLogicalName.TryGetValue(n, out var bound) && bound);

            result.Add(new WorkflowStatusView
            {
                WorkflowId = workflow.WorkflowId,
                DisplayName = workflow.DisplayName,
                FilePath = workflow.FilePath,
                State = workflow.State,
                ConnectionReferenceLogicalNames = workflow.ConnectionReferenceLogicalNames,
                CanEnable = canEnable,
            });
        }

        return result;
    }

    public virtual async Task<WorkflowActivationResult> SetWorkflowActivationsAsync(DirectoryPath workspaceFolder, IReadOnlyList<WorkflowActivationRequest> requests, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
    {
        var cache = ReadConnectionsCache(workspaceFolder);
        var views = cache?.Connections ?? ImmutableArray<AgentConnectionView>.Empty;
        var workflows = GetWorkflowStatusViews(workspaceFolder, views.ToList());

        if (requests == null || requests.Count == 0)
        {
            return new WorkflowActivationResult { Succeeded = true, Workflows = workflows.ToImmutableArray() };
        }

        var byId = new Dictionary<string, WorkflowStatusView>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in workflows)
        {
            byId[w.WorkflowId] = w;
        }

        var applied = new Dictionary<Guid, bool>();
        var confirmed = new Dictionary<Guid, bool>();
        string? firstError = null;

        foreach (var request in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!byId.TryGetValue(request.WorkflowId.ToString(), out var target))
            {
                firstError ??= $"Workflow '{request.WorkflowId}' was not found in this agent.";
                continue;
            }

            if (request.Activate && !target.CanEnable)
            {
                firstError ??= "All connection references used by this workflow must be bound to an existing connection before it can be enabled.";
                continue;
            }

            try
            {
                await dataverseClient.SetWorkflowStateAsync(request.WorkflowId, request.Activate, cancellationToken).ConfigureAwait(false);
                UpdateWorkflowStateInMetadata(workspaceFolder, target.FilePath, request.Activate);
                applied[request.WorkflowId] = request.Activate;
                confirmed[request.WorkflowId] = request.Activate;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (request.Activate && WorkflowActivationPlanner.IsConnectionAuthorizationFailure(ex))
            {
                UpdateWorkflowStateInMetadata(workspaceFolder, target.FilePath, activate: false);
                applied[request.WorkflowId] = false;
                firstError ??= $"Workflow '{target.DisplayName}' was kept as a draft because its connection could not be used. Bind a valid connection you can access, then enable it again.";
            }
        }

        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        if (confirmed.Count > 0)
        {
            UpdateWorkflowStatesInCloudCache(fileAccessor, confirmed);
        }

        var appliedByWorkflowId = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in applied)
        {
            appliedByWorkflowId[entry.Key.ToString()] = entry.Value;
        }

        var refreshed = workflows.Select(w => appliedByWorkflowId.TryGetValue(w.WorkflowId, out var activate)
                ? new WorkflowStatusView
                {
                    WorkflowId = w.WorkflowId,
                    DisplayName = w.DisplayName,
                    FilePath = w.FilePath,
                    State = activate ? WorkflowState.Activated : WorkflowState.Draft,
                    ConnectionReferenceLogicalNames = w.ConnectionReferenceLogicalNames,
                    CanEnable = w.CanEnable,
                }
                : w)
            .ToImmutableArray();

        WriteConnectionsCacheAndBump(workspaceFolder, fileAccessor, views.ToList(), refreshed);

        return new WorkflowActivationResult
        {
            Succeeded = firstError == null,
            Message = firstError,
            Workflows = refreshed,
        };
    }

    private void UpdateWorkflowStateInMetadata(DirectoryPath workspaceFolder, string? metadataFilePath, bool activate)
    {
        if (metadataFilePath is null || string.IsNullOrWhiteSpace(metadataFilePath))
        {
            return;
        }

        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var path = new AgentFilePath(metadataFilePath);
        if (!fileAccessor.Exists(path))
        {
            return;
        }

        string yaml;
        try
        {
            using var readStream = fileAccessor.OpenRead(path);
            using var reader = new StreamReader(readStream);
            yaml = reader.ReadToEnd();
        }
        catch (IOException)
        {
            return;
        }
        Dictionary<string, object?> document;
        try
        {
            document = McsYamlReader.Parse(yaml);
        }
        catch (McsYamlFormatException)
        {
            return;
        }

        if (document.Count == 0)
        {
            return;
        }

        ApplyWorkflowActivationState(document, activate);
        using var writeStream = fileAccessor.OpenWrite(path);
        using var writer = new StreamWriter(writeStream, Encoding.UTF8);
        writer.Write(McsYamlWriter.Write(document));
    }

    private static void ApplyWorkflowActivationState(IDictionary<string, object?> document, bool activate)
    {
        document[McsYamlObjectMapper.SerializeName(nameof(WorkflowMetadata.StateCode))] = activate ? "1" : "0";
        document[McsYamlObjectMapper.SerializeName(nameof(WorkflowMetadata.StatusCode))] = activate ? "2" : "1";
    }

    private void UpdateWorkflowStatesInCloudCache(IFileAccessor fileAccessor, IReadOnlyDictionary<Guid, bool> activations)
    {
        var snapshot = ReadCloudCacheSnapshot(fileAccessor, allowMissing: true);
        if (snapshot?.Flows == null)
        {
            return;
        }

        var rebuilt = ImmutableArray.CreateBuilder<CloudFlowDefinition>(snapshot.Flows.Length);
        var changed = false;

        foreach (var flow in snapshot.Flows)
        {
            if (activations.TryGetValue(flow.WorkflowId.Value, out var activate))
            {
                var metadataYaml = GetWorkflowMetadata(flow);
                if (!string.IsNullOrEmpty(metadataYaml))
                {
                    WorkflowMetadata? metadata;
                    try
                    {
                        metadata = McsYamlObjectMapper.Deserialize<WorkflowMetadata>(metadataYaml);
                    }
                    catch (McsYamlFormatException)
                    {
                        metadata = null;
                    }

                    if (metadata != null)
                    {
                        metadata.StateCode = activate ? 1 : 0;
                        metadata.StatusCode = activate ? 2 : 1;
                        metadata.ClientData = GetClientData(flow);
                        var (updatedFlow, _) = GetFlowDefinition(metadata);
                        rebuilt.Add(updatedFlow);
                        changed = true;
                        continue;
                    }
                }
            }

            rebuilt.Add(flow);
        }

        if (changed)
        {
            WriteCloudCache(fileAccessor, snapshot.WithFlows(rebuilt.ToImmutable()));
        }
    }

    public virtual async Task<DeclareConnectionReferencesResult> DeclareConnectionReferencesAsync(DirectoryPath workspaceFolder, DefinitionBase definition, IReadOnlyList<string> logicalNames, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
    {
        if (logicalNames == null || logicalNames.Count == 0)
        {
            return new DeclareConnectionReferencesResult();
        }

        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var declaredRefs = ReadDeclaredConnectionReferencesFromDisk(fileAccessor, definition);
        var existing = new HashSet<string>(declaredRefs.Select(c => c.ConnectionReferenceLogicalName.Value), StringComparer.OrdinalIgnoreCase);
        var additions = ImmutableArray.CreateBuilder<ConnectionReference>();
        var declared = ImmutableArray.CreateBuilder<string>();
        var invalid = ImmutableArray.CreateBuilder<string>();

        var pendingDeclarations = new List<(string LogicalName, string RawConnectorId)>();
        foreach (var logicalName in logicalNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(logicalName) || existing.Contains(logicalName))
            {
                continue;
            }

            var internalId = ParseConnectorInternalId(logicalName);
            if (string.IsNullOrWhiteSpace(internalId))
            {
                invalid.Add(logicalName);
                continue;
            }

            pendingDeclarations.Add((logicalName, $"/providers/Microsoft.PowerApps/apis/{internalId}"));
            existing.Add(logicalName);
        }

        var prefixCache = await BuildConnectorPrefixCacheAsync(pendingDeclarations.Select(pending => pending.RawConnectorId), dataverseClient, cancellationToken).ConfigureAwait(false);

        foreach (var (logicalName, rawConnectorId) in pendingDeclarations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var connectorId = await ResolveTargetConnectorIdAsync(rawConnectorId, dataverseClient, cancellationToken, prefixCache).ConfigureAwait(false);
            await dataverseClient.EnsureConnectionReferenceExistsAsync(logicalName, connectorId, cancellationToken).ConfigureAwait(false);
            additions.Add(new ConnectionReference(connectionReferenceLogicalName: logicalName, connectionId: string.Empty, connectorId: connectorId));
            declared.Add(logicalName);
        }

        if (additions.Count == 0)
        {
            return new DeclareConnectionReferencesResult { Invalid = invalid.ToImmutable() };
        }

        var updated = definition.WithConnectionReferences(declaredRefs.AddRange(additions.ToImmutable()));
        var isCliAgent = UsesLayeredConnectionReferences(fileAccessor, definition);
        await WriteConnectionReferencesAsync(fileAccessor, updated, isCliAgent, cancellationToken).ConfigureAwait(false);

        return new DeclareConnectionReferencesResult
        {
            Declared = declared.ToImmutable(),
            Invalid = invalid.ToImmutable(),
        };
    }

    public virtual async Task<string> CreateConnectionReferenceForConnectorAsync(DirectoryPath workspaceFolder, DefinitionBase definition, string connectorInternalId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(connectorInternalId))
        {
            throw new ArgumentException("Connector internal id is required.", nameof(connectorInternalId));
        }

        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var declaredRefs = ReadDeclaredConnectionReferencesFromDisk(fileAccessor, definition);
        var prefix = DeriveConnectionReferencePrefix(definition.WithConnectionReferences(declaredRefs));
        var logicalName = $"{prefix}.{connectorInternalId}.{Guid.NewGuid():N}";
        var connectorId = $"/providers/Microsoft.PowerApps/apis/{connectorInternalId}";

        var addition = new ConnectionReference(connectionReferenceLogicalName: logicalName, connectionId: string.Empty, connectorId: connectorId);
        var updated = definition.WithConnectionReferences(declaredRefs.Add(addition));
        var isCliAgent = UsesLayeredConnectionReferences(fileAccessor, definition);

        await WriteConnectionReferencesAsync(fileAccessor, updated, isCliAgent, cancellationToken).ConfigureAwait(false);

        return logicalName;
    }

    private static string DeriveConnectionReferencePrefix(DefinitionBase snapshot)
    {
        foreach (var reference in snapshot.ConnectionReferences)
        {
            var value = reference.ConnectionReferenceLogicalName.Value;
            var firstDot = value.IndexOf('.');
            if (firstDot > 0)
            {
                return value.Substring(0, firstDot);
            }
        }

        if (snapshot is BotDefinition bot && bot.Entity != null)
        {
            var schemaName = bot.Entity.SchemaName.Value;
            if (!string.IsNullOrWhiteSpace(schemaName))
            {
                return schemaName;
            }
        }

        return "new_agent";
    }

    private ImmutableArray<ConnectionReference> ReadDeclaredConnectionReferencesFromDisk(IFileAccessor fileAccessor, DefinitionBase definition) => ReadDeclaredConnectionReferencesFromDisk(fileAccessor, ReadLayeredConnectionReferenceFiles(fileAccessor, definition, _syncProgress.Report, CancellationToken.None), ReadFlatConnectionReferences);

    private static List<CliAgentConnectionsReader.ConnectionReferenceFile> ReadLayeredConnectionReferenceFiles(IFileAccessor fileAccessor, DefinitionBase definition, Action<string>? reportWarning, CancellationToken cancellationToken) => UsesLayeredConnectionReferences(fileAccessor, definition) ? CliAgentConnectionsReader.ReadFiles(fileAccessor, reportWarning, cancellationToken).ToList() : [];

    private static ImmutableArray<ConnectionReference> ReadDeclaredConnectionReferencesFromDisk(IFileAccessor fileAccessor, IReadOnlyCollection<CliAgentConnectionsReader.ConnectionReferenceFile> layeredConnectionReferenceFiles, Func<IFileAccessor, ImmutableArray<ConnectionReference>> readFlatConnectionReferences)
    {
        if (layeredConnectionReferenceFiles.Count > 0)
        {
            return CliAgentConnectionsReader.OverlayFiles(layeredConnectionReferenceFiles, Array.Empty<ConnectionReference>()).ToImmutableArray();
        }

        return fileAccessor.Exists(ConnectionReferencesPath) ? readFlatConnectionReferences(fileAccessor) : ImmutableArray<ConnectionReference>.Empty;
    }

    private static ImmutableArray<ConnectionReference> ReadFlatConnectionReferences(IFileAccessor fileAccessor)
    {
        string yaml;
        try
        {
            using var stream = fileAccessor.OpenRead(ConnectionReferencesPath);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            yaml = reader.ReadToEnd();
        }
        catch (IOException)
        {
            return ImmutableArray<ConnectionReference>.Empty;
        }

        try
        {
            using var ctx = YamlSerializationContext.UseStandardSerializationContextIfNotDefined(throwOnInvalidYaml: false);
            var parsed = CodeSerializer.Deserialize<ConnectionReferencesSourceFile>(yaml, sourceUri: null);
            if (parsed == null || parsed.ConnectionReferences.IsDefaultOrEmpty)
            {
                return ImmutableArray<ConnectionReference>.Empty;
            }

            return parsed.ConnectionReferences;
        }
        catch (Exception)
        {
            return ImmutableArray<ConnectionReference>.Empty;
        }
    }

    public virtual async Task<ConnectionReferenceRemovalResult> RemoveConnectionReferenceAsync(DirectoryPath workspaceFolder, DefinitionBase definition, string logicalName, bool confirmed, CancellationToken cancellationToken)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var scan = ScanConnectionReferenceUsages(workspaceFolder, Array.Empty<ConnectionNeeded>());
        var usages = scan.GetUsages(logicalName);

        if (usages.Length > 0 && !confirmed)
        {
            return new ConnectionReferenceRemovalResult { Removed = false, Usages = usages };
        }

        var declaredRefs = ReadDeclaredConnectionReferencesFromDisk(fileAccessor, definition);
        var remaining = declaredRefs.Where(c => !string.Equals(c.ConnectionReferenceLogicalName.Value, logicalName, StringComparison.OrdinalIgnoreCase)).ToImmutableArray();

        if (remaining.Length == declaredRefs.Length)
        {
            return new ConnectionReferenceRemovalResult { Removed = false, Usages = usages };
        }

        var updated = definition.WithConnectionReferences(remaining);
        var isCliAgent = UsesLayeredConnectionReferences(fileAccessor, definition);
        await WriteConnectionReferencesAsync(fileAccessor, updated, isCliAgent, cancellationToken).ConfigureAwait(false);

        return new ConnectionReferenceRemovalResult { Removed = true };
    }

    public virtual async Task<IReadOnlyList<AgentConnectionView>> ApplyConnectionBindingsAsync(
        DirectoryPath workspaceFolder,
        DefinitionBase definition,
        ISyncDataverseClient dataverseClient,
        IConnectionCatalogClient catalogClient,
        PowerAppsContext catalogContext,
        IReadOnlyList<ConnectionBindingRequest> bindings,
        CancellationToken cancellationToken)
    {
        await DeclareConnectionReferencesAsync(workspaceFolder, definition, bindings.Select(b => b.ConnectionReferenceLogicalName).ToList(), dataverseClient, cancellationToken).ConfigureAwait(false);

        var prefixCache = new ConcurrentDictionary<string, CustomConnectorMetadata[]>(StringComparer.OrdinalIgnoreCase);

#if NETSTANDARD2_0
        foreach (var binding in bindings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await BindConnectionAsync(binding, dataverseClient, prefixCache, cancellationToken).ConfigureAwait(false);
        }
#else
        await Parallel.ForEachAsync(bindings, new ParallelOptions
        {
            MaxDegreeOfParallelism = MaxParallelSyncOperations,
            CancellationToken = cancellationToken
        },
        async (binding, ct) =>
        {
            await BindConnectionAsync(binding, dataverseClient, prefixCache, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
#endif

        var (views, scan) = await GetAgentConnectionViewsCoreAsync(workspaceFolder, definition, dataverseClient, catalogClient, catalogContext, cancellationToken).ConfigureAwait(false);

        var writeAccessor = this.OpenWorkspace(workspaceFolder);
        var workflows = BuildWorkflowStatusViews(scan, views);
        WriteConnectionsCacheAndBump(workspaceFolder, writeAccessor, views, workflows);

        return views;
    }

    private static async Task BindConnectionAsync(ConnectionBindingRequest binding, ISyncDataverseClient dataverseClient, IDictionary<string, CustomConnectorMetadata[]> prefixCache, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(binding.ConnectionReferenceLogicalName) || string.IsNullOrWhiteSpace(binding.ConnectionId))
        {
            return;
        }

        await EnsureConnectionReferenceExistsBeforeBindAsync(binding.ConnectionReferenceLogicalName, dataverseClient, prefixCache, cancellationToken).ConfigureAwait(false);

        await dataverseClient.BindConnectionReferenceAsync(binding.ConnectionReferenceLogicalName, binding.ConnectionId, cancellationToken, binding.ConnectionDisplayName).ConfigureAwait(false);
    }

    private static async Task EnsureConnectionReferenceExistsBeforeBindAsync(string logicalName, ISyncDataverseClient dataverseClient, IDictionary<string, CustomConnectorMetadata[]> prefixCache, CancellationToken cancellationToken)
    {
        var internalId = ParseConnectorInternalId(logicalName);
        if (string.IsNullOrWhiteSpace(internalId))
        {
            return;
        }

        var rawConnectorId = $"/providers/Microsoft.PowerApps/apis/{internalId}";
        var resolvedConnectorId = await ResolveTargetConnectorIdAsync(rawConnectorId, dataverseClient, cancellationToken, prefixCache).ConfigureAwait(false);
        await dataverseClient.EnsureConnectionReferenceExistsAsync(logicalName, resolvedConnectorId, cancellationToken).ConfigureAwait(false);
    }

    public virtual void WriteConnectionsCache(DirectoryPath workspaceFolder, IReadOnlyList<AgentConnectionView> views)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var workflows = GetWorkflowStatusViews(workspaceFolder, views);
        WriteConnectionsCacheAndBump(workspaceFolder, fileAccessor, views, workflows);
    }

    public virtual long GetConnectionsCacheGeneration(DirectoryPath workspaceFolder)
    {
        lock (_connectionsCacheGate)
        {
            return GetConnectionsCacheGenerationLocked(workspaceFolder);
        }
    }

    public virtual bool TryWriteConnectionsCache(DirectoryPath workspaceFolder, IReadOnlyList<AgentConnectionView> views, long expectedGeneration)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var workflows = GetWorkflowStatusViews(workspaceFolder, views);
        lock (_connectionsCacheGate)
        {
            if (GetConnectionsCacheGenerationLocked(workspaceFolder) != expectedGeneration)
            {
                return false;
            }

            try
            {
                WriteConnectionsCacheToDisk(fileAccessor, views, workflows);
            }
            catch (IOException)
            {
                return false;
            }

            _connectionsCacheGeneration[workspaceFolder.ToString()] = expectedGeneration + 1;
            return true;
        }
    }

    public virtual ConnectionsCacheFile? ReadConnectionsCache(DirectoryPath workspaceFolder)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        return ReadConnectionsCache(fileAccessor);
    }

    private void WriteConnectionsCacheAndBump(DirectoryPath workspaceFolder, IFileAccessor fileAccessor, IReadOnlyList<AgentConnectionView> views, IReadOnlyList<WorkflowStatusView>? workflows)
    {
        lock (_connectionsCacheGate)
        {
            WriteConnectionsCacheToDisk(fileAccessor, views, workflows);
            _connectionsCacheGeneration[workspaceFolder.ToString()] = GetConnectionsCacheGenerationLocked(workspaceFolder) + 1;
        }
    }

    private long GetConnectionsCacheGenerationLocked(DirectoryPath workspaceFolder) => _connectionsCacheGeneration.TryGetValue(workspaceFolder.ToString(), out var generation) ? generation : 0;

    private static void WriteConnectionsCacheToDisk(IFileAccessor fileAccessor, IReadOnlyList<AgentConnectionView> views, IReadOnlyList<WorkflowStatusView>? workflows)
    {
        var cache = new ConnectionsCacheFile
        {
            RefreshedAt = DateTimeOffset.UtcNow,
            Connections = views.ToImmutableArray(),
            Workflows = workflows?.ToImmutableArray() ?? ImmutableArray<WorkflowStatusView>.Empty,
        };

        var tempPath = new AgentFilePath(ConnectionsCachePath.ToString() + "." + Guid.NewGuid().ToString("N") + ".tmp");
        using (var stream = fileAccessor.OpenWrite(tempPath))
        {
            JsonSerializer.Serialize(stream, cache, ConnectionsCacheJsonOptions);
        }

        try
        {
            ReplaceWithRetry(fileAccessor, tempPath, ConnectionsCachePath);
        }
        catch (IOException)
        {
            try
            {
                fileAccessor.Delete(tempPath);
            }
            catch (IOException)
            {
            }

            throw;
        }
    }

    private static void ReplaceWithRetry(IFileAccessor fileAccessor, AgentFilePath sourcePath, AgentFilePath targetPath)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                fileAccessor.Replace(sourcePath, targetPath);
                return;
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                Thread.Sleep(40 * attempt);
            }
        }
    }

    private static ConnectionsCacheFile? ReadConnectionsCache(IFileAccessor fileAccessor)
    {
        if (!fileAccessor.Exists(ConnectionsCachePath))
        {
            return null;
        }

        try
        {
            using var stream = fileAccessor.OpenRead(ConnectionsCachePath);
            return JsonSerializer.Deserialize<ConnectionsCacheFile>(stream, ConnectionsCacheJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions ConnectionsCacheJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    /// <summary>
    /// Returns connection reference declared by the bot definition, annotated with its current Dataverse binding state.
    /// </summary>
    public virtual async Task<IReadOnlyList<ConnectionNeeded>> GetAgentConnectionReferencesAsync(DefinitionBase definition, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
    {
        var connectionRefs = definition.ConnectionReferences;
        if (connectionRefs.IsDefaultOrEmpty)
        {
            return Array.Empty<ConnectionNeeded>();
        }

        var logicalNames = connectionRefs
            .Select(cr => cr.ConnectionReferenceLogicalName.ToString())
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (logicalNames.Count == 0)
        {
            return Array.Empty<ConnectionNeeded>();
        }

        var cloudRefs = await dataverseClient.GetConnectionReferencesByLogicalNamesAsync(logicalNames, cancellationToken).ConfigureAwait(false);
        var boundIdByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var info in cloudRefs)
        {
            if (string.IsNullOrWhiteSpace(info.ConnectionReferenceLogicalName))
            {
                continue;
            }

            boundIdByName[info.ConnectionReferenceLogicalName] = info.ConnectionId ?? string.Empty;
        }

        var prefixCache = await BuildConnectorPrefixCacheAsync(connectionRefs.Select(connectionReference => connectionReference.ConnectorId.ToString()), dataverseClient, cancellationToken).ConfigureAwait(false);
        var result = new List<ConnectionNeeded>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var connRef in connectionRefs)
        {
            var logicalName = connRef.ConnectionReferenceLogicalName.ToString();
            if (string.IsNullOrWhiteSpace(logicalName) || !seen.Add(logicalName))
            {
                continue;
            }

            boundIdByName.TryGetValue(logicalName, out var boundConnectionId);
            var connectorId = await ResolveTargetConnectorIdAsync(connRef.ConnectorId.ToString(), dataverseClient, cancellationToken, prefixCache).ConfigureAwait(false);
            var connectorName = SyncDataverseClient.ExtractConnectorInternalId(connectorId) ?? string.Empty;

            result.Add(new ConnectionNeeded
            {
                ConnectionReferenceLogicalName = logicalName,
                ConnectorId = connectorId,
                ConnectorName = connectorName,
                BoundConnectionId = boundConnectionId ?? string.Empty,
            });
        }

        return result;
    }

    /// <summary>
    /// Resolves each connection reference's connector id to the target environment.
    /// </summary>
    private static async Task<DefinitionBase> ResolveConnectionReferenceConnectorIdsAsync(DefinitionBase definition, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
    {
        if (definition.ConnectionReferences.IsDefaultOrEmpty)
        {
            return definition;
        }

        var prefixCache = await BuildConnectorPrefixCacheAsync(definition.ConnectionReferences.Select(connectionReference => connectionReference.ConnectorId.ToString()), dataverseClient, cancellationToken).ConfigureAwait(false);

        var resolved = ImmutableArray.CreateBuilder<ConnectionReference>(definition.ConnectionReferences.Length);
        var changed = false;
        foreach (var connRef in definition.ConnectionReferences)
        {
            var originalConnectorId = connRef.ConnectorId.ToString();
            var targetConnectorId = await ResolveTargetConnectorIdAsync(originalConnectorId, dataverseClient, cancellationToken, prefixCache).ConfigureAwait(false);
            if (string.Equals(originalConnectorId, targetConnectorId, StringComparison.Ordinal))
            {
                resolved.Add(connRef);
                continue;
            }

            var builder = connRef.ToBuilder();
            builder.ConnectorId = targetConnectorId;
            resolved.Add(builder.Build());
            changed = true;
        }

        return changed ? definition.WithConnectionReferences(resolved.ToImmutable()) : definition;
    }

    private static async Task<ConcurrentDictionary<string, CustomConnectorMetadata[]>> BuildConnectorPrefixCacheAsync(
        IEnumerable<string> connectorIds,
        ISyncDataverseClient dataverseClient,
        CancellationToken cancellationToken)
    {
        var prefixCache = new ConcurrentDictionary<string, CustomConnectorMetadata[]>(StringComparer.OrdinalIgnoreCase);

        var distinctPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var connectorId in connectorIds)
        {
            var connectorInternalId = SyncDataverseClient.ExtractConnectorInternalId(connectorId);
            if (string.IsNullOrWhiteSpace(connectorInternalId))
            {
                continue;
            }

            var prefix = CustomConnectorInternalId.StablePrefixOf(connectorInternalId);
            if (prefix != null)
            {
                distinctPrefixes.Add(prefix);
            }
        }

        if (distinctPrefixes.Count == 0)
        {
            return prefixCache;
        }

        using var throttler = new SemaphoreSlim(MaxParallelSyncOperations);
        var fetchTasks = distinctPrefixes.Select(async prefix =>
        {
            await throttler.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                prefixCache[prefix] = await dataverseClient.GetConnectorsByInternalIdPrefixAsync(prefix, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                throttler.Release();
            }
        });

        await Task.WhenAll(fetchTasks).ConfigureAwait(false);
        return prefixCache;
    }

    /// <summary>
    /// Rewrites a full connector id so its internal-id segment points at the target environment's connector when the connector is environment-specific.
    /// </summary>
    private static async Task<string> ResolveTargetConnectorIdAsync(string connectorId, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken, IDictionary<string, CustomConnectorMetadata[]>? prefixCache = null)
    {
        var connectorName = SyncDataverseClient.ExtractConnectorInternalId(connectorId) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(connectorName))
        {
            return connectorId;
        }

        var resolvedConnectorName = await ResolveTargetConnectorNameAsync(connectorName, dataverseClient, cancellationToken, prefixCache).ConfigureAwait(false);
        if (resolvedConnectorName is null || string.IsNullOrWhiteSpace(resolvedConnectorName) || string.Equals(resolvedConnectorName, connectorName, StringComparison.OrdinalIgnoreCase))
        {
            return connectorId;
        }

        var slash = connectorId.LastIndexOf('/');
        return slash >= 0 ? connectorId.Substring(0, slash + 1) + resolvedConnectorName : resolvedConnectorName;
    }

    /// <summary>
    /// Resolves the environment-specific connector internal id for a connector whose trailing hash differs between environments.
    /// </summary>
    private static async Task<string?> ResolveTargetConnectorNameAsync(string connectorInternalId, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken, IDictionary<string, CustomConnectorMetadata[]>? prefixCache = null)
    {
        var prefix = CustomConnectorInternalId.StablePrefixOf(connectorInternalId);
        if (prefix == null)
        {
            return connectorInternalId;
        }

        CustomConnectorMetadata[] matches;
        if (prefixCache != null && prefixCache.TryGetValue(prefix, out var cached))
        {
            matches = cached;
        }
        else
        {
            matches = await dataverseClient.GetConnectorsByInternalIdPrefixAsync(prefix, cancellationToken).ConfigureAwait(false);
            if (prefixCache != null)
            {
                prefixCache[prefix] = matches;
            }
        }

        if (matches.Length == 0)
        {
            return connectorInternalId;
        }

        var exact = matches.FirstOrDefault(m => string.Equals(m.ConnectorInternalId, connectorInternalId, StringComparison.OrdinalIgnoreCase));
        if (exact != null)
        {
            return exact.ConnectorInternalId;
        }

        var newest = matches
            .Where(m => !string.IsNullOrWhiteSpace(m.ConnectorInternalId))
            .OrderByDescending(m => m.ModifiedOn)
            .FirstOrDefault();

        return newest?.ConnectorInternalId ?? connectorInternalId;
    }

    /// <summary>
    /// Sync workspace to write bot definition, git ignore, change token files in .mcs.
    /// </summary>
    /// <param name="workspaceFolder">Workspace folder.</param>
    /// <param name="operationContext">Context.</param>
    /// <param name="changeToken">Change token.</param>
    /// <param name="updateWorkspaceDirectory">Whether to update workspace directory.</param>
    /// <param name="dataverseClient">The dataverse client to use for communication with the dataverse service.</param>
    /// <param name="syncInfo">Synchronization information for the agent.</param>
    /// <param name="cloudFlowMetadata">The cloud flow metadata containing workflow definitions and connection references.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    /// <returns>Workspace sync result.</returns>
    public Task<WorkspaceSyncInfo> SyncWorkspaceAsync(DirectoryPath workspaceFolder, AuthoringOperationContextBase operationContext, string? changeToken, bool updateWorkspaceDirectory, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, CloudFlowMetadata? cloudFlowMetadata, CancellationToken cancellationToken)
        => SyncWorkspaceAsync(workspaceFolder, operationContext, changeToken, updateWorkspaceDirectory, dataverseClient, syncInfo, cloudFlowMetadata, cancellationToken, default);

    /// <summary>
    /// Sync workspace using AI prompt metadata already upserted to the target environment during retarget.
    /// </summary>
    /// <param name="workspaceFolder">Workspace folder.</param>
    /// <param name="operationContext">Context.</param>
    /// <param name="changeToken">Change token.</param>
    /// <param name="updateWorkspaceDirectory">Whether to update workspace directory.</param>
    /// <param name="dataverseClient">The dataverse client to use for communication with the dataverse service.</param>
    /// <param name="syncInfo">Synchronization information for the agent.</param>
    /// <param name="cloudFlowMetadata">The cloud flow metadata containing workflow definitions and connection references.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    /// <param name="aiPromptMetadata">AI prompt metadata already upserted to the target environment.</param>
    /// <param name="syncCustomConnectors">When false, skips custom connector folder reconciliation so a pre-push retarget sync does not delete local connector content before it is pushed.</param>
    /// <param name="syncWorkflowsAndPrompts">When false, skips workflow and AI prompt reconciliation so a pre-push retarget sync does not delete local workflow or prompt content before it is pushed.</param>
    /// <param name="preserveLocalConnectorAndPromptChanges">When true, keeps custom connector and AI prompt folders edited since their last sync, and their sync baselines, instead of replacing them with the cloud copies.</param>
    /// <returns>Workspace sync result.</returns>
    public async Task<WorkspaceSyncInfo> SyncWorkspaceAsync(DirectoryPath workspaceFolder, AuthoringOperationContextBase operationContext, string? changeToken, bool updateWorkspaceDirectory, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, CloudFlowMetadata? cloudFlowMetadata, CancellationToken cancellationToken, ImmutableArray<AIPromptMetadata> aiPromptMetadata, bool syncCustomConnectors = true, bool syncWorkflowsAndPrompts = true, bool preserveLocalConnectorAndPromptChanges = false)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var workflows = cloudFlowMetadata ?? (syncWorkflowsAndPrompts ? await GetWorkflowsAsync(workspaceFolder, dataverseClient, syncInfo, fileAccessor, cancellationToken).ConfigureAwait(false) : new CloudFlowMetadata());
        var changeset = await _islandControlPlaneService.GetComponentsAsync(operationContext, changeToken, cancellationToken).ConfigureAwait(false);

        DefinitionBase emptyDefinition = operationContext switch
        {
            BotComponentCollectionAuthoringOperationContext => new BotComponentCollectionDefinition(flows: workflows.Workflows, connectionReferences: workflows.ConnectionReferences),
            _ => new BotDefinition(flows: workflows.Workflows, connectionReferences: workflows.ConnectionReferences),
        };

        var definition = emptyDefinition.ApplyChanges(changeset);
        var discoveredAiModelIds = ExtractAiModelIds(definition);
        var aiPrompts = !aiPromptMetadata.IsDefaultOrEmpty ? aiPromptMetadata : (syncWorkflowsAndPrompts ? await GetAIPromptsCoreAsync(workspaceFolder, dataverseClient, syncInfo, fileAccessor, discoveredAiModelIds.Count > 0 ? discoveredAiModelIds : null, cancellationToken, preserveLocalConnectorAndPromptChanges).ConfigureAwait(false) : ImmutableArray<AIPromptMetadata>.Empty);
        if (!aiPrompts.IsDefaultOrEmpty)
        {
            definition = definition.WithAIModelDefinitions(BuildAIModelDefinitions(aiPrompts));
        }

        definition = EnsureEntityCdsBotId(definition, syncInfo.AgentId);
        definition = await ResolveConnectionReferenceConnectorIdsAsync(definition, dataverseClient, cancellationToken).ConfigureAwait(false);
        await RemoveSourceCopiesOfTargetEnvironmentVariablesAsync(fileAccessor, definition, dataverseClient, cancellationToken).ConfigureAwait(false);

        await fileAccessor.WriteAsync(GitIgnorePath, "*", cancellationToken).ConfigureAwait(false);
        WriteCloudCache(fileAccessor, definition);

        await WriteChangeTokenAsync(fileAccessor, changeset, cancellationToken).ConfigureAwait(false);

        if (updateWorkspaceDirectory)
        {
            await UpdateWorkspaceDirectoryAsync(fileAccessor, workspaceFolder, changeset, definition, deletedComponents: [], dataverseClient, cancellationToken: cancellationToken).ConfigureAwait(false);
            RecordReadOnlyComponents(fileAccessor, definition);
        }
        else
        {
            ReadOnlyComponentRecord.Merge(fileAccessor, definition);
        }

        WriteReferenceBaseline(fileAccessor, workspaceFolder, definition);

        if (syncCustomConnectors)
        {
            await WriteCustomConnectorsAsync(fileAccessor, workspaceFolder, definition, dataverseClient, cancellationToken, preserveLocalConnectorAndPromptChanges).ConfigureAwait(false);
        }

        return new WorkspaceSyncInfo
        {
            Definition = definition,
            Changeset = changeset
        };
    }

    private async Task<DefinitionBase> WriteChangeSetAsync(DirectoryPath workspaceFolder, PvaComponentChangeSet changeset, CloudFlowMetadata? cloudFlowMetadata, ImmutableArray<AIPromptMetadata> aiPrompts, Guid? agentId, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var cachedSnapshot = ReadCloudCacheSnapshot(fileAccessor);
        var (definition, deletedComponents) = BuildUpdatedCloudCache(fileAccessor, changeset, cloudFlowMetadata, aiPrompts, agentId, preserveExistingAIModelDefinitions: true, cachedSnapshot: cachedSnapshot);
        await UpdateWorkspaceDirectoryAsync(fileAccessor, workspaceFolder, changeset, definition, deletedComponents, dataverseClient, cancellationToken, previousCloudSnapshot: cachedSnapshot).ConfigureAwait(false);
        WriteCloudCache(fileAccessor, definition);
        ReadOnlyComponentRecord.Merge(fileAccessor, definition);
        await WriteChangeTokenAsync(fileAccessor, changeset, cancellationToken).ConfigureAwait(false);
        return definition;
    }

    private Task WriteReferencesAsync(
        IFileAccessor fileAccessor,
        DirectoryPath workspaceFolder,
        DefinitionBase definition,
        IEnumerable<BotComponentCollectionChange> changes,
        string thisSchema)
    {
        var changeList = changes as IReadOnlyList<BotComponentCollectionChange> ?? changes.ToList();

        var referencedSchemaNames = changeList
            .OfType<BotComponentCollectionUpsert>()
            .Select(upsert => upsert.ComponentCollection)
            .Where(componentCollection => componentCollection != null && !string.IsNullOrWhiteSpace(componentCollection.SchemaName.Value) && componentCollection.SchemaName.Value != thisSchema)
            .OfType<BotComponentCollection>()
            .Select(componentCollection => componentCollection.SchemaName)
            .ToList();

        if (!fileAccessor.Exists(ReferencesCollectionPath))
        {
            WriteReferenceItems(fileAccessor, referencedSchemaNames.Select(schemaName => new ReferenceItemSourceFile(schemaName, string.Empty)));
            return Task.CompletedTask;
        }

        var existingReferences = ReadReferencesOrNull(fileAccessor);
        if (existingReferences == null)
        {
            return Task.CompletedTask;
        }

        var removedSchemaNames = GetRemovedComponentCollectionSchemaNames(definition, changeList);

        var locallyRepresentedSchemaNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var localCollection in GetComponentCollectionsOrEmpty(definition as BotDefinition))
        {
            if (!string.IsNullOrWhiteSpace(localCollection.SchemaName.Value))
            {
                locallyRepresentedSchemaNames.Add(localCollection.SchemaName.Value);
            }
        }
        foreach (var existingItem in existingReferences.ComponentCollections)
        {
            if (existingItem.SchemaName.HasValue && !string.IsNullOrWhiteSpace(existingItem.SchemaName.Value))
            {
                locallyRepresentedSchemaNames.Add(existingItem.SchemaName.Value);
            }
        }

        var missingSchemaNames = referencedSchemaNames
            .Where(schemaName => !locallyRepresentedSchemaNames.Contains(schemaName.Value))
            .GroupBy(schemaName => schemaName.Value, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        var retainedItems = existingReferences.ComponentCollections
            .Where(existingItem => !IsReferencedCollectionRemoved(existingItem, removedSchemaNames, workspaceFolder))
            .Select(existingItem => new ReferenceItemSourceFile(existingItem.SchemaName, existingItem.Directory))
            .ToList();

        var removedAny = retainedItems.Count != existingReferences.ComponentCollections.Count();

        if (missingSchemaNames.Count == 0 && !removedAny)
        {
            return Task.CompletedTask;
        }

        retainedItems.AddRange(missingSchemaNames.Select(schemaName => new ReferenceItemSourceFile(schemaName, string.Empty)));

        if (retainedItems.Count == 0)
        {
            fileAccessor.Delete(ReferencesCollectionPath);
            return Task.CompletedTask;
        }

        WriteReferenceItems(fileAccessor, retainedItems);
        return Task.CompletedTask;
    }

    private static HashSet<string> GetRemovedComponentCollectionSchemaNames(DefinitionBase definition, IReadOnlyList<BotComponentCollectionChange> changes)
    {
        var removedSchemaNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removedIds = new HashSet<Guid>(changes.OfType<BotComponentCollectionDelete>().Select(delete => delete.BotComponentCollectionId.Value));
        if (removedIds.Count == 0)
        {
            return removedSchemaNames;
        }

        foreach (var collection in GetComponentCollectionsOrEmpty(definition as BotDefinition))
        {
            if (removedIds.Contains(collection.Id.Value) && !string.IsNullOrWhiteSpace(collection.SchemaName.Value))
            {
                removedSchemaNames.Add(collection.SchemaName.Value);
            }
        }

        return removedSchemaNames;
    }

    private bool IsReferencedCollectionRemoved(ReferenceItemSourceFile existingItem, HashSet<string> removedSchemaNames, DirectoryPath workspaceFolder)
    {
        if (removedSchemaNames.Count == 0)
        {
            return false;
        }

        if (existingItem.SchemaName.HasValue && !string.IsNullOrWhiteSpace(existingItem.SchemaName.Value))
        {
            return removedSchemaNames.Contains(existingItem.SchemaName.Value);
        }

        var resolvedSchemaName = TryReadReferencedCollectionSchemaName(workspaceFolder, existingItem.Directory);
        return resolvedSchemaName != null && removedSchemaNames.Contains(resolvedSchemaName);
    }

    private string? TryReadReferencedCollectionSchemaName(DirectoryPath workspaceFolder, string? directory)
    {
        if (directory is null || string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        try
        {
            var siblingAccessor = this.OpenWorkspace(workspaceFolder.ResolveRelativeRef(new RelativeDirectoryPath(directory)));
            if (!siblingAccessor.Exists(ComponentCollectionPath))
            {
                return null;
            }

            using var file = siblingAccessor.OpenRead(ComponentCollectionPath);
            using var reader = new StreamReader(file);
            var collection = CodeSerializer.Deserialize<BotComponentCollection>(reader.ReadToEnd());
            var schemaName = collection?.SchemaName.Value;
            return string.IsNullOrWhiteSpace(schemaName) ? null : schemaName;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _syncProgress.Report("Could not resolve a referenced component collection.");
            return null;
        }
    }

    private void WriteReferenceBaseline(
        IFileAccessor fileAccessor,
        DirectoryPath workspaceFolder,
        DefinitionBase? syncedDefinition)
    {
        var syncedCollections = GetComponentCollectionsOrEmpty(syncedDefinition as BotDefinition);
        if (syncedCollections.IsEmpty)
        {
            fileAccessor.Delete(ReferencesBaselinePath);
            return;
        }

        var currentReferences = ReadReferencesOrNull(fileAccessor);
        var existingBaseline = ReadReferencesOrNull(fileAccessor, ReferencesBaselinePath);
        var baselineItems = syncedCollections
            .Select(collection =>
            {
                var schemaName = collection.SchemaName.Value;
                var currentItem = currentReferences?.ComponentCollections.FirstOrDefault(item =>
                {
                    var currentSchemaName = item.SchemaName.HasValue && !string.IsNullOrWhiteSpace(item.SchemaName.Value)
                        ? item.SchemaName.Value
                        : TryReadReferencedCollectionSchemaName(workspaceFolder, item.Directory);
                    return string.Equals(currentSchemaName, schemaName, StringComparison.OrdinalIgnoreCase);
                });
                var baselineItem = existingBaseline?.ComponentCollections.FirstOrDefault(item =>
                    item.SchemaName.HasValue
                    && string.Equals(item.SchemaName.Value, schemaName, StringComparison.OrdinalIgnoreCase));
                return new ReferenceItemSourceFile(
                    new BotComponentCollectionSchemaName(schemaName),
                    currentItem?.Directory ?? baselineItem?.Directory ?? string.Empty);
            })
            .ToList();

        WriteReferenceItems(fileAccessor, baselineItems, ReferencesBaselinePath);
    }

    private static ReferencesSourceFile? ReadReferencesOrNull(
        IFileAccessor fileAccessor,
        AgentFilePath? path = null)
    {
        var referencesPath = path ?? ReferencesCollectionPath;
        if (!fileAccessor.Exists(referencesPath))
        {
            return null;
        }

        try
        {
            using var file = fileAccessor.OpenRead(referencesPath);
            using var reader = new StreamReader(file);
            return CodeSerializer.Deserialize<ReferencesSourceFile>(reader.ReadToEnd());
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void WriteReferenceItems(
        IFileAccessor fileAccessor,
        IEnumerable<ReferenceItemSourceFile> items,
        AgentFilePath? path = null)
    {
        var itemList = items.ToList();
        if (itemList.Count == 0)
        {
            return;
        }

        var references = new ReferencesSourceFile(itemList);
        using var file = fileAccessor.OpenWrite(path ?? ReferencesCollectionPath);
        using var writer = new StreamWriter(file, Encoding.UTF8);
        CodeSerializer.SerializeWithoutKind(writer, references);
    }

    // Write the files in the change set to the user's yaml files.
    // PvaComponentChangeSet only has deleted Ids,
    // so we must pass those components separately. 
    private async Task<DefinitionBase> UpdateWorkspaceDirectoryAsync(IFileAccessor fileAccessor, DirectoryPath workspaceFolder, PvaComponentChangeSet changeset, DefinitionBase definition, IReadOnlyList<BotComponentBase> deletedComponents, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken, DefinitionBase? pathGroundingDefinition = null, bool overrideConnectionReferences = false, DefinitionBase? previousCloudSnapshot = null, ReadOnlyComponentRecord? restorableReadOnlyComponents = null)
    {
        var thisSchema = string.Empty;

        // CliAgentSyncSupport / Nodes D2 + D3 + D4: compute kind ONCE per
        // UpdateWorkspaceDirectoryAsync call and plumb it to every per-
        // component decision (entity write, tool write, skill write,
        // knowledge write, deletes). The shared AgentClassifier is the
        // single classification chokepoint (PRD R1, cli-merge Node F).
        var effectiveEntity = (definition is BotDefinition botForKind)
            ? (changeset.Bot ?? botForKind.Entity)
            : null;
        var isCliAgent = effectiveEntity != null && IsCliAgentEntity(effectiveEntity);

        if (definition is BotComponentCollectionDefinition collection)
        {
            var cc = changeset.ComponentCollectionChanges.OfType<BotComponentCollectionUpsert>().Select(cc => cc.ComponentCollection).FirstOrDefault(static d => d != null);
            WriteComponentCollection(fileAccessor, cc, cancellationToken);

            thisSchema = collection.GetRootSchemaName();
        }
        else if (definition is BotDefinition bot)
        {
            // Prefer changeset.Bot (fresh from cloud) if available, otherwise use bot.Entity from definition.
            await WriteBotEntityAsync(fileAccessor, changeset.Bot ?? bot.Entity, cancellationToken).ConfigureAwait(false);
            thisSchema = bot.GetRootSchemaName();
        }

        // $$$ In the case of Clone, the definition already had ApplyChanges called,
        // and now we're double applying and creating duplicate components.
        // This is benign because the only thing we use these for is looking up ids. 

        var updatedDefinition = definition.ApplyChanges(changeset);
        if (overrideConnectionReferences)
        {
            updatedDefinition = OverrideConnectionReferencesWithUsed(updatedDefinition);
        }

        var groundingDefinition = pathGroundingDefinition != null
            ? pathGroundingDefinition.ApplyChanges(changeset)
            : updatedDefinition;
        var deleteGroundingDefinition = deletedComponents.Count == 0 ? groundingDefinition : groundingDefinition.WithComponents(groundingDefinition.Components.Concat(deletedComponents));
        var componentFolderOverrides = BuildComponentFolderOverrides(fileAccessor, deleteGroundingDefinition);
        var writer = new ComponentWriter
        {
            FileAccessor = fileAccessor,
            Definition = updatedDefinition,
            PathGroundingDefinition = pathGroundingDefinition != null ? groundingDefinition : null,
            PathResolver = _pathResolver,
            SyncProgress = _syncProgress,
            ComponentFolderOverrides = componentFolderOverrides,
        };

        // Write connectionreferences.mcs.yml with updated connection references from cloud.
        // CliAgentSyncSupport / Node D5: pass isCliAgent so the writer can
        // branch to the per-reference layered shape (infrastructure/connections/)
        // for CLI agents while preserving the classic flat file for everyone
        // else. ConnectionReference is not a BotComponentBase, so this is the
        // only dispatch site (no per-component delete loop participates).
        await WriteConnectionReferencesAsync(fileAccessor, updatedDefinition, isCliAgent, cancellationToken).ConfigureAwait(false);

        // Write References.mcs.yml.
        await WriteReferencesAsync(fileAccessor, workspaceFolder, definition, changeset.ComponentCollectionChanges, thisSchema).ConfigureAwait(false);

        Func<BotComponentBase, AgentFilePath> resolveComponentPath = component => GetStickyComponentPath(component, groundingDefinition, componentFolderOverrides);
        TranslationsFolderMigration.Migrate(fileAccessor, groundingDefinition.Components.Where(component => !CacheOnlyComponents.IsCacheOnly(component)), GetSchemaName(groundingDefinition), resolveComponentPath, _syncProgress.Report);

        foreach (var change in changeset.BotComponentChanges)
        {
            if (change is BotComponentUpsert { Component: { } component } && !IsWrittenToWorkspace(component, definition))
            {
                continue;
            }

            change.Accept(writer);
        }

        SkillLayoutMigration.Migrate(fileAccessor, groundingDefinition, resolveComponentPath, writer.Write);

        foreach (var restored in groundingDefinition.Components.Where(component => restorableReadOnlyComponents?.Protects(component) == true && IsWrittenToWorkspace(component, definition) && !fileAccessor.Exists(resolveComponentPath(component))))
        {
            writer.Write(restored);
        }

        if (deletedComponents.Count != 0)
        {
            var deletedSchemaNames = new HashSet<string>(deletedComponents.Select(deleted => deleted.SchemaNameString ?? string.Empty), StringComparer.Ordinal);
            var replacementKnowledgeFileIds = new HashSet<BotComponentId>(GetUpsertedComponents(changeset.BotComponentChanges).OfType<FileAttachmentComponent>().Select(component => component.Id).Where(id => id.HasValue));
            updatedDefinition = updatedDefinition.WithComponents(updatedDefinition.Components.Where(component => replacementKnowledgeFileIds.Contains(component.Id) || !deletedSchemaNames.Contains(component.SchemaNameString ?? string.Empty)));
        }

        // Deleted components are resolved against a grounding that still contains the deleted
        // components themselves. A child component (e.g. a sub-agent's knowledge file) is
        // projected under its parent sub-agent's folder, which requires that parent to be
        // resolvable - but the parent agent is itself being deleted and is absent from
        // groundingDefinition. Re-adding the deleted components lets each delete path resolve to
        // its real on-disk location (agents/<child>/...) instead of falling back to the main folder.
        var deletedChildAgentFolders = new List<string>();
        var deletedChildAgentSchemas = new List<string>();
        var deletedSkillFolders = new List<string>();
        HashSet<AgentFilePath>? survivingKnowledgeFilePaths = null;
        foreach (var deleted in deletedComponents.Where(CacheOnlyComponents.HasFileProjection))
        {
            // Shape-aware single source of truth (D20/D30): the delete target is
            // the same .mcs.yml path the writer/reader use, so a server-deleted
            // component is removed from the workspace at its projected location.
            var path = new AgentFilePath(_pathResolver.GetComponentPath(deleted, deleteGroundingDefinition));
            path = ResolveOnDiskComponentPath(fileAccessor, ApplyComponentFolderOverride(path, deleted, deleteGroundingDefinition, componentFolderOverrides), deleted, deleteGroundingDefinition);
            if (deleted is FileAttachmentComponent fileComponent)
            {
                survivingKnowledgeFilePaths ??= updatedDefinition.Components.OfType<FileAttachmentComponent>().SelectMany(component => GetKnowledgeFilePaths(GetStickyComponentPath(component, groundingDefinition, componentFolderOverrides), component)).ToHashSet();
                foreach (var knowledgeFilePath in GetKnowledgeFilePaths(path, fileComponent))
                {
                    if (!survivingKnowledgeFilePaths.Contains(knowledgeFilePath))
                    {
                        fileAccessor.Delete(knowledgeFilePath);
                    }
                }

                continue;
            }

            fileAccessor.Delete(path);

            if (deleted is DialogComponent { RootElement: AgentDialog })
            {
                // A child agent (sub-agent folder) was removed in the cloud: drop its hidden
                // .agent.json link too, and remember the folder to prune once emptied below.
                ChildAgentLinkFile.DeleteLink(fileAccessor, path);
                deletedChildAgentFolders.Add(path.ParentDirectoryName);
                if (deleted.SchemaNameString is { Length: > 0 } deletedSchema)
                {
                    deletedChildAgentSchemas.Add(deletedSchema);
                }
            }
            else if (deleted is DialogComponent { Dialog: InlineAgentSkill } && SkillLink.TryGetSkillName(path, out var deletedSkillName))
            {
                SkillLinkFile.DeleteLink(fileAccessor, path);
                deletedSkillFolders.Add(SkillLayout.GetSkillFolderPath(deletedSkillName));
            }
        }

        // Remove sub-agent folders whose components were all deleted, so a cloud-side child-agent
        // deletion doesn't leave an empty folder (with an orphaned .agent.json) behind on pull.
        foreach (var folder in deletedChildAgentFolders.Distinct(StringComparer.Ordinal))
        {
            if (!fileAccessor.ListFiles(folder).Any())
            {
                fileAccessor.DeleteDirectory(new AgentFilePath(folder.TrimEnd('/')));
            }
        }

        foreach (var folder in deletedSkillFolders.Distinct(StringComparer.Ordinal))
        {
            fileAccessor.DeleteDirectory(new AgentFilePath(folder));
        }

        if (!string.IsNullOrEmpty(thisSchema))
        {
            foreach (var deletedSchema in deletedChildAgentSchemas.Distinct(StringComparer.Ordinal))
            {
                var actualFolder = FindChildAgentFolderBySchema(fileAccessor, deletedSchema, thisSchema);
                if (actualFolder != null)
                {
                    fileAccessor.DeleteDirectory(new AgentFilePath(actualFolder));
                }
            }
        }

        await DeleteFilesOfDeletedReadOnlyComponentsAsync(fileAccessor, updatedDefinition, deletedComponents, isCliAgent, cancellationToken).ConfigureAwait(false);

        // Project environment variables as environmentvariables/*.mcs.yml
        await WriteEnvironmentVariablesAsync(fileAccessor, previousCloudSnapshot, updatedDefinition, groundingDefinition, changeset, thisSchema, dataverseClient, cancellationToken).ConfigureAwait(false);
        WriteReferenceBaseline(fileAccessor, workspaceFolder, groundingDefinition);

        return updatedDefinition;
    }

    private async Task WriteEnvironmentVariablesAsync(IFileAccessor fileAccessor, DefinitionBase? previousCloudSnapshot, DefinitionBase updatedDefinition, DefinitionBase cloudDefinition, PvaComponentChangeSet changeset, string rootSchemaName, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
    {
        var projectedFiles = ListEnvironmentVariableFiles(fileAccessor);
        foreach (var delete in changeset.EnvironmentVariableChanges.OfType<EnvironmentVariableDelete>())
        {
            if (previousCloudSnapshot is not null && GetChangedName(delete, previousCloudSnapshot) is { } schemaName && projectedFiles.TryGetValue(schemaName, out var path))
            {
                fileAccessor.Delete(path);
            }
        }

        foreach (var environmentVariable in GetUpsertedEnvironmentVariables(changeset))
        {
            WriteOwnedEnvironmentVariable(fileAccessor, updatedDefinition, rootSchemaName, environmentVariable);
        }

        WriteMissingOwnedEnvironmentVariables(fileAccessor, cloudDefinition, rootSchemaName);
        await WriteSharedEnvironmentVariablesAsync(fileAccessor, previousCloudSnapshot, updatedDefinition, cloudDefinition, changeset, rootSchemaName, dataverseClient, cancellationToken).ConfigureAwait(false);
    }

    private static void WriteMissingOwnedEnvironmentVariables(IFileAccessor fileAccessor, DefinitionBase cloudDefinition, string rootSchemaName)
    {
        var syncState = ReadEnvironmentVariablesSyncState(fileAccessor);
        var ownedEnvironmentVariables = GetEnvironmentVariablesBySchemaName(cloudDefinition.EnvironmentVariables.Where(environmentVariable => environmentVariable.Id.HasValue && EnvironmentVariableOwnership.IsOwnedBy(environmentVariable.SchemaName.Value, rootSchemaName)));
        var projectedFiles = ListEnvironmentVariableFiles(fileAccessor);
        foreach (var environmentVariable in ownedEnvironmentVariables.Values.Where(environmentVariable => !projectedFiles.ContainsKey(environmentVariable.SchemaName.Value) && !IsPendingDelete(environmentVariable, syncState)))
        {
            WriteEnvironmentVariableFile(fileAccessor, environmentVariable);
        }

        if (ownedEnvironmentVariables.Count != syncState.Count || ownedEnvironmentVariables.Values.Any(environmentVariable => !syncState.TryGetValue(environmentVariable.SchemaName.Value, out var definitionId) || definitionId != FormatDefinitionId(environmentVariable)))
        {
            WriteEnvironmentVariablesSyncState(fileAccessor, ownedEnvironmentVariables.Values);
        }
    }

    private static bool IsPendingDelete(EnvironmentVariableDefinition environmentVariable, IReadOnlyDictionary<string, string> syncState) => environmentVariable.ValueComponent is not null && syncState.ContainsKey(environmentVariable.SchemaName.Value);

    private static Dictionary<string, string> ReadEnvironmentVariablesSyncState(IFileAccessor fileAccessor) => SyncStateMap.Read(fileAccessor, EnvironmentVariablesSyncStatePath);

    internal static void WriteEnvironmentVariablesSyncState(IFileAccessor fileAccessor, IEnumerable<EnvironmentVariableDefinition> environmentVariables) => SyncStateMap.Write(fileAccessor, EnvironmentVariablesSyncStatePath, environmentVariables.ToDictionary(environmentVariable => environmentVariable.SchemaName.Value, FormatDefinitionId, StringComparer.OrdinalIgnoreCase));

    private static string FormatDefinitionId(EnvironmentVariableDefinition environmentVariable) => environmentVariable.Id.Value.ToString("N");

    private static void WriteOwnedEnvironmentVariable(IFileAccessor fileAccessor, DefinitionBase definition, string rootSchemaName, EnvironmentVariableDefinition environmentVariableDefinition)
    {
        if (environmentVariableDefinition.Id.HasValue && EnvironmentVariableOwnership.IsOwnedBy(environmentVariableDefinition.SchemaName.Value, rootSchemaName) && definition.TryGetEnvironmentVariableDefinitionBySchemaName(environmentVariableDefinition.SchemaName, out var environmentVariable) && environmentVariable.Id.HasValue)
        {
            WriteEnvironmentVariableFile(fileAccessor, environmentVariable);
        }
    }

    private async Task WriteSharedEnvironmentVariablesAsync(IFileAccessor fileAccessor, DefinitionBase? previousCloudSnapshot, DefinitionBase updatedDefinition, DefinitionBase cloudDefinition, PvaComponentChangeSet changeset, string rootSchemaName, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
    {
        var sharedEnvironmentVariables = cloudDefinition.EnvironmentVariables.Where(environmentVariable => environmentVariable.Id.HasValue && environmentVariable.SchemaName.Value is { Length: > 0 } schemaName && !EnvironmentVariableOwnership.IsOwnedBy(schemaName, rootSchemaName)).GroupBy(environmentVariable => environmentVariable.SchemaName.Value, StringComparer.OrdinalIgnoreCase).Select(group => group.Last()).ToList();
        if (sharedEnvironmentVariables.Count == 0)
        {
            return;
        }

        var referencedNames = EnvironmentVariableDependencies.GetReferencedSchemaNames(GetAuthoredComponents(updatedDefinition), _expressionSyntaxAnalyzer);
        var projectedFiles = ListEnvironmentVariableFiles(fileAccessor);
        var cloudChangedNames = GetUpsertedEnvironmentVariableNames(changeset);
        var newNames = sharedEnvironmentVariables.Select(environmentVariable => environmentVariable.SchemaName.Value).Where(schemaName => referencedNames.Contains(schemaName) && !projectedFiles.ContainsKey(schemaName)).ToList();
        var managedNames = await GetManagedEnvironmentVariableNamesAsync(dataverseClient, newNames, cancellationToken).ConfigureAwait(false);
        foreach (var environmentVariable in sharedEnvironmentVariables)
        {
            var schemaName = environmentVariable.SchemaName.Value;
            var isProjected = projectedFiles.TryGetValue(schemaName, out var projectedPath);
            if (!referencedNames.Contains(schemaName))
            {
                if (isProjected && previousCloudSnapshot is not null && MatchesCloudCopy(fileAccessor, projectedPath, environmentVariable, previousCloudSnapshot))
                {
                    fileAccessor.Delete(projectedPath);
                }
            }
            else if (isProjected ? cloudChangedNames.Contains(schemaName) : !managedNames.Contains(schemaName))
            {
                WriteEnvironmentVariableFile(fileAccessor, environmentVariable, isProjected ? projectedPath : GetEnvironmentVariablePath(environmentVariable));
            }
        }
    }

    private static IEnumerable<BotComponentBase> GetAuthoredComponents(DefinitionBase definition) => definition.Components.Where(component => !CacheOnlyComponents.IsCacheOnly(component)).GroupBy(component => component.SchemaNameString, StringComparer.Ordinal).Select(group => group.Last());

    private static bool IsWrittenToWorkspace(BotComponentBase component, DefinitionBase definition) => !CacheOnlyComponents.IsCacheOnly(component) && !(definition is BotDefinition && component.ParentBotComponentCollectionId.HasValue);

    private async Task DeleteFilesOfDeletedReadOnlyComponentsAsync(IFileAccessor fileAccessor, DefinitionBase definition, IReadOnlyList<BotComponentBase> deletedComponents, bool isCliAgent, CancellationToken cancellationToken)
    {
        var deletedReadOnlyComponents = deletedComponents.Where(component => !CacheOnlyComponents.HasFileProjection(component)).ToList();
        if (deletedReadOnlyComponents.Count == 0)
        {
            return;
        }

        var claimedPaths = GetClaimedComponentPaths(fileAccessor, definition);
        var deletedReadOnlyDefinition = definition.WithComponents(deletedReadOnlyComponents);
        if (isCliAgent)
        {
            DeleteSkillFoldersOfDeletedComponents(fileAccessor, deletedReadOnlyDefinition, claimedPaths);
        }

        foreach (var file in ListUnclaimedComponentFiles(fileAccessor, claimedPaths, isCliAgent).ToList())
        {
            BotElement? element;
            try
            {
                element = McsYamlValidator.Deserialize(await fileAccessor.ReadStringAsync(file, cancellationToken).ConfigureAwait(false), typeof(BotElement), null);
            }
            catch (Exception failure) when (IsUnreadableFileFailure(failure))
            {
                continue;
            }

            if (element != null && CacheOnlyComponents.HasUnreadableCloudCopy(element, file, deletedReadOnlyDefinition, _pathResolver, GetSchemaName(definition), isCliAgent ? AuthoringShape.CliCopilot : AuthoringShape.Classic))
            {
                fileAccessor.Delete(file);
            }
        }
    }

    private static void DeleteSkillFoldersOfDeletedComponents(IFileAccessor fileAccessor, DefinitionBase deletedReadOnlyDefinition, HashSet<string> claimedPaths)
    {
        foreach (var skillFolder in ListUnclaimedSkillFolders(fileAccessor, claimedPaths, deletedReadOnlyDefinition).Where(skillFolder => deletedReadOnlyDefinition.TryGetComponentBySchemaName(skillFolder.SchemaName, out _)))
        {
            fileAccessor.Delete(SkillLayout.GetLegacyAnchorPath(skillFolder.Folder));
            fileAccessor.DeleteDirectory(new AgentFilePath(SkillLayout.GetSkillFolderPath(skillFolder.Folder)));
        }
    }

    private static IEnumerable<(string Folder, string SchemaName)> ListUnclaimedSkillFolders(IFileAccessor fileAccessor, HashSet<string> claimedPaths, DefinitionBase cloudDefinition)
    {
        var unclaimedSkillFolders = SkillLayout.ListSkillFolders(fileAccessor).Where(folder => !claimedPaths.Contains(SkillLayout.GetAnchorPath(folder).ToString()) && !claimedPaths.Contains(SkillLayout.GetLegacyAnchorPath(folder).ToString())).ToList();
        var linkedSchemaNames = SkillLink.ReadSchemaLinks(fileAccessor, cloudDefinition as BotDefinition, throwOnInvalidLink: false, unclaimedSkillFolders);
        return unclaimedSkillFolders.Select(folder => (folder, linkedSchemaNames.TryGetValue(folder, out var linkedSchemaName) ? linkedSchemaName : SkillLayout.GetFolderSchemaName(folder, GetSchemaName(cloudDefinition)) ?? string.Empty));
    }

    private HashSet<string> GetClaimedComponentPaths(IFileAccessor fileAccessor, DefinitionBase definition) => definition.Components.Where(CacheOnlyComponents.HasFileProjection).Select(component => ResolveOnDiskComponentPath(fileAccessor, new AgentFilePath(_pathResolver.GetComponentPath(component, definition)), component, definition).ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<AgentFilePath> ListUnclaimedComponentFiles(IFileAccessor fileAccessor, HashSet<string> claimedPaths, bool isCliAgent) => (isCliAgent ? CliComponentFolders.SelectMany(folder => fileAccessor.ListFiles(folder, "*" + McsFileExtension).Where(file => IsDirectMcsComponentFile(file, folder))) : fileAccessor.ListFiles(filePattern: "*" + McsFileExtension)).Where(file => !claimedPaths.Contains(file.ToString()));

    private static async Task<HashSet<string>> GetManagedEnvironmentVariableNamesAsync(ISyncDataverseClient dataverseClient, IReadOnlyCollection<string> schemaNames, CancellationToken cancellationToken) => new HashSet<string>(schemaNames.Count > 0 && dataverseClient is IEnvironmentVariableOperations environmentVariableOperations ? (await environmentVariableOperations.GetEnvironmentVariableDefinitionsBySchemaNamesAsync(schemaNames, cancellationToken).ConfigureAwait(false)).Where(definition => definition.IsManaged).Select(definition => definition.SchemaName) : Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);

    private static async Task RemoveSourceCopiesOfTargetEnvironmentVariablesAsync(IFileAccessor fileAccessor, DefinitionBase definition, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
    {
        var sharedFiles = ListEnvironmentVariableFiles(fileAccessor).Where(file => !EnvironmentVariableOwnership.IsOwnedBy(file.Key, definition)).ToList();
        if (sharedFiles.Count == 0 || dataverseClient is not IEnvironmentVariableOperations environmentVariableOperations || ReadRetargetSourceCloudCache(fileAccessor) is not { } sourceCloudSnapshot)
        {
            return;
        }

        var uneditedFiles = sharedFiles.Where(file => IsUneditedCloudCopy(fileAccessor, sourceCloudSnapshot, file)).ToList();
        if (uneditedFiles.Count == 0)
        {
            return;
        }

        var heldNames = new HashSet<string>((await environmentVariableOperations.GetEnvironmentVariableDefinitionsBySchemaNamesAsync(uneditedFiles.Select(file => file.Key), cancellationToken).ConfigureAwait(false)).Select(targetDefinition => targetDefinition.SchemaName), StringComparer.OrdinalIgnoreCase);
        foreach (var file in uneditedFiles.Where(file => heldNames.Contains(file.Key) && IsUneditedCloudCopy(fileAccessor, sourceCloudSnapshot, file)))
        {
            fileAccessor.Delete(file.Value);
        }
    }

    private static HashSet<string> GetEnvironmentVariableNames(IEnumerable<EnvironmentVariableDefinition?>? environmentVariables) => new HashSet<string>(environmentVariables?.Select(environmentVariable => environmentVariable?.SchemaName.Value).OfType<string>() ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<EnvironmentVariableDefinition> GetUpsertedEnvironmentVariables(PvaComponentChangeSet changeSet) => changeSet.EnvironmentVariableChanges.OfType<EnvironmentVariableUpsert>().Select(upsert => upsert.EnvironmentVariable).OfType<EnvironmentVariableDefinition>();

    private static HashSet<string> GetUpsertedEnvironmentVariableNames(PvaComponentChangeSet changeSet) => GetEnvironmentVariableNames(GetUpsertedEnvironmentVariables(changeSet));

    private static IEnumerable<AgentFilePath> ListEnvironmentVariableFilePaths(IFileAccessor fileAccessor) => fileAccessor.ListFiles(EnvironmentVariablesFolder, "*" + EnvironmentVariableFileSuffix);

    private static Dictionary<string, AgentFilePath> ListEnvironmentVariableFiles(IFileAccessor fileAccessor) => IndexEnvironmentVariableFiles(ListEnvironmentVariableFilePaths(fileAccessor));

    private static Dictionary<string, AgentFilePath> IndexEnvironmentVariableFiles(IEnumerable<AgentFilePath> environmentVariableFiles) => environmentVariableFiles.Where(path => path.FileName.EndsWith(EnvironmentVariableFileSuffix, StringComparison.OrdinalIgnoreCase)).GroupBy(path => path.FileName.Substring(0, path.FileName.Length - EnvironmentVariableFileSuffix.Length), StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

    private static void WriteEnvironmentVariableFile(IFileAccessor fileAccessor, EnvironmentVariableDefinition environmentVariable) => WriteEnvironmentVariableFile(fileAccessor, environmentVariable, GetEnvironmentVariablePath(environmentVariable));

    private static void WriteEnvironmentVariableFile(IFileAccessor fileAccessor, EnvironmentVariableDefinition environmentVariable, AgentFilePath path)
    {
        using var writer = new StringWriter();
        CodeSerializer.Serialize(writer, environmentVariable);
        ConnectionReferenceStore.WriteIfChanged(fileAccessor, path, writer.ToString(), Utf8WithoutByteOrderMark);
    }

    private static async Task<EnvironmentVariableDefinition?> ReadEnvironmentVariableFileAsync(IFileAccessor fileAccessor, AgentFilePath path, CancellationToken cancellationToken) => DeserializeEnvironmentVariable(await fileAccessor.ReadStringAsync(path, cancellationToken).ConfigureAwait(false));

    private static EnvironmentVariableDefinition? DeserializeEnvironmentVariable(string yaml) => McsYamlValidator.Deserialize(yaml, typeof(EnvironmentVariableDefinition), null) as EnvironmentVariableDefinition;

    private static EnvironmentVariableDefinition? ReadEnvironmentVariable(Stream stream)
    {
        using var reader = new StreamReader(stream);
        return DeserializeEnvironmentVariable(reader.ReadToEnd());
    }

    private static bool MatchesCloudCopy(IFileAccessor fileAccessor, AgentFilePath path, EnvironmentVariableDefinition cloudEnvironmentVariable, DefinitionBase? previousCloudSnapshot)
    {
        try
        {
            return ReadEnvironmentVariable(fileAccessor.OpenRead(path)) is { } environmentVariable && (HasSameContent(environmentVariable, cloudEnvironmentVariable) || previousCloudSnapshot is not null && previousCloudSnapshot.TryGetEnvironmentVariableDefinitionBySchemaName(cloudEnvironmentVariable.SchemaName, out var previousCloudEnvironmentVariable) && HasSameContent(environmentVariable, previousCloudEnvironmentVariable));
        }
        catch (Exception failure) when (IsUnreadableFileFailure(failure))
        {
            return false;
        }
    }

    private static bool IsUneditedCloudCopy(IFileAccessor fileAccessor, DefinitionBase? cloudSnapshot, KeyValuePair<string, AgentFilePath> file) => cloudSnapshot is not null && cloudSnapshot.TryGetEnvironmentVariableDefinitionBySchemaName(file.Key, out var cloudEnvironmentVariable) && MatchesCloudCopy(fileAccessor, file.Value, cloudEnvironmentVariable, previousCloudSnapshot: null);

    internal static AgentFilePath GetEnvironmentVariablePath(EnvironmentVariableDefinition envVar) => GetEnvironmentVariablePath(envVar.SchemaName.Value);

    private static AgentFilePath GetEnvironmentVariablePath(string schemaName) => new AgentFilePath($"{EnvironmentVariablesFolder}/{schemaName}{EnvironmentVariableFileSuffix}");

    private static AgentFilePath GetEnvironmentVariablePath(IReadOnlyDictionary<string, AgentFilePath> projectedFiles, string schemaName) => projectedFiles.TryGetValue(schemaName, out var path) ? path : GetEnvironmentVariablePath(schemaName);
    
    private void WriteComponentCollection(IFileAccessor fileAccessor, BotComponentCollection? collection, CancellationToken cancellationToken)
    {
        if (collection == null)
        {
            return;
        }

        using var file = fileAccessor.OpenWrite(ComponentCollectionPath);
        using var sw = new StreamWriter(file, new UTF8Encoding(false));
        CodeSerializer.SerializeWithoutKind(sw, collection.WithOnlyYamlFileProperties());
    }

    private async Task WriteBotEntityAsync(IFileAccessor fileAccessor, BotEntity? entity, CancellationToken cancellationToken)
    {
        if (entity == null)
        {
            return;
        }

        // Icon is a base64 string, but write it as a separate file.
        if (entity.IconBase64 != null)
        {
            var icon = Convert.FromBase64String(entity.IconBase64);
            await fileAccessor.WriteAsync(IconPath, icon, cancellationToken).ConfigureAwait(false);
        }
        else if (fileAccessor.Exists(IconPath))
        {
            fileAccessor.Delete(IconPath);
        }

        // CLI and classic agents both persist the BotEntity identity to the
        // language-recognized settings.mcs.yml via the OM serializer. The CLI
        // recognizer + agentSettings live in BotConfiguration, which
        // WithOnlySettingsYamlProperties preserves, so a single OM path serves both
        // shapes (TDD D22). The separate curated agent.yaml writer is retired.
        using (var file = fileAccessor.OpenWrite(SettingsPath))
        using (var sw = new StreamWriter(file, new UTF8Encoding(false)))
        using (var yamlContext = YamlSerializationContext.UseStandardSerializationContextIfNotDefined(throwOnInvalidYaml: false))
        {
            YamlSerializer.SerializeWithoutKind(sw, entity.WithOnlyAuthoredSettingsProperties());
        }

        // CliAgentSyncSupport / Node Q2 (TDD D29): emit the forward-looking workspace
        // layout marker for CLI agents ONLY. Generic-YAML .sync.yaml (never MCS-parsed),
        // layout-only (no identity/shape echo - settings.mcs.yml is the single identity
        // source). Classic agents emit nothing, preserving classic byte-identity. The
        // marker is excluded from the D30 component allowlist scan by construction (it is
        // .sync.yaml at the root, not a .mcs.yml in a component folder), so push never
        // uploads it.
        if (IsCliAgentEntity(entity))
        {
            await fileAccessor.WriteAsync(AgentSyncMarkerPath, BuildAgentSyncMarker(), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Builds the <c>agent.sync.yaml</c> marker body (TDD D29). Self-describing header
    /// comment + the single <c>layoutVersion</c> field; nothing else.
    /// </summary>
    private static string BuildAgentSyncMarker() => AgentClassifier.BuildWorkspaceLayoutMarker();

    /// <summary>
    /// CLI/classic discriminator for the per-component dispatch seam. Routes through
    /// the shared <see cref="AgentClassifier"/> so the sync engine and the product
    /// surfaces use one classification contract (PRD R1). Prefers native CLI
    /// configuration-shape over template prefix (D15).
    /// </summary>
    private static bool IsCliAgentEntity(BotEntity entity)
        => AgentClassifier.DetectAuthoringShape(entity) == AuthoringShape.CliCopilot;

    private static bool UsesLayeredConnectionReferences(IFileAccessor fileAccessor, DefinitionBase definition) =>
        (definition as BotDefinition)?.Entity is { } entity
            ? IsCliAgentEntity(entity)
            : WorkflowWorkspace.IsStandaloneWorkspace(fileAccessor);

    // This should be bot definition from cloud (not local).
    // This is bot definition at point of time when we synced from cloud.
    // We can use this to Detect local changes and upload back to cloud. 
    internal static void WriteCloudCache(IFileAccessor fileAccessor, DefinitionBase definition)
    {
        using var stream = fileAccessor.OpenWrite(BotCachePath);
        using (YamlSerializationContext.UseYamlPassThroughSerializationContext())
        {
            JsonSerializer.Serialize(stream, definition, ElementSerializer.CreateOptions());
        }
    }

    internal static DefinitionBase? ReadCloudCacheSnapshot(IFileAccessor fileAccessor, bool allowMissing = false)
    {
        if (!fileAccessor.Exists(BotCachePath) && fileAccessor.Exists(OldBotCachePath))
        {
            using var yamlStream = fileAccessor.OpenRead(OldBotCachePath);
            using var reader = new StreamReader(yamlStream, Encoding.UTF8);
            return UnreadableCloudCacheException.ThrowIfUnreadable(YamlSerializer.Deserialize<DefinitionBase>(reader));
        }

        if (allowMissing)
        {
            // We can't make any assumptions about file system.
            // File might be deleted, or user could have opened a wrong directory.
            if (!fileAccessor.Exists(BotCachePath))
            {
                return null;
            }
        }

        if (!fileAccessor.Exists(BotCachePath))
        {
            throw new FileNotFoundException($".mcs/botdefinition.json was not found. Please resync.");
        }

        using var stream = fileAccessor.OpenRead(BotCachePath);
        using (YamlSerializationContext.UseYamlPassThroughSerializationContext())
        {
            return UnreadableCloudCacheException.ThrowIfUnreadable(JsonSerializer.Deserialize<DefinitionBase>(stream, ElementSerializer.CreateOptions()));
        }
    }

    // This will ensure our cloud cache reflects the actual cloud. This is simple because:
    // - the cloud cache has BotIds, so it's easy to apply the changeset.
    // - the user can't edit the cloud cache, so there's never any conflict resolution. 
    private (DefinitionBase newCache, ImmutableArray<BotComponentBase> deletedComponents) UpdateCloudCache(IFileAccessor fileAccessor, PvaComponentChangeSet changeset, CloudFlowMetadata? cloudFlowMetadata = null, ImmutableArray<AIPromptMetadata> aiPrompts = default, Guid? agentId = null, bool overrideConnectionReferences = false, bool preserveExistingAIModelDefinitions = false, DefinitionBase? cachedSnapshot = null)
    {
        var result = BuildUpdatedCloudCache(fileAccessor, changeset, cloudFlowMetadata, aiPrompts, agentId, overrideConnectionReferences, preserveExistingAIModelDefinitions, cachedSnapshot);
        WriteCloudCache(fileAccessor, result.newCache);
        return result;
    }

    private (DefinitionBase newCache, ImmutableArray<BotComponentBase> deletedComponents) BuildUpdatedCloudCache(IFileAccessor fileAccessor, PvaComponentChangeSet changeset, CloudFlowMetadata? cloudFlowMetadata = null, ImmutableArray<AIPromptMetadata> aiPrompts = default, Guid? agentId = null, bool overrideConnectionReferences = false, bool preserveExistingAIModelDefinitions = false, DefinitionBase? cachedSnapshot = null)
    {
        var snapshot = cachedSnapshot ?? ReadCloudCacheSnapshot(fileAccessor);
        if (snapshot == null)
        {
            throw new InvalidOperationException($"Unable to read cloud cache from .mcs/botdefinition.json");
        }

        var newSnapshot = DeduplicateComponentCollections(snapshot.ApplyChanges(changeset));

        if (newSnapshot is BotDefinition bd && changeset.Bot != null)
        {
            newSnapshot = bd.WithEntity(changeset.Bot);
        }

        newSnapshot = EnsureEntityCdsBotId(newSnapshot, agentId ?? GetSnapshotCdsBotId(snapshot));

        if (cloudFlowMetadata != null)
        {
            var mergedConnectionReferences = newSnapshot.ConnectionReferences.Concat(cloudFlowMetadata.ConnectionReferences)
                    .Where(cr => !string.IsNullOrEmpty(cr.ConnectionReferenceLogicalName.Value))
                    .GroupBy(cr => cr.ConnectionReferenceLogicalName.Value, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.Last())
                    .ToList();
            newSnapshot = newSnapshot.WithFlows(cloudFlowMetadata.Workflows).WithConnectionReferences(mergedConnectionReferences);
        }

        if (preserveExistingAIModelDefinitions)
        {
            var mergedAIModelDefinitions = MergeAIModelDefinitionsPreservingExisting(snapshot, BuildAIModelDefinitions(aiPrompts));
            if (!mergedAIModelDefinitions.IsDefaultOrEmpty)
            {
                newSnapshot = newSnapshot.WithAIModelDefinitions(mergedAIModelDefinitions);
            }
        }
        else if (!aiPrompts.IsDefaultOrEmpty)
        {
            newSnapshot = newSnapshot.WithAIModelDefinitions(BuildAIModelDefinitions(aiPrompts));
        }

        if (overrideConnectionReferences)
        {
            newSnapshot = OverrideConnectionReferencesWithUsed(newSnapshot);
        }

        return (newSnapshot, GetDeletedComponents(snapshot, changeset));
    }

    private static Guid? GetSnapshotCdsBotId(DefinitionBase snapshot)
    {
        if (snapshot is BotDefinition bd && bd.Entity is BotEntity entity && entity.CdsBotId != default)
        {
            return entity.CdsBotId.Value;
        }

        return null;
    }

    private static DefinitionBase EnsureEntityCdsBotId(DefinitionBase definition, Guid? agentId)
    {
        if (agentId is null || agentId.Value == Guid.Empty)
        {
            return definition;
        }

        if (definition is not BotDefinition bd || bd.Entity is not BotEntity entity || entity.CdsBotId != default)
        {
            return definition;
        }

        var builder = entity.ToBuilder();
        builder.CdsBotId = agentId.Value;
        return bd.WithEntity(builder.Build());
    }

    private async Task WriteChangeTokenAsync(IFileAccessor fileAccessor, PvaComponentChangeSet changeSet, CancellationToken cancellationToken)
    {
        var changeToken = changeSet.ChangeToken;
        if (changeToken == null)
        {
            throw new InvalidOperationException($"Expected change token");
        }

        await fileAccessor.WriteAsync(ChangeTokenPath, changeToken, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> GetChangeTokenOrNullAsync(IFileAccessor fileAccessor, CancellationToken cancellationToken)
    {
        if (!fileAccessor.Exists(ChangeTokenPath))
        {
            return null;
        }

        return await fileAccessor.ReadStringAsync(ChangeTokenPath, cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveSyncInfoAsync(DirectoryPath workspaceFolder, AgentSyncInfo syncInfo)
    {
        var writer = this.OpenWorkspace(workspaceFolder);
        writer.CreateHiddenDirectory(new(HiddenRoot));
        using var stream = writer.OpenWrite(ConnectionDetailsPath);
        await JsonSerializer.SerializeAsync(stream, syncInfo).ConfigureAwait(false);
    }

    public virtual void ClearComponentSyncBaselines(DirectoryPath workspaceFolder)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        fileAccessor.Delete(ConnectorsSyncStatePath);
        fileAccessor.Delete(ConnectorsDownloadStatePath);
        fileAccessor.Delete(KnowledgeSyncStatePath);
        fileAccessor.Delete(AiPromptsSyncStatePath);
        fileAccessor.Delete(EnvironmentVariablesSyncStatePath);
    }

    public virtual RemoteBindingSnapshot ResetRemoteBindingState(DirectoryPath workspaceFolder)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var captured = ImmutableArray.CreateBuilder<RemoteBindingFile>();

        if (fileAccessor.Exists(ConnectionDetailsPath))
        {
            captured.Add(new RemoteBindingFile(ConnectionDetailsPath, ReadAllBytes(fileAccessor, ConnectionDetailsPath)));
        }

        foreach (var path in RemoteBindingFilePaths.Concat(EnumerateComponentFolders(fileAccessor, WorkflowFolder).Select(folder => new AgentFilePath($"{folder}/{WorkflowWorkspace.MetadataFileName}"))).Concat(ListEnvironmentVariableFilePaths(fileAccessor)))
        {
            if (fileAccessor.Exists(path))
            {
                captured.Add(new RemoteBindingFile(path, ReadAllBytes(fileAccessor, path)));
            }
        }

        var snapshot = new RemoteBindingSnapshot(captured.ToImmutable());

        try
        {
            foreach (var path in RemoteBindingFilePaths)
            {
                fileAccessor.Delete(path);
            }
        }
        catch
        {
            foreach (var file in snapshot.Files)
            {
                WriteAllBytes(fileAccessor, file.Path, file.Content);
            }
            throw;
        }

        return snapshot;
    }

    public virtual void RestoreRemoteBindingState(DirectoryPath workspaceFolder, RemoteBindingSnapshot snapshot)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var environmentVariableFiles = ListEnvironmentVariableFilesByUneditedCopy(fileAccessor, snapshot);
        var projectedEnvironmentVariablePaths = environmentVariableFiles.Where(file => file.Value).Select(file => file.Key).Except(snapshot.Files.Select(file => file.Path)).ToArray();
        var restoredFiles = snapshot.Files.Where(file => !environmentVariableFiles.TryGetValue(file.Path, out var isUneditedCopy) || isUneditedCopy).ToArray();

        var affectedPaths = RemoteBindingFilePaths.Append(ConnectionDetailsPath).Concat(restoredFiles.Select(file => file.Path)).Concat(projectedEnvironmentVariablePaths).Distinct().ToArray();
        var preImage = ImmutableArray.CreateBuilder<RemoteBindingFile>();
        foreach (var path in affectedPaths)
        {
            if (fileAccessor.Exists(path))
            {
                preImage.Add(new RemoteBindingFile(path, ReadAllBytes(fileAccessor, path)));
            }
        }

        try
        {
            foreach (var path in RemoteBindingFilePaths.Concat(projectedEnvironmentVariablePaths))
            {
                fileAccessor.Delete(path);
            }
            foreach (var file in restoredFiles)
            {
                WriteAllBytes(fileAccessor, file.Path, file.Content);
            }
        }
        catch
        {
            foreach (var path in affectedPaths)
            {
                fileAccessor.Delete(path);
            }
            foreach (var file in preImage)
            {
                WriteAllBytes(fileAccessor, file.Path, file.Content);
            }
            throw;
        }
    }

    private static Dictionary<AgentFilePath, bool> ListEnvironmentVariableFilesByUneditedCopy(IFileAccessor fileAccessor, RemoteBindingSnapshot snapshot)
    {
        var files = ListEnvironmentVariableFiles(fileAccessor);
        var cloudSnapshot = files.Count == 0 ? null : ReadCloudCacheSnapshotOrNull(fileAccessor);
        var uploadedNames = ReadRetargetUploadedEnvironmentVariables(fileAccessor);
        return files.ToDictionary(file => file.Value, file => uploadedNames.Contains(file.Key) ? MatchesCapturedCopy(fileAccessor, snapshot, file.Value) : IsUneditedCloudCopy(fileAccessor, cloudSnapshot, file));
    }

    private static bool MatchesCapturedCopy(IFileAccessor fileAccessor, RemoteBindingSnapshot snapshot, AgentFilePath path)
    {
        try
        {
            return snapshot.Files.Where(file => file.Path.Equals(path)).Select(file => ReadEnvironmentVariable(new MemoryStream(file.Content))).FirstOrDefault() is { } capturedEnvironmentVariable && MatchesCloudCopy(fileAccessor, path, capturedEnvironmentVariable, previousCloudSnapshot: null);
        }
        catch (Exception failure) when (IsUnreadableFileFailure(failure))
        {
            return false;
        }
    }

    private static DefinitionBase? ReadCloudCacheSnapshotOrNull(IFileAccessor fileAccessor)
    {
        try
        {
            return ReadCloudCacheSnapshot(fileAccessor, allowMissing: true);
        }
        catch (Exception failure) when (failure is JsonException || IsUnreadableFileFailure(failure))
        {
            return null;
        }
    }

    public virtual void PersistRetargetBackup(DirectoryPath workspaceFolder, RemoteBindingSnapshot snapshot)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        fileAccessor.CreateHiddenDirectory(new AgentFilePath(HiddenRoot));
        fileAccessor.Delete(RetargetUploadedEnvironmentVariablesPath);
        var entries = snapshot.Files.Select(file => new RetargetBackupEntry
        {
            Path = file.Path.ToString(),
            Content = Convert.ToBase64String(file.Content),
        }).ToArray();

        using var stream = fileAccessor.OpenWrite(RetargetBackupPath);
        JsonSerializer.Serialize(stream, entries);
    }

    public virtual bool FinalizeRetarget(DirectoryPath workspaceFolder, bool pushSucceeded)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        if (!fileAccessor.Exists(RetargetBackupPath))
        {
            return false;
        }

        if (!pushSucceeded)
        {
            RestoreRemoteBindingState(workspaceFolder, ReadRetargetBackup(fileAccessor));
        }

        fileAccessor.Delete(RetargetBackupPath);
        fileAccessor.Delete(RetargetUploadedEnvironmentVariablesPath);
        return true;
    }

    private static RemoteBindingSnapshot ReadRetargetBackup(IFileAccessor fileAccessor) => new RemoteBindingSnapshot((JsonSerializer.Deserialize<RetargetBackupEntry[]>(ReadAllBytes(fileAccessor, RetargetBackupPath)) ?? Array.Empty<RetargetBackupEntry>()).Select(entry => new RemoteBindingFile(new AgentFilePath(entry.Path), Convert.FromBase64String(entry.Content))).ToImmutableArray());

    private void RecordRetargetUploadedEnvironmentVariables(IFileAccessor fileAccessor, PvaComponentChangeSet changeSet)
    {
        var uploadedNames = GetUpsertedEnvironmentVariableNames(changeSet);
        if (uploadedNames.Count == 0 || !IsRetargetInProgress(fileAccessor))
        {
            return;
        }

        uploadedNames.UnionWith(ReadRetargetUploadedEnvironmentVariables(fileAccessor));
        using var stream = fileAccessor.OpenWrite(RetargetUploadedEnvironmentVariablesPath);
        JsonSerializer.Serialize(stream, uploadedNames);
    }

    private static HashSet<string> ReadRetargetUploadedEnvironmentVariables(IFileAccessor fileAccessor) => new HashSet<string>(fileAccessor.Exists(RetargetUploadedEnvironmentVariablesPath) ? JsonSerializer.Deserialize<string[]>(ReadAllBytes(fileAccessor, RetargetUploadedEnvironmentVariablesPath)) ?? Array.Empty<string>() : Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

    private static DefinitionBase? ReadRetargetSourceCloudCache(IFileAccessor fileAccessor)
    {
        if (!fileAccessor.Exists(RetargetBackupPath))
        {
            return null;
        }

        var sourceCloudCache = new InMemoryFileAccessor();
        foreach (var file in ReadRetargetBackup(fileAccessor).Files.Where(file => file.Path.Equals(BotCachePath) || file.Path.Equals(OldBotCachePath)))
        {
            WriteAllBytes(sourceCloudCache, file.Path, file.Content);
        }

        return ReadCloudCacheSnapshot(sourceCloudCache, allowMissing: true);
    }

    public virtual void ClearRetargetBackup(DirectoryPath workspaceFolder)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        if (fileAccessor.Exists(RetargetBackupPath))
        {
            fileAccessor.Delete(RetargetBackupPath);
        }

        fileAccessor.Delete(RetargetUploadedEnvironmentVariablesPath);
    }

    private sealed class RetargetBackupEntry
    {
        public string Path { get; set; } = string.Empty;

        public string Content { get; set; } = string.Empty;
    }

    private static byte[] ReadAllBytes(IFileAccessor fileAccessor, AgentFilePath path)
    {
        using var stream = fileAccessor.OpenRead(path);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static void WriteAllBytes(IFileAccessor fileAccessor, AgentFilePath path, byte[] content)
    {
        using var stream = fileAccessor.OpenWrite(path);
        stream.Write(content, 0, content.Length);
    }

    /// <summary>
    /// Check if the sync info (mcs\conn.json) is available in the workspace folder.
    /// </summary>
    /// <param name="workspaceFolder">Workspace folder.</param>
    /// <returns>True/False if sync info is available/not available.</returns>
    public bool IsSyncInfoAvailable(DirectoryPath workspaceFolder)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        return fileAccessor.Exists(ConnectionDetailsPath);
    }

    public async Task<AgentSyncInfo> GetSyncInfoAsync(DirectoryPath workspaceFolder)
    {
        var accessor = this.OpenWorkspace(workspaceFolder);
        if (!accessor.Exists(ConnectionDetailsPath))
        {
            throw new FileNotFoundException($"The connection file .mcs/conn.json was not found. Please clone the workspace again or perform a reattach.");
        }

        using var stream = accessor.OpenRead(ConnectionDetailsPath);
        var obj = await JsonSerializer.DeserializeAsync<AgentSyncInfo>(stream).ConfigureAwait(false);
        // This only happens if the file contains the string "null".
        if (obj == null)
        {
            throw new InvalidOperationException($"Unable to process content in the connection file .mcs/conn.json.");
        }

        return obj;
    }

    // Determine local changes by comparing the user files to the cloud cache. 
    public Task<(PvaComponentChangeSet, ImmutableArray<Change>)> GetLocalChangesAsync(
        DirectoryPath workspaceFolder,
        DefinitionBase workspaceDefinition,
        CancellationToken cancellationToken)
        => GetLocalChangesAsync(workspaceFolder, workspaceDefinition, cloudSnapshot: null, includeSyncedAssets: true, cancellationToken);

    public Task<(PvaComponentChangeSet, ImmutableArray<Change>)> GetLocalChangesAsync(DirectoryPath workspaceFolder, DefinitionBase workspaceDefinition, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, CancellationToken cancellationToken)
        => GetLocalChangesAsync(workspaceFolder, workspaceDefinition, cloudSnapshot: null, includeSyncedAssets: true, cancellationToken);

    private async Task<(PvaComponentChangeSet, ImmutableArray<Change>)> GetLocalChangesAsync(DirectoryPath workspaceFolder, DefinitionBase workspaceDefinition, DefinitionBase? cloudSnapshot, bool includeSyncedAssets, CancellationToken cancellationToken)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);

        if (cloudSnapshot is null && WorkspaceClassifier.DetectKind(fileAccessor) == WorkspaceKind.StandaloneWorkflow)
        {
            return await GetStandaloneWorkflowChangesAsync(fileAccessor, cancellationToken).ConfigureAwait(false);
        }

        cloudSnapshot ??= ReadCloudCacheSnapshot(fileAccessor);
        if (cloudSnapshot == null)
        {
            throw new InvalidOperationException($"Unable to read cloud cache from .mcs/botdefinition.json");
        }

        var changeToken = await GetChangeTokenOrNullAsync(fileAccessor, cancellationToken).ConfigureAwait(false);
        var effectiveDefinition = OverlayCliConnectionReferences(workspaceDefinition, fileAccessor, cancellationToken);
        effectiveDefinition = DetectNewLocalSkills(fileAccessor, effectiveDefinition, cloudSnapshot, out _);
        var definitionWithNewKnowledgeFiles = DetectNewKnowledgeFiles(workspaceFolder, effectiveDefinition, out _, cancellationToken);

        var (changeSet, changes) = GetLocalChanges(definitionWithNewKnowledgeFiles, cloudSnapshot, fileAccessor, changeToken, isRemoteChange: false, deferMissingParents: true, out _, await GetReferencedCollectionComponentSchemaNamesAsync(workspaceFolder, cancellationToken).ConfigureAwait(false), surfaceFileChildrenOfNewParents: true);

        var workflowChanges = GetLocalWorkflowChangesAsync(workspaceFolder, cloudSnapshot, cancellationToken);
        var syncedAssetChanges = includeSyncedAssets ? GetLocalSyncedAssetChangesAsync(fileAccessor, cancellationToken) : NoChangesTask;
        await Task.WhenAll(workflowChanges, syncedAssetChanges).ConfigureAwait(false);

        return (changeSet, changes.AddRange(await workflowChanges.ConfigureAwait(false)).AddRange(await syncedAssetChanges.ConfigureAwait(false)));
    }

    public DiscardResult DiscardStandaloneWorkflowChanges(DirectoryPath workspaceFolder, IReadOnlyCollection<Change> changes)
    {
        if (changes is null)
        {
            throw new ArgumentNullException(nameof(changes));
        }

        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var skipped = ImmutableArray.CreateBuilder<DiscardSkippedChange>();
        var restored = 0;
        var deleted = 0;

        foreach (var change in changes)
        {
            if (StandaloneWorkflowIdOf(change) is not { } workflowId)
            {
                skipped.Add(CreateDiscardSkippedChange(change, StandaloneWorkflowDiscardSkipReason));

                continue;
            }

            try
            {
                var cached = StandaloneWorkflowCache.Read(fileAccessor, workflowId);
                var existing = WorkflowWorkspace.FindAll(fileAccessor).FirstOrDefault(file => file.WorkflowId == workflowId);

                foreach (var (cachedText, localPath) in StandaloneWorkflowDiscardTargets(change, workflowId, cached, existing))
                {
                    if (cachedText is not null)
                    {
                        ConnectionReferenceStore.WriteIfChanged(fileAccessor, localPath, cachedText, Utf8WithoutByteOrderMark);
                        restored++;
                    }
                    else if (fileAccessor.Exists(localPath))
                    {
                        fileAccessor.Delete(localPath);
                        deleted++;
                    }
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                skipped.Add(CreateDiscardSkippedChange(change, exception.Message));
            }
        }

        return new DiscardResult { Restored = restored, Deleted = deleted, Skipped = skipped.ToImmutable() };
    }

    private static Guid? StandaloneWorkflowIdOf(Change change)
    {
        if (change.SchemaName is not { } schemaName || !schemaName.StartsWith(StandaloneWorkflowSchemaPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var identifier = schemaName.Substring(StandaloneWorkflowSchemaPrefix.Length);

        if (identifier.EndsWith(StandaloneWorkflowMetadataSuffix, StringComparison.OrdinalIgnoreCase))
        {
            identifier = identifier.Substring(0, identifier.Length - StandaloneWorkflowMetadataSuffix.Length);
        }

        return Guid.TryParse(identifier, out var workflowId) ? workflowId : null;
    }

    private static IEnumerable<(string? CachedText, AgentFilePath LocalPath)> StandaloneWorkflowDiscardTargets(Change change, Guid workflowId, WorkflowMetadata? cached, WorkflowFile? existing)
    {
        if (change.ChangeType == ChangeType.Delete)
        {
            var restoredFolder = WorkflowWorkspace.RelativeFolderFor(cached?.Name ?? change.Name, workflowId);

            yield return (cached?.ClientData, existing?.DefinitionPath ?? new AgentFilePath($"{restoredFolder}/{WorkflowWorkspace.DefinitionFileName}"));
            yield return (CachedMetadataText(cached), existing?.MetadataPath ?? new AgentFilePath($"{restoredFolder}/{WorkflowWorkspace.MetadataFileName}"));

            yield break;
        }

        var isMetadata = change.SchemaName.EndsWith(StandaloneWorkflowMetadataSuffix, StringComparison.OrdinalIgnoreCase);
        var resolvedPath = isMetadata ? existing?.MetadataPath : existing?.DefinitionPath;

        if (resolvedPath is null && string.IsNullOrWhiteSpace(change.Uri))
        {
            yield break;
        }

        yield return (isMetadata ? CachedMetadataText(cached) : cached?.ClientData, resolvedPath ?? new AgentFilePath(change.Uri));
    }

    private static string? CachedMetadataText(WorkflowMetadata? cached) => cached is null ? null : WorkflowMetadataFile.Write(cached);

    public DiscardResult DiscardLocalChanges(DirectoryPath workspaceFolder, IReadOnlyCollection<Change> changes)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var cloudSnapshot = ReadCloudCacheSnapshot(fileAccessor)
            ?? throw new InvalidOperationException("Unable to read cloud cache from .mcs/botdefinition.json");
        var workspaceDefinition = DetectNewKnowledgeFiles(
            workspaceFolder,
            cloudSnapshot,
            out _,
            CancellationToken.None);
        return DiscardLocalChanges(workspaceFolder, workspaceDefinition, changes);
    }

    public DiscardResult DiscardLocalChanges(
        DirectoryPath workspaceFolder,
        DefinitionBase workspaceDefinition,
        IReadOnlyCollection<Change> changes)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var cloudSnapshot = ReadCloudCacheSnapshot(fileAccessor)
            ?? throw new InvalidOperationException("Unable to read cloud cache from .mcs/botdefinition.json");
        var skipped = ImmutableArray.CreateBuilder<DiscardSkippedChange>();
        var restored = 0;
        var deleted = 0;

        var referenceChanges = changes.Where(IsComponentCollectionReferenceChange).ToArray();
        if (referenceChanges.Length > 0)
        {
            try
            {
                var skippedReferenceChanges = RestoreComponentCollectionReferences(fileAccessor, workspaceFolder, referenceChanges);
                var skippedReferenceChangeSet = skippedReferenceChanges.ToHashSet();
                foreach (var change in skippedReferenceChanges)
                {
                    skipped.Add(CreateDiscardSkippedChange(change, RestoreWithGetReason("component collection reference")));
                }

                restored += referenceChanges.Count(change =>
                    change.ChangeType != ChangeType.Create && !skippedReferenceChangeSet.Contains(change));
                deleted += referenceChanges.Count(change =>
                    change.ChangeType == ChangeType.Create && !skippedReferenceChangeSet.Contains(change));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                foreach (var change in referenceChanges)
                {
                    skipped.Add(CreateDiscardSkippedChange(change, exception.Message));
                }
            }
        }

        foreach (var change in changes.Where(change => !IsComponentCollectionReferenceChange(change)))
        {
            try
            {
                if (change.ChangeKind == BotElementKind.FileAttachmentComponent.ToString())
                {
                    if (change.ChangeType == ChangeType.Create)
                    {
                        DeleteCreatedKnowledgeAttachment(fileAccessor, workspaceDefinition, change);
                        deleted++;
                    }
                    else
                    {
                        skipped.Add(CreateDiscardSkippedChange(change, RestoreWithGetReason("knowledge file content")));
                    }

                    continue;
                }

                if (SyncedAssetKind.Find(change.ChangeKind) is { } assetKind)
                {
                    if (change.ChangeType == ChangeType.Create)
                    {
                        if (assetKind.HasCloudCopy(fileAccessor, change.SchemaName))
                        {
                            fileAccessor.Delete(new AgentFilePath(change.Uri));
                        }
                        else
                        {
                            DeleteLocalComponentFolders(fileAccessor, new[] { new AgentFilePath(change.Uri).ParentDirectoryName.TrimEnd('/') });
                        }

                        deleted++;
                    }
                    else
                    {
                        skipped.Add(CreateDiscardSkippedChange(change, RestoreWithGetReason($"{assetKind.DisplayName} content")));
                    }

                    continue;
                }

                if (change.ChangeType == ChangeType.Create)
                {
                    fileAccessor.Delete(new AgentFilePath(change.Uri));
                    deleted++;
                    continue;
                }

                if (change.SchemaName.Equals("icon", StringComparison.OrdinalIgnoreCase))
                {
                    skipped.Add(CreateDiscardSkippedChange(change, RestoreWithGetReason("binary icon content")));
                    continue;
                }

                if (change.ChangeKind == nameof(ConnectionReference))
                {
                    RestoreCliConnectionReference(fileAccessor, cloudSnapshot, change);
                }
                else if (change.ChangeKind == BotElementKind.CloudFlowDefinition.ToString())
                {
                    RestoreWorkflow(fileAccessor, cloudSnapshot, change);
                }
                else
                {
                    RestoreCachedComponent(fileAccessor, cloudSnapshot, change);
                }

                restored++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                skipped.Add(CreateDiscardSkippedChange(change, exception.Message));
            }
        }

        return new DiscardResult
        {
            Restored = restored,
            Deleted = deleted,
            Skipped = skipped.ToImmutable(),
        };
    }

    private void DeleteCreatedKnowledgeAttachment(
        IFileAccessor fileAccessor,
        DefinitionBase workspaceDefinition,
        Change change)
    {
        var component = workspaceDefinition.Components
            .OfType<FileAttachmentComponent>()
            .FirstOrDefault(candidate =>
                string.Equals(candidate.SchemaNameString, change.SchemaName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                $"Knowledge attachment '{change.SchemaName}' was not found in the workspace.");
        if (component.DisplayName is not { } displayName || string.IsNullOrWhiteSpace(displayName))
        {
            throw new InvalidOperationException(
                $"Knowledge attachment '{change.SchemaName}' does not have a file name.");
        }

        var metadataPath = new AgentFilePath(change.Uri);
        var metadataContent = fileAccessor.Exists(metadataPath)
            ? ReadAllBytes(fileAccessor, metadataPath)
            : null;

        try
        {
            fileAccessor.Delete(metadataPath);
            fileAccessor.Delete(GetKnowledgeContentFilePath(metadataPath, displayName));
        }
        catch
        {
            if (metadataContent != null && !fileAccessor.Exists(metadataPath))
            {
                WriteAllBytes(fileAccessor, metadataPath, metadataContent);
            }

            throw;
        }
    }

    private static bool IsComponentCollectionReferenceChange(Change change)
        => change.ChangeKind == nameof(BotComponentCollection)
            && string.Equals(change.Uri, ReferencesCollectionPath.ToString(), StringComparison.OrdinalIgnoreCase);

    private static string RestoreWithGetReason(string subject) => $"{subject} can only be restored with Get";

    private const string StandaloneWorkflowSchemaPrefix = WorkflowLayout.SchemaNamePrefix;

    private const string StandaloneWorkflowMetadataSuffix = ".metadata";

    private const string StandaloneWorkflowDiscardSkipReason = "this change does not name a workflow file";

    private IReadOnlyList<Change> RestoreComponentCollectionReferences(
        IFileAccessor fileAccessor,
        DirectoryPath workspaceFolder,
        IReadOnlyCollection<Change> changes)
    {
        var existingReferences = ReadReferencesOrNull(fileAccessor);
        if (fileAccessor.Exists(ReferencesCollectionPath) && existingReferences == null)
        {
            throw new InvalidOperationException("Could not read the referenced component collections file.");
        }

        var baselineReferences = ReadReferencesOrNull(fileAccessor, ReferencesBaselinePath);
        if (baselineReferences != null)
        {
            var baselineItems = baselineReferences.ComponentCollections
                .Select(item => !string.IsNullOrWhiteSpace(item.Directory)
                    ? new ReferenceItemSourceFile(
                        new BotComponentCollectionSchemaName(string.Empty),
                        item.Directory)
                    : new ReferenceItemSourceFile(item.SchemaName, string.Empty))
                .ToList();
            if (baselineItems.Count == 0)
            {
                fileAccessor.Delete(ReferencesCollectionPath);
            }
            else
            {
                WriteReferenceItems(fileAccessor, baselineItems);
            }

            return [];
        }

        var createdSchemaNames = changes
            .Where(change => change.ChangeType == ChangeType.Create)
            .Select(change => change.SchemaName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var deletedSchemaNames = changes
            .Where(change => change.ChangeType == ChangeType.Delete)
            .Select(change => change.SchemaName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removedCreatedSchemaNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var retainedItems = new List<ReferenceItemSourceFile>();

        foreach (var item in existingReferences?.ComponentCollections ?? [])
        {
            var schemaName = item.SchemaName.HasValue && !string.IsNullOrWhiteSpace(item.SchemaName.Value)
                ? item.SchemaName.Value
                : TryReadReferencedCollectionSchemaName(workspaceFolder, item.Directory);
            if (schemaName != null && createdSchemaNames.Contains(schemaName))
            {
                removedCreatedSchemaNames.Add(schemaName);
                continue;
            }

            retainedItems.Add(new ReferenceItemSourceFile(item.SchemaName, item.Directory));
        }

        if (!removedCreatedSchemaNames.SetEquals(createdSchemaNames))
        {
            throw new InvalidOperationException("Could not identify every newly added component collection reference.");
        }

        var representedSchemaNames = retainedItems
            .Select(item => item.SchemaName.HasValue && !string.IsNullOrWhiteSpace(item.SchemaName.Value)
                ? item.SchemaName.Value
                : TryReadReferencedCollectionSchemaName(workspaceFolder, item.Directory))
            .Where(schemaName => !string.IsNullOrWhiteSpace(schemaName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // No reference baseline (.references-cache.yml) exists for this workspace, so the original
        // directory linkage of a deleted directory-based reference cannot be recovered. Fabricating
        // a schema-only reference would silently degrade the workspace: the LSP rejects a
        // directory-less reference to a locally materialized collection, yet the recomputed local
        // diff treats the schema-only declaration as satisfied and would falsely report the discard
        // as successful. Skip these deletes so the caller reports them honestly; Get restores them.
        var unrestorableDeletedSchemaNames = deletedSchemaNames
            .Where(schemaName => !representedSchemaNames.Contains(schemaName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (retainedItems.Count == 0)
        {
            fileAccessor.Delete(ReferencesCollectionPath);
        }
        else
        {
            WriteReferenceItems(fileAccessor, retainedItems);
        }

        return changes
            .Where(change => change.ChangeType == ChangeType.Delete
                && unrestorableDeletedSchemaNames.Contains(change.SchemaName))
            .ToList();
    }

    private static void RestoreCliConnectionReference(IFileAccessor fileAccessor, DefinitionBase cloudSnapshot, Change change)
    {
        var connectionReference = cloudSnapshot.ConnectionReferences.FirstOrDefault(
            candidate => string.Equals(
                candidate.ConnectionReferenceLogicalName.Value,
                change.SchemaName,
                StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Connection reference '{change.SchemaName}' was not found in the cloud cache.");

        using var stream = fileAccessor.OpenWrite(new AgentFilePath(change.Uri));
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        using var context = YamlSerializationContext.UseStandardSerializationContextIfNotDefined(throwOnInvalidYaml: false);
        CodeSerializer.SerializeConnectionReferences(writer, [connectionReference]);
    }

    private static void RestoreWorkflow(IFileAccessor fileAccessor, DefinitionBase cloudSnapshot, Change change)
    {
        const string WorkflowSchemaPrefix = StandaloneWorkflowSchemaPrefix;
        if (!change.SchemaName.StartsWith(WorkflowSchemaPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Workflow schema name '{change.SchemaName}' is invalid.");
        }

        var workflowIdText = change.SchemaName.Substring(WorkflowSchemaPrefix.Length);
        var isMetadata = workflowIdText.EndsWith(".metadata", StringComparison.OrdinalIgnoreCase);
        if (isMetadata)
        {
            workflowIdText = workflowIdText.Substring(0, workflowIdText.Length - ".metadata".Length);
        }

        if (!Guid.TryParse(workflowIdText, out var workflowId))
        {
            throw new InvalidOperationException($"Workflow schema name '{change.SchemaName}' does not contain a valid ID.");
        }

        var workflow = cloudSnapshot.Flows.FirstOrDefault(candidate => candidate.WorkflowId.Value == workflowId)
            ?? throw new InvalidOperationException($"Workflow '{workflowId}' was not found in the cloud cache.");
        if (change.ChangeType == ChangeType.Delete)
        {
            var (workflowJsonPath, workflowMetadataPath) = GetWorkflowPath(workflow.DisplayName, workflowId);
            WriteText(fileAccessor, workflowJsonPath, GetClientData(workflow));
            WriteText(fileAccessor, workflowMetadataPath, GetWorkflowMetadata(workflow));
            return;
        }

        WriteText(
            fileAccessor,
            new AgentFilePath(change.Uri),
            isMetadata ? GetWorkflowMetadata(workflow) : GetClientData(workflow));
    }

    private static bool ElementProjectionsMatch(BotElement left, BotElement right)
    {
        try
        {
            return string.Equals(SerializeElementYaml(left), SerializeElementYaml(right), StringComparison.Ordinal);
        }
        catch (Exception exception) when (IsProjectionSerializationFailure(exception))
        {
            return false;
        }
    }

    private static string SerializeElementYaml(BotElement element)
    {
        using var writer = new StringWriter();
        CodeSerializer.Serialize(writer, element);
        return writer.ToString();
    }

    private static bool SettingsProjectionsMatch(BotEntity left, BotEntity right)
    {
        try
        {
            var leftYaml = SerializeSettingsYaml(left);
            var rightYaml = SerializeSettingsYaml(right);
            if (string.Equals(leftYaml, rightYaml, StringComparison.Ordinal))
            {
                return true;
            }

            var leftRoundTripped = RoundTripSettingsProjection(leftYaml);
            var rightRoundTripped = RoundTripSettingsProjection(rightYaml);
            return leftRoundTripped is not null && rightRoundTripped is not null && leftRoundTripped.Equals(rightRoundTripped, NodeComparison.Structural);
        }
        catch (Exception exception) when (IsProjectionSerializationFailure(exception))
        {
            return false;
        }
    }

    private static BotEntity? RoundTripSettingsProjection(string settingsYaml) => CodeSerializer.Deserialize<BotEntity>(settingsYaml)?.WithOnlyAuthoredSettingsProperties();

    internal BotEntity MergeBotEntitySettings(BotEntity? originalEntity, BotEntity localBot, BotEntity remoteBot, out string? conflictedSettingsYaml)
    {
        conflictedSettingsYaml = null;

        if (!TryGetSettingsYaml(originalEntity, out var originalComponentYaml) || !TryGetSettingsYaml(localBot, out var localYaml) || !TryGetSettingsYaml(remoteBot, out var remoteYaml))
        {
            throw new SettingsMergeConflictException("The agent settings could not be read for merging. Review settings.mcs.yml and try again.");
        }

        var mergedYaml = MergeStrings(originalComponentYaml, localYaml, remoteYaml);

        if (ContainsConflictMarkers(mergedYaml))
        {
            conflictedSettingsYaml = mergedYaml;
            return localBot;
        }

        var merged = TryDeserializeSettingsYaml(mergedYaml);
        if (merged != null)
        {
            return merged;
        }

        conflictedSettingsYaml = mergedYaml;
        return localBot;
    }

    internal static bool ContainsConflictMarkers(string mergedYaml) => McsConflictMarkers.Contains(mergedYaml);

    private static void WriteMergedEnvironmentVariables(IFileAccessor fileAccessor, MergeConflictReport conflicts, ICollection<WorkspaceDiagnostic>? reported)
    {
        foreach (var mergedEnvironmentVariable in conflicts.EnvironmentVariablesBySchemaName)
        {
            var path = GetEnvironmentVariablePath(mergedEnvironmentVariable.Key);
            ConnectionReferenceStore.WriteIfChanged(fileAccessor, path, mergedEnvironmentVariable.Value.Yaml, Utf8WithoutByteOrderMark);
            if (ContainsConflictMarkers(mergedEnvironmentVariable.Value.Yaml))
            {
                reported?.Add(CreateConflictDiagnostic(path.ToString(), mergedEnvironmentVariable.Value.Yaml));
            }
        }
    }

    private static DefinitionBase WithMergedEnvironmentVariables(DefinitionBase definition, MergeConflictReport conflicts) => conflicts.EnvironmentVariablesBySchemaName.Count == 0 ? definition : definition.WithEnvironmentVariables(definition.EnvironmentVariables.Select(environmentVariable => conflicts.EnvironmentVariablesBySchemaName.TryGetValue(environmentVariable.SchemaName.Value, out var merged) ? merged.Definition ?? environmentVariable : environmentVariable));

    private async Task WriteConflictedComponentsAsync(IFileAccessor fileAccessor, MergeConflictReport conflicts, DefinitionBase groundingDefinition, ICollection<WorkspaceDiagnostic>? reported, CancellationToken cancellationToken)
    {
        if (conflicts.ComponentsBySchemaName.Count == 0)
        {
            return;
        }

        var definition = GroundPreservedComponents(groundingDefinition, conflicts);
        var folderOverrides = BuildComponentFolderOverrides(fileAccessor, definition);
        var encoding = new UTF8Encoding(false);

        foreach (var conflict in conflicts.ComponentsBySchemaName)
        {
            if (conflict.Value.Yaml == null)
            {
                continue;
            }

            var component = conflict.Value.Component;
            var path = ResolveOnDiskComponentPath(fileAccessor, GetStickyComponentPath(component, definition, folderOverrides), component, definition);
            var body = McsComponentBodyWriter.ReplaceBodyPreservingMetadata(component, definition, path, conflict.Value.Yaml, conflict.Value.DisplayName, conflict.Value.Description);
            await fileAccessor.WriteAsync(path, encoding.GetBytes(body), cancellationToken).ConfigureAwait(false);
            reported?.Add(CreateConflictDiagnostic(path.ToString(), body));
        }
    }

    private static DefinitionBase GroundPreservedComponents(DefinitionBase groundingDefinition, MergeConflictReport conflicts)
    {
        var preserved = conflicts.ComponentsBySchemaName.Values
            .Select(conflict => conflict.Component)
            .Where(component => !groundingDefinition.TryGetComponentBySchemaName(component.SchemaNameString, out _))
            .ToList();

        return preserved.Count == 0 ? groundingDefinition : groundingDefinition.WithComponents(groundingDefinition.Components.Concat(preserved));
    }

    internal static bool TryGetSettingsYaml(BotEntity? entity, out string? settingsYaml)
    {
        settingsYaml = null;
        if (entity == null)
        {
            return true;
        }

        string projected;
        try
        {
            projected = SerializeSettingsYaml(entity.WithOnlyAuthoredSettingsProperties());
        }
        catch (Exception exception) when (IsProjectionSerializationFailure(exception))
        {
            return false;
        }

        try
        {
            var reparsed = RoundTripSettingsProjection(projected);
            settingsYaml = reparsed == null ? projected : SerializeSettingsYaml(reparsed);
        }
        catch (Exception exception) when (IsProjectionSerializationFailure(exception))
        {
            settingsYaml = projected;
        }

        return true;
    }

    internal static BotEntity? TryDeserializeSettingsYaml(string settingsYaml)
    {
        try
        {
            return CodeSerializer.Deserialize<BotEntity>(settingsYaml);
        }
        catch (Exception exception) when (IsProjectionSerializationFailure(exception))
        {
            return null;
        }
    }

    internal static bool IsProjectionSerializationFailure(Exception exception)
    {
        return exception is McsYamlFormatException
            or YamlReaderException
            or InvalidDialogJsonException
            or Microsoft.Agents.ObjectModel.Exceptions.ObjectModelException
            or InvalidOperationException
            or ArgumentException
            or FormatException;
    }

    internal static bool IsUnreadableFileFailure(Exception failure) => IsProjectionSerializationFailure(failure) || failure is IOException or UnauthorizedAccessException;

    internal static T? ReadValidatedWorkspaceFile<T>(IFileAccessor fileAccessor, AgentFilePath path) where T : BotElement
    {
        try
        {
            using var stream = fileAccessor.OpenRead(path);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return McsYamlValidator.Deserialize<T>(reader.ReadToEnd());
        }
        catch (Exception failure) when (IsUnreadableFileFailure(failure))
        {
            throw new WorkspaceValidationException([WorkspaceDiagnostic.FromException(path.ToString(), failure)]);
        }
    }

    private static string SerializeSettingsYaml(BotEntity settingsView)
    {
        using var writer = new StringWriter();
        using (YamlSerializationContext.UseStandardSerializationContextIfNotDefined(throwOnInvalidYaml: false))
        {
            YamlSerializer.SerializeWithoutKind(writer, settingsView);
        }

        return writer.ToString();
    }

    private static void RestoreCachedComponent(IFileAccessor fileAccessor, DefinitionBase cloudSnapshot, Change change)
    {
        var path = new AgentFilePath(change.Uri);
        var content = GetCachedComponentContent(cloudSnapshot, change.SchemaName, path);
        if (cloudSnapshot.TryGetComponentBySchemaName(change.SchemaName, out var component)
            && SkillBodyProjection.TryGetManifestWrite(component, path, out var manifestPath, out var manifestText))
        {
            WriteText(fileAccessor, manifestPath, manifestText);
        }

        WriteText(fileAccessor, path, content);
    }

    private static string GetCachedComponentContent(DefinitionBase cloudSnapshot, string schemaName, AgentFilePath path)
    {
        using var writer = new StringWriter();
        if (schemaName.Equals("entity", StringComparison.OrdinalIgnoreCase)
            && cloudSnapshot is BotDefinition botDefinition
            && botDefinition.Entity is not null)
        {
            CodeSerializer.SerializeWithoutKind(writer, botDefinition.Entity.WithOnlyAuthoredSettingsProperties());
        }
        else if (schemaName.Equals("collection", StringComparison.OrdinalIgnoreCase)
            && cloudSnapshot is BotComponentCollectionDefinition collectionDefinition
            && collectionDefinition.ComponentCollection is not null)
        {
            CodeSerializer.SerializeWithoutKind(writer, collectionDefinition.ComponentCollection.WithOnlyYamlFileProperties());
        }
        else if (cloudSnapshot.TryGetComponentBySchemaName(schemaName, out var component))
        {
            writer.Write(McsComponentBodyWriter.SerializeComponent(component, cloudSnapshot, path));
        }
        else if (cloudSnapshot.TryGetEnvironmentVariableDefinitionBySchemaName(schemaName, out var environmentVariable)
            && environmentVariable.Id.HasValue)
        {
            CodeSerializer.Serialize(writer, environmentVariable);
        }
        else
        {
            throw new InvalidOperationException($"Schema name '{schemaName}' was not found in the cloud cache.");
        }

        return writer.ToString();
    }

    private static void WriteText(IFileAccessor fileAccessor, AgentFilePath path, string content)
    {
        using var stream = fileAccessor.OpenWrite(path);
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }

    private static DiscardSkippedChange CreateDiscardSkippedChange(Change change, string reason) => new()
    {
        SchemaName = change.SchemaName,
        Path = change.Uri,
        Reason = reason,
    };

    /// <summary>
    /// Overlays the on-disk CLI connection references (the per-reference
    /// <c>infrastructure/connections/*.sync.yaml</c> layered shape) onto a definition before a
    /// local diff (TDD D38). CLI connection-reference files route to generic YAML and never
    /// reach the MCS workspace compiler, so the LSP <c>workspace.Definition</c> the push /
    /// local-diff handlers pass into <see cref="GetLocalChangesAsync(DirectoryPath, DefinitionBase, ISyncDataverseClient, AgentSyncInfo, CancellationToken)"/> does NOT contain them.
    /// Without this overlay <see cref="GetCliConnectionReferenceChanges"/> builds its
    /// insert/update set from a definition missing the disk references, so CLI
    /// connection-reference CREATE/UPDATE are missed on the VS Code push/diff path (the delete
    /// side already enumerates disk via <c>ListDiskLogicalNames</c>). This mirrors the overlay
    /// <see cref="IWorkspaceSynchronizer.ReadWorkspaceDefinitionAsync"/> applies on the sync-engine path, and is a
    /// no-op for classic agents and for an already-overlaid definition.
    /// </summary>
    private DefinitionBase OverlayCliConnectionReferences(DefinitionBase definition, IFileAccessor fileAccessor, CancellationToken cancellationToken, bool dropReferencesMissingFromDisk = false)
    {
        var entity = (definition as BotDefinition)?.Entity;
        if (entity != null && IsCliAgentEntity(entity) && CliAgentConnectionsReader.IsLayeredShapeActive(fileAccessor))
        {
            var overlaid = CliAgentConnectionsReader.Overlay(
                fileAccessor, definition.ConnectionReferences, _syncProgress.Report, cancellationToken);
            var diskNames = dropReferencesMissingFromDisk ? CliAgentConnectionsReader.ListDiskLogicalNames(fileAccessor) : null;
            return definition.WithConnectionReferences(overlaid.Where(connectionReference => diskNames == null || diskNames.Contains(connectionReference.ConnectionReferenceLogicalName.Value)).ToImmutableArray());
        }

        return definition;
    }

    // Determine remote changes by comparing the user files to the cloud cache. 
    public async Task<(PvaComponentChangeSet, ImmutableArray<Change>)> GetRemoteChangesAsync(DirectoryPath workspaceFolder, AuthoringOperationContextBase operationContext, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, CancellationToken cancellationToken)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        return await GetRemoteChangesAsync(fileAccessor, await GetRemoteComponentChangesAsync(fileAccessor, operationContext, cancellationToken).ConfigureAwait(false), dataverseClient, syncInfo, cloudSnapshot: null, includeSyncedAssets: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(string? ChangeToken, PvaComponentChangeSet Changeset)> GetRemoteComponentChangesAsync(IFileAccessor fileAccessor, AuthoringOperationContextBase operationContext, CancellationToken cancellationToken)
    {
        var changeToken = await GetChangeTokenOrNullAsync(fileAccessor, cancellationToken).ConfigureAwait(false);
        return (changeToken, await _islandControlPlaneService.GetComponentsAsync(operationContext, changeToken: changeToken, cancellationToken).ConfigureAwait(false));
    }

    private async Task<(PvaComponentChangeSet, ImmutableArray<Change>)> GetRemoteChangesAsync(IFileAccessor fileAccessor, (string? ChangeToken, PvaComponentChangeSet Changeset) remoteComponentChanges, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, DefinitionBase? cloudSnapshot, bool includeSyncedAssets, CancellationToken cancellationToken)
    {
        cloudSnapshot ??= ReadCloudCacheSnapshot(fileAccessor) ?? BotDefinition.Empty;

        var appliedDefinition = cloudSnapshot.ApplyChanges(remoteComponentChanges.Changeset);
        var computeChanges = GetLocalChanges(appliedDefinition, cloudSnapshot, fileAccessor, remoteComponentChanges.ChangeToken, isRemoteChange: true);

        var workflowChanges = GetRemoteWorkflowChangesAsync(dataverseClient, syncInfo, cloudSnapshot, cancellationToken);
        var connectorChanges = includeSyncedAssets ? GetRemoteConnectorChangesAsync(fileAccessor, dataverseClient, cancellationToken) : NoChangesTask;
        var promptChanges = includeSyncedAssets ? GetRemotePromptChangesAsync(fileAccessor, dataverseClient, cancellationToken) : NoChangesTask;
        await Task.WhenAll(workflowChanges, connectorChanges, promptChanges).ConfigureAwait(false);

        return (remoteComponentChanges.Changeset, computeChanges.Item2.AddRange(await workflowChanges.ConfigureAwait(false)).AddRange(await connectorChanges.ConfigureAwait(false)).AddRange(await promptChanges.ConfigureAwait(false)));
    }

    private async Task<ImmutableArray<Change>> GetLocalSyncedAssetChangesAsync(IFileAccessor fileAccessor, CancellationToken cancellationToken)
    {
        var readCloudCopy = CreateCloudCopyReader(fileAccessor);
        var changes = ImmutableArray.CreateBuilder<Change>();
        foreach (var asset in (await ReadLocalConnectorsAsync(fileAccessor, cancellationToken).ConfigureAwait(false)).Select(localConnector => localConnector.Snapshot).Concat((await ReadLocalPromptsAsync(fileAccessor, cancellationToken).ConfigureAwait(false)).Select(localPrompt => localPrompt.Snapshot)).Where(asset => asset.IsChangedLocally))
        {
            changes.AddRange(await DetectLocalAssetChangesAsync(fileAccessor, asset, readCloudCopy, cancellationToken).ConfigureAwait(false));
        }

        return changes.ToImmutable();
    }

    private static async Task<IReadOnlyList<Change>> DetectLocalAssetChangesAsync(IFileAccessor fileAccessor, SyncedAssetSnapshot asset, Func<SyncedAssetSnapshot, IReadOnlyDictionary<string, string>> readCloudCopy, CancellationToken cancellationToken) => SyncedAssetChangeDetector.DetectLocalChanges(asset, readCloudCopy(asset), await ReadLocalAssetFilesAsync(fileAccessor, asset, cancellationToken).ConfigureAwait(false)).ToList();

    private static Func<SyncedAssetSnapshot, IReadOnlyDictionary<string, string>> CreateCloudCopyReader(IFileAccessor fileAccessor)
    {
        var cloudCopiesByKind = new Dictionary<SyncedAssetKind, Dictionary<string, string>>();
        return asset => asset.Kind.GetCloudCopy(cloudCopiesByKind.TryGetValue(asset.Kind, out var cloudCopies) ? cloudCopies : cloudCopiesByKind[asset.Kind] = asset.Kind.ReadCloudCopies(fileAccessor), asset.Id);
    }

    private static async Task<IReadOnlyDictionary<string, string>> ReadLocalAssetFilesAsync(IFileAccessor fileAccessor, SyncedAssetSnapshot asset, CancellationToken cancellationToken)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fileName in asset.Kind.FileNames)
        {
            var path = new AgentFilePath($"{asset.Folder}/{fileName}");
            if (fileAccessor.Exists(path))
            {
                files[fileName] = fileName == CustomConnectorLayout.IconFileName ? Convert.ToBase64String(await fileAccessor.ReadBytesAsync(path, cancellationToken).ConfigureAwait(false)) : await fileAccessor.ReadStringAsync(path, cancellationToken).ConfigureAwait(false);
            }
        }

        return files;
    }

    private async Task<HashSet<string>> GetReferencedCollectionComponentSchemaNamesAsync(DirectoryPath workspaceFolder, CancellationToken cancellationToken)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        if (!fileAccessor.Exists(ReferencesCollectionPath))
        {
            return result;
        }

        ReferencesSourceFile? references;
        try
        {
            using var file = fileAccessor.OpenRead(ReferencesCollectionPath);
            using var reader = new StreamReader(file);
            references = CodeSerializer.Deserialize<ReferencesSourceFile>(reader.ReadToEnd());
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _syncProgress.Report("Could not read the referenced component collections file.");
            return result;
        }

        if (references == null)
        {
            return result;
        }

        foreach (var item in references.ComponentCollections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = item.Directory;
            if (directory is null || string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            DefinitionBase collectionDefinition;
            try
            {
                collectionDefinition = await ReadWorkspaceDefinitionAsync(workspaceFolder.ResolveRelativeRef(new RelativeDirectoryPath(directory)), cancellationToken, checkKnowledgeFiles: true).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _syncProgress.Report("Could not read a referenced component collection.");
                continue;
            }

            foreach (var component in collectionDefinition.Components)
            {
                if (!string.IsNullOrWhiteSpace(component.SchemaNameString))
                {
                    result.Add(component.SchemaNameString);
                }
            }
        }

        return result;
    }

    private static Change CreateSettingsChange(BotEntity entity) => new Change
    {
        ChangeType = ChangeType.Update,
        Name = "Settings",
        Uri = SettingsPath.ToString(),
        SchemaName = "entity",
        ChangeKind = entity.Kind.ToString(),
    };

    public (PvaComponentChangeSet, ImmutableArray<Change>) GetLocalChanges(DefinitionBase localDefinition, DefinitionBase cloudSnapshot, IFileAccessor fileAccessor, string? changeToken, bool isRemoteChange = false)
        => GetLocalChanges(localDefinition, cloudSnapshot, fileAccessor, changeToken, isRemoteChange, deferMissingParents: false, out _);

    public (PvaComponentChangeSet, ImmutableArray<Change>) GetLocalChanges(DefinitionBase localDefinition, DefinitionBase cloudSnapshot, IFileAccessor fileAccessor, string? changeToken, bool isRemoteChange, bool deferMissingParents, out bool deferredMissingParent, HashSet<string>? collectionOwnedComponentSchemaNames = null, bool surfaceFileChildrenOfNewParents = false, bool refuseRepeatedInserts = false)
    {
        deferredMissingParent = false;

        // Local (push/preview) diff only: resolve each on-disk child-agent folder to its real
        // cloud schema (from .agent.json, or self-healed from the cloud cache when the link is
        // missing) and remap the folder-derived local schema so it correlates to the existing
        // cloud agent. Skipped for remote previews, where local folders are rewritten from the
        // cloud. See ChildAgentLinkFile / ResolveChildAgentSchemas.
        if (!isRemoteChange)
        {
            localDefinition = ResolveChildAgentSchemas(localDefinition, cloudSnapshot, fileAccessor);
            localDefinition = ResolveSkillSchemas(localDefinition, cloudSnapshot, fileAccessor);
        }

        var folderOverrideDefinition = localDefinition;
        if (isRemoteChange)
        {
            var localSchemaNames = localDefinition.Components.Select(component => component.SchemaNameString).OfType<string>().Where(schema => schema.Length > 0).ToHashSet(StringComparer.Ordinal);
            folderOverrideDefinition = localDefinition.WithComponents(localDefinition.Components.Concat(cloudSnapshot.Components.Where(component => !localSchemaNames.Contains(component.SchemaNameString))));
        }
        var componentFolderOverrides = BuildComponentFolderOverrides(fileAccessor, folderOverrideDefinition);

        var changes = ImmutableArray.CreateBuilder<Change>();
        var botComponentBuilderList = new List<BotComponentChange>();
        var botComponentCollectionChangeList = new List<BotComponentCollectionChange>();

        BotEntity? botEntity = null;
        BotEntityId parentBotId = default;
        BotComponentCollectionId parentCollectionId = default;
        if (localDefinition is BotComponentCollectionDefinition collection)
        {
            parentCollectionId = collection.ComponentCollection?.Id ?? throw new InvalidOperationException("Missing component collection definition");
        }
        else if (localDefinition is BotDefinition bot)
        {
            botEntity = bot.Entity ?? throw new InvalidOperationException("Missing bot definition");
            var cloudSnapshotEntity = (cloudSnapshot as BotDefinition)?.Entity;
            AddBotComponentCollectionChanges(bot, cloudSnapshot as BotDefinition, fileAccessor, isRemoteChange, botComponentCollectionChangeList, changes);
            if (cloudSnapshotEntity != null && cloudSnapshotEntity.CdsBotId != default && botEntity.CdsBotId != cloudSnapshotEntity.CdsBotId)
            {
                var entityBuilder = botEntity.ToBuilder();
                entityBuilder.CdsBotId = cloudSnapshotEntity.CdsBotId;
                botEntity = entityBuilder.Build();
            }
            parentBotId = botEntity.CdsBotId;
            if (cloudSnapshotEntity != null)
            {
                // only generate changes if the content in Settings.mcs.yml has changed
                // ignore syntax differences
                if (!AuthoredSettingsMatch(cloudSnapshotEntity, botEntity))
                {
                    var change = CreateSettingsChange(botEntity);

                    if (cloudSnapshotEntity is null)
                    {
                        changes.Add(change with { ChangeType = ChangeType.Create });
                    }
                    if (cloudSnapshotEntity == null || !botEntity.Equals(cloudSnapshotEntity, NodeComparison.Structural))
                    {
                        changes.Add(change with { ChangeType = ChangeType.Update });
                    }
                }
            }

            // If icon has changed, highlight it.
            if (cloudSnapshotEntity != null && cloudSnapshotEntity.IconBase64 != botEntity.IconBase64)
            {
                var iconPathValue = IconPath.ToString();
                var change = new Change
                {
                    ChangeType = ChangeType.Update,
                    Name = "Icon",
                    Uri = iconPathValue,
                    SchemaName = "icon",
                    ChangeKind = "update"
                };

                changes.Add(change with { ChangeType = ChangeType.Update });
            }
        }

        // incoming newBotDefinition does not have ids, versions numbers.
        // We must correlate to the cloud snapshot to get those. 

        var insertedComponentUris = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Inserts, Updates, Deletes.
        foreach (var localComponent in localDefinition.Components)
        {
            if (CacheOnlyComponents.IsCacheOnly(localComponent))
            {
                continue;
            }

            if (!isRemoteChange && CacheOnlyComponents.HasUnreadableCloudCopy(localComponent, cloudSnapshot))
            {
                _syncProgress.Report(CacheOnlyComponents.DescribeReadOnlyFile(GetChangeUri(fileAccessor, localComponent, localDefinition, componentFolderOverrides)));
                continue;
            }

            if (collectionOwnedComponentSchemaNames != null && collectionOwnedComponentSchemaNames.Contains(localComponent.SchemaNameString))
            {
                continue;
            }

            if (IsComponentCollectionOwned(localDefinition, localComponent))
            {
                continue;
            }

            BotComponentId parentBotComponentId = default;
            var parentBotComponentIdResolved = !localComponent.ParentBotComponentId.HasValue;
            var surfacedFileChildForDisplayOnly = false;
            // Remap local botIds (which were fabricated) to real botIds from the cloud.
            if (localComponent is FileAttachmentComponent)
            {
                if (localComponent.ParentBotComponentId.HasValue
                    && localDefinition.TryGetBotComponentById(localComponent.ParentBotComponentId.Value, out var localFileParent))
                {
                    if (cloudSnapshot.TryGetComponentBySchemaName(localFileParent.SchemaNameString, out var cloudFileParent))
                    {
                        parentBotComponentId = cloudFileParent.Id;
                        parentBotComponentIdResolved = true;
                    }
                    else if (isRemoteChange)
                    {
                        parentBotComponentId = localFileParent.Id;
                        parentBotComponentIdResolved = true;
                    }
                    else if (deferMissingParents && !surfaceFileChildrenOfNewParents)
                    {
                        deferredMissingParent = true;
                        continue;
                    }
                    else
                    {
                        // The parent skill is new and not yet in the cloud. Resolve to the local
                        // (fabricated) parent id. When the preview flag is set, surface the file
                        // payload as a Create in the change display list so it appears like a new
                        // knowledge file, but keep it OUT of the returned changeset: push-capable
                        // callers send the changeset in a single SaveChangesAsync that cannot resolve
                        // the fabricated parent id. When the flag is off (the default overload, e.g.
                        // deferMissingParents == false), this branch behaves as before and emits the
                        // insert. The multi-pass push path defers instead of reaching here.
                        parentBotComponentId = localFileParent.Id;
                        parentBotComponentIdResolved = true;
                        surfacedFileChildForDisplayOnly = surfaceFileChildrenOfNewParents;
                    }
                }
            }
            else if (localComponent.ParentBotComponentId.HasValue && localDefinition.TryGetBotComponentById(localComponent.ParentBotComponentId.Value, out var localParentComponent))
            {
                var parentSchemaName = localParentComponent.SchemaNameString;
                if (cloudSnapshot.TryGetComponentBySchemaName(parentSchemaName, out var cloudComponentParent))
                {
                    parentBotComponentId = cloudComponentParent.Id;
                    parentBotComponentIdResolved = true;
                }
                else if (isRemoteChange)
                {
                    parentBotComponentId = localParentComponent.Id;
                    parentBotComponentIdResolved = true;
                }
                else if (deferMissingParents)
                {
                    deferredMissingParent = true;
                    continue;
                }
                else
                {
                    // This happens if we locally create both a new sub agent, and new component in that new agent.
                    // Instead, we need to do this in 2 passes:
                    // - first upload the new sub agents (to create the component ids)
                    // - then upload the new child components.
                    throw new InvalidOperationException($"Unsupported sync operation. ParentId does not exist on cloud: {parentSchemaName}");
                }
            }

            if (cloudSnapshot.TryGetComponentBySchemaName(localComponent.SchemaNameString, out var cloudComponent))
            {
                // In new and old ... --> possible Update
                var r1 = localComponent.RootElement?.WithoutMcsMetadata();
                var r2 = cloudComponent.RootElement?.WithoutMcsMetadata();
                var same = HasSameMetadata(localComponent, cloudComponent, isRemoteChange);

                if (localComponent is not FileAttachmentComponent)
                {
                    same = same && (r1 is not null) && (r2 is not null)
                        && (r1.Equals(r2, NodeComparison.Structural)
                            || ElementProjectionsMatch(r1, r2)
                            // Stripping metadata can disrupt serialization of nodes carrying validation errors.
                            || (localComponent.RootElement is { } localRoot
                                && cloudComponent.RootElement is { } cloudRoot
                                && ElementProjectionsMatch(localRoot, cloudRoot)));
                }

                if (!same)
                {
                    var b2 = localComponent.ToBuilder();
                    b2.Id = cloudComponent.Id;
                    b2.Version = cloudComponent.Version;
                    b2.ParentBotId = parentBotId;
                    b2.ParentBotComponentId = parentBotComponentIdResolved ? parentBotComponentId : cloudComponent.ParentBotComponentId;
                    b2.ParentBotComponentCollectionId = parentCollectionId;
                    b2.DisplayName = localComponent.DisplayName;
                    b2.Description = localComponent.Description;
                    botComponentBuilderList.Add(new BotComponentUpdate(b2.Build()));
                    changes.Add(new Change() { ChangeType = ChangeType.Update, Name = b2.SchemaNameString, Uri = GetChangeUri(fileAccessor, localComponent, localDefinition, componentFolderOverrides), SchemaName = cloudComponent.SchemaNameString, ChangeKind = cloudComponent.Kind.ToString() });
                }
            }
            else
            {
                if (!parentBotComponentIdResolved && deferMissingParents)
                {
                    deferredMissingParent = true;
                    continue;
                }

                var createUri = GetChangeUri(fileAccessor, localComponent, localDefinition, componentFolderOverrides);
                if (IsRootAgentMetadata(localComponent, createUri, isRemoteChange))
                {
                    continue;
                }

                if (refuseRepeatedInserts && localComponent.SchemaNameString is { Length: > 0 } insertedSchemaName)
                {
                    if (insertedComponentUris.TryGetValue(insertedSchemaName, out var firstCreateUri))
                    {
                        throw new WorkspaceValidationException([RepeatedSchemaDiagnostic(insertedSchemaName, firstCreateUri, createUri)]);
                    }

                    insertedComponentUris[insertedSchemaName] = createUri;
                }

                // In local, but not in cloud . --> Insert to cloud
                var b2 = localComponent.ToBuilder();
                b2.ParentBotId = parentBotId;
                b2.ParentBotComponentId = parentBotComponentId;
                b2.ParentBotComponentCollectionId = parentCollectionId;
                b2.DisplayName = localComponent.DisplayName;
                b2.Description = localComponent.Description;
                if (!surfacedFileChildForDisplayOnly)
                {
                    botComponentBuilderList.Add(new BotComponentInsert(b2.Build()));
                }

                changes.Add(new Change() { ChangeType = ChangeType.Create, Name = b2.SchemaNameString, Uri = createUri, SchemaName = b2.SchemaNameString, ChangeKind = localComponent.Kind.ToString() });
            }
        }

        var pendingDeletes = new List<BotComponentBase>();
        foreach (var cloudComponent in cloudSnapshot.Components)
        {
            if (!CacheOnlyComponents.IsCacheOnly(cloudComponent) && !CacheOnlyComponents.HasUnreadableParent(cloudComponent, cloudSnapshot) && !localDefinition.TryGetComponentBySchemaName(cloudComponent.SchemaNameString, out var _))
            {
                if (cloudComponent is FileAttachmentComponent && (isRemoteChange || localDefinition is not BotDefinition || (GetParentSkillSchema(cloudComponent, cloudSnapshot) != null && fileAccessor.Exists(ResolveOnDiskComponentPath(fileAccessor, GetStickyComponentPath(cloudComponent, cloudSnapshot, componentFolderOverrides), cloudComponent, cloudSnapshot)))))
                {
                    continue;
                }

                if (IsComponentCollectionOwned(cloudSnapshot, cloudComponent))
                {
                    continue;
                }

                pendingDeletes.Add(cloudComponent);
            }
        }

        foreach (var cloudComponent in OrderDeletesDescendantsFirst(pendingDeletes))
        {
            botComponentBuilderList.Add(new BotComponentDelete(cloudComponent.Id, cloudComponent.Version));
            changes.Add(new Change() { ChangeType = ChangeType.Delete, Name = cloudComponent.SchemaNameString, Uri = GetChangeUri(fileAccessor, cloudComponent, cloudSnapshot, componentFolderOverrides), SchemaName = cloudComponent.SchemaNameString, ChangeKind = cloudComponent.Kind.ToString() });
        }

        // Handle EnvironmentVariableDefinitions
        var (environmentVariableChanges, changesOfEnvironmentVariables) = GetEnvironmentVariableLocalChanges(localDefinition, cloudSnapshot, fileAccessor, isRemoteChange);
        changes.AddRange(changesOfEnvironmentVariables);

        // CliAgentSyncSupport / Node F: connection-reference change
        // emission. CLI-only; classic agents have no per-reference disk
        // shape so there's nothing to diff.
        List<ConnectionReferenceChange>? connectionReferenceChanges = null;
        if (botEntity != null && IsCliAgentEntity(botEntity))
        {
            connectionReferenceChanges = GetCliConnectionReferenceChanges(
                fileAccessor, localDefinition, cloudSnapshot, changes, isRemoteChange);
        }

        var changeset = new PvaComponentChangeSet(
              botComponentChanges: botComponentBuilderList,
              connectorDefinitionChanges: null,
              environmentVariableChanges: environmentVariableChanges,
              connectionReferenceChanges: connectionReferenceChanges,
              aIPluginOperationChanges: null,
              componentCollectionChanges: botComponentCollectionChangeList,
              dataverseTableSearchChanges: null,
              dataverseTableSearchEntityConfigurationChanges: null,
              connectedAgentDefinitionChanges: null,
              bot: botEntity,
              changeToken: changeToken);

        return (changeset, changes.ToImmutable());
    }

    private static void AddBotComponentCollectionChanges(BotDefinition localDefinition, BotDefinition? cloudSnapshot, IFileAccessor fileAccessor, bool isRemoteChange, List<BotComponentCollectionChange> botComponentCollectionChanges, ImmutableArray<Change>.Builder changes)
    {
        var cloudCollectionsBySchemaName = GetComponentCollectionsOrEmpty(cloudSnapshot).Where(collection => !string.IsNullOrWhiteSpace(collection.SchemaName.Value)).GroupBy(collection => collection.SchemaName.Value, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
        var localCollectionsBySchemaName = GetComponentCollectionsOrEmpty(localDefinition).Where(collection => !string.IsNullOrWhiteSpace(collection.SchemaName.Value)).GroupBy(collection => collection.SchemaName.Value, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);

        foreach (var localCollection in localCollectionsBySchemaName.Values)
        {
            if (!cloudCollectionsBySchemaName.ContainsKey(localCollection.SchemaName.Value))
            {
                botComponentCollectionChanges.Add(new BotComponentCollectionInsert(localCollection));
                changes.Add(CreateComponentCollectionChange(ChangeType.Create, localCollection));
            }
        }

        var declaredCollectionSchemaNames = isRemoteChange ? null : ReadDeclaredComponentCollectionSchemaNames(fileAccessor);
        foreach (var cloudCollection in cloudCollectionsBySchemaName.Values)
        {
            if (!localCollectionsBySchemaName.ContainsKey(cloudCollection.SchemaName.Value) && (declaredCollectionSchemaNames == null || !declaredCollectionSchemaNames.Contains(cloudCollection.SchemaName.Value)))
            {
                botComponentCollectionChanges.Add(new BotComponentCollectionDelete(cloudCollection.Id, cloudCollection.Version));
                changes.Add(CreateComponentCollectionChange(ChangeType.Delete, cloudCollection));
            }
        }
    }

    private static HashSet<string> ReadDeclaredComponentCollectionSchemaNames(IFileAccessor fileAccessor)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var references = ReadReferencesOrNull(fileAccessor);
        if (references == null)
        {
            return result;
        }

        foreach (var item in references.ComponentCollections)
        {
            if (item.SchemaName.HasValue && !string.IsNullOrWhiteSpace(item.SchemaName.Value))
            {
                result.Add(item.SchemaName.Value);
            }
        }

        return result;
    }

    private static Change CreateComponentCollectionChange(ChangeType changeType, BotComponentCollection collection) => new()
    {
        ChangeType = changeType,
        Name = collection.DisplayName ?? collection.SchemaName.Value,
        Uri = ReferencesCollectionPath.ToString(),
        SchemaName = collection.SchemaName.Value,
        ChangeKind = nameof(BotComponentCollection)
    };

    private static ImmutableArray<BotComponentCollection> GetComponentCollectionsOrEmpty(BotDefinition? definition) => definition == null || definition.ComponentCollections.IsDefault ? ImmutableArray<BotComponentCollection>.Empty : definition.ComponentCollections;

    private static bool IsComponentCollectionOwned(DefinitionBase snapshot, BotComponentBase component) => snapshot is BotDefinition && component.ParentBotComponentCollectionId.HasValue;

    private static DefinitionBase DeduplicateComponentCollections(DefinitionBase definition)
    {
        if (definition is not BotDefinition bot || bot.ComponentCollections.IsDefaultOrEmpty)
        {
            return definition;
        }

        var lastIndexBySchemaName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < bot.ComponentCollections.Length; index++)
        {
            var schemaName = bot.ComponentCollections[index].SchemaName.Value;
            if (!string.IsNullOrWhiteSpace(schemaName))
            {
                lastIndexBySchemaName[schemaName] = index;
            }
        }

        var deduplicated = new List<BotComponentCollection>();
        for (var index = 0; index < bot.ComponentCollections.Length; index++)
        {
            var schemaName = bot.ComponentCollections[index].SchemaName.Value;
            if (string.IsNullOrWhiteSpace(schemaName) || lastIndexBySchemaName[schemaName] == index)
            {
                deduplicated.Add(bot.ComponentCollections[index]);
            }
        }

        return deduplicated.Count == bot.ComponentCollections.Length ? definition : bot.WithComponentCollections(deduplicated);
    }

    /// <summary>
    /// CliAgentSyncSupport / Node F: diff connection references against the
    /// cloud-cache snapshot and emit Insert/Update/Delete changes. CLI-only.
    /// </summary>
    /// <remarks>
    /// Delete detection (TDD D32) sources its "present" set by direction:
    /// <list type="bullet">
    /// <item>LOCAL (push) diff (<paramref name="isRemoteChange"/> false):
    /// <paramref name="localDefinition"/> is the post-overlay disk read, and Node E's
    /// overlay preserves cloud-only refs verbatim, so "deleted on disk" never shows up as
    /// missing from the in-memory definition. The disk enumeration
    /// (<see cref="CliAgentConnectionsReader.ListDiskLogicalNames"/>) is the only signal
    /// that surfaces destructive intent, and deletes are gated on isCliLayoutAdopted so a
    /// pre-D1 clone never synthesizes phantom delete intent.</item>
    /// <item>REMOTE (pull) preview (<paramref name="isRemoteChange"/> true):
    /// <paramref name="localDefinition"/> is the cloud-applied snapshot (the NEW cloud
    /// state), so its own ref set is authoritative and local disk must NOT be consulted
    /// (mirrors the env-var handling in <see cref="GetEnvironmentVariableLocalChanges"/>):
    /// a ref in the old cloud cache but absent from the new cloud state is an incoming
    /// remote delete, while a local-only on-disk delete is NOT an incoming remote change.</item>
    /// </list>
    /// </remarks>
    private List<ConnectionReferenceChange> GetCliConnectionReferenceChanges(
        IFileAccessor fileAccessor,
        DefinitionBase localDefinition,
        DefinitionBase cloudSnapshot,
        ImmutableArray<Change>.Builder changes,
        bool isRemoteChange = false)
    {
        var result = new List<ConnectionReferenceChange>();
        var isCliLayoutAdopted = CliAgentBotEntityReader.IsCliLayoutAdopted(fileAccessor);

        // Index cloud refs by logical name (OrdinalIgnoreCase — matches
        // CliAgentConnectionsReader / WriteConnectionReferencesAsync).
        var cloudByName = new Dictionary<string, ConnectionReference>(StringComparer.OrdinalIgnoreCase);
        foreach (var cr in cloudSnapshot.ConnectionReferences)
        {
            if (cr is null || cr.ConnectionReferenceLogicalName.Value is not { Length: > 0 } name)
            {
                continue;
            }
            cloudByName[name] = cr;
        }

        // Local definition is post-overlay (Node E); reflects disk content
        // plus cloud-only refs. Drive Insert/Update from this set.
        var localByName = new Dictionary<string, ConnectionReference>(StringComparer.OrdinalIgnoreCase);
        foreach (var cr in localDefinition.ConnectionReferences)
        {
            if (cr is null || cr.ConnectionReferenceLogicalName.Value is not { Length: > 0 } name)
            {
                continue;
            }
            localByName[name] = cr;
        }

        // Present-name set drives delete detection (a cloud ref absent from this set is
        // treated as deleted). Sourced by direction per TDD D32 - see the method remarks.
        HashSet<string> presentNames;
        bool emitDeletes;
        if (isRemoteChange)
        {
            presentNames = new HashSet<string>(localByName.Keys, StringComparer.OrdinalIgnoreCase);
            emitDeletes = true;
        }
        else
        {
            presentNames = isCliLayoutAdopted
                ? CliAgentConnectionsReader.ListDiskLogicalNames(fileAccessor)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            emitDeletes = isCliLayoutAdopted;
        }

        foreach (var kvp in localByName)
        {
            var name = kvp.Key;
            var local = kvp.Value;

            if (cloudByName.TryGetValue(name, out var cloud))
            {
                var connectorChanged = !string.Equals(
                    local.ConnectorId.Value ?? string.Empty,
                    cloud.ConnectorId.Value ?? string.Empty,
                    StringComparison.Ordinal);
                if (connectorChanged)
                {
                    // Carry forward cloud Id/Version on Update so the
                    // server can apply by Id.
                    var builder = local.ToBuilder();
                    builder.Id = cloud.Id;
                    builder.Version = cloud.Version;
                    result.Add(new ConnectionReferenceUpdate(builder.Build()));
                    changes.Add(new Change
                    {
                        ChangeType = ChangeType.Update,
                        Name = name,
                        Uri = $"{CliAgentConnectionsWriter.InfrastructureConnectionsFolder}/{name}{CliAgentConnectionsWriter.FileExtension}",
                        SchemaName = name,
                        ChangeKind = nameof(ConnectionReference),
                    });
                }
            }
            else
            {
                result.Add(new ConnectionReferenceInsert(local));
                changes.Add(new Change
                {
                    ChangeType = ChangeType.Create,
                    Name = name,
                    Uri = $"{CliAgentConnectionsWriter.InfrastructureConnectionsFolder}/{name}{CliAgentConnectionsWriter.FileExtension}",
                    SchemaName = name,
                    ChangeKind = nameof(ConnectionReference),
                });
            }
        }

        if (!emitDeletes)
        {
            // Pre-D1 local clone (no CLI layout adopted) — never emit destructive delete
            // intent. Remote previews always emit deletes (emitDeletes is forced true).
            return result;
        }

        foreach (var kvp in cloudByName)
        {
            var name = kvp.Key;
            var cloud = kvp.Value;
            if (presentNames.Contains(name))
            {
                continue;
            }
            if (cloud.Id.Value == Guid.Empty)
            {
                // Cloud entry without a server-assigned Id can't be deleted
                // through the changeset (Apply pivots on Id). Skip and log.
                _syncProgress.Report(
                    $"CLI connection reference '{name}' missing from disk but cloud cache has no Id; cannot emit delete.");
                continue;
            }
            result.Add(new ConnectionReferenceDelete(cloud.Id.Value, cloud.Version));
            changes.Add(new Change
            {
                ChangeType = ChangeType.Delete,
                Name = name,
                Uri = $"{CliAgentConnectionsWriter.InfrastructureConnectionsFolder}/{name}{CliAgentConnectionsWriter.FileExtension}",
                SchemaName = name,
                ChangeKind = nameof(ConnectionReference),
            });
        }

        return result;
    }

    private (ImmutableArray<EnvironmentVariableChange>, ImmutableArray<Change>) GetEnvironmentVariableLocalChanges(DefinitionBase localDefinition, DefinitionBase cloudSnapshot, IFileAccessor fileAccessor, bool isRemoteChange = false)
    {
        if (localDefinition.EnvironmentVariables.IsDefaultOrEmpty && cloudSnapshot.EnvironmentVariables.IsDefaultOrEmpty)
        {
            return (ImmutableArray<EnvironmentVariableChange>.Empty, ImmutableArray<Change>.Empty);
        }

        var changes = ImmutableArray.CreateBuilder<Change>();
        var environmentVariableChanges = new List<EnvironmentVariableChange>();
        var projectedFiles = ListEnvironmentVariableFiles(fileAccessor);
        var localEnvironmentVariables = GetEnvironmentVariablesBySchemaName(localDefinition.EnvironmentVariables.Where(environmentVariable => projectedFiles.ContainsKey(environmentVariable.SchemaName.Value) || isRemoteChange && EnvironmentVariableOwnership.IsOwnedBy(environmentVariable.SchemaName.Value, localDefinition)));
        var cloudEnvironmentVariables = GetEnvironmentVariablesBySchemaName(cloudSnapshot.EnvironmentVariables.Where(environmentVariable => EnvironmentVariableOwnership.IsOwnedBy(environmentVariable.SchemaName.Value, cloudSnapshot) || projectedFiles.ContainsKey(environmentVariable.SchemaName.Value)));
        ISet<string>? referencedNames = null;

        foreach (var localEnvironmentVariable in localEnvironmentVariables.Values)
        {
            if (!cloudEnvironmentVariables.TryGetValue(localEnvironmentVariable.SchemaName.Value, out var cloudEnvironmentVariable))
            {
                if (!isRemoteChange && !EnvironmentVariableOwnership.IsOwnedBy(localEnvironmentVariable.SchemaName.Value, localDefinition) && !(referencedNames ??= EnvironmentVariableDependencies.GetReferencedSchemaNames(GetAuthoredComponents(localDefinition), _expressionSyntaxAnalyzer)).Contains(localEnvironmentVariable.SchemaName.Value))
                {
                    continue;
                }

                environmentVariableChanges.Add(new EnvironmentVariableInsert(localEnvironmentVariable));
                changes.Add(CreateEnvironmentVariableChange(ChangeType.Create, localEnvironmentVariable));
            }
            else
            {
                var updatedEnvironmentVariable = isRemoteChange ? localEnvironmentVariable : WithEnvironmentVariableTargetMetadata(localEnvironmentVariable, cloudEnvironmentVariable);
                if (!updatedEnvironmentVariable.Equals(cloudEnvironmentVariable, NodeComparison.Structural))
                {
                    environmentVariableChanges.Add(new EnvironmentVariableUpdate(updatedEnvironmentVariable));
                    changes.Add(CreateEnvironmentVariableChange(ChangeType.Update, updatedEnvironmentVariable));
                }
            }
        }

        IReadOnlyDictionary<string, string>? syncState = null;
        foreach (var cloudEnvironmentVariable in cloudEnvironmentVariables.Values.Where(environmentVariable => !localEnvironmentVariables.ContainsKey(environmentVariable.SchemaName.Value) && (isRemoteChange || !projectedFiles.ContainsKey(environmentVariable.SchemaName.Value) && EnvironmentVariableOwnership.IsOwnedBy(environmentVariable.SchemaName.Value, cloudSnapshot) && IsPendingDelete(environmentVariable, syncState ??= ReadEnvironmentVariablesSyncState(fileAccessor)))))
        {
            environmentVariableChanges.Add(new EnvironmentVariableDelete(cloudEnvironmentVariable.Id, cloudEnvironmentVariable.ValueComponent?.Id ?? default, cloudEnvironmentVariable.Version));
            changes.Add(CreateEnvironmentVariableChange(ChangeType.Delete, cloudEnvironmentVariable));
        }

        return (environmentVariableChanges.ToImmutableArray(), changes.ToImmutable());
    }

    private static Dictionary<string, EnvironmentVariableDefinition> GetEnvironmentVariablesBySchemaName(IEnumerable<EnvironmentVariableDefinition> environmentVariables)
    {
        var environmentVariablesBySchemaName = new Dictionary<string, EnvironmentVariableDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var environmentVariable in environmentVariables)
        {
            environmentVariablesBySchemaName[environmentVariable.SchemaName.Value] = environmentVariable;
        }

        return environmentVariablesBySchemaName;
    }

    private static Change CreateEnvironmentVariableChange(ChangeType changeType, EnvironmentVariableDefinition environmentVariable) => new Change { ChangeType = changeType, Name = environmentVariable.DisplayName ?? environmentVariable.SchemaName.Value, Uri = GetEnvironmentVariablePath(environmentVariable).ToString(), SchemaName = environmentVariable.SchemaName.Value, ChangeKind = BotElementKind.EnvironmentVariableDefinition.ToString() };

    private static EnvironmentVariableDefinition WithEnvironmentVariableTargetMetadata(EnvironmentVariableDefinition environmentVariable, EnvironmentVariableDefinition targetEnvironmentVariable) => WithEnvironmentVariableTargetMetadata(environmentVariable, targetEnvironmentVariable.Id, targetEnvironmentVariable.Version, targetEnvironmentVariable.ValueComponent?.Id ?? default, targetEnvironmentVariable.ValueComponent?.Version ?? 0);

    private static bool HasSameContent(EnvironmentVariableDefinition environmentVariable, EnvironmentVariableDefinition cloudEnvironmentVariable) => WithEnvironmentVariableTargetMetadata(environmentVariable, cloudEnvironmentVariable).Equals(cloudEnvironmentVariable, NodeComparison.Structural);

    private static EnvironmentVariableDefinition WithEnvironmentVariableTargetMetadata(EnvironmentVariableDefinition environmentVariable, EnvironmentVariableDefinitionId definitionId, long version, EnvironmentVariableValueId valueId, long valueVersion)
    {
        var builder = environmentVariable.ToBuilder();
        builder.Id = definitionId;
        builder.Version = version;
        if (environmentVariable.ValueComponent is { } valueComponent)
        {
            var valueBuilder = valueComponent.ToBuilder();
            valueBuilder.Id = valueId;
            valueBuilder.DefinitionId = definitionId;
            valueBuilder.Version = valueVersion;
            builder.ValueComponent = valueBuilder.Build();
        }

        return builder.Build();
    }

    private static string NormalizeString(string? value) => value is null || string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim().Trim('"').Replace("\r\n", "\n").Replace("\r", "\n");
        
    /// <summary>
    /// True when one <c>mcs.metadata</c> field (display name or description) is unchanged against the
    /// cloud cache.
    /// </summary>
    /// <param name="metadata">Value carried by the component being compared.</param>
    /// <param name="cached">Value recorded in the cloud cache.</param>
    /// <param name="isRemoteChange">
    /// When false the candidate is a locally read component, whose header the reader may not have
    /// populated, so a blank local value is treated as "not stated" rather than as a change.
    /// </param>
    private static bool IsMetadataUnchanged(string? metadata, string? cached, bool isRemoteChange)
    {
        if (!isRemoteChange && string.IsNullOrWhiteSpace(metadata))
        {
            return true;
        }

        return NormalizeString(metadata) == NormalizeString(cached);
    }

    private static bool HasSameMetadata(BotComponentBase component, BotComponentBase other, bool isRemoteChange) => IsMetadataUnchanged(component.DisplayName, other.DisplayName, isRemoteChange) && IsMetadataUnchanged(component.Description, other.Description, isRemoteChange);

    private static bool IsRootAgentMetadata(BotComponentBase localComponent, string componentUri, bool isRemoteChange)
        => !isRemoteChange
            && localComponent is GptComponent gptComponent
            && (gptComponent.Metadata is null || gptComponent.Metadata.Equals(new GptComponentMetadata(), NodeComparison.Structural))
            && string.Equals(componentUri, TopAgentPath.ToString(), StringComparison.OrdinalIgnoreCase);

    private string? GetMcsYaml(BotElement? element)
    {
        if (element == null)
        {
            return null;
        }

        using var sw = new StringWriter();
        if (element is BotComponentBase component)
        {
            if (component.RootElement != null)
            {
                CodeSerializer.Serialize(sw, component.RootElement);
            }
        }
        else
        {
            CodeSerializer.Serialize(sw, element);
        }

        return sw.ToString();
    }

    private class ComponentWriter : BotComponentChangeVisitor
    {
        // ! Set by the ComponentWriter object initializer before visiting changes.
        public IFileAccessor FileAccessor { get; init; } = null!;

        // ! Set by the ComponentWriter object initializer before visiting changes.
        public DefinitionBase Definition { get; init; } = null!;

        public DefinitionBase? PathGroundingDefinition { get; init; }

        // ! Set by the ComponentWriter object initializer before visiting changes.
        public IComponentPathResolver PathResolver { get; init; } = null!;

        public ISyncProgress? SyncProgress { get; init; }

        public IReadOnlyDictionary<string, string> ComponentFolderOverrides { get; init; } = ImmutableDictionary<string, string>.Empty;

        public override void Visit(UnknownBotComponentChange item)
        {
            // ignore unknown changes
        }

        public override void Visit(BotComponentInsert item)
        {
            Write(item.Component);
        }

        public override void Visit(BotComponentUpdate item)
        {
            Write(item.Component);
        }

        public override void Visit(BotComponentDelete item)
        {
            // handle delete separately
        }

        // Write (for insert/update).
        internal void Write(BotComponentBase? botComponent)
        {
            if (botComponent == null)
            {
                return;
            }

            if (!botComponent.Id.HasValue)
            {
                // Fail now, because this would cause VerifiedGetBotComponentById
                // to return the wrong component!
                throw new InvalidOperationException($"Component is missing Id: {botComponent.SchemaNameString}");
            }

            // Bot definitions from the PvaChangeSet are orphaned and not in a BotDefinition.
            // Need the BotDef to do things like compute file path.
            // Use TryGet instead of VerifiedGet to avoid crash when a component type
            // (e.g., SkillComponent in batch push) isn't properly round-tripped through
            // ApplyChanges or deserialization.
            if (!Definition.TryGetBotComponentById(botComponent.Id, out var groundedComponent))
            {
                SyncProgress?.Report($"Skipping component {botComponent.SchemaNameString}: not found in definition after ApplyChanges (Id: {botComponent.Id})");
                return;
            }

            // CLI and classic both fall through to the single tail: the
            // shape-aware PathResolver.GetComponentPath (TDD D20/D30 derives the
            // authoring shape from Definition.Entity) routes CLI components to
            // the three-layer .mcs.yml paths and classic components to their
            // classic locations, and SerializeAsMcsYml emits the full component
            // body (with mcs.metadata) at that path. The hand-coded CliAgent*
            // writer dispatch (bare-dialog .yaml bodies) is retired (Node Q).
            var path = ApplyComponentFolderOverride(new AgentFilePath(PathResolver.GetComponentPath(groundedComponent, PathGroundingDefinition ?? Definition)), groundedComponent, PathGroundingDefinition ?? Definition, ComponentFolderOverrides);
            var groundingDefinition = PathGroundingDefinition ?? Definition;

            if (SkillBodyProjection.IsImplicitManifest(groundedComponent, groundingDefinition))
            {
                return;
            }

            if (SkillBodyProjection.TryGetManifestWrite(groundedComponent, path, out var manifestPath, out var manifestText))
            {
                using var manifestStream = FileAccessor.OpenWrite(manifestPath);
                using var manifestWriter = new StreamWriter(manifestStream);
                manifestWriter.Write(manifestText);
            }

            var body = McsComponentBodyWriter.Serialize(SkillBodyProjection.PrepareForWrite(NormalizeForMcsYml(groundedComponent), path), SkillBodyProjection.GetBodyMetadata(groundedComponent, groundingDefinition, path));

            using (var stream = FileAccessor.OpenWrite(path))
            using (var textWriter = new StreamWriter(stream))
            {
                textWriter.Write(body);
            }
        }

        private static BotComponentBase NormalizeForMcsYml(BotComponentBase component)
        {
            if (component is not DialogComponent dialogComponent || dialogComponent.Dialog is not InlineAgentSkill)
            {
                return component;
            }

            if (string.IsNullOrWhiteSpace(component.DisplayName) && string.IsNullOrWhiteSpace(component.Description))
            {
                return component;
            }

            using var probe = new StringWriter();
            CodeSerializer.SerializeAsMcsYml(probe, component);
            if (probe.ToString().Contains("mcs.metadata:", StringComparison.Ordinal))
            {
                return component;
            }

            try
            {
                string json;
                using (YamlSerializationContext.UseYamlPassThroughSerializationContext())
                {
                    json = JsonSerializer.Serialize<DefinitionBase>(new BotDefinition().WithComponents(ImmutableArray.Create((BotComponentBase)component)), ElementSerializer.CreateOptions());
                }

                DefinitionBase? roundTripped;
                using (YamlSerializationContext.UseYamlPassThroughSerializationContext())
                {
                    roundTripped = JsonSerializer.Deserialize<DefinitionBase>(json, ElementSerializer.CreateOptions());
                }

                return roundTripped?.Components.SingleOrDefault() ?? component;
            }
            catch (JsonException)
            {
                return component;
            }
        }
    }

    public virtual async Task<(ImmutableArray<WorkflowResponse>, CloudFlowMetadata)> UpsertWorkflowForAgentAsync(DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, Guid? agentId, CancellationToken cancellationToken, WorkflowActivationMode activationMode = WorkflowActivationMode.PreserveSavedState)
    {
        var workflows = new List<WorkflowMetadata>();
        var uploads = Array.Empty<AgentWorkflowUpload>();
        var connectionReferences = ImmutableArray<ConnectionReference>.Empty;

        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var cloudSnapshot = ReadCloudCacheSnapshot(fileAccessor, allowMissing: true);
        var cachedWorkflowClientData = new Dictionary<Guid, string>();
        var cachedWorkflowMetadata = new Dictionary<Guid, string>();
        if (cloudSnapshot?.Flows != null)
        {
            foreach (var flow in cloudSnapshot.Flows)
            {
                cachedWorkflowClientData[flow.WorkflowId.Value] = GetClientData(flow);
                cachedWorkflowMetadata[flow.WorkflowId.Value] = GetWorkflowMetadata(flow);
            }
        }

        {
            var workflowsToUpload = new List<WorkflowMetadata>();
            var workflowMetadataRelativePaths = new Dictionary<Guid, string>();

            foreach (var workflowFolder in EnumerateComponentFolders(fileAccessor, WorkflowFolder))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var workflowName = GetComponentFolderName(workflowFolder);
                var workflowId = WorkflowWorkspace.WorkflowIdOf(workflowName);

                if (workflowId == null)
                {
                    continue;
                }

                var jsonPath = new AgentFilePath($"{workflowFolder}/workflow.json");
                var metadataPath = new AgentFilePath($"{workflowFolder}/metadata.yml");
                if (!fileAccessor.Exists(jsonPath) || !fileAccessor.Exists(metadataPath))
                {
                    continue;
                }

                var workflowUploadSize = GetFileSize(fileAccessor, jsonPath) + GetFileSize(fileAccessor, metadataPath);
                if (workflowUploadSize > MaxWorkflowUploadSizeBytes)
                {
                    _syncProgress.Report($"Workflow '{workflowName}' exceeded the upload size limit of 125MB and will be skipped.");
                    continue;
                }

                var clientDataJson = await fileAccessor.ReadStringAsync(jsonPath, cancellationToken).ConfigureAwait(false);
                var metadata = await ReadWorkflowMetadataAsync(fileAccessor, metadataPath, cancellationToken).ConfigureAwait(false);
                metadata.ClientData = clientDataJson;
                workflows.Add(metadata);
                workflowMetadataRelativePaths[metadata.WorkflowId] = $"{WorkflowFolder}/{workflowName}/metadata.yml";

                _ = GetFlowDefinition(metadata);

                var hasConnectionReferences = WorkflowActivationPlanner.HasConnectionReferences(metadata);

                if (activationMode != WorkflowActivationMode.ActivateWhenConnectionsBound
                    && !(activationMode == WorkflowActivationMode.DraftWhenConnectionReferencesExist && hasConnectionReferences)
                    && cachedWorkflowClientData.TryGetValue(workflowId.Value, out var cachedClientData)
                    && string.Equals(cachedClientData, WorkflowDefinitionFile.Format(clientDataJson), StringComparison.Ordinal)
                    && cachedWorkflowMetadata.TryGetValue(workflowId.Value, out var cachedMetadata)
                    && McsYamlComparer.DocumentsMatch(cachedMetadata, NormalizeWorkflowMetadata(metadata)))
                {
                    continue;
                }

                workflowsToUpload.Add(metadata);
            }

            var downgradedWorkflows = (IReadOnlyList<WorkflowMetadata>)Array.Empty<WorkflowMetadata>();
            if (activationMode == WorkflowActivationMode.ActivateWhenConnectionsBound)
            {
                if (workflowsToUpload.Count > 0)
                {
                    await ApplyConnectionAwareWorkflowStateAsync(workflowsToUpload, dataverseClient, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (activationMode == WorkflowActivationMode.DraftWhenConnectionReferencesExist)
            {
                downgradedWorkflows = DraftConnectionReferenceWorkflows(workflowsToUpload);
            }
            else if (activationMode == WorkflowActivationMode.DraftWhenConnectionsUnbound)
            {
                downgradedWorkflows = await WorkflowActivationPlanner.DraftUnboundActivationsAsync(workflowsToUpload, dataverseClient, cancellationToken).ConfigureAwait(false);
            }

            uploads = await UploadAgentWorkflowsAsync(workflowsToUpload, dataverseClient, agentId, cancellationToken).ConfigureAwait(false);

            var uploadedWorkflowIds = new HashSet<Guid>(uploads.Where(upload => upload.Succeeded).Select(upload => upload.Workflow.WorkflowId));

            WriteWorkflowDraftStateToDisk(workspaceFolder, downgradedWorkflows.Where(workflow => uploadedWorkflowIds.Contains(workflow.WorkflowId)).ToList(), workflowMetadataRelativePaths);

            connectionReferences = await GetConnectionReferenceFromLogicalNamesAsync(GetConnectionReferenceLogicalNamesFromFlows(workflows), dataverseClient, cancellationToken).ConfigureAwait(false);
        }

        return (uploads.Select(upload => upload.Response).ToImmutableArray(), new CloudFlowMetadata
        {
            Workflows = uploads.Select(upload => upload.ServiceCopy).OfType<WorkflowMetadata>().Aggregate(cloudSnapshot?.Flows is { IsDefault: false } cachedFlows ? cachedFlows : ImmutableArray<CloudFlowDefinition>.Empty, (flows, serviceCopy) => StandaloneWorkflowCache.WithFlow(flows, serviceCopy.WorkflowId, GetFlowDefinition(serviceCopy).Item1)),
            ConnectionReferences = connectionReferences
        });
    }

    private static async Task<AgentWorkflowUpload[]> UploadAgentWorkflowsAsync(List<WorkflowMetadata> workflows, ISyncDataverseClient dataverseClient, Guid? agentId, CancellationToken cancellationToken)
    {
        var uploads = new AgentWorkflowUpload[workflows.Count];

#if NETSTANDARD2_0
        for (var index = 0; index < workflows.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            uploads[index] = await UploadAgentWorkflowAsync(workflows[index], dataverseClient, agentId, cancellationToken).ConfigureAwait(false);
        }
#else
        await Parallel.ForEachAsync(Enumerable.Range(0, workflows.Count), new ParallelOptions { MaxDegreeOfParallelism = MaxParallelSyncOperations, CancellationToken = cancellationToken }, async (index, uploadCancellation) => uploads[index] = await UploadAgentWorkflowAsync(workflows[index], dataverseClient, agentId, uploadCancellation).ConfigureAwait(false)).ConfigureAwait(false);
#endif

        return uploads;
    }

    private static async Task<AgentWorkflowUpload> UploadAgentWorkflowAsync(WorkflowMetadata workflow, ISyncDataverseClient dataverseClient, Guid? agentId, CancellationToken cancellationToken)
    {
        var response = await dataverseClient.UpdateWorkflowAsync(agentId, workflow, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(response.ErrorMessage))
        {
            return new AgentWorkflowUpload(workflow, response, null);
        }

        return new AgentWorkflowUpload(workflow, response, response.StoredWorkflow?.WorkflowId == workflow.WorkflowId ? response.StoredWorkflow : dataverseClient is IStandaloneWorkflowDataverseClient reader ? await reader.GetWorkflowAsync(workflow.WorkflowId, cancellationToken).ConfigureAwait(false) : null);
    }

    private sealed record AgentWorkflowUpload(WorkflowMetadata Workflow, WorkflowResponse Response, WorkflowMetadata? ServiceCopy)
    {
        public bool Succeeded => string.IsNullOrEmpty(Response.ErrorMessage);
    }

    private static IReadOnlyList<WorkflowMetadata> DraftConnectionReferenceWorkflows(IEnumerable<WorkflowMetadata> workflows)
    {
        var downgraded = new List<WorkflowMetadata>();
        foreach (var workflow in workflows)
        {
            if (!WorkflowActivationPlanner.HasConnectionReferences(workflow))
            {
                continue;
            }

            if (workflow.StateCode == 1)
            {
                downgraded.Add(workflow);
            }

            workflow.StateCode = 0;
            workflow.StatusCode = 1;
        }

        return downgraded;
    }

    private static async Task ApplyConnectionAwareWorkflowStateAsync(
        List<WorkflowMetadata> workflows,
        ISyncDataverseClient dataverseClient,
        CancellationToken cancellationToken)
        => await WorkflowActivationPlanner.ActivateWhenBoundAsync(workflows, dataverseClient, cancellationToken).ConfigureAwait(false);

    private void WriteWorkflowDraftStateToDisk(DirectoryPath workspaceFolder, IReadOnlyList<WorkflowMetadata> downgradedWorkflows, IReadOnlyDictionary<Guid, string> metadataRelativePaths)
    {
        foreach (var workflow in downgradedWorkflows)
        {
            if (metadataRelativePaths.TryGetValue(workflow.WorkflowId, out var metadataPath))
            {
                UpdateWorkflowStateInMetadata(workspaceFolder, metadataPath, activate: false);
            }
        }
    }

    private bool IsRetargetInProgress(IFileAccessor fileAccessor) => fileAccessor.Exists(RetargetBackupPath);

    private void DeleteLocalComponentFolders(IFileAccessor fileAccessor, IEnumerable<string> folderPaths)
    {
        if (IsRetargetInProgress(fileAccessor))
        {
            return;
        }

        foreach (var folderPath in folderPaths)
        {
            WorkspaceFolders.Remove(fileAccessor, folderPath);
        }
    }

    private static IEnumerable<string> EnumerateComponentFolders(IFileAccessor fileAccessor, string relativeRoot)
    {
        var prefix = relativeRoot + "/";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in fileAccessor.ListFiles(relativeRoot))
        {
            var rel = file.ToString();
            if (!rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rest = rel.Substring(prefix.Length);
            var slash = rest.IndexOf('/');
            if (slash < 0)
            {
                continue;
            }

            var folder = prefix + rest.Substring(0, slash);
            if (seen.Add(folder))
            {
                yield return folder;
            }
        }
    }

    private static string GetComponentFolderName(string relativeFolder)
    {
        var slash = relativeFolder.LastIndexOf('/');
        return slash < 0 ? relativeFolder : relativeFolder.Substring(slash + 1);
    }

    private static long GetFileSize(IFileAccessor fileAccessor, AgentFilePath path)
    {
        using var stream = fileAccessor.OpenRead(path);
        return GetStreamLength(stream);
    }

    private static long GetStreamLength(Stream stream)
    {
        if (stream.CanSeek)
        {
            return stream.Length;
        }

        var buffer = new byte[DefaultCopyBufferSize];
        long total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
        }

        return total;
    }

    internal static void MoveComponentFolder(IFileAccessor fileAccessor, string sourceFolder, string targetFolder)
    {
        var sourcePrefix = sourceFolder + "/";
        var targetPrefix = targetFolder + "/";
        var sourceFiles = fileAccessor.ListFiles(sourceFolder).Where(file => file.ToString().StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase)).ToList();
        var preservedPrefix = targetFolder + ".move." + Guid.NewGuid().ToString("N") + "/";
        var preserved = new List<(AgentFilePath Original, AgentFilePath Preserved)>();
        var moved = new List<(AgentFilePath Source, AgentFilePath Target)>(sourceFiles.Count);

        try
        {
            foreach (var file in fileAccessor.ListFiles(targetFolder).Where(file => file.ToString().StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                var preservedPath = new AgentFilePath(preservedPrefix + file.ToString().Substring(targetPrefix.Length));
                fileAccessor.Replace(file, preservedPath);
                preserved.Add((file, preservedPath));
            }

            foreach (var file in sourceFiles)
            {
                var target = new AgentFilePath(targetPrefix + file.ToString().Substring(sourcePrefix.Length));
                fileAccessor.Replace(file, target);
                moved.Add((file, target));
            }
        }
        catch
        {
            RollbackComponentFolderMove(fileAccessor, moved, preserved, preservedPrefix);
            throw;
        }

        foreach (var entry in preserved)
        {
            fileAccessor.Delete(entry.Preserved);
        }

        if (preserved.Count > 0)
        {
            fileAccessor.DeleteDirectory(new AgentFilePath(preservedPrefix.TrimEnd('/')));
        }

        fileAccessor.DeleteDirectory(new AgentFilePath(sourceFolder));
    }

    private static void RollbackComponentFolderMove(IFileAccessor fileAccessor, List<(AgentFilePath Source, AgentFilePath Target)> moved, List<(AgentFilePath Original, AgentFilePath Preserved)> preserved, string preservedPrefix)
    {
        for (var index = moved.Count - 1; index >= 0; index--)
        {
            TryAccessorOperation(() => fileAccessor.Replace(moved[index].Target, moved[index].Source));
        }

        foreach (var entry in preserved)
        {
            TryAccessorOperation(() => fileAccessor.Replace(entry.Preserved, entry.Original));
        }

        var unrestored = fileAccessor.ListFiles().Any(file => file.ToString().StartsWith(preservedPrefix, StringComparison.OrdinalIgnoreCase));
        if (!unrestored)
        {
            TryAccessorOperation(() => fileAccessor.DeleteDirectory(new AgentFilePath(preservedPrefix.TrimEnd('/'))));
        }
    }

    private static void TryAccessorOperation(Action accessorOperation)
    {
        try
        {
            accessorOperation();
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or FileNotFoundException)
        {
        }
    }

    public async Task<CloudFlowMetadata> GetWorkflowsAsync(DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, IFileAccessor fileAccessor, CancellationToken cancellationToken)
    {
        var cloudFlowDefinitions = new List<CloudFlowDefinition>();
        var workflows = new List<WorkflowMetadata>();
        var connectionReferences = ImmutableArray<ConnectionReference>.Empty;
        var succeeded = true;

        try
        {
            var remote = await dataverseClient.DownloadAllWorkflowsForAgentAsync(syncInfo, cancellationToken).ConfigureAwait(false);
            var existingFolders = new Dictionary<Guid, string>();
            var cachedWorkflowIds = (ReadCloudCacheSnapshot(fileAccessor, allowMissing: true)?.Flows ?? ImmutableArray<CloudFlowDefinition>.Empty)
                .Select(flow => flow.WorkflowId.Value)
                .ToHashSet();

            foreach (var folder in EnumerateComponentFolders(fileAccessor, WorkflowFolder))
            {
                var workflowId = WorkflowWorkspace.WorkflowIdOf(GetComponentFolderName(folder));
                if (workflowId.HasValue)
                {
                    existingFolders[workflowId.Value] = folder;
                }
            }

            if (remote is null || remote.Length == 0)
            {
                DeleteLocalComponentFolders(fileAccessor, existingFolders.Where(folder => cachedWorkflowIds.Contains(folder.Key)).Select(folder => folder.Value));

                return new CloudFlowMetadata
                {
                    Workflows = ImmutableArray<CloudFlowDefinition>.Empty,
                    ConnectionReferences = ImmutableArray<ConnectionReference>.Empty
                };
            }

            foreach (var workflow in remote)
            {
                cancellationToken.ThrowIfCancellationRequested();

                workflows.Add(workflow);

                var (definition, _) = GetFlowDefinition(workflow);
                cloudFlowDefinitions.Add(definition);
                var folderPath = WorkflowWorkspace.RelativeFolderFor(workflow.Name, workflow.WorkflowId);

                if (existingFolders.TryGetValue(workflow.WorkflowId, out var existingFolderPath))
                {
                    if (!string.Equals(existingFolderPath, folderPath, StringComparison.OrdinalIgnoreCase))
                    {
                        MoveComponentFolder(fileAccessor, existingFolderPath, folderPath);
                    }
                    existingFolders[workflow.WorkflowId] = folderPath;
                }
                else
                {
                    existingFolders[workflow.WorkflowId] = folderPath;
                }

                if (workflow.ClientData is { } clientData && !string.IsNullOrWhiteSpace(clientData))
                {
                    using var jsonDoc = JsonDocument.Parse(clientData);

                    await WriteFileIfChangedAsync(fileAccessor, new AgentFilePath($"{folderPath}/workflow.json"), JsonSerializer.Serialize(jsonDoc.RootElement, IndentedJsonOptions), cancellationToken).ConfigureAwait(false);
                    await WriteFileIfChangedAsync(fileAccessor, new AgentFilePath($"{folderPath}/metadata.yml"), WorkflowMetadataFile.Write(workflow), cancellationToken).ConfigureAwait(false);
                }
            }

            connectionReferences = await GetConnectionReferenceFromLogicalNamesAsync(GetConnectionReferenceLogicalNamesFromFlows(workflows), dataverseClient, cancellationToken).ConfigureAwait(false);

            // Remove local workflow if cloud workflow is removed.
            var existingWorkflowIds = existingFolders.Keys.ToHashSet();
            var cloudWorkflowIds = new HashSet<Guid>(cloudFlowDefinitions.Select(w => w.WorkflowId.Value));
            var workflowsToDelete = existingWorkflowIds.Intersect(cachedWorkflowIds).Except(cloudWorkflowIds);

            DeleteLocalComponentFolders(fileAccessor, workflowsToDelete.Where(existingFolders.ContainsKey).Select(id => existingFolders[id]));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            succeeded = false;
            _syncProgress.Report($"Failed to download workflows for agent {syncInfo.AgentId}. Exception: {ex.Message}");
        }

        return new CloudFlowMetadata
        {
            Workflows = cloudFlowDefinitions.ToImmutableArray(),
            ConnectionReferences = connectionReferences,
            Succeeded = succeeded
        };
    }

    public virtual Task<ImmutableArray<AIPromptMetadata>> GetAIPromptsAsync(DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, IFileAccessor fileAccessor, CancellationToken cancellationToken)
        => GetAIPromptsCoreAsync(workspaceFolder, dataverseClient, syncInfo, fileAccessor, knownAiModelIds: null, cancellationToken);

    private async Task<ImmutableArray<AIPromptMetadata>> GetAIPromptsCoreAsync(DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, IFileAccessor fileAccessor, IReadOnlyCollection<Guid>? knownAiModelIds, CancellationToken cancellationToken, bool preserveLocalChanges = false)
    {
        var prompts = ImmutableArray.CreateBuilder<AIPromptMetadata>();

        try
        {
            var remotePrompts = knownAiModelIds != null
                ? await dataverseClient.DownloadAIPromptsByModelIdsAsync(knownAiModelIds, cancellationToken).ConfigureAwait(false)
                : await dataverseClient.DownloadAllAIPromptsForAgentAsync(syncInfo, cancellationToken).ConfigureAwait(false);
            var preservedPromptIds = preserveLocalChanges ? (await ReadLocalPromptsAsync(fileAccessor, cancellationToken).ConfigureAwait(false)).Where(localPrompt => localPrompt.Snapshot.IsChangedLocally).Select(localPrompt => localPrompt.Snapshot.Id).ToHashSet() : new HashSet<Guid>();
            var existingFolders = MapComponentFoldersById(fileAccessor, AiPromptLayout.FolderName).Where(existingFolder => !preservedPromptIds.Contains(existingFolder.Key)).ToDictionary(existingFolder => existingFolder.Key, existingFolder => existingFolder.Value);

            if (remotePrompts == null || remotePrompts.Length == 0)
            {
                DeleteLocalComponentFolders(fileAccessor, existingFolders.Values);
                RecordPromptBaselines(fileAccessor, Array.Empty<PromptFolderContent>(), replaceAll: !preserveLocalChanges);

                return ImmutableArray<AIPromptMetadata>.Empty;
            }

            var serverContents = new List<PromptFolderContent>();

            foreach (var prompt in remotePrompts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                prompts.Add(prompt);

                if (prompt.IsUnreadableReferencePlaceholder || preservedPromptIds.Contains(prompt.AIModelId))
                {
                    continue;
                }

                var content = ProjectPromptFolder(prompt);
                await WritePromptFolderAsync(fileAccessor, content, existingFolders, cancellationToken).ConfigureAwait(false);
                serverContents.Add(content);
            }

            var remoteIds = remotePrompts
                .Where(prompt => !prompt.IsUnreadableReferencePlaceholder)
                .Select(prompt => prompt.AIModelId)
                .ToHashSet();
            DeleteLocalComponentFolders(fileAccessor, existingFolders.Where(existingFolder => !remoteIds.Contains(existingFolder.Key)).Select(existingFolder => existingFolder.Value));

            RecordPromptBaselines(fileAccessor, serverContents, replaceAll: !preserveLocalChanges);
        }
        catch (Exception ex)
        {
            _syncProgress.Report($"Failed to download AI prompts for agent {syncInfo.AgentId}. Exception: {ex.Message}");
        }

        return prompts.ToImmutable();
    }

    public virtual async Task<(ImmutableArray<AIPromptResponse>, ImmutableArray<AIPromptMetadata>)> UpsertAIPromptsForAgentAsync(DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, Guid? agentId, CancellationToken cancellationToken, bool overwriteRemoteChanges = false)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var localPrompts = await ReadLocalPromptsAsync(fileAccessor, cancellationToken).ConfigureAwait(false);
        var responses = ImmutableArray.CreateBuilder<AIPromptResponse>();
        var writtenPromptIds = new HashSet<Guid>();
        var readCloudCopy = CreateCloudCopyReader(fileAccessor);

        foreach (var localPrompt in localPrompts.Where(localPrompt => localPrompt.Snapshot.IsChangedLocally))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((await DetectLocalAssetChangesAsync(fileAccessor, localPrompt.Snapshot, readCloudCopy, cancellationToken).ConfigureAwait(false)).Count == 0)
            {
                continue;
            }

            var response = (overwriteRemoteChanges ? null : await DescribePromptCloudConflictAsync(dataverseClient, localPrompt, cancellationToken).ConfigureAwait(false)) is { } conflict
                ? new AIPromptResponse { AIModelId = localPrompt.Snapshot.Id, PromptName = localPrompt.Snapshot.Name, ErrorMessage = conflict }
                : await dataverseClient.UpsertAIPromptAsync(agentId, localPrompt.Prompt, cancellationToken).ConfigureAwait(false);
            responses.Add(response);

            if (string.IsNullOrEmpty(response.ErrorMessage))
            {
                writtenPromptIds.Add(localPrompt.Snapshot.Id);
            }
            else
            {
                _syncProgress.Report($"AI prompt '{response.PromptName}' publish failed; error: {response.ErrorMessage}");
            }
        }

        return (responses.ToImmutable(), await RefreshPushedPromptsAsync(fileAccessor, dataverseClient, localPrompts, writtenPromptIds, cancellationToken).ConfigureAwait(false));
    }

    private async Task<ImmutableArray<AIPromptMetadata>> RefreshPushedPromptsAsync(IFileAccessor fileAccessor, ISyncDataverseClient dataverseClient, IReadOnlyList<LocalPrompt> localPrompts, IReadOnlyCollection<Guid> writtenPromptIds, CancellationToken cancellationToken)
    {
        if (localPrompts.Count == 0)
        {
            return ImmutableArray<AIPromptMetadata>.Empty;
        }

        AIPromptMetadata[] serverPrompts;
        try
        {
            serverPrompts = (await dataverseClient.DownloadAIPromptsByModelIdsAsync(localPrompts.Select(localPrompt => localPrompt.Snapshot.Id).Distinct().ToList(), cancellationToken).ConfigureAwait(false) ?? Array.Empty<AIPromptMetadata>()).Where(prompt => !prompt.IsUnreadableReferencePlaceholder).ToArray();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _syncProgress.Report($"Failed to read back pushed AI prompts: {exception.Message}");
            return ImmutableArray<AIPromptMetadata>.Empty;
        }

        var existingFolders = MapComponentFoldersById(fileAccessor, AiPromptLayout.FolderName);
        var serverContents = serverPrompts.Where(prompt => writtenPromptIds.Contains(prompt.AIModelId)).Select(ProjectPromptFolder).ToList();
        foreach (var content in serverContents)
        {
            if (await IsUnchangedSinceReadAsync(fileAccessor, localPrompts.Last(localPrompt => localPrompt.Snapshot.Id == content.Prompt.AIModelId), cancellationToken).ConfigureAwait(false))
            {
                await WritePromptFolderAsync(fileAccessor, content, existingFolders, cancellationToken).ConfigureAwait(false);
            }
        }

        RecordPromptBaselines(fileAccessor, serverContents, replaceAll: false);

        return serverPrompts.ToImmutableArray();
    }

    private static void RecordPromptBaselines(IFileAccessor fileAccessor, IReadOnlyCollection<PromptFolderContent> serverContents, bool replaceAll)
    {
        if (serverContents.Count == 0)
        {
            if (replaceAll)
            {
                fileAccessor.Delete(AiPromptsSyncStatePath);
                fileAccessor.Delete(SyncedAssetKind.AiPrompt.CloudCopyPath);
            }

            return;
        }

        var contentHashes = replaceAll ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : ReadAiPromptSyncState(fileAccessor);
        foreach (var content in serverContents)
        {
            contentHashes[content.Prompt.AIModelId.ToString("N")] = content.ContentHash;
        }

        WriteAiPromptSyncState(fileAccessor, contentHashes);
        RecordCloudCopies(fileAccessor, SyncedAssetKind.AiPrompt, serverContents.Select(content => (content.Prompt.AIModelId, content.Files)).ToList(), replaceAll);
    }

    private async Task<IReadOnlyList<LocalPrompt>> ReadLocalPromptsAsync(IFileAccessor fileAccessor, CancellationToken cancellationToken)
    {
        var localPrompts = new List<LocalPrompt>();
        var baselines = ReadAiPromptSyncState(fileAccessor);

        foreach (var promptFolder in EnumerateComponentFolders(fileAccessor, AiPromptLayout.FolderName))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var aiModelId = ComponentFolderName.ExtractTrailingGuid(GetComponentFolderName(promptFolder));
            if (aiModelId == null || await ReadPromptFilesAsync(fileAccessor, promptFolder, cancellationToken).ConfigureAwait(false) is not { } files)
            {
                continue;
            }

            var (metadataYaml, promptJson) = files;
            AIPromptMetadata prompt;
            try
            {
                prompt = McsYamlObjectMapper.Deserialize<AIPromptMetadata>(metadataYaml) ?? new AIPromptMetadata();
            }
            catch (Exception exception)
            {
                _syncProgress.Report($"Failed to parse {promptFolder}/{AiPromptLayout.MetadataFileName}: {exception.Message}");
                continue;
            }

            prompt.AIModelId = aiModelId.Value;
            if (promptJson != null)
            {
                prompt.CustomConfiguration = AiPromptProjection.BuildCustomConfigurationFromPromptJson(promptJson);
                var promptName = AiPromptProjection.TryReadPromptName(promptJson);
                if (!string.IsNullOrWhiteSpace(promptName))
                {
                    prompt.Name = promptName;
                }
            }

            var baselineHash = baselines.TryGetValue(aiModelId.Value.ToString("N"), out var hash) ? hash : null;
            localPrompts.Add(new LocalPrompt(prompt, new SyncedAssetSnapshot(SyncedAssetKind.AiPrompt, aiModelId.Value, FirstNonBlank(prompt.Name) ?? aiModelId.Value.ToString(), promptFolder, ComputeAiPromptHash(metadataYaml, promptJson), baselineHash, baselineHash, baselineHash)));
        }

        return localPrompts;
    }

    private static async Task<(string MetadataYaml, string? PromptJson)?> ReadPromptFilesAsync(IFileAccessor fileAccessor, string promptFolder, CancellationToken cancellationToken)
    {
        var metadataPath = new AgentFilePath($"{promptFolder}/{AiPromptLayout.MetadataFileName}");
        if (!fileAccessor.Exists(metadataPath))
        {
            return null;
        }

        var promptJsonPath = new AgentFilePath($"{promptFolder}/{AiPromptLayout.PromptFileName}");
        return (await fileAccessor.ReadStringAsync(metadataPath, cancellationToken).ConfigureAwait(false), fileAccessor.Exists(promptJsonPath) ? await fileAccessor.ReadStringAsync(promptJsonPath, cancellationToken).ConfigureAwait(false) : null);
    }

    private static async Task<bool> IsUnchangedSinceReadAsync(IFileAccessor fileAccessor, LocalPrompt localPrompt, CancellationToken cancellationToken) => await ReadPromptFilesAsync(fileAccessor, localPrompt.Snapshot.Folder, cancellationToken).ConfigureAwait(false) is { } files && string.Equals(ComputeAiPromptHash(files.MetadataYaml, files.PromptJson), localPrompt.Snapshot.ContentHash, StringComparison.Ordinal);

    private async Task<ImmutableArray<Change>> GetRemotePromptChangesAsync(IFileAccessor fileAccessor, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
    {
        var localPrompts = await ReadLocalPromptsAsync(fileAccessor, cancellationToken).ConfigureAwait(false);
        if (localPrompts.Count == 0)
        {
            return ImmutableArray<Change>.Empty;
        }

        return SyncedAssetChangeDetector.DetectRemoteChanges(localPrompts.Select(localPrompt => localPrompt.Snapshot), await ReadRemotePromptStatesAsync(dataverseClient, localPrompts.Select(localPrompt => localPrompt.Snapshot.Id).Distinct().ToList(), cancellationToken).ConfigureAwait(false), CreateCloudCopyReader(fileAccessor)).ToImmutableArray();
    }

    private static async Task<string?> DescribePromptCloudConflictAsync(ISyncDataverseClient dataverseClient, LocalPrompt localPrompt, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<Guid, RemoteAssetState> remoteStates;
        try
        {
            remoteStates = await ReadRemotePromptStatesAsync(dataverseClient, new[] { localPrompt.Snapshot.Id }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return $"Could not check whether it changed in the cloud: {exception.Message}";
        }

        var remoteState = remoteStates.TryGetValue(localPrompt.Snapshot.Id, out var state) ? state : null;
        return SyncedAssetChangeDetector.GetRemoteChangeType(localPrompt.Snapshot, remoteState) == null || string.Equals(remoteState?.ContentHash, localPrompt.Snapshot.ContentHash, StringComparison.Ordinal) ? null : "It changed in the cloud since it was last synced. Get the latest changes, or overwrite the cloud copy.";
    }

    private static async Task<IReadOnlyDictionary<Guid, RemoteAssetState>> ReadRemotePromptStatesAsync(ISyncDataverseClient dataverseClient, IReadOnlyCollection<Guid> promptIds, CancellationToken cancellationToken)
    {
        var remoteStates = new Dictionary<Guid, RemoteAssetState>();
        foreach (var serverPrompt in (await dataverseClient.DownloadAIPromptsByModelIdsAsync(promptIds, cancellationToken).ConfigureAwait(false) ?? Array.Empty<AIPromptMetadata>()).Where(serverPrompt => !serverPrompt.IsUnreadableReferencePlaceholder))
        {
            var content = ProjectPromptFolder(serverPrompt);
            remoteStates[serverPrompt.AIModelId] = new RemoteAssetState(content.ContentHash, content.Files, content.ContentHash);
        }

        return remoteStates;
    }

    private static PromptFolderContent ProjectPromptFolder(AIPromptMetadata prompt)
    {
        var metadataYaml = McsYamlObjectMapper.Serialize(prompt);
        var promptJson = prompt.CustomConfiguration is { } customConfiguration && !string.IsNullOrWhiteSpace(customConfiguration) ? BuildPromptJson(prompt.Name, customConfiguration) : null;
        return new PromptFolderContent(prompt, metadataYaml, promptJson, ComputeAiPromptHash(metadataYaml, promptJson));
    }

    private static async Task WritePromptFolderAsync(IFileAccessor fileAccessor, PromptFolderContent content, IDictionary<Guid, string> existingFolders, CancellationToken cancellationToken)
    {
        var folderPath = $"{AiPromptLayout.FolderName}/{SanitizeFolderSegment(content.Prompt.Name ?? string.Empty)}-{content.Prompt.AIModelId}";
        if (existingFolders.TryGetValue(content.Prompt.AIModelId, out var existingFolderPath) && !string.Equals(existingFolderPath, folderPath, StringComparison.OrdinalIgnoreCase))
        {
            MoveComponentFolder(fileAccessor, existingFolderPath, folderPath);
        }

        existingFolders[content.Prompt.AIModelId] = folderPath;
        var promptJsonPath = new AgentFilePath($"{folderPath}/{AiPromptLayout.PromptFileName}");
        if (content.PromptJson != null)
        {
            await WriteFileIfChangedAsync(fileAccessor, promptJsonPath, content.PromptJson, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            fileAccessor.Delete(promptJsonPath);
        }

        await WriteFileIfChangedAsync(fileAccessor, new AgentFilePath($"{folderPath}/{AiPromptLayout.MetadataFileName}"), content.MetadataYaml, cancellationToken).ConfigureAwait(false);
    }

    private static Dictionary<Guid, string> MapComponentFoldersById(IFileAccessor fileAccessor, string relativeRoot)
    {
        var foldersById = new Dictionary<Guid, string>();
        foreach (var folder in EnumerateComponentFolders(fileAccessor, relativeRoot))
        {
            if (ComponentFolderName.ExtractTrailingGuid(GetComponentFolderName(folder)) is Guid id)
            {
                foldersById[id] = folder;
            }
        }

        return foldersById;
    }

    private sealed record LocalPrompt(AIPromptMetadata Prompt, SyncedAssetSnapshot Snapshot);

    private sealed record PromptFolderContent(AIPromptMetadata Prompt, string MetadataYaml, string? PromptJson, string ContentHash)
    {
        internal IReadOnlyDictionary<string, string> Files => SyncedAssetKind.ToFiles(new (string, string?)[] { (AiPromptLayout.MetadataFileName, MetadataYaml), (AiPromptLayout.PromptFileName, PromptJson) });
    }

    /// <summary>
    /// Scans the components of <paramref name="definition"/> for <c>aIModelId</c> references and returns the
    /// distinct AI model ids. Mirrors the server-side data-column scan but uses the local cloud-cache image,
    /// avoiding a full re-download of every component body just to discover referenced AI models.
    /// </summary>
    internal static HashSet<Guid> ExtractAiModelIds(DefinitionBase definition)
    {
        var aiModelIds = new HashSet<Guid>();
        foreach (var component in definition.Components)
        {
            if (component.RootElement == null || IsComponentCollectionOwned(definition, component))
            {
                continue;
            }

            var serializedComponent = CodeSerializer.Serialize(component.RootElement);
            if (string.IsNullOrEmpty(serializedComponent) || serializedComponent.IndexOf("aIModelId", StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            foreach (Match aiModelIdMatch in AiModelIdReferenceRegex.Matches(serializedComponent))
            {
                if (Guid.TryParse(aiModelIdMatch.Groups[1].Value, out var modelId))
                {
                    aiModelIds.Add(modelId);
                }
            }
        }

        return aiModelIds;
    }

    private static ImmutableArray<AIModelDefinition> BuildAIModelDefinitions(ImmutableArray<AIPromptMetadata> prompts)
    {
        if (prompts.IsDefaultOrEmpty)
        {
            return ImmutableArray<AIModelDefinition>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<AIModelDefinition>(prompts.Length);
        foreach (var prompt in prompts)
        {
            if (prompt.AIModelId == Guid.Empty)
            {
                continue;
            }

            builder.Add(AiPromptProjection.Build(prompt.AIModelId, prompt.Name, prompt.CustomConfiguration));
        }
        return builder.ToImmutable();
    }

    private static ImmutableArray<AIModelDefinition> MergeAIModelDefinitionsPreservingExisting(
        DefinitionBase existingSnapshot,
        ImmutableArray<AIModelDefinition> rebuilt)
    {
        var existing = existingSnapshot.AIModelDefinitions;
        if (existing.IsDefaultOrEmpty)
        {
            return rebuilt;
        }

        var rebuiltIds = new HashSet<Guid>();
        foreach (var definition in rebuilt)
        {
            if (definition.Id.HasValue)
            {
                rebuiltIds.Add(definition.Id.Value);
            }
        }

        var merged = rebuilt.ToBuilder();
        foreach (var definition in existing)
        {
            if (definition.Id.HasValue && !rebuiltIds.Contains(definition.Id.Value))
            {
                merged.Add(definition);
            }
        }

        return merged.ToImmutable();
    }

    internal static string SanitizeFolderSegment(string raw)
    {
        return new string(raw.Where(character => !Path.GetInvalidFileNameChars().Contains(character) && !char.IsWhiteSpace(character)).ToArray()).TrimEnd('.', ' ');
    }

    internal static string BuildPromptJson(string? promptName, string rawCustomConfiguration)
    {
        JsonDocument rawDocument;
        try
        {
            rawDocument = JsonDocument.Parse(rawCustomConfiguration);
        }
        catch (JsonException)
        {
            return rawCustomConfiguration;
        }

        using (rawDocument)
        {
            var rootElement = rawDocument.RootElement;
            var result = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);

            if (!string.IsNullOrWhiteSpace(promptName))
            {
                result["name"] = promptName;
            }

            if (rootElement.TryGetProperty("prompt", out var promptArrayElement) && promptArrayElement.ValueKind == JsonValueKind.Array)
            {
                var instructionBuilder = new StringBuilder();
                foreach (var segment in promptArrayElement.EnumerateArray())
                {
                    var segmentType = segment.TryGetProperty("type", out var segmentTypeElement) ? segmentTypeElement.GetString() : null;
                    if (string.Equals(segmentType, "literal", StringComparison.Ordinal))
                    {
                        if (segment.TryGetProperty("text", out var textElement) && textElement.ValueKind == JsonValueKind.String)
                        {
                            instructionBuilder.Append(textElement.GetString());
                        }
                    }
                    else if (string.Equals(segmentType, "inputVariable", StringComparison.Ordinal))
                    {
                        if (segment.TryGetProperty("id", out var inputIdElement) && inputIdElement.ValueKind == JsonValueKind.String)
                        {
                            instructionBuilder.Append("{{").Append(inputIdElement.GetString()).Append("}}");
                        }
                    }
                }

                result["instruction"] = instructionBuilder.ToString();
            }

            if (rootElement.TryGetProperty("modelParameters", out var modelParametersElement) && modelParametersElement.ValueKind == JsonValueKind.Object)
            {
                if (modelParametersElement.TryGetProperty("modelType", out var modelTypeElement) && modelTypeElement.ValueKind == JsonValueKind.String)
                {
                    result["model"] = modelTypeElement.GetString();
                }

                var extraModelParameters = new JsonObject();
                foreach (var parameter in modelParametersElement.EnumerateObject())
                {
                    if (string.Equals(parameter.Name, "modelType", StringComparison.Ordinal)) continue;
                    extraModelParameters[parameter.Name] = JsonNode.Parse(parameter.Value.GetRawText());
                }

                if (extraModelParameters.Count > 0)
                {
                    result["modelParameters"] = extraModelParameters;
                }
            }

            if (rootElement.TryGetProperty("definitions", out var definitionsElement) && definitionsElement.ValueKind == JsonValueKind.Object)
            {
                if (definitionsElement.TryGetProperty("inputs", out var inputsElement))
                {
                    result["inputs"] = JsonNode.Parse(inputsElement.GetRawText());
                }

                if (definitionsElement.TryGetProperty("output", out var outputElement))
                {
                    result["output"] = JsonNode.Parse(outputElement.GetRawText());
                }

                if (definitionsElement.TryGetProperty("formulas", out var formulasElement) && formulasElement.ValueKind == JsonValueKind.Array && formulasElement.GetArrayLength() > 0)
                {
                    result["formulas"] = JsonNode.Parse(formulasElement.GetRawText());
                }

                if (definitionsElement.TryGetProperty("data", out var dataElement) && dataElement.ValueKind == JsonValueKind.Array && dataElement.GetArrayLength() > 0)
                {
                    result["data"] = JsonNode.Parse(dataElement.GetRawText());
                }
            }

            if (rootElement.TryGetProperty("settings", out var settingsElement))
            {
                result["settings"] = JsonNode.Parse(settingsElement.GetRawText());
            }

            if (rootElement.TryGetProperty("version", out var versionElement) && versionElement.ValueKind == JsonValueKind.String)
            {
                result["version"] = versionElement.GetString();
            }

            if (rootElement.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.String)
            {
                var codeText = codeElement.GetString();
                if (!string.IsNullOrEmpty(codeText))
                {
                    result["code"] = codeText;
                }
            }

            if (rootElement.TryGetProperty("signature", out var signatureElement) && signatureElement.ValueKind == JsonValueKind.String)
            {
                var signatureText = signatureElement.GetString();
                if (!string.IsNullOrEmpty(signatureText))
                {
                    result["signature"] = signatureText;
                }
            }

            var resultObject = new JsonObject();
            foreach (var entry in result)
            {
                resultObject[entry.Key] = entry.Value;
            }

            return resultObject.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
    }

    public Task<DefinitionBase> ReadWorkspaceDefinitionAsync(DirectoryPath workspaceFolder, CancellationToken cancellationToken, bool checkKnowledgeFiles = false) => ReadWorkspaceDefinitionAsync(workspaceFolder, cancellationToken, checkKnowledgeFiles, diagnostics: null, validate: true);

    public async Task<AuthoredWorkspace> ReadAuthoredWorkspaceAsync(DirectoryPath workspaceFolder, CancellationToken cancellationToken)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        CliAgentBotEntityReader.ThrowIfUnsupportedHigherLayoutVersion(fileAccessor, "package");
        var cloudSnapshot = ReadCloudCacheSnapshot(fileAccessor, allowMissing: true);
        var baseDefinition = ResolveBaseDefinition(fileAccessor, cloudSnapshot);
        ThrowIfComponentCollection(baseDefinition);
        var environmentVariableFiles = new List<AgentFilePath>();
        var newLocalFileTexts = new Dictionary<string, string>(StringComparer.Ordinal);
        var legacyCliYamlComponentFiles = new List<AgentFilePath>();
        var definition = await ReadWorkspaceDefinitionAsync(workspaceFolder, cancellationToken, checkKnowledgeFiles: true, diagnostics: null, validate: true, baseDefinition: baseDefinition, overlayLayeredConnectionReferences: false, listedEnvironmentVariableFiles: environmentVariableFiles, newLocalFileTexts: newLocalFileTexts, diskSettingsEntity: cloudSnapshot is null ? (baseDefinition as BotDefinition)?.Entity : null, listedLegacyCliYamlComponentFiles: legacyCliYamlComponentFiles).ConfigureAwait(false);
        var workflowFoldersWithoutMetadata = new List<string>();
        var workflowMetadata = await ValidateWorkspaceAsync(fileAccessor, definition, cloudSnapshot, cancellationToken, workflowFoldersWithoutMetadata).ConfigureAwait(false);
        ThrowIfWorkflowIdsAreMissing(workflowMetadata);
        ThrowIfWorkflowFoldersAreIncomplete(fileAccessor, workflowMetadata.Keys, workflowFoldersWithoutMetadata);
        var authoredDefinition = WithCloudOnlyComponentMetadata(fileAccessor, OverlayAuthoredAgentFiles(new PreloadedFileAccessor(fileAccessor, newLocalFileTexts), definition, legacyCliYamlComponentFiles, cancellationToken), cloudSnapshot).WithEnvironmentVariables(GetLocalEnvironmentVariables(definition, environmentVariableFiles)).WithFlows((await ReadWorkflowFoldersAsync(fileAccessor, WorkflowFolder, diagnostics: null, cancellationToken, workflowMetadata).ConfigureAwait(false)).Workflows);
        ThrowIfChildAgentFoldersLackTheirAgentFile(fileAccessor, authoredDefinition, cloudSnapshot);
        return new AuthoredWorkspace(authoredDefinition, ListKnowledgeFiles(fileAccessor, authoredDefinition, cancellationToken));
    }

    private static void ThrowIfComponentCollection(DefinitionBase definition)
    {
        if (definition is BotComponentCollectionDefinition)
        {
            throw new WorkspaceValidationException([new WorkspaceDiagnostic(ComponentCollectionPath.ToString(), "This workspace is a component collection, and packaging reads agent workspaces only.", 0, 0)]);
        }
    }

    private static DefinitionBase OverlayAuthoredAgentFiles(IFileAccessor fileAccessor, DefinitionBase definition, IEnumerable<AgentFilePath> legacyCliYamlComponentFiles, CancellationToken cancellationToken) => OverlayAuthoredEntity(fileAccessor, definition, legacyCliYamlComponentFiles).WithConnectionReferences(ReadAuthoredConnectionReferences(fileAccessor, definition, cancellationToken));

    private static void ThrowIfWorkflowIdsAreMissing(Dictionary<AgentFilePath, WorkflowMetadata> workflowMetadata) => ThrowIfAnyProblem(workflowMetadata.Where(workflow => workflow.Value.WorkflowId == Guid.Empty).Select(workflow => new WorkspaceDiagnostic(workflow.Key.ToString(), "This file must declare its workflow's workflowId. Add it, then try again.", 0, 0)).ToList());

    private static void ThrowIfWorkflowFoldersAreIncomplete(IFileAccessor fileAccessor, IEnumerable<AgentFilePath> workflowMetadataPaths, IEnumerable<string> workflowFoldersWithoutMetadata) => ThrowIfAnyProblem(workflowMetadataPaths.Select(metadataPath => new AgentFilePath($"{metadataPath.ParentDirectoryName.TrimEnd('/')}/{WorkflowWorkspace.DefinitionFileName}")).Where(definitionPath => !fileAccessor.Exists(definitionPath)).Concat(workflowFoldersWithoutMetadata.Where(workflowFolder => fileAccessor.Exists(new AgentFilePath($"{workflowFolder}/{WorkflowWorkspace.DefinitionFileName}"))).Select(workflowFolder => new AgentFilePath($"{workflowFolder}/{WorkflowWorkspace.MetadataFileName}"))).Select(missingPath => new WorkspaceDiagnostic(missingPath.ToString(), "This file is missing from its workflow's folder. Restore it, or delete the folder to remove the workflow.", 0, 0)).ToList());

    private static DefinitionBase OverlayAuthoredEntity(IFileAccessor fileAccessor, DefinitionBase definition, IEnumerable<AgentFilePath> legacyCliYamlComponentFiles)
    {
        if (definition is not BotDefinition { Entity: { } entity } botDefinition)
        {
            return definition;
        }

        if (IsCliAgentEntity(entity))
        {
            CliAgentBotEntityReader.ThrowIfSettingsMissing(fileAccessor);
            ThrowIfAnyProblem(legacyCliYamlComponentFiles.Select(path => new WorkspaceDiagnostic(path.ToString(), "This component file uses an earlier workspace layout whose files are no longer read. Re-clone the agent to move its components to .mcs.yml files.", 0, 0)).ToList());
            return definition;
        }

        return botDefinition.WithEntity(CliAgentBotEntityReader.Overlay(fileAccessor, entity));
    }

    private static ImmutableArray<ConnectionReference> ReadAuthoredConnectionReferences(IFileAccessor fileAccessor, DefinitionBase definition, CancellationToken cancellationToken)
    {
        var layeredConnectionReferenceFiles = ReadLayeredConnectionReferenceFiles(fileAccessor, definition, reportWarning: null, cancellationToken);
        ThrowIfAnyProblem(layeredConnectionReferenceFiles.Where(file => file.ConnectionReference is null).Select(file => new WorkspaceDiagnostic(file.Path.ToString(), "This file must declare exactly one connection reference whose logical name matches the file name. Fix or delete it, then try again.", 0, 0)).ToList());
        return ReadDeclaredConnectionReferencesFromDisk(fileAccessor, layeredConnectionReferenceFiles, ReadAuthoredFlatConnectionReferences);
    }

    private static ImmutableArray<ConnectionReference> ReadAuthoredFlatConnectionReferences(IFileAccessor fileAccessor) => ReadValidatedWorkspaceFile<ConnectionReferencesSourceFile>(fileAccessor, ConnectionReferencesPath) is { ConnectionReferences: { IsDefaultOrEmpty: false } connectionReferences } && connectionReferences.All(connectionReference => !string.IsNullOrEmpty(connectionReference.ConnectionReferenceLogicalName.Value)) ? connectionReferences : throw new WorkspaceValidationException([new WorkspaceDiagnostic(ConnectionReferencesPath.ToString(), "This file must list at least one connection reference under connectionReferences, each with a connectionReferenceLogicalName. Fix it, or delete it to declare none, then try again.", 0, 0)]);

    private static IEnumerable<EnvironmentVariableDefinition> GetLocalEnvironmentVariables(DefinitionBase definition, IEnumerable<AgentFilePath> environmentVariableFiles)
    {
        var projectedFiles = IndexEnvironmentVariableFiles(environmentVariableFiles);
        return definition.EnvironmentVariables.Where(environmentVariable => projectedFiles.ContainsKey(environmentVariable.SchemaName.Value));
    }

    private sealed class PreloadedFileAccessor(IFileAccessor fileAccessor, IReadOnlyDictionary<string, string> preloadedTexts) : IFileAccessor
    {
        public bool Exists(AgentFilePath path) => fileAccessor.Exists(path);

        public Stream OpenRead(AgentFilePath path) => preloadedTexts.TryGetValue(path.ToString(), out var text) ? new MemoryStream(Encoding.UTF8.GetBytes(text), writable: false) : fileAccessor.OpenRead(path);

        public IEnumerable<AgentFilePath> ListFiles(string? relativeFolder = null, string filePattern = "*.*") => fileAccessor.ListFiles(relativeFolder, filePattern);

        public Stream OpenWrite(AgentFilePath path) => throw new NotSupportedException();

        public void Delete(AgentFilePath path) => throw new NotSupportedException();

        public void DeleteDirectory(AgentFilePath path) => throw new NotSupportedException();

        public void CreateHiddenDirectory(AgentFilePath path) => throw new NotSupportedException();

        public void Replace(AgentFilePath sourcePath, AgentFilePath targetPath) => throw new NotSupportedException();
    }

    private DefinitionBase WithCloudOnlyComponentMetadata(IFileAccessor fileAccessor, DefinitionBase definition, DefinitionBase? cloudSnapshot)
    {
        if (cloudSnapshot == null)
        {
            return definition;
        }

        var childAgentIdsByFolderId = GetChildAgentIdsByFolderId(fileAccessor, cloudSnapshot);
        var authoredDefinition = definition.WithComponents(definition.Components.Select(component => WithCloudOnlyMetadata(childAgentIdsByFolderId.TryGetValue(component.ParentBotComponentId, out var childAgentId) ? component.WithParentBotComponentId(childAgentId) : component, cloudSnapshot)));
        ThrowIfDeletedChildAgentsKeepComponents(fileAccessor, authoredDefinition, cloudSnapshot);
        return authoredDefinition;
    }

    private void ThrowIfDeletedChildAgentsKeepComponents(IFileAccessor fileAccessor, DefinitionBase authoredDefinition, DefinitionBase cloudSnapshot)
    {
        var deletedChildAgents = cloudSnapshot.Components.Where(childAgent => childAgent.RootElement is AgentDialog && childAgent.Id.HasValue && !CacheOnlyComponents.IsCacheOnly(childAgent) && !authoredDefinition.TryGetBotComponentById(childAgent.Id, out _) && authoredDefinition.Components.Any(component => component.ParentBotComponentId == childAgent.Id)).ToList();
        if (deletedChildAgents.Count > 0)
        {
            var folderOverrides = BuildComponentFolderOverrides(fileAccessor, cloudSnapshot);
            throw new WorkspaceValidationException(deletedChildAgents.Select(childAgent => new WorkspaceDiagnostic(GetChangeUri(fileAccessor, childAgent, cloudSnapshot, folderOverrides), "This child agent's file was deleted, but its folder still holds components that belong to it. Restore the file, or delete the folder to remove the child agent with its components.", 0, 0)).ToImmutableArray());
        }
    }

    private static void ThrowIfChildAgentFoldersLackTheirAgentFile(IFileAccessor fileAccessor, DefinitionBase authoredDefinition, DefinitionBase? cloudSnapshot)
    {
        var unknownParentIds = authoredDefinition.Components.Select(component => component.ParentBotComponentId).Where(parentId => parentId.HasValue && !authoredDefinition.TryGetBotComponentById(parentId, out _) && cloudSnapshot?.TryGetBotComponentById(parentId, out _) != true).ToHashSet();
        if (unknownParentIds.Count > 0)
        {
            ThrowIfAnyProblem(fileAccessor.ListFiles(ChildAgentLink.AgentsFolderName, "*" + McsFileExtension).Select(path => path.TryGetSubAgentName(out var folderName, out _) ? folderName : null).OfType<string>().Distinct(StringComparer.Ordinal).Where(folderName => unknownParentIds.Contains(new BotComponentId(GetChildAgentFolderComponentId(folderName)))).Select(folderName => new WorkspaceDiagnostic(GetChildAgentDefinitionPath(folderName).ToString(), "This file must define the child agent that owns the other components in its folder. Define it here, or delete the folder to remove those components.", 0, 0)).ToList());
        }
    }

    private static BotComponentBase WithCloudOnlyMetadata(BotComponentBase component, DefinitionBase cloudSnapshot)
    {
        if (!cloudSnapshot.TryGetComponentBySchemaName(component.SchemaNameString, out var cloudComponent))
        {
            return component;
        }

        return cloudComponent is TranslationsComponent translation && component is not TranslationsComponent && component.RootElement is LocalizableContentContainer content
            ? translation.WithContent(content).WithDisplayName(component.DisplayName).WithDescription(component.Description)
            : component.WithState(cloudComponent.State).WithStatus(cloudComponent.Status).WithManagedProperties(cloudComponent.ManagedProperties);
    }

    private Dictionary<BotComponentId, BotComponentId> GetChildAgentIdsByFolderId(IFileAccessor fileAccessor, DefinitionBase cloudSnapshot)
    {
        var folderOverrides = BuildComponentFolderOverrides(fileAccessor, cloudSnapshot, childAgentFolderComparison: StringComparison.Ordinal);
        var childAgentIdsByFolderId = new Dictionary<BotComponentId, BotComponentId>();
        foreach (var childAgent in cloudSnapshot.Components.Where(component => component.RootElement is AgentDialog && component.Id.HasValue))
        {
            if (ResolveOnDiskComponentPath(fileAccessor, GetStickyComponentPath(childAgent, cloudSnapshot, folderOverrides), childAgent, cloudSnapshot).TryGetSubAgentName(out var folderName, out _))
            {
                childAgentIdsByFolderId[new BotComponentId(GetChildAgentFolderComponentId(folderName))] = childAgent.Id;
            }
        }

        return childAgentIdsByFolderId;
    }

    public async Task<(DefinitionBase Definition, ImmutableArray<Change> UnreadableChanges)> ReadWorkspaceDefinitionForDiscardAsync(DirectoryPath workspaceFolder, CancellationToken cancellationToken)
    {
        var diagnostics = new SyncDiagnosticsCollector();
        var definition = await ReadWorkspaceDefinitionAsync(workspaceFolder, cancellationToken, checkKnowledgeFiles: true, diagnostics, validate: false).ConfigureAwait(false);
        return (definition, diagnostics.UnreadableFiles);
    }

    internal async Task<DefinitionBase> ReadWorkspaceDefinitionAsync(DirectoryPath workspaceFolder, CancellationToken cancellationToken, bool checkKnowledgeFiles, SyncDiagnosticsCollector? diagnostics, bool validate, DefinitionBase? baseDefinition = null, bool overlayLayeredConnectionReferences = true, List<AgentFilePath>? listedEnvironmentVariableFiles = null, IDictionary<string, string>? newLocalFileTexts = null, BotEntity? diskSettingsEntity = null, List<AgentFilePath>? listedLegacyCliYamlComponentFiles = null)
    {
        var readDiagnostics = new List<WorkspaceDiagnostic>();
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var definition = ResolveBaseDefinition(fileAccessor, baseDefinition ?? ReadCloudCacheSnapshot(fileAccessor, allowMissing: true));

        // CliAgentSyncSupport / Node E: compute kind ONCE per read so every
        // per-component decision uses the same discriminator. Mirrors the
        // single-chokepoint pattern from UpdateWorkspaceDirectoryAsync, routed
        // through the shared AgentClassifier (PRD R1).
        var isCliAgent = definition is BotDefinition botForKind
                         && botForKind.Entity != null
                         && IsCliAgentEntity(botForKind.Entity);

        // CliAgentSyncSupport / Node F: "CLI layout adopted" gate. Used to
        // gate destructive per-component / connection-reference delete
        // detection later in this method, and (transitively) in
        // GetLocalChanges. Computed once here. Note: this is the agent.yaml
        // exists check — stronger than per-route IsActive signals
        // (because deleting the only file in a route would disable the
        // per-route signal).
        var isCliLayoutAdopted = isCliAgent && CliAgentBotEntityReader.IsCliLayoutAdopted(fileAccessor);

        // CliAgentSyncSupport / Node Q (D30, old-layout-no-nuke): the workspace has
        // adopted the new .mcs.yml component layout when it is a CLI agent with the
        // settings.mcs.yml entity present AND no legacy bare-body .yaml component
        // files linger in the three-layer folders. Only then may a missing
        // component file be interpreted as a user delete; an old-layout workspace
        // (whose components are .yaml, written by pre-Q code) must instead preserve
        // the cloud cache so the new reader never synthesizes a phantom delete.
        listedLegacyCliYamlComponentFiles?.AddRange(isCliLayoutAdopted ? EnumerateLegacyCliYamlComponentFiles(fileAccessor) : []);
        var cliNewLayoutAdopted = isCliLayoutAdopted && !(listedLegacyCliYamlComponentFiles ?? EnumerateLegacyCliYamlComponentFiles(fileAccessor)).Any();

        // CliAgentSyncSupport / Node F: agent.yaml overlay. When the
        // workspace has adopted the CLI layout (agent.yaml exists), overlay
        // identity + recognizer + agentSettings from disk onto the
        // cloud-cache entity. Hard-fails on malformed agent.yaml or
        // schemaName change — see CliAgentBotEntityReader for rationale.
        if (isCliLayoutAdopted && definition is BotDefinition botForOverlay && botForOverlay.Entity != null)
        {
            try
            {
                var overlaidEntity = CliAgentBotEntityReader.Overlay(fileAccessor, botForOverlay.Entity, diskSettingsEntity);
                definition = botForOverlay.WithEntity(overlaidEntity);
            }
            catch (WorkspaceValidationException failure)
            {
                readDiagnostics.AddRange(failure.Diagnostics);
            }
        }

        var updatedComponents = new List<BotComponentBase>();
        var existingSchemaNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var droppedSchemaNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var readComponentPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var readFolderOverrides = BuildComponentFolderOverrides(fileAccessor, definition);
        ReadOnlyComponentRecord? readOnlyComponentRecord = null;

        foreach (var component in definition.Components)
        {
            cancellationToken.ThrowIfCancellationRequested();

            existingSchemaNames.Add(component.SchemaNameString);

            if (!CacheOnlyComponents.HasFileProjection(component))
            {
                continue;
            }

            if (CacheOnlyComponents.IsCacheOnly(component))
            {
                readComponentPaths.Add(_pathResolver.GetComponentPath(component, definition));
                continue;
            }

            // CliAgentSyncSupport / Node Q (D20/D30): the reader resolves every
            // component (CLI + classic) through the SAME shape-aware
            // PathResolver.GetComponentPath the writer used, so read/write/delete
            // stay in agreement and the reader never synthesizes a phantom delete.
            var filePath = ResolveOnDiskComponentPath(fileAccessor, GetStickyComponentPath(component, definition, readFolderOverrides), component, definition);
            readComponentPaths.Add(filePath.ToString());

            // SKILL.md has no sidecar of its own; the anchor declares it. So its liveness follows
            // the skill folder, not the payload file - a manifest that has not been downloaded yet
            // must not read as a user delete.
            if (SkillBodyProjection.IsImplicitManifest(component, definition) && !fileAccessor.Exists(filePath))
            {
                if (filePath.TryGetSkillFolderName(out var manifestSkillFolder, out _) && SkillLayout.TryGetAnchorPath(fileAccessor, manifestSkillFolder, out _))
                {
                    updatedComponents.Add(component);
                }

                continue;
            }

            if (!fileAccessor.Exists(filePath))
            {
                if ((readOnlyComponentRecord ??= ReadReadOnlyComponentRecord(fileAccessor)).Protects(component))
                {
                    updatedComponents.Add(component);
                    continue;
                }

                if (isCliAgent && !cliNewLayoutAdopted)
                {
                    // Old/transition CLI layout: pre-Q code wrote component bodies
                    // as bare .yaml (not .mcs.yml), so a missing .mcs.yml is NOT a
                    // user delete. Preserve the cloud-cache component; reading an
                    // old-layout workspace with new code must never nuke it
                    // (re-clone migrates to the .mcs.yml layout). [old-layout-no-nuke]
                    updatedComponents.Add(component);
                    continue;
                }

                // Classic, or an adopted CLI .mcs.yml layout: the user deleted the
                // file -> drop the component (synthesize delete intent). [delete-safety]
                droppedSchemaNames.Add(component.SchemaNameString);
                continue;
            }

            string yaml;
            BotElement? deserialized;
            try
            {
                using var stream = fileAccessor.OpenRead(filePath);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                // No #if: small component file; boundary cancellation is sufficient.
                cancellationToken.ThrowIfCancellationRequested();
                yaml = await reader.ReadToEndAsync().ConfigureAwait(false);

                deserialized = McsYamlValidator.Deserialize(yaml, component.RootElement?.GetType() ?? typeof(BotElement), null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RecordUnreadableComponent(readDiagnostics, diagnostics, filePath, component, ex);
                updatedComponents.Add(component);
                continue;
            }

            var (fileDisplayName, fileDescription) = McsFileParserCore.TryGetMcsMetadata(deserialized);
            var (parsed, error) = _fileParser.CompileFileModel(
                component.SchemaNameString,
                deserialized,
                fileDisplayName ?? component.DisplayName,
                fileDescription ?? component.Description);

            if (error != null || parsed == null)
            {
                if (component.RootElement != null)
                {
                    RecordUnreadableComponent(
                        readDiagnostics,
                        diagnostics,
                        filePath,
                        component,
                        error ?? new InvalidOperationException("This file could not be interpreted as a supported component, so the last synced version is being used. Fix or remove it, then sync again."));
                }

                updatedComponents.Add(component is FileAttachmentComponent && (fileDescription ?? SkillLayout.ParseMetadata(yaml).Description) is { Length: > 0 } sidecarDescription ? component.WithDescription(sidecarDescription) : component);
                continue;
            }

            // Copy metadata from cloud cache component
            var builder = parsed.ToBuilder();
            builder.Id = component.Id;
            builder.Version = component.Version;
            builder.ParentBotId = component.ParentBotId;
            builder.ParentBotComponentId = component.ParentBotComponentId;
            builder.ParentBotComponentCollectionId = component.ParentBotComponentCollectionId;
            updatedComponents.Add(builder.Build());
        }

        var environmentVariableFiles = ListEnvironmentVariableFilePaths(fileAccessor).ToList();
        listedEnvironmentVariableFiles?.AddRange(environmentVariableFiles);

        // CliAgentSyncSupport / Node E (rubber-duck non-blocking #5): gate
        // the classic *.mcs.yml new-file scan when the workspace is a CLI
        // agent. On CLI workspaces, the only *.mcs.yml files would be stale
        // siblings from a pre-CLI-rewrite clone (D1 deletes settings.mcs.yml
        // but does not sweep topics/, knowledge/, etc.). Treating those as
        // "new local files" would synthesize phantom components that the
        // next push would then attempt to insert into the cloud — clearly
        // wrong. New-CLI-file discovery (capabilities/tools/foo.yaml, etc.)
        // is a push-side problem handled by ScanForNewCliFiles below.
        if (!isCliAgent)
        {
            // Detect new local files
            var knownPaths = readComponentPaths;
            knownPaths.UnionWith(environmentVariableFiles.Select(path => path.ToString()));
            var localFiles = fileAccessor.ListFiles(filePattern: "*.mcs.yml").ToList();
            var newLocalFiles = localFiles.Where(f => !knownPaths.Contains(f.ToString())).ToList();

            if (newLocalFiles.Count != 0)
            {
                var projectionContext = new ProjectionContext(GetSchemaName(definition));
                var newComponentFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                IReadOnlyDictionary<string, string>? childAgentSchemaLinks = null;

                foreach (var localFile in newLocalFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    BotElement? element;
                    try
                    {
                        var yaml = await fileAccessor.ReadStringAsync(localFile, cancellationToken).ConfigureAwait(false);
                        newLocalFileTexts?.Add(localFile.ToString(), yaml);
                        element = McsYamlValidator.Deserialize(yaml, typeof(BotElement), null);
                    }
                    catch (Exception failure) when (IsUnreadableFileFailure(failure))
                    {
                        readDiagnostics.Add(WorkspaceDiagnostic.FromException(localFile.ToString(), failure));
                        AddUnreadableNewFile(diagnostics, localFile);
                        continue;
                    }

                    if (element == null || ReportIfReadOnlyFile(element, localFile, definition, projectionContext.BotName, AuthoringShape.Classic))
                    {
                        continue;
                    }

                    string? schemaNameOverride = null;
                    if (element is AgentDialog && localFile.TryGetSubAgentName(out var childAgentFolderName, out _))
                    {
                        childAgentSchemaLinks ??= ChildAgentLink.ReadSchemaLinks(fileAccessor);
                        childAgentSchemaLinks.TryGetValue(childAgentFolderName, out schemaNameOverride);
                    }

                    var (component, error) = _fileParser.CompileFile(localFile, element, projectionContext, AuthoringShape.Classic, schemaNameOverride);

                    if (component != null && error == null)
                    {
                        AddNewComponent(updatedComponents, existingSchemaNames, droppedSchemaNames, newComponentFiles, readDiagnostics, component, localFile);
                    }
                }
            }
        }
        else
        {
            // CliAgentSyncSupport / Node F: scan CLI route directories for
            // new files the user authored locally (no cloud-cache match).
            // Mirrors the classic new-file scan but uses the route-specific
            // filename → schemaName projections (TryProjectSchemaNameFromFilePath).
            ScanForNewCliFiles(fileAccessor, definition, updatedComponents, existingSchemaNames, droppedSchemaNames, readDiagnostics, diagnostics, cancellationToken);
        }

        if (checkKnowledgeFiles)
        {
            var diskSkills = updatedComponents.Where(component => component is DialogComponent { Dialog: InlineAgentSkill }).ToImmutableArray();
            var scanComponents = definition.Components.Where(component => component is not DialogComponent { Dialog: InlineAgentSkill }).Concat(diskSkills).ToImmutableArray();
            var scanDefinition = DetectNewLocalSkills(fileAccessor, definition.WithComponents(scanComponents), definition, out var synthesizedSkills);
            var newKnowledgeComponents = ScanForNewKnowledgeFiles(fileAccessor, scanDefinition, existingSchemaNames, droppedSchemaNames, cancellationToken);

            // ! The filter excludes skills without a schema name before building the lookup.
            var resolvedSkillsBySchema = scanDefinition.Components.Where(component => component is DialogComponent { Dialog: InlineAgentSkill } && !string.IsNullOrEmpty(component.SchemaNameString)).ToDictionary(component => component.SchemaNameString!, component => component, StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < updatedComponents.Count; index++)
            {
                if (updatedComponents[index] is DialogComponent { Dialog: InlineAgentSkill } skill && resolvedSkillsBySchema.TryGetValue(skill.SchemaNameString ?? string.Empty, out var resolvedSkill))
                {
                    updatedComponents[index] = resolvedSkill;
                }
            }

            updatedComponents.AddRange(synthesizedSkills);
            updatedComponents.AddRange(newKnowledgeComponents);
        }

        CollectSkillManifestConflicts(fileAccessor, definition, updatedComponents, readFolderOverrides, readDiagnostics);

        // Read environment variables from environmentvariables/*.mcs.yml
        var updatedEnvVars = await ReadEnvironmentVariablesAsync(fileAccessor, definition, environmentVariableFiles, readDiagnostics, diagnostics, cancellationToken).ConfigureAwait(false);

        // CliAgentSyncSupport / Node E: overlay on-disk connection refs
        // (per-reference layered shape from D5) onto cloud-cache. Gated by
        // the migration-safe activation rule — see CliAgentConnectionsReader
        // for rationale on why we keep cache verbatim when the directory
        // is empty or absent.
        var updatedConnectionRefs = definition.ConnectionReferences;
        if (overlayLayeredConnectionReferences && isCliAgent && CliAgentConnectionsReader.IsLayeredShapeActive(fileAccessor))
        {
            var overlaid = CliAgentConnectionsReader.Overlay(
                fileAccessor,
                definition.ConnectionReferences,
                _syncProgress.Report,
                cancellationToken);
            updatedConnectionRefs = overlaid.ToImmutableArray();
        }

        var readDefinition = definition
            .WithComponents(updatedComponents)
            .WithEnvironmentVariables(updatedEnvVars)
            .WithConnectionReferences(updatedConnectionRefs);

        if (readDefinition is BotDefinition botDefinitionWithIcon && botDefinitionWithIcon.Entity != null)
        {
            string? localIconBase64 = null;
            if (fileAccessor.Exists(IconPath))
            {
                var iconBytes = await fileAccessor.ReadBytesAsync(IconPath, cancellationToken).ConfigureAwait(false);
                localIconBase64 = Convert.ToBase64String(iconBytes);
            }

            if (!string.Equals(botDefinitionWithIcon.Entity.IconBase64, localIconBase64, StringComparison.Ordinal))
            {
                var entityBuilder = botDefinitionWithIcon.Entity.ToBuilder();
                entityBuilder.IconBase64 = localIconBase64;
                readDefinition = botDefinitionWithIcon.WithEntity(entityBuilder.Build());
            }
        }

        if (diagnostics != null
            && readDefinition is BotDefinition { Entity: { } settingsEntity }
            && readDiagnostics.Any(diagnostic => diagnostic.FilePath == SettingsPath.ToString()))
        {
            diagnostics.AddUnreadableFile(CreateSettingsChange(settingsEntity));
        }

        diagnostics?.AddRange(readDiagnostics);

        if (validate && readDiagnostics.Count > 0)
        {
            throw new WorkspaceValidationException(readDiagnostics.ToImmutableArray());
        }
        return readDefinition;
    }

    private static void RecordUnreadableComponent(List<WorkspaceDiagnostic> readDiagnostics, SyncDiagnosticsCollector? diagnostics, AgentFilePath filePath, BotComponentBase component, Exception failure)
    {
        readDiagnostics.Add(WorkspaceDiagnostic.FromException(filePath.ToString(), failure));
        diagnostics?.AddUnreadableFile(new Change
        {
            ChangeType = ChangeType.Update,
            Name = component.SchemaNameString,
            Uri = filePath.ToString(),
            SchemaName = component.SchemaNameString,
            ChangeKind = component.Kind.ToString(),
        });
    }

    private static WorkspaceDiagnostic CreateConflictDiagnostic(string filePath, string? text) => CreateConflictDiagnostic(filePath, McsConflictMarkers.FindFirstMarkerLine(text));

    private static WorkspaceDiagnostic CreateConflictDiagnostic(string filePath, int line) => new WorkspaceDiagnostic(filePath, McsConflictMarkers.Message, line, 1, WorkspaceDiagnosticKind.MergeConflict);

    private static void AddUnreadableNewFile(SyncDiagnosticsCollector? diagnostics, AgentFilePath path)
    {
        if (diagnostics != null && !path.Equals(SettingsPath) && !path.Equals(ComponentCollectionPath)
            && !path.Equals(ReferencesCollectionPath) && !path.Equals(ConnectionReferencesPath))
        {
            diagnostics.AddUnreadableFile(new Change
            {
                ChangeType = ChangeType.Create,
                Name = path.ToString(),
                Uri = path.ToString(),
            });
        }
    }

    public async Task ThrowIfWorkspaceInvalidAsync(DirectoryPath workspaceFolder, DefinitionBase workspaceDefinition, CancellationToken cancellationToken)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        await ValidateWorkspaceAsync(fileAccessor, workspaceDefinition, ReadCloudCacheSnapshot(fileAccessor, allowMissing: true), cancellationToken).ConfigureAwait(false);
    }

    private async Task<Dictionary<AgentFilePath, WorkflowMetadata>> ValidateWorkspaceAsync(IFileAccessor fileAccessor, DefinitionBase workspaceDefinition, DefinitionBase? cloudSnapshot, CancellationToken cancellationToken, ICollection<string>? workflowFoldersWithoutMetadata = null)
    {
        var definition = cloudSnapshot == null
            ? workspaceDefinition
            : DetectNewLocalSkills(fileAccessor, workspaceDefinition, cloudSnapshot, out _);

        var problems = new List<WorkspaceDiagnostic>();

        CollectSkillManifestConflicts(fileAccessor, definition, definition.Components.ToList(), BuildComponentFolderOverrides(fileAccessor, definition), problems);
        var workflowMetadata = await ReadComponentMetadataAsync(fileAccessor, problems, cancellationToken, workflowFoldersWithoutMetadata).ConfigureAwait(false);

        ThrowIfAnyProblem(problems);
        return workflowMetadata;
    }

    private async Task<Dictionary<AgentFilePath, WorkflowMetadata>> ReadComponentMetadataAsync(IFileAccessor fileAccessor, ICollection<WorkspaceDiagnostic> problems, CancellationToken cancellationToken, ICollection<string>? workflowFoldersWithoutMetadata)
    {
        var workflowMetadata = new Dictionary<AgentFilePath, WorkflowMetadata>();
        foreach (var workflowFolder in EnumerateComponentFolders(fileAccessor, WorkflowFolder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var metadataPath = new AgentFilePath($"{workflowFolder}/metadata.yml");
            if (!fileAccessor.Exists(metadataPath))
            {
                workflowFoldersWithoutMetadata?.Add(workflowFolder);
                continue;
            }

            try
            {
                workflowMetadata[metadataPath] = await ReadWorkflowMetadataAsync(fileAccessor, metadataPath, cancellationToken).ConfigureAwait(false);
            }
            catch (WorkspaceValidationException failure)
            {
                foreach (var diagnostic in failure.Diagnostics)
                {
                    problems.Add(diagnostic);
                }
            }
        }

        foreach (var promptFolder in EnumerateComponentFolders(fileAccessor, AiPromptLayout.FolderName))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var metadataPath = new AgentFilePath($"{promptFolder}/metadata.yml");
            if (!fileAccessor.Exists(metadataPath))
            {
                continue;
            }

            try
            {
                var yaml = await fileAccessor.ReadStringAsync(metadataPath, cancellationToken).ConfigureAwait(false);
                if (McsConflictMarkers.Contains(yaml))
                {
                    problems.Add(CreateConflictDiagnostic(metadataPath.ToString(), yaml));
                    continue;
                }

                McsYamlObjectMapper.Deserialize<AIPromptMetadata>(yaml);
            }
            catch (Exception failure) when (failure is McsYamlFormatException or IOException or UnauthorizedAccessException)
            {
                problems.Add(WorkspaceDiagnostic.FromException(metadataPath.ToString(), failure));
            }
        }

        return workflowMetadata;
    }

    private void ThrowIfWorkspaceInvalid(IFileAccessor fileAccessor, DefinitionBase definition, IReadOnlyDictionary<string, string> folderOverrides)
    {
        var problems = new List<WorkspaceDiagnostic>();

        CollectSkillManifestConflicts(fileAccessor, definition, definition.Components.ToList(), folderOverrides, problems);

        ThrowIfAnyProblem(problems);
    }

    private static void ThrowIfAnyProblem(List<WorkspaceDiagnostic> problems)
    {
        if (problems.Count > 0)
        {
            throw new WorkspaceValidationException(problems.ToImmutableArray());
        }
    }

    private void CollectSkillManifestConflicts(IFileAccessor fileAccessor, DefinitionBase definition, List<BotComponentBase> components, IReadOnlyDictionary<string, string> folderOverrides, ICollection<WorkspaceDiagnostic> readDiagnostics)
    {
        var visitedPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var component in components)
        {
            if (component is not DialogComponent { Dialog: InlineAgentSkill skill })
            {
                continue;
            }

            var hasFolder = SkillLink.TryGetSkillName(GetStickyComponentPath(component, definition, folderOverrides), out var folderName);
            var filePath = hasFolder
                ? SkillLayout.GetManifestPath(folderName).ToString()
                : component.SchemaNameString ?? SkillLayout.ManifestFileName;
            var hasManifestFile = hasFolder && SkillLayout.HasManifestFile(fileAccessor, folderName);
            if (hasManifestFile && !visitedPaths.Add(filePath))
            {
                continue;
            }

            var manifestText = hasManifestFile
                ? SkillLayout.ReadManifestText(fileAccessor, folderName)
                : skill.Content;

            if (!McsConflictMarkers.Contains(manifestText))
            {
                continue;
            }

            readDiagnostics.Add(CreateConflictDiagnostic(filePath, McsConflictMarkers.FindFirstMarkerLine(manifestText)));
        }
    }

    private static DefinitionBase ResolveBaseDefinition(IFileAccessor fileAccessor, DefinitionBase? cloudSnapshot) => cloudSnapshot ?? ReadCachelessCliDefinitionOrNull(fileAccessor) ?? ReadCachelessCollectionDefinitionOrNull(fileAccessor) ?? throw new FileNotFoundException(".mcs/botdefinition.json was not found. Please resync.");

    private static DefinitionBase? ReadCachelessCliDefinitionOrNull(IFileAccessor fileAccessor)
    {
        if (!fileAccessor.Exists(SettingsPath))
        {
            return null;
        }

        var entity = CliAgentBotEntityReader.Read(fileAccessor);
        if (AgentClassifier.DetectAuthoringShape(entity) == AuthoringShape.CliCopilot)
        {
            return new BotDefinition(entity: entity);
        }

        return null;
    }

    private static DefinitionBase? ReadCachelessCollectionDefinitionOrNull(IFileAccessor fileAccessor)
    {
        if (!fileAccessor.Exists(ComponentCollectionPath))
        {
            return null;
        }

        try
        {
            using var stream = fileAccessor.OpenRead(ComponentCollectionPath);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return CodeSerializer.Deserialize<BotComponentCollection>(reader.ReadToEnd()) is BotComponentCollection collection
                ? new BotComponentCollectionDefinition().WithComponentCollection(collection)
                : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// CliAgentSyncSupport / Node Q (D30): positive-allowlist scan for new
    /// user-authored CLI component files. Scans ONLY the <c>.mcs.yml</c> files that
    /// are direct children of the three-layer component folders LspProjection
    /// projects to, so <c>settings.mcs.yml</c>, <c>agent.sync.yaml</c>, and other
    /// <c>.sync.*</c> overlays are excluded by construction (they are never
    /// components). Each discovered file is compiled with the CLI projection shape
    /// so its schema name is derived from the CLI rules, mirroring the writer exactly.
    /// </summary>
    private void ScanForNewCliFiles(IFileAccessor fileAccessor, DefinitionBase definition, List<BotComponentBase> updatedComponents, HashSet<string> existingSchemaNames, HashSet<string> droppedSchemaNames, List<WorkspaceDiagnostic> readDiagnostics, SyncDiagnosticsCollector? diagnostics, CancellationToken cancellationToken)
    {
        var projectionContext = new ProjectionContext(GetSchemaName(definition));
        var newComponentFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var claimedPaths = GetClaimedComponentPaths(fileAccessor, definition);

        foreach (var file in ListUnclaimedComponentFiles(fileAccessor, claimedPaths, isCliAgent: true))
        {
            cancellationToken.ThrowIfCancellationRequested();

            string yaml;
            BotElement? element;
            try
            {
                using var stream = fileAccessor.OpenRead(file);
                using var sr = new StreamReader(stream, Encoding.UTF8);
                yaml = sr.ReadToEnd();
                element = McsYamlValidator.Deserialize(yaml, typeof(BotElement), null);
            }
            catch (Exception failure) when (IsUnreadableFileFailure(failure))
            {
                readDiagnostics.Add(WorkspaceDiagnostic.FromException(file.ToString(), failure));
                AddUnreadableNewFile(diagnostics, file);
                continue;
            }

            if (element == null || ReportIfReadOnlyFile(element, file, definition, projectionContext.BotName, AuthoringShape.CliCopilot))
            {
                continue;
            }

            var (component, error) = _fileParser.CompileFile(file, element, projectionContext, AuthoringShape.CliCopilot, SkillLayout.ParseMetadata(yaml).SchemaName);
            if (component != null && error == null)
            {
                AddNewComponent(updatedComponents, existingSchemaNames, droppedSchemaNames, newComponentFiles, readDiagnostics, component, file);
            }
        }

        if (definition.Components.Any(component => !CacheOnlyComponents.HasFileProjection(component)))
        {
            foreach (var skillFolder in ListUnclaimedSkillFolders(fileAccessor, claimedPaths, definition).Where(skillFolder => CacheOnlyComponents.HasUnreadableCloudCopy(skillFolder.SchemaName, definition)))
            {
                _syncProgress.Report(CacheOnlyComponents.DescribeReadOnlyFile(SkillLayout.TryGetAnchorPath(fileAccessor, skillFolder.Folder, out var anchorPath) ? anchorPath.ToString() : SkillLayout.GetSkillFolderPath(skillFolder.Folder)));
            }
        }
    }

    private bool ReportIfReadOnlyFile(BotElement element, AgentFilePath file, DefinitionBase definition, string? botName, AuthoringShape shape)
    {
        if (!CacheOnlyComponents.HasUnreadableCloudCopy(element, file, definition, _pathResolver, botName, shape))
        {
            return false;
        }

        _syncProgress.Report(CacheOnlyComponents.DescribeReadOnlyFile(file.ToString()));
        return true;
    }

    private static void AddNewComponent(List<BotComponentBase> updatedComponents, HashSet<string> existingSchemaNames, HashSet<string> droppedSchemaNames, Dictionary<string, string> newComponentFiles, List<WorkspaceDiagnostic> readDiagnostics, BotComponentBase component, AgentFilePath file)
    {
        if (ClaimSchemaName(existingSchemaNames, droppedSchemaNames, component.SchemaNameString))
        {
            newComponentFiles[component.SchemaNameString] = file.ToString();
            updatedComponents.Add(component);
        }
        else if (newComponentFiles.TryGetValue(component.SchemaNameString, out var firstFile))
        {
            readDiagnostics.Add(RepeatedSchemaDiagnostic(component.SchemaNameString, firstFile, file.ToString()));
        }
    }

    private static bool ClaimSchemaName(HashSet<string> existingSchemaNames, HashSet<string> droppedSchemaNames, string schemaName) => existingSchemaNames.Add(schemaName) || droppedSchemaNames.Remove(schemaName);

    private static WorkspaceDiagnostic RepeatedSchemaDiagnostic(string schemaName, string firstPath, string secondPath) => new(secondPath, $"The component schema name {schemaName} is {(string.Equals(firstPath, secondPath, StringComparison.Ordinal) ? $"read twice from {secondPath}" : $"defined by both {firstPath} and {secondPath}")}, so a push would create it twice.", 0, 0);

    /// <summary>Component-body file extension (language-recognized MCS, D28).</summary>
    private const string McsFileExtension = ".mcs.yml";

    /// <summary>
    /// The CLI three-layer component-body folders for the D30 allowlist scan, sourced
    /// from <see cref="LspProjection.CliComponentBodyFolders"/> (derived from the CLI
    /// projection rules) so this scan cannot drift from the projection.
    /// </summary>
    private static string[] CliComponentFolders => LspProjection.CliComponentBodyFolders;

    /// <summary>
    /// True when <paramref name="file"/> is a direct <c>.mcs.yml</c> child of
    /// <paramref name="folder"/> (no nested path segment), the D30 allowlist predicate.
    /// </summary>
    private static bool IsDirectMcsComponentFile(AgentFilePath file, string folder)
    {
        var prefix = folder + "/";
        var pathStr = file.ToString();
        if (!pathStr.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var leaf = pathStr.Substring(prefix.Length);
        if (leaf.IndexOf('/') >= 0 || leaf.IndexOf('\\') >= 0)
        {
            return false;
        }

        return leaf.EndsWith(McsFileExtension, StringComparison.Ordinal);
    }

    private static IEnumerable<AgentFilePath> EnumerateLegacyCliYamlComponentFiles(IFileAccessor fileAccessor)
    {
        foreach (var folder in CliComponentFolders)
        {
            var prefix = folder + "/";
            foreach (var file in fileAccessor.ListFiles(folder, "*.yaml"))
            {
                var pathStr = file.ToString();
                if (!pathStr.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var leaf = pathStr.Substring(prefix.Length);
                if (leaf.IndexOf('/') >= 0 || leaf.IndexOf('\\') >= 0)
                {
                    continue;
                }

                if (leaf.EndsWith(".sync.yaml", StringComparison.Ordinal)
                    || leaf.EndsWith(".mcs.yaml", StringComparison.Ordinal))
                {
                    continue;
                }

                yield return file;
            }
        }
    }

    private async Task<ImmutableArray<EnvironmentVariableDefinition>> ReadEnvironmentVariablesAsync(IFileAccessor fileAccessor, DefinitionBase definition, IReadOnlyCollection<AgentFilePath> environmentVariableFiles, ICollection<WorkspaceDiagnostic> readDiagnostics, SyncDiagnosticsCollector? diagnostics, CancellationToken cancellationToken)
    {
        if (environmentVariableFiles.Count == 0)
        {
            // No env var files on disk — return what's in the cloud cache
            return definition.EnvironmentVariables;
        }

        var result = ImmutableArray.CreateBuilder<EnvironmentVariableDefinition>();

        foreach (var filePath in environmentVariableFiles)
        {
            if (await ReadEnvironmentVariableFileOrCachedCopyAsync(fileAccessor, filePath, definition, readDiagnostics, diagnostics, cancellationToken).ConfigureAwait(false) is EnvironmentVariableDefinition envVar)
            {
                // Restore metadata (Id, etc.) from cloud cache if available
                var cached = definition.EnvironmentVariables.FirstOrDefault(
                    e => string.Equals(e.SchemaName.Value, envVar.SchemaName.Value, StringComparison.OrdinalIgnoreCase));
                if (cached != null)
                {
                    result.Add(WithEnvironmentVariableTargetMetadata(envVar, cached));
                }
                else
                {
                    result.Add(envVar);
                }
            }
        }

        return result.ToImmutable();
    }

    private static async Task<EnvironmentVariableDefinition?> ReadEnvironmentVariableFileOrCachedCopyAsync(IFileAccessor fileAccessor, AgentFilePath path, DefinitionBase definition, ICollection<WorkspaceDiagnostic> readDiagnostics, SyncDiagnosticsCollector? diagnostics, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadEnvironmentVariableFileAsync(fileAccessor, path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (IsUnreadableFileFailure(failure))
        {
            readDiagnostics.Add(WorkspaceDiagnostic.FromException(path.ToString(), failure));
            var cachedCopy = definition.EnvironmentVariables.FirstOrDefault(environmentVariable => string.Equals(GetEnvironmentVariablePath(environmentVariable).FileName, path.FileName, StringComparison.OrdinalIgnoreCase));
            if (cachedCopy is null)
            {
                AddUnreadableNewFile(diagnostics, path);
            }
            else
            {
                diagnostics?.AddUnreadableFile(CreateEnvironmentVariableChange(ChangeType.Update, cachedCopy) with { Uri = path.ToString() });
            }

            return cachedCopy;
        }
    }

    private static AgentFilePath GetKnowledgeContentFilePath(AgentFilePath componentPath, string displayName)
    {
        return KnowledgeFilePath.GetContentFilePath(componentPath, displayName);
    }

    private static IEnumerable<AgentFilePath> GetKnowledgeFilePaths(AgentFilePath metadataPath, FileAttachmentComponent component) => component.DisplayName is { Length: > 0 } displayName ? [metadataPath, GetKnowledgeContentFilePath(metadataPath, displayName)] : [metadataPath];

    private static string GetKnowledgeSyncKey(FileAttachmentComponent component) => component.Id.Value.ToString("N");

    private List<FileAttachmentComponent> ExceptKnowledgeFilesEditedLocally(IFileAccessor fileAccessor, DefinitionBase snapshot, IReadOnlyCollection<FileAttachmentComponent> components, IReadOnlyDictionary<string, string> folderOverrides)
    {
        var baseline = ReadKnowledgeSyncState(fileAccessor);
        var unedited = new List<FileAttachmentComponent>(components.Count);

        foreach (var component in components)
        {
            if (IsPayloadEditedSinceLastSync(fileAccessor, snapshot, component, baseline, folderOverrides))
            {
                _syncProgress.Report($"Kept {GetPayloadPath(snapshot, component, folderOverrides)}: it changed after its last sync, so the copy in the environment did not replace it.");
                continue;
            }

            unedited.Add(component);
        }

        return unedited;
    }

    private bool IsValidFileToUpload(IFileAccessor fileAccessor, AgentFilePath knowledgeFile)
    {
        if (string.Equals(knowledgeFile.FileName, SkillLink.LinkFileName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IsKnowledgeDownloadStagingFile(knowledgeFile))
        {
            return false;
        }

        if (!fileAccessor.Exists(knowledgeFile))
        {
            return false;
        }

        long length = 0;
        try
        {
            length = GetFileSize(fileAccessor, knowledgeFile);
        }
        catch (FileNotFoundException)
        {
            return false;
        }

        if (length > MaxKnowledgeFileSizeBytes)
        {
            _syncProgress.Report($"File '{knowledgeFile.FileName}' exceeded file size limit of 125MB and will be skipped.");
            return false;
        }

        return true;
    }

    private static string GetSchemaName(DefinitionBase definition)
    {
        return definition switch
        {
            BotDefinition botDef when botDef.Entity != null => botDef.Entity.SchemaName.Value,
            BotComponentCollectionDefinition collectionDef when collectionDef.ComponentCollection != null => collectionDef.ComponentCollection.SchemaName.Value,
            _ => string.Empty
        };
    }

    private async Task<ImmutableArray<Change>> GetLocalWorkflowChangesAsync(DirectoryPath workspaceFolder, DefinitionBase originalDefinition, CancellationToken cancellationToken)
    {
        var localContent = await GetLocalWorkflowContentAsync(workspaceFolder, cancellationToken).ConfigureAwait(false);
        var originalContent = new CloudFlowMetadata
        {
            Workflows = originalDefinition.Flows,
            ConnectionReferences = ImmutableArray<ConnectionReference>.Empty
        };
        return ComputeWorkflowChanges(originalContent, localContent, isLocal: true);
    }

    private async Task<ImmutableArray<Change>> GetRemoteWorkflowChangesAsync(ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, DefinitionBase originalDefinition, CancellationToken cancellationToken)
    {
        var remoteContent = await GetRemoteWorkflowContentAsync(dataverseClient, syncInfo, cancellationToken).ConfigureAwait(false);
        var originalContent = await GetOriginalWorkflowContentAsync(originalDefinition, dataverseClient, cancellationToken).ConfigureAwait(false);
        return ComputeWorkflowChanges(originalContent, remoteContent, isLocal: false);
    }

    private async Task<CloudFlowMetadata> GetLocalWorkflowContentAsync(DirectoryPath workspaceFolder, CancellationToken cancellationToken) =>
        await ReadWorkflowFoldersAsync(this.OpenWorkspace(workspaceFolder), WorkflowFolder, diagnostics: null, cancellationToken).ConfigureAwait(false);

    private async Task<(PvaComponentChangeSet, ImmutableArray<Change>)> GetStandaloneWorkflowChangesAsync(IFileAccessor fileAccessor, CancellationToken cancellationToken)
    {
        var local = await ReadWorkflowFoldersAsync(fileAccessor, WorkflowFolder, diagnostics: null, cancellationToken).ConfigureAwait(false);

        return (new PvaComponentChangeSet(null, null, null), ComputeWorkflowChanges(ReadCachedWorkflows(fileAccessor), local, isLocal: true, comparePortableDefinitions: true));
    }

    /// <summary>Lists standalone workflow changes for discard, reporting unparsable files instead of failing.</summary>
    public async Task<(ImmutableArray<Change> Changes, ImmutableArray<Change> UnreadableChanges)> GetStandaloneWorkflowChangesForDiscardAsync(DirectoryPath workspaceFolder, CancellationToken cancellationToken)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var diagnostics = new SyncDiagnosticsCollector();
        var local = await ReadWorkflowFoldersAsync(fileAccessor, WorkflowFolder, diagnostics, cancellationToken).ConfigureAwait(false);

        return (ComputeWorkflowChanges(ReadCachedWorkflows(fileAccessor), local, isLocal: true, comparePortableDefinitions: true), diagnostics.UnreadableFiles);
    }

    private static CloudFlowMetadata ReadCachedWorkflows(IFileAccessor fileAccessor) => new CloudFlowMetadata
    {
        Workflows = StandaloneWorkflowCache.Flows(fileAccessor),
        ConnectionReferences = ImmutableArray<ConnectionReference>.Empty,
    };

    public async Task<(PvaComponentChangeSet, ImmutableArray<Change>)> GetStandaloneWorkflowRemoteChangesAsync(DirectoryPath workspaceFolder, Func<Guid, CancellationToken, Task<WorkflowMetadata?>> readWorkflow, CancellationToken cancellationToken)
    {
        if (readWorkflow is null)
        {
            throw new ArgumentNullException(nameof(readWorkflow));
        }

        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var cached = ReadCachedWorkflows(fileAccessor);
        var tracked = new HashSet<Guid>(cached.Workflows.Select(workflow => workflow.WorkflowId.Value));

        foreach (var workflow in WorkflowWorkspace.FindAll(fileAccessor))
        {
            tracked.Add(workflow.WorkflowId);
        }

        var remoteDefinitions = new List<CloudFlowDefinition>();

        foreach (var workflowId in tracked)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (await readWorkflow(workflowId, cancellationToken).ConfigureAwait(false) is { } metadata)
            {
                var (definition, _) = GetFlowDefinition(metadata);
                remoteDefinitions.Add(definition);
            }
        }

        var remote = new CloudFlowMetadata
        {
            Workflows = remoteDefinitions.ToImmutableArray(),
            ConnectionReferences = ImmutableArray<ConnectionReference>.Empty
        };

        return (new PvaComponentChangeSet(null, null, null), ComputeWorkflowChanges(cached, remote, isLocal: false, comparePortableDefinitions: true));
    }

    private static async Task<CloudFlowMetadata> ReadWorkflowFoldersAsync(IFileAccessor fileAccessor, string relativeRoot, SyncDiagnosticsCollector? diagnostics, CancellationToken cancellationToken, IReadOnlyDictionary<AgentFilePath, WorkflowMetadata>? validatedMetadata = null)
    {
        var cloudFlowDefinitions = new List<CloudFlowDefinition>();

        foreach (var workflowFolder in validatedMetadata?.Keys.Select(validatedMetadataPath => validatedMetadataPath.ParentDirectoryName.TrimEnd('/')) ?? EnumerateComponentFolders(fileAccessor, relativeRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var metadataPath = new AgentFilePath($"{workflowFolder}/{WorkflowWorkspace.MetadataFileName}");
            var jsonPath = new AgentFilePath($"{workflowFolder}/{WorkflowWorkspace.DefinitionFileName}");

            if (validatedMetadata is null && (!fileAccessor.Exists(metadataPath) || !fileAccessor.Exists(jsonPath)))
            {
                continue;
            }

            try
            {
                var json = await fileAccessor.ReadStringAsync(jsonPath, cancellationToken).ConfigureAwait(false);
                var metadata = validatedMetadata != null && validatedMetadata.TryGetValue(metadataPath, out var validated) ? validated : await ReadWorkflowMetadataAsync(fileAccessor, metadataPath, cancellationToken).ConfigureAwait(false);
                metadata.ClientData = json;
                var (definition, _) = GetFlowDefinition(metadata);
                cloudFlowDefinitions.Add(definition);
            }
            catch (Exception failure) when (diagnostics is not null && failure is not OperationCanceledException)
            {
                RecordUnreadableWorkflow(diagnostics, workflowFolder, jsonPath, metadataPath);
            }
        }

        return new CloudFlowMetadata
        {
            Workflows = cloudFlowDefinitions.ToImmutableArray(),
            ConnectionReferences = ImmutableArray<ConnectionReference>.Empty
        };
    }

    private static void RecordUnreadableWorkflow(SyncDiagnosticsCollector diagnostics, string workflowFolder, AgentFilePath jsonPath, AgentFilePath metadataPath)
    {
        if (WorkflowWorkspace.WorkflowIdOf(workflowFolder.Substring(workflowFolder.LastIndexOf('/') + 1)) is not { } workflowId)
        {
            return;
        }

        diagnostics.AddUnreadableFile(new Change
        {
            Name = workflowId.ToString(),
            Uri = jsonPath.ToString(),
            ChangeType = ChangeType.Update,
            ChangeKind = BotElementKind.CloudFlowDefinition.ToString(),
            SchemaName = $"{StandaloneWorkflowSchemaPrefix}{workflowId}",
        });

        diagnostics.AddUnreadableFile(new Change
        {
            Name = workflowId.ToString(),
            Uri = metadataPath.ToString(),
            ChangeType = ChangeType.Update,
            ChangeKind = BotElementKind.CloudFlowDefinition.ToString(),
            SchemaName = $"{StandaloneWorkflowSchemaPrefix}{workflowId}{StandaloneWorkflowMetadataSuffix}",
        });
    }

    private static async Task<WorkflowMetadata> ReadWorkflowMetadataAsync(IFileAccessor fileAccessor, AgentFilePath metadataPath, CancellationToken cancellationToken)
    {
        try
        {
            var yaml = await fileAccessor.ReadStringAsync(metadataPath, cancellationToken).ConfigureAwait(false);
            if (McsConflictMarkers.Contains(yaml))
            {
                throw new WorkspaceValidationException([CreateConflictDiagnostic(metadataPath.ToString(), yaml)]);
            }

            return McsYamlObjectMapper.DeserializeStrict<WorkflowMetadata>(yaml)
                ?? throw new McsYamlFormatException("Workflow metadata file is empty or invalid.", 0, 0);
        }
        catch (Exception failure) when (failure is McsYamlFormatException or IOException or UnauthorizedAccessException)
        {
            throw new WorkspaceValidationException([WorkspaceDiagnostic.FromException(metadataPath.ToString(), failure)]);
        }
    }

    private async Task<CloudFlowMetadata> GetRemoteWorkflowContentAsync(ISyncDataverseClient dataverseClient, AgentSyncInfo syncInfo, CancellationToken cancellationToken)
    {
        var cloudFlowDefinitions = new List<CloudFlowDefinition>();
        var workflows = new List<WorkflowMetadata>();
        var remote = await dataverseClient.DownloadAllWorkflowsForAgentAsync(syncInfo, cancellationToken).ConfigureAwait(false);

        if (remote == null || remote.Length == 0)
        {
            return new CloudFlowMetadata
            {
                Workflows = ImmutableArray<CloudFlowDefinition>.Empty,
                ConnectionReferences = ImmutableArray<ConnectionReference>.Empty
            };
        }

        foreach (var workflow in remote)
        {
            var (definition, _) = GetFlowDefinition(workflow);
            cloudFlowDefinitions.Add(definition);
            workflows.Add(workflow);
        }

        return new CloudFlowMetadata
        {
            Workflows = cloudFlowDefinitions.ToImmutableArray(),
            ConnectionReferences = await GetConnectionReferenceFromLogicalNamesAsync(GetConnectionReferenceLogicalNamesFromFlows(workflows).ToImmutableArray(), dataverseClient, cancellationToken).ConfigureAwait(false)
        };
    }

    private async Task<CloudFlowMetadata> GetOriginalWorkflowContentAsync(DefinitionBase definitionBase, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
    {
        if (definitionBase?.Flows == null)
        {
            return new CloudFlowMetadata
            {
                Workflows = ImmutableArray<CloudFlowDefinition>.Empty,
                ConnectionReferences = ImmutableArray<ConnectionReference>.Empty
            };
        }

        var workflows = definitionBase.Flows;
        var allLogicalNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var flow in workflows)
        {
            var clientData = GetClientData(flow);
            if (!string.IsNullOrWhiteSpace(clientData))
            {
                using var doc = JsonDocument.Parse(clientData);
                var names = ExtractConnectionReferenceLogicalNames(doc.RootElement);

                foreach (var name in names)
                {
                    allLogicalNames.Add(name);
                }
            }
        }

        return new CloudFlowMetadata
        {
            Workflows = workflows,
            ConnectionReferences = await GetConnectionReferenceFromLogicalNamesAsync(allLogicalNames.ToImmutableArray(), dataverseClient, cancellationToken).ConfigureAwait(false)
        };
    }

    private static ImmutableArray<Change> ComputeWorkflowChanges(CloudFlowMetadata original, CloudFlowMetadata current, bool isLocal, bool comparePortableDefinitions = false)
    {
        var changes = ImmutableArray.CreateBuilder<Change>();
        var originalMap = original.Workflows.ToDictionary(x => x.WorkflowId.Value);
        var currentMap = current.Workflows.ToDictionary(x => x.WorkflowId.Value);

        foreach (var kvp in currentMap)
        {
            var workflowId = kvp.Key;
            var workflow = kvp.Value;
            var (workflowJsonPath, workflowMetadataPath) = GetWorkflowPath(workflow.DisplayName, workflowId);
            var name = workflow.DisplayName ?? workflowId.ToString();
            var remoteClientData = !isLocal ? GetClientData(workflow) : null;
            var remoteMetadata = !isLocal ? GetWorkflowMetadata(workflow) : null;

            if (!originalMap.ContainsKey(workflowId))
            {
                changes.Add(new Change
                {
                    Name = name,
                    Uri = workflowJsonPath.ToString(),
                    ChangeType = ChangeType.Create,
                    ChangeKind = BotElementKind.CloudFlowDefinition.ToString(),
                    SchemaName = $"Mcs.Workflow.{workflowId}",
                    RemoteContent = remoteClientData
                });

                changes.Add(new Change
                {
                    Name = name,
                    Uri = workflowMetadataPath.ToString(),
                    ChangeType = ChangeType.Create,
                    ChangeKind = BotElementKind.CloudFlowDefinition.ToString(),
                    SchemaName = $"Mcs.Workflow.{workflowId}.metadata",
                    RemoteContent = remoteMetadata
                });
            }
            else
            {
                var originalWorkflow = originalMap[workflowId];
                var clientChanged = CompareDefinition(workflow, comparePortableDefinitions) != CompareDefinition(originalWorkflow, comparePortableDefinitions);
                var metadataChanged = !McsYamlComparer.DocumentsMatch(GetWorkflowMetadata(workflow), GetWorkflowMetadata(originalWorkflow));

                if (clientChanged)
                {
                    changes.Add(new Change
                    {
                        Name = name,
                        Uri = workflowJsonPath.ToString(),
                        ChangeType = ChangeType.Update,
                        ChangeKind = BotElementKind.CloudFlowDefinition.ToString(),
                        SchemaName = $"Mcs.Workflow.{workflowId}",
                        RemoteContent = remoteClientData
                    });
                }

                if (metadataChanged)
                {
                    changes.Add(new Change
                    {
                        Name = name,
                        Uri = workflowMetadataPath.ToString(),
                        ChangeType = ChangeType.Update,
                        ChangeKind = BotElementKind.CloudFlowDefinition.ToString(),
                        SchemaName = $"Mcs.Workflow.{workflowId}.metadata",
                        RemoteContent = remoteMetadata
                    });
                }
            }
        }

        foreach (var kvp in originalMap)
        {
            var workflowId = kvp.Key;
            var workflow = kvp.Value;

            if (!currentMap.ContainsKey(workflowId))
            {
                changes.Add(new Change
                {
                    Name = workflow.DisplayName ?? workflowId.ToString(),
                    Uri = workflowId.ToString(),
                    ChangeType = ChangeType.Delete,
                    ChangeKind = BotElementKind.CloudFlowDefinition.ToString(),
                    SchemaName = $"Mcs.Workflow.{workflowId}"
                });
            }
        }

        return changes.ToImmutable();
    }

    private static string CompareDefinition(CloudFlowDefinition? flow, bool portable) =>
        portable ? WorkflowDefinitionFile.Canonicalize(GetRawClientData(flow)) : GetClientData(flow);

    private static (AgentFilePath, AgentFilePath) GetWorkflowPath(string? workflowName, Guid workflowId)
    {
        var relativeFolder = WorkflowWorkspace.RelativeFolderFor(workflowName, workflowId);

        return (new AgentFilePath($"{relativeFolder}/{WorkflowWorkspace.DefinitionFileName}"), new AgentFilePath($"{relativeFolder}/{WorkflowWorkspace.MetadataFileName}"));
    }

    private async Task<ImmutableArray<ConnectionReference>> GetConnectionReferenceFromLogicalNamesAsync(IEnumerable<string> logicalNames, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
    {
        var references = ImmutableArray<ConnectionReference>.Empty;

        if (logicalNames.Any())
        {
            var result = await dataverseClient.GetConnectionReferencesByLogicalNamesAsync(logicalNames, cancellationToken).ConfigureAwait(false);
            references = result.Select(dto => new ConnectionReference.Builder
            {
                Id = dto.ConnectionReferenceId,
                Version = dto.Version,
                ConnectionReferenceLogicalName = dto.ConnectionReferenceLogicalName,
                ConnectionId = dto.ConnectionId ?? string.Empty,
                ConnectorId = dto.ConnectorId ?? throw new InvalidOperationException($"ConnectorId missing for connection reference {dto.ConnectionReferenceLogicalName}"),
            }.Build()).ToImmutableArray();
        }

        return references;
    }

    private static DefinitionBase OverrideConnectionReferencesWithUsed(DefinitionBase definition)
    {
        if (definition.ConnectionReferences.IsDefaultOrEmpty)
        {
            return definition;
        }

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var component in definition.Components)
        {
            if (component.RootElement is null)
            {
                continue;
            }

            var yaml = CodeSerializer.Serialize(component.RootElement);
            foreach (var name in ConnectionReferenceText.ExtractConnectionReferenceNames(yaml))
            {
                used.Add(name);
            }
        }

        if (!definition.Flows.IsDefaultOrEmpty)
        {
            foreach (var flow in definition.Flows)
            {
                foreach (var name in GetFlowConnectionReferenceLogicalNames(flow))
                {
                    used.Add(name);
                }
            }
        }

        var kept = definition.ConnectionReferences.Where(cr => used.Contains(cr.ConnectionReferenceLogicalName.Value)).ToImmutableArray();

        return kept.Length == definition.ConnectionReferences.Length ? definition : definition.WithConnectionReferences(kept);
    }
    private static IEnumerable<string> GetFlowConnectionReferenceLogicalNames(CloudFlowDefinition? flow)
    {
        var metadataYaml = GetWorkflowMetadata(flow);
        if (string.IsNullOrWhiteSpace(metadataYaml))
        {
            return Array.Empty<string>();
        }

        SyncDataverseClient.WorkflowMetadata? metadata;
        try
        {
            metadata = McsYamlObjectMapper.Deserialize<SyncDataverseClient.WorkflowMetadata>(metadataYaml);
        }
        catch (McsYamlFormatException)
        {
            return Array.Empty<string>();
        }

        if (metadata?.ConnectionReferences == null)
        {
            return Array.Empty<string>();
        }

        return metadata.ConnectionReferences.Where(n => !string.IsNullOrWhiteSpace(n));
    }

    private static ImmutableArray<string> GetConnectionReferenceLogicalNamesFromFlows(IEnumerable<WorkflowMetadata> workflows)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var workflow in workflows)
        {
            if (workflow.ConnectionReferences.Count > 0)
            {
                foreach (var name in workflow.ConnectionReferences)
                {
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        set.Add(name);
                    }
                }

                continue;
            }

            if (workflow.ClientData is not { } clientData || string.IsNullOrWhiteSpace(clientData))
            {
                continue;
            }

            using var doc = JsonDocument.Parse(clientData);
            var root = doc.RootElement;
            var names = ExtractConnectionReferenceLogicalNames(root);

            foreach (var name in names)
            {
                set.Add(name);
            }
        }

        return set.ToImmutableArray();
    }

    internal static string GetRawClientData(CloudFlowDefinition? flow)
    {
        if (flow?.ExtensionData?.Properties.TryGetValue("clientdata", out var value) == true && value is StringDataValue s && !string.IsNullOrEmpty(s.Value))
        {
            return s.Value ?? string.Empty;
        }

        return string.Empty;
    }

    private static string GetClientData(CloudFlowDefinition? flow)
    {
        var raw = GetRawClientData(flow);
        return string.IsNullOrEmpty(raw) ? string.Empty : IndentJson(raw);
    }

    private static string IndentJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(document.RootElement, IndentedJsonOptions);
        }
        catch (JsonException)
        {
            return json;
        }
    }

    internal static string GetWorkflowMetadata(CloudFlowDefinition? flow)
    {
        if (flow?.ExtensionData?.Properties.TryGetValue("metadata", out var value) == true && value is StringDataValue s && !string.IsNullOrEmpty(s.Value))
        {
            return s.Value ?? string.Empty;
        }

        return string.Empty;
    }

    private static string NormalizeWorkflowMetadata(WorkflowMetadata workflow) => WorkflowMetadataFile.Write(workflow);

    private static async Task WriteFileIfChangedAsync(IFileAccessor fileAccessor, AgentFilePath finalPath, string content, CancellationToken cancellationToken)
    {
        if (fileAccessor.Exists(finalPath) && string.Equals(await fileAccessor.ReadStringAsync(finalPath, cancellationToken).ConfigureAwait(false), content, StringComparison.Ordinal))
        {
            return;
        }

        var tempPath = new AgentFilePath($"{finalPath}.tmp");
#if NETSTANDARD2_0
        using (var stream = fileAccessor.OpenWrite(tempPath))
        using (var writer = new StreamWriter(stream, Encoding.UTF8))
        {
            await writer.WriteAsync(content).ConfigureAwait(false);
        }
#else
        var stream = fileAccessor.OpenWrite(tempPath);
        await using (stream.ConfigureAwait(false))
        {
            var writer = new StreamWriter(stream, Encoding.UTF8);
            await using (writer.ConfigureAwait(false))
            {
                await writer.WriteAsync(content).ConfigureAwait(false);
            }
        }
#endif
        fileAccessor.Replace(tempPath, finalPath);
    }

    private static async Task WriteBytesIfChangedAsync(IFileAccessor fileAccessor, AgentFilePath path, byte[] content, CancellationToken cancellationToken)
    {
        if (!fileAccessor.Exists(path) || !(await fileAccessor.ReadBytesAsync(path, cancellationToken).ConfigureAwait(false)).SequenceEqual(content))
        {
            await fileAccessor.WriteAsync(path, content, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static (CloudFlowDefinition, ImmutableArray<string>) GetFlowDefinition(WorkflowMetadata workflow)
    {
        RecordDataType? inputType = null;
        RecordDataType? outputType = null;
        var workflowConnectionNames = ImmutableArray<string>.Empty;
        if (workflow.ClientData is { } clientData && !string.IsNullOrWhiteSpace(clientData))
        {
            using var document = JsonDocument.Parse(clientData);
            var root = document.RootElement;
            inputType = ExtractRecordDataType(
                root,
                "properties",
                "definition",
                "triggers",
                "manual",
                "inputs",
                "schema",
                "properties"
            );

            outputType = ExtractWorkflowOutputType(root);
            workflowConnectionNames = ExtractConnectionReferenceLogicalNames(root);
            workflow.ConnectionReferences = workflowConnectionNames.ToList();
        }

        var cloudFlowDefinition = new CloudFlowDefinition(
            displayName: workflow.Name,
            isEnabled: true,
            workflowId: new FlowId(workflow.WorkflowId),
            inputType: inputType,
            outputType: outputType,
            extensionData: new RecordDataValue(BuildFlowExtensionData(workflow))
        );

        return (cloudFlowDefinition, workflowConnectionNames);
    }

    private static ImmutableDictionary<string, DataValue> BuildFlowExtensionData(WorkflowMetadata workflow)
    {
        var properties = ImmutableDictionary<string, DataValue>.Empty.Add("metadata", DataValue.Create(NormalizeWorkflowMetadata(workflow)));

        if (workflow.ClientData is { } clientData && !string.IsNullOrWhiteSpace(clientData))
        {
            properties = properties.Add("clientdata", DataValue.Create(clientData));
        }

        return properties;
    }

    private static ImmutableArray<string> ExtractConnectionReferenceLogicalNames(JsonElement root) =>
        WorkflowDefinitionFile.ConnectionReferences(root).Select(reference => reference.LogicalName).ToImmutableArray();

    private static RecordDataType? ExtractRecordDataType(JsonElement root, params string[] propertyPath)
    {
        var current = root;
        foreach (var prop in propertyPath)
        {
            if (!current.TryGetProperty(prop, out current))
            {
                return null;
            }
        }

        var dict = new Dictionary<string, PropertyInfo>();
        foreach (var prop in current.EnumerateObject())
        {
            dict[prop.Name] = AiPromptProjection.CreatePropertyInfoFromJson(prop.Value, prop.Name);
        }

        return dict.Count == 0 ? null : new RecordDataType(dict.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase));
    }

    private static RecordDataType? ExtractWorkflowOutputType(JsonElement root)
    {
        if (!root.TryGetProperty("properties", out var props) || !props.TryGetProperty("definition", out var definition) || !definition.TryGetProperty("actions", out var actions))
        {
            return null;
        }

        var properties = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
        CollectResponseOutputs(actions, properties);

        return properties.Count == 0 ? null : new RecordDataType(properties.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase));
    }

    private static void CollectResponseOutputs(JsonElement actions, Dictionary<string, PropertyInfo> properties)
    {
        if (actions.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var actionProperty in actions.EnumerateObject())
        {
            var actionValue = actionProperty.Value;
            if (actionValue.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var isResponse = actionValue.TryGetProperty("type", out var typeNode) && string.Equals(typeNode.GetString(), "Response", StringComparison.OrdinalIgnoreCase);

            if (isResponse && actionValue.TryGetProperty("inputs", out var inputs) && inputs.TryGetProperty("schema", out var schema) && schema.TryGetProperty("properties", out var outputProps) && outputProps.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in outputProps.EnumerateObject())
                {
                    if (!properties.ContainsKey(prop.Name))
                    {
                        properties[prop.Name] = AiPromptProjection.CreatePropertyInfoFromJson(prop.Value, prop.Name);
                    }
                }
            }

            // Recurse into nested actions
            if (actionValue.TryGetProperty("actions", out var nestedActions))
            {
                CollectResponseOutputs(nestedActions, properties);
            }

            if (actionValue.TryGetProperty("else", out var elseBranch) && elseBranch.TryGetProperty("actions", out var elseActions))
            {
                CollectResponseOutputs(elseActions, properties);
            }

            if (actionValue.TryGetProperty("cases", out var cases) && cases.ValueKind == JsonValueKind.Object)
            {
                foreach (var caseProperty in cases.EnumerateObject())
                {
                    if (caseProperty.Value.ValueKind == JsonValueKind.Object && caseProperty.Value.TryGetProperty("actions", out var caseActions))
                    {
                        CollectResponseOutputs(caseActions, properties);
                    }
                }
            }

            if (actionValue.TryGetProperty("default", out var defaultBranch) && defaultBranch.TryGetProperty("actions", out var defaultActions))
            {
                CollectResponseOutputs(defaultActions, properties);
            }
        }
    }

    private Task WriteConnectionReferencesAsync(IFileAccessor fileAccessor, DefinitionBase definition, bool isCliAgent, CancellationToken cancellationToken)
    {
        ConnectionReferenceStore.Write(
            fileAccessor,
            definition.ConnectionReferences,
            isCliAgent ? ConnectionReferenceLayout.Layered : ConnectionReferenceLayout.Flat,
            _syncProgress.Report,
            cancellationToken);

        return Task.CompletedTask;
    }

    private async Task WriteCustomConnectorsAsync(IFileAccessor fileAccessor, DirectoryPath workspaceFolder, DefinitionBase definition, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken, bool preserveLocalChanges = false)
    {
        var internalIdToConnectorId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var preservedConnectors = preserveLocalChanges ? (await ReadLocalConnectorsAsync(fileAccessor, cancellationToken).ConfigureAwait(false)).Where(localConnector => localConnector.Snapshot.IsChangedLocally).ToList() : new List<LocalConnector>();

        if (!definition.ConnectionReferences.IsDefaultOrEmpty)
        {
            foreach (var cr in definition.ConnectionReferences)
            {
                var internalId = SyncDataverseClient.ExtractConnectorInternalId(cr.ConnectorId.ToString());
                if (internalId is null || internalId.Length == 0)
                {
                    continue;
                }

                internalIdToConnectorId[internalId] = cr.ConnectorId.ToString();
            }
        }

        CustomConnectorMetadata[]? connectorVersions = null;
        if (internalIdToConnectorId.Count > 0)
        {
            try
            {
                connectorVersions = await dataverseClient.GetConnectorVersionsByInternalIdsAsync(internalIdToConnectorId.Keys, isManaged: false, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _syncProgress.Report($"Failed to probe custom connector versions: {ex.Message}");
                connectorVersions = null;
            }
        }

        var existingConnectorRowIds = internalIdToConnectorId.Count == 0
            ? new HashSet<Guid>()
            : connectorVersions == null ? null : new HashSet<Guid>(connectorVersions.Select(c => c.ConnectorId));

        var existingFolders = new Dictionary<Guid, string>();

        void TryDeleteConnectorFolder(string folderPath, string folderName)
        {
            if (preservedConnectors.Any(localConnector => string.Equals(localConnector.Folder, folderPath, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            try
            {
                fileAccessor.DeleteDirectory(new AgentFilePath(folderPath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _syncProgress.Report($"Failed to remove connector folder '{folderName}': {ex.Message}");
            }
        }

        foreach (var existing in EnumerateComponentFolders(fileAccessor, CustomConnectorLayout.FolderName))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folderName = GetComponentFolderName(existing);
            var guid = ComponentFolderName.ExtractTrailingGuid(folderName);

            if (guid == null)
            {
                continue;
            }

            if (existingConnectorRowIds == null || existingConnectorRowIds.Contains(guid.Value))
            {
                existingFolders[guid.Value] = existing;
                continue;
            }

            TryDeleteConnectorFolder(existing, folderName);
        }

        if (internalIdToConnectorId.Count == 0)
        {
            return;
        }

        var versionBaseline = SyncStateMap.Read(fileAccessor, ConnectorsDownloadStatePath);
        var connectorCloudCopies = SyncedAssetKind.CustomConnector.ReadCloudCopies(fileAccessor);
        var cloudCopyOnlyConnectorIds = new HashSet<Guid>();

        List<string> internalIdsToDownload;
        if (connectorVersions == null)
        {
            internalIdsToDownload = internalIdToConnectorId.Keys.ToList();
        }
        else
        {
            internalIdsToDownload = new List<string>();
            foreach (var connectorVersion in connectorVersions)
            {
                if (connectorVersion.ConnectorInternalId is not { } internalId || string.IsNullOrWhiteSpace(internalId))
                {
                    continue;
                }

                var unchanged = existingFolders.TryGetValue(connectorVersion.ConnectorId, out var existingFolder)
                    && string.Equals(GetConnectorBaseVersion(await TryReadConnectorMetadataAsync(fileAccessor, existingFolder, cancellationToken).ConfigureAwait(false), connectorVersion.ConnectorId, versionBaseline), FormatConnectorVersion(connectorVersion.VersionNumber), StringComparison.Ordinal);
                if (!unchanged)
                {
                    internalIdsToDownload.Add(internalId);
                }
                else if (!connectorCloudCopies.ContainsKey(SyncedAssetKind.CustomConnector.GetFileSchemaName(connectorVersion.ConnectorId, CustomConnectorLayout.MetadataFileName)))
                {
                    internalIdsToDownload.Add(internalId);
                    cloudCopyOnlyConnectorIds.Add(connectorVersion.ConnectorId);
                }
            }
        }

        CustomConnectorMetadata[] connectors;
        if (internalIdsToDownload.Count == 0)
        {
            connectors = Array.Empty<CustomConnectorMetadata>();
        }
        else
        {
            try
            {
                connectors = await dataverseClient.DownloadConnectorsByInternalIdsAsync(internalIdsToDownload, isManaged: false, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _syncProgress.Report($"Failed to download custom connectors: {ex.Message}");
                return;
            }
        }

        if (connectorVersions == null)
        {
            var downloadedRowIds = new HashSet<Guid>(connectors.Select(connector => connector.ConnectorId));
            foreach (var existing in EnumerateComponentFolders(fileAccessor, CustomConnectorLayout.FolderName))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var folderName = GetComponentFolderName(existing);
                var guid = ComponentFolderName.ExtractTrailingGuid(folderName);
                if (guid == null || downloadedRowIds.Contains(guid.Value))
                {
                    continue;
                }

                TryDeleteConnectorFolder(existing, folderName);
            }
        }

        var locallyChangedConnectors = new Dictionary<Guid, SyncedAssetSnapshot>();
        foreach (var localConnector in connectors.Length == 0 ? Array.Empty<LocalConnector>() : await ReadLocalConnectorsAsync(fileAccessor, cancellationToken).ConfigureAwait(false))
        {
            if (localConnector.Snapshot.IsChangedLocally)
            {
                locallyChangedConnectors[localConnector.Snapshot.Id] = localConnector.Snapshot;
            }
        }

        var contents = connectors.Where(connector => !cloudCopyOnlyConnectorIds.Contains(connector.ConnectorId) && !preservedConnectors.Any(localConnector => localConnector.Snapshot.Id == connector.ConnectorId)).Select(connector => ProjectConnectorFolder(connector, ResolveConnectorFolder(connector, existingFolders))).Where(content => !locallyChangedConnectors.TryGetValue(content.Connector.ConnectorId, out var snapshot) || SyncedAssetChangeDetector.GetRemoteChangeType(snapshot, new RemoteAssetState(FormatConnectorVersion(content.Connector.VersionNumber), content.Files, content.ContentHash)) != null).ToList();

#if NETSTANDARD2_0
        foreach (var content in contents)
        {
            await WriteConnectorFolderAsync(fileAccessor, content, cancellationToken).ConfigureAwait(false);
        }
#else
        await Parallel.ForEachAsync(contents, new ParallelOptions
        {
            MaxDegreeOfParallelism = MaxParallelSyncOperations,
            CancellationToken = cancellationToken
        }, async (content, ct) => await WriteConnectorFolderAsync(fileAccessor, content, ct).ConfigureAwait(false)).ConfigureAwait(false);
#endif

        RecordConnectorBaselines(fileAccessor, contents);
        RecordCloudCopies(fileAccessor, SyncedAssetKind.CustomConnector, connectors.Where(connector => cloudCopyOnlyConnectorIds.Contains(connector.ConnectorId)).Select(connector => (connector.ConnectorId, ProjectConnectorFolder(connector, ResolveConnectorFolder(connector, existingFolders)).Files)).ToList());

        if (connectorVersions != null)
        {
            var scheduledForDownload = new HashSet<string>(internalIdsToDownload, StringComparer.OrdinalIgnoreCase);
            var writtenConnectorRowIds = connectors.Select(connector => connector.ConnectorId).ToHashSet();
            foreach (var connectorVersion in connectorVersions.Where(connectorVersion => connectorVersion.ConnectorInternalId is { } internalId && !string.IsNullOrWhiteSpace(internalId) && scheduledForDownload.Contains(internalId) && !writtenConnectorRowIds.Contains(connectorVersion.ConnectorId)))
            {
                _syncProgress.Report($"Custom connector '{connectorVersion.ConnectorInternalId}' was not returned by the download; keeping its previous download baseline.");
            }
        }
    }

    private static string FormatConnectorVersion(long? versionNumber) => versionNumber?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;

    private static string? GetConnectorBaseVersion(CustomConnectorMetadata? folderMetadata, Guid connectorId, IReadOnlyDictionary<string, string> downloadedVersions) => folderMetadata?.VersionNumber is { } versionNumber ? FormatConnectorVersion(versionNumber) : downloadedVersions.TryGetValue(connectorId.ToString("N"), out var downloadedVersion) ? downloadedVersion : null;

    private static void RecordConnectorBaselines(IFileAccessor fileAccessor, IReadOnlyCollection<ConnectorFolderContent> serverContents)
    {
        if (serverContents.Count == 0)
        {
            return;
        }

        var contentHashes = SyncStateMap.Read(fileAccessor, ConnectorsSyncStatePath);
        var versions = SyncStateMap.Read(fileAccessor, ConnectorsDownloadStatePath);
        foreach (var content in serverContents)
        {
            var key = content.Connector.ConnectorId.ToString("N");
            contentHashes[key] = content.ContentHash;
            versions[key] = FormatConnectorVersion(content.Connector.VersionNumber);
        }

        SyncStateMap.Write(fileAccessor, ConnectorsSyncStatePath, contentHashes);
        SyncStateMap.Write(fileAccessor, ConnectorsDownloadStatePath, versions);
        RecordCloudCopies(fileAccessor, SyncedAssetKind.CustomConnector, serverContents.Select(content => (content.Connector.ConnectorId, content.Files)).ToList());
    }

    private static void RecordCloudCopies(IFileAccessor fileAccessor, SyncedAssetKind kind, IReadOnlyCollection<(Guid Id, IReadOnlyDictionary<string, string> Files)> serverCopies, bool replaceAll = false)
    {
        if (serverCopies.Count == 0)
        {
            return;
        }

        var cloudCopies = replaceAll ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : kind.ReadCloudCopies(fileAccessor);
        foreach (var serverCopy in serverCopies)
        {
            kind.SetCloudCopy(cloudCopies, serverCopy.Id, serverCopy.Files);
        }

        kind.WriteCloudCopies(fileAccessor, cloudCopies);
    }

    private static string ComputeConnectorContentHash(CustomConnectorMetadata connector) => ComputeConnectorContentHash(connector, connector.OpenApiDefinition, connector.ConnectionParameters, connector.PolicyTemplateInstances, connector.IconBlobBase64);

    private static string ComputeConnectorContentHash(CustomConnectorMetadata connector, string? openApiDefinition, string? connectionParameters, string? policyTemplateInstances, string? iconBase64)
    {
        var builder = new StringBuilder();
        builder.Append(connector.ConnectorId.ToString("N"));
        AppendHashField(builder, connector.Name);
        AppendHashField(builder, connector.DisplayName);
        AppendHashField(builder, connector.Description);
        AppendHashField(builder, connector.ConnectorInternalId);
        AppendHashField(builder, connector.IconBrandColor);
        AppendHashField(builder, iconBase64);
        AppendHashField(builder, connector.ConnectorType?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AppendHashField(builder, NormalizeJsonForHash(openApiDefinition));
        AppendHashField(builder, NormalizeJsonForHash(connectionParameters));
        AppendHashField(builder, NormalizeJsonForHash(connector.ConnectionParameterSets));
        AppendHashField(builder, NormalizeJsonForHash(policyTemplateInstances));

        return Sha256Base64(builder.ToString());
    }

    private static void AppendHashField(StringBuilder sb, string? value)
    {
        sb.Append('\u001f').Append(value ?? string.Empty);
    }

    private static string NormalizeJsonForHash(string? value)
    {
        if (value is null || string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(value);
            return JsonSerializer.Serialize(doc.RootElement);
        }
        catch (JsonException)
        {
            return value;
        }
    }

    private static Dictionary<string, string> ReadKnowledgeSyncState(IFileAccessor fileAccessor)
        => SyncStateMap.Read(fileAccessor, KnowledgeSyncStatePath);

    private static void WriteKnowledgeSyncState(IFileAccessor fileAccessor, IReadOnlyDictionary<string, string> state)
        => SyncStateMap.Write(fileAccessor, KnowledgeSyncStatePath, state);

    private static Dictionary<string, string> ReadAiPromptSyncState(IFileAccessor fileAccessor)
        => SyncStateMap.Read(fileAccessor, AiPromptsSyncStatePath);

    private static void WriteAiPromptSyncState(IFileAccessor fileAccessor, IReadOnlyDictionary<string, string> state)
        => SyncStateMap.Write(fileAccessor, AiPromptsSyncStatePath, state);

    private static string ComputeAiPromptHash(string? metadataYaml, string? promptJson)
    {
        return Sha256Base64((metadataYaml ?? string.Empty) + "\u001f" + (promptJson ?? string.Empty));
    }

    private static string Sha256Base64(string value)
    {
        using var sha = SHA256.Create();
        return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(value)));
    }

    private static string? ComputeKnowledgeFileHash(IFileAccessor fileAccessor, AgentFilePath knowledgeFile)
    {
        try
        {
            using var stream = fileAccessor.OpenRead(knowledgeFile);
            using var sha = SHA256.Create();
            var bytes = sha.ComputeHash(stream);
            return Convert.ToBase64String(bytes);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void RecordKnowledgeFilesBaseline(IFileAccessor fileAccessor, DefinitionBase snapshot, IEnumerable<FileAttachmentComponent> components, IReadOnlyDictionary<string, string> folderOverrides)
    {
        var state = ReadKnowledgeSyncState(fileAccessor);
        var changed = false;
        foreach (var component in components)
        {
            if (string.IsNullOrEmpty(component.DisplayName))
            {
                continue;
            }

            var componentPath = GetStickyComponentPath(component, snapshot, folderOverrides);
            var contentPath = GetKnowledgeContentFilePath(componentPath, component.DisplayName ?? string.Empty);
            if (!fileAccessor.Exists(contentPath))
            {
                continue;
            }

            var hash = ComputeKnowledgeFileHash(fileAccessor, contentPath);
            if (hash == null)
            {
                continue;
            }

            var key = GetKnowledgeSyncKey(component);
            if (!state.TryGetValue(key, out var existing) || !string.Equals(existing, hash, StringComparison.Ordinal))
            {
                state[key] = hash;
                changed = true;
            }
        }

        if (changed)
        {
            WriteKnowledgeSyncState(fileAccessor, state);
        }
    }

    public async Task<CustomConnectorPushResult> PushCustomConnectorsAsync(DirectoryPath workspaceFolder, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken, bool overwriteRemoteChanges = false)
    {
        var fileAccessor = this.OpenWorkspace(workspaceFolder);
        var localConnectors = await ReadLocalConnectorsAsync(fileAccessor, cancellationToken).ConfigureAwait(false);
        var changedConnectors = localConnectors.Where(localConnector => localConnector.Snapshot.IsChangedLocally).ToList();
        var remoteConnectors = changedConnectors.Count == 0 ? Array.Empty<CustomConnectorMetadata>() : await GetConnectorVersionsAsync(dataverseClient, changedConnectors, cancellationToken).ConfigureAwait(false);
        var remoteVersions = new Dictionary<Guid, long?>();
        foreach (var remoteConnector in remoteConnectors)
        {
            remoteVersions[remoteConnector.ConnectorId] = remoteConnector.VersionNumber;
        }

        var serverConnectors = new Dictionary<Guid, CustomConnectorMetadata>();
        foreach (var serverConnector in await DownloadConnectorsAsync(dataverseClient, remoteConnectors, cancellationToken).ConfigureAwait(false))
        {
            serverConnectors[serverConnector.ConnectorId] = serverConnector;
        }

        var serverContents = new List<ConnectorFolderContent>();
        var created = new List<Change>();
        var updated = new List<Change>();
        var failed = new List<Change>();
        var failureReasons = new List<string>();

        void Fail(Change change, string reason)
        {
            _syncProgress.Report(reason);
            failed.Add(change);
            failureReasons.Add(reason);
        }

        try
        {
            foreach (var localConnector in changedConnectors)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var serverContent = serverConnectors.TryGetValue(localConnector.Snapshot.Id, out var serverConnector) ? ProjectConnectorFolder(serverConnector, localConnector.Folder) : null;
                if (serverContent != null && string.Equals(serverContent.ContentHash, localConnector.Snapshot.ContentHash, StringComparison.Ordinal))
                {
                    await WriteConnectorFolderIfUnchangedAsync(fileAccessor, serverContent, localConnector, cancellationToken).ConfigureAwait(false);
                    serverContents.Add(serverContent);
                    continue;
                }

                var exists = remoteVersions.TryGetValue(localConnector.Snapshot.Id, out var remoteVersion);
                var change = localConnector.Snapshot.ToChange(exists ? ChangeType.Update : ChangeType.Create);
                if (!overwriteRemoteChanges && SyncedAssetChangeDetector.GetRemoteChangeType(localConnector.Snapshot, exists ? new RemoteAssetState(FormatConnectorVersion(remoteVersion), serverContent?.Files, serverContent?.ContentHash) : null) != null)
                {
                    Fail(change, DescribeConnectorChangedInTheCloud(localConnector.Snapshot.Name));
                    continue;
                }

                CustomConnectorMetadata storedConnector;
                try
                {
                    storedConnector = await SaveConnectorAsync(dataverseClient, localConnector.Connector, exists, overwriteRemoteChanges ? null : remoteVersion, cancellationToken).ConfigureAwait(false);
                }
                catch (DataverseRequestException exception) when (exception.StatusCode == System.Net.HttpStatusCode.PreconditionFailed)
                {
                    Fail(change, DescribeConnectorChangedInTheCloud(localConnector.Snapshot.Name));
                    continue;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    Fail(change, $"Failed to push custom connector '{localConnector.Snapshot.Name}': {exception.Message}");
                    continue;
                }

                var content = ProjectConnectorFolder(storedConnector, localConnector.Folder);
                await WriteConnectorFolderIfUnchangedAsync(fileAccessor, content, localConnector, cancellationToken).ConfigureAwait(false);
                serverContents.Add(content);
                (exists ? updated : created).Add(change);
            }
        }
        finally
        {
            RecordConnectorBaselines(fileAccessor, serverContents);
        }

        var failedSchemaNames = failed.Select(change => change.SchemaName).ToHashSet();
        var pushedRowIds = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (var localConnector in localConnectors.Where(localConnector => !failedSchemaNames.Contains(localConnector.Snapshot.SchemaName)))
        {
            if (localConnector.Connector.ConnectorInternalId is { } internalId && !string.IsNullOrWhiteSpace(internalId))
            {
                pushedRowIds[internalId] = localConnector.Snapshot.Id;
            }
        }

        return new CustomConnectorPushResult { PushedRowIds = pushedRowIds, Created = created, Updated = updated, Failed = failed, FailureReasons = failureReasons };
    }

    private static async Task<IReadOnlyList<LocalConnector>> ReadLocalConnectorsAsync(IFileAccessor fileAccessor, CancellationToken cancellationToken)
    {
        var localConnectors = new List<LocalConnector>();
        var contentHashes = SyncStateMap.Read(fileAccessor, ConnectorsSyncStatePath);
        var versions = SyncStateMap.Read(fileAccessor, ConnectorsDownloadStatePath);

        foreach (var folder in EnumerateComponentFolders(fileAccessor, CustomConnectorLayout.FolderName))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await LoadLocalConnectorAsync(fileAccessor, folder, cancellationToken).ConfigureAwait(false) is not { } connector)
            {
                continue;
            }

            var key = connector.ConnectorId.ToString("N");
            var baselineHash = contentHashes.TryGetValue(key, out var contentHash) ? contentHash : null;
            var baseVersion = baselineHash == null ? null : GetConnectorBaseVersion(connector, connector.ConnectorId, versions);
            localConnectors.Add(new LocalConnector(connector, folder, new SyncedAssetSnapshot(SyncedAssetKind.CustomConnector, connector.ConnectorId, FirstNonBlank(connector.DisplayName, connector.Name) ?? key, folder, ComputeConnectorContentHash(connector), baselineHash, baseVersion, versions.TryGetValue(key, out var recordedVersion) && string.Equals(baseVersion, recordedVersion, StringComparison.Ordinal) ? baselineHash : null)));
        }

        return localConnectors;
    }

    private static async Task<ImmutableArray<Change>> GetRemoteConnectorChangesAsync(IFileAccessor fileAccessor, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken)
    {
        var localConnectors = await ReadLocalConnectorsAsync(fileAccessor, cancellationToken).ConfigureAwait(false);
        if (localConnectors.Count == 0)
        {
            return ImmutableArray<Change>.Empty;
        }

        var remoteConnectors = new Dictionary<Guid, CustomConnectorMetadata>();
        foreach (var remoteConnector in await GetConnectorVersionsAsync(dataverseClient, localConnectors, cancellationToken).ConfigureAwait(false))
        {
            remoteConnectors[remoteConnector.ConnectorId] = remoteConnector;
        }

        var remoteStates = remoteConnectors.ToDictionary(entry => entry.Key, entry => new RemoteAssetState(FormatConnectorVersion(entry.Value.VersionNumber), null, null));
        var changedFolders = new Dictionary<Guid, string>();
        foreach (var localConnector in localConnectors.Where(localConnector => SyncedAssetChangeDetector.GetRemoteChangeType(localConnector.Snapshot, remoteStates.TryGetValue(localConnector.Snapshot.Id, out var remoteState) ? remoteState : null) is ChangeType.Create or ChangeType.Update))
        {
            changedFolders[localConnector.Snapshot.Id] = localConnector.Folder;
        }

        foreach (var downloadedConnector in await DownloadConnectorsAsync(dataverseClient, changedFolders.Keys.Select(connectorId => remoteConnectors[connectorId]), cancellationToken).ConfigureAwait(false))
        {
            if (changedFolders.TryGetValue(downloadedConnector.ConnectorId, out var folder))
            {
                var content = ProjectConnectorFolder(downloadedConnector, folder);
                remoteStates[downloadedConnector.ConnectorId] = remoteStates[downloadedConnector.ConnectorId] with { Files = content.Files, ContentHash = content.ContentHash };
            }
        }

        return SyncedAssetChangeDetector.DetectRemoteChanges(localConnectors.Select(localConnector => localConnector.Snapshot), remoteStates, CreateCloudCopyReader(fileAccessor)).ToImmutableArray();
    }

    private static async Task<CustomConnectorMetadata[]> GetConnectorVersionsAsync(ISyncDataverseClient dataverseClient, IReadOnlyCollection<LocalConnector> localConnectors, CancellationToken cancellationToken) => dataverseClient is ICustomConnectorOperations connectorOperations
        ? await connectorOperations.GetConnectorVersionsByIdsAsync(localConnectors.Select(localConnector => localConnector.Snapshot.Id).Distinct().ToList(), cancellationToken).ConfigureAwait(false)
        : await dataverseClient.GetConnectorVersionsByInternalIdsAsync(localConnectors.Select(localConnector => localConnector.Connector.ConnectorInternalId).OfType<string>(), isManaged: true, cancellationToken).ConfigureAwait(false);

    private static async Task<CustomConnectorMetadata> SaveConnectorAsync(ISyncDataverseClient dataverseClient, CustomConnectorMetadata connector, bool exists, long? expectedVersion, CancellationToken cancellationToken)
    {
        if (dataverseClient is ICustomConnectorOperations connectorOperations)
        {
            return await connectorOperations.SaveConnectorAsync(connector, exists, expectedVersion, cancellationToken).ConfigureAwait(false);
        }

        await dataverseClient.UpsertConnectorAsync(connector, cancellationToken).ConfigureAwait(false);
        return (await DownloadConnectorsAsync(dataverseClient, new[] { connector }, cancellationToken).ConfigureAwait(false)).FirstOrDefault(storedConnector => storedConnector.ConnectorId == connector.ConnectorId) ?? throw new InvalidOperationException($"Connector '{connector.ConnectorId}' was not returned after it was saved.");
    }

    private static string DescribeConnectorChangedInTheCloud(string name) => $"Failed to push custom connector '{name}': it changed in the cloud since it was last synced. Get the latest changes, or overwrite the cloud copy.";

    internal static CustomConnectorMetadata? ParseLocalConnector(string metadataText, string folderName)
    {
        var connector = JsonSerializer.Deserialize<CustomConnectorMetadata>(metadataText, LocalConnectorJsonOptions);

        if (connector is not null && connector.ConnectorId == Guid.Empty)
        {
            connector.ConnectorId = ComponentFolderName.ExtractTrailingGuid(folderName) ?? Guid.Empty;
        }

        return connector is null || connector.ConnectorId == Guid.Empty ? null : connector;
    }

    private async Task WriteConnectorFolderIfUnchangedAsync(IFileAccessor fileAccessor, ConnectorFolderContent content, LocalConnector localConnector, CancellationToken cancellationToken)
    {
        var current = await LoadLocalConnectorAsync(fileAccessor, localConnector.Folder, cancellationToken).ConfigureAwait(false);
        if (current != null && string.Equals(ComputeConnectorContentHash(current), localConnector.Snapshot.ContentHash, StringComparison.Ordinal))
        {
            await WriteConnectorFolderAsync(fileAccessor, content, cancellationToken).ConfigureAwait(false);
        }
        else if (current?.VersionNumber is { } folderVersion && folderVersion == localConnector.FolderVersion && content.Connector.VersionNumber is { } savedVersion)
        {
            await WriteConnectorVersionAsync(fileAccessor, localConnector.Folder, savedVersion, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task WriteConnectorVersionAsync(IFileAccessor fileAccessor, string folder, long versionNumber, CancellationToken cancellationToken)
    {
        var metadataPath = new AgentFilePath($"{folder}/{CustomConnectorLayout.MetadataFileName}");
        try
        {
            if (JsonNode.Parse(await fileAccessor.ReadStringAsync(metadataPath, cancellationToken).ConfigureAwait(false), new JsonNodeOptions { PropertyNameCaseInsensitive = true }) is JsonObject metadata && metadata.ContainsKey("versionnumber"))
            {
                metadata["versionnumber"] = versionNumber;
                await WriteFileIfChangedAsync(fileAccessor, metadataPath, metadata.ToJsonString(IndentedJsonOptions), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or IOException)
        {
            _syncProgress.Report($"Failed to record version {versionNumber} in {metadataPath}: {exception.Message}");
        }
    }

    private static async Task<CustomConnectorMetadata[]> DownloadConnectorsAsync(ISyncDataverseClient dataverseClient, IEnumerable<CustomConnectorMetadata> connectorVersions, CancellationToken cancellationToken)
    {
        var internalIds = connectorVersions.Select(connectorVersion => connectorVersion.ConnectorInternalId).OfType<string>().Where(internalId => !string.IsNullOrWhiteSpace(internalId)).ToList();
        return internalIds.Count == 0 ? Array.Empty<CustomConnectorMetadata>() : await dataverseClient.DownloadConnectorsByInternalIdsAsync(internalIds, isManaged: true, cancellationToken).ConfigureAwait(false);
    }

    private static ConnectorFolderContent ProjectConnectorFolder(CustomConnectorMetadata connector, string folder)
    {
        var openApiDefinition = connector.OpenApiDefinition is { } definition && !string.IsNullOrWhiteSpace(definition) ? IndentJson(definition) : null;
        var connectionParameters = IndentJson(connector.ConnectionParameters is { } parameters && !string.IsNullOrWhiteSpace(parameters) ? parameters : "{}");
        var policyTemplateInstances = IndentJson(connector.PolicyTemplateInstances is { } policies && !string.IsNullOrWhiteSpace(policies) ? policies : "{}");
        var icon = TryDecodeBase64(connector.IconBlobBase64);
        var metadata = JsonSerializer.SerializeToNode(connector, IndentedJsonOptions) as JsonObject ?? throw new InvalidOperationException("A connector must serialize to a JSON object.");
        metadata["openapidefinition"] = openApiDefinition == null ? null : $"{folder}/{CustomConnectorLayout.OpenApiDefinitionFileName}";
        metadata["connectionparameters"] = $"{folder}/{CustomConnectorLayout.ConnectionParametersFileName}";
        metadata["policytemplateinstances"] = $"{folder}/{CustomConnectorLayout.PolicyTemplateInstancesFileName}";
        metadata["iconblob"] = icon == null ? null : $"{folder}/{CustomConnectorLayout.IconFileName}";
        return new ConnectorFolderContent(connector, folder, metadata.ToJsonString(IndentedJsonOptions), openApiDefinition, connectionParameters, policyTemplateInstances, icon, ComputeConnectorContentHash(connector, openApiDefinition, connectionParameters, policyTemplateInstances, icon == null ? null : Convert.ToBase64String(icon)));
    }

    private async Task WriteConnectorFolderAsync(IFileAccessor fileAccessor, ConnectorFolderContent content, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (content.Icon == null && !string.IsNullOrWhiteSpace(content.Connector.IconBlobBase64))
        {
            _syncProgress.Report($"Connector '{content.Connector.ConnectorInternalId}': icon base64 decode failed; skipping {CustomConnectorLayout.IconFileName}");
        }

        if (content.OpenApiDefinition != null)
        {
            await WriteFileIfChangedAsync(fileAccessor, new AgentFilePath($"{content.Folder}/{CustomConnectorLayout.OpenApiDefinitionFileName}"), content.OpenApiDefinition, cancellationToken).ConfigureAwait(false);
        }

        await WriteFileIfChangedAsync(fileAccessor, new AgentFilePath($"{content.Folder}/{CustomConnectorLayout.ConnectionParametersFileName}"), content.ConnectionParameters, cancellationToken).ConfigureAwait(false);
        await WriteFileIfChangedAsync(fileAccessor, new AgentFilePath($"{content.Folder}/{CustomConnectorLayout.PolicyTemplateInstancesFileName}"), content.PolicyTemplateInstances, cancellationToken).ConfigureAwait(false);
        if (content.Icon != null)
        {
            await WriteBytesIfChangedAsync(fileAccessor, new AgentFilePath($"{content.Folder}/{CustomConnectorLayout.IconFileName}"), content.Icon, cancellationToken).ConfigureAwait(false);
        }

        await WriteFileIfChangedAsync(fileAccessor, new AgentFilePath($"{content.Folder}/{CustomConnectorLayout.MetadataFileName}"), content.Metadata, cancellationToken).ConfigureAwait(false);
    }

    private static string ResolveConnectorFolder(CustomConnectorMetadata connector, IReadOnlyDictionary<Guid, string> existingFolders) => existingFolders.TryGetValue(connector.ConnectorId, out var folder) ? folder : $"{CustomConnectorLayout.FolderName}/{SanitizeConnectorFolderName(FirstNonBlank(connector.Name, connector.ConnectorInternalId) ?? connector.ConnectorId.ToString())}-{connector.ConnectorId}";

    private static string? FirstNonBlank(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static byte[]? TryDecodeBase64(string? value)
    {
        if (value is null || string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            return Convert.FromBase64String(value);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private sealed record LocalConnector(CustomConnectorMetadata Connector, string Folder, SyncedAssetSnapshot Snapshot)
    {
        internal long? FolderVersion { get; } = Connector.VersionNumber;
    }

    private sealed record ConnectorFolderContent(CustomConnectorMetadata Connector, string Folder, string Metadata, string? OpenApiDefinition, string ConnectionParameters, string PolicyTemplateInstances, byte[]? Icon, string ContentHash)
    {
        internal IReadOnlyDictionary<string, string> Files => SyncedAssetKind.ToFiles(new (string, string?)[] { (CustomConnectorLayout.MetadataFileName, Metadata), (CustomConnectorLayout.OpenApiDefinitionFileName, OpenApiDefinition), (CustomConnectorLayout.ConnectionParametersFileName, ConnectionParameters), (CustomConnectorLayout.PolicyTemplateInstancesFileName, PolicyTemplateInstances), (CustomConnectorLayout.IconFileName, Icon == null ? null : Convert.ToBase64String(Icon)) });
    }

    private static async Task<CustomConnectorMetadata?> LoadLocalConnectorAsync(IFileAccessor fileAccessor, string folder, CancellationToken cancellationToken)
    {
        var meta = await TryReadConnectorMetadataAsync(fileAccessor, folder, cancellationToken).ConfigureAwait(false);
        if (meta == null)
        {
            return null;
        }

        meta.OpenApiDefinition = await ReadConnectorMetadataAsync(fileAccessor, folder, meta.OpenApiDefinition, cancellationToken).ConfigureAwait(false);
        meta.ConnectionParameters = await ReadConnectorMetadataAsync(fileAccessor, folder, meta.ConnectionParameters, cancellationToken).ConfigureAwait(false);
        meta.PolicyTemplateInstances = await ReadConnectorMetadataAsync(fileAccessor, folder, meta.PolicyTemplateInstances, cancellationToken).ConfigureAwait(false);
        meta.IconBlobBase64 = await ReadConnectorIconAsync(fileAccessor, folder, meta.IconBlobBase64, cancellationToken).ConfigureAwait(false);

        return meta;
    }

    private static async Task<CustomConnectorMetadata?> TryReadConnectorMetadataAsync(IFileAccessor fileAccessor, string folder, CancellationToken cancellationToken)
    {
        var metadataPath = new AgentFilePath($"{folder}/{CustomConnectorLayout.MetadataFileName}");
        if (!fileAccessor.Exists(metadataPath))
        {
            return null;
        }

        string metadataText;
        try
        {
            metadataText = await fileAccessor.ReadStringAsync(metadataPath, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return null;
        }

        try
        {
            return ParseLocalConnector(metadataText, GetComponentFolderName(folder));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<string?> ReadConnectorMetadataAsync(IFileAccessor fileAccessor, string connectorFolder, string? value, CancellationToken cancellationToken)
    {
        var relativePath = TryResolveConnectorRelativePath(connectorFolder, value);
        if (relativePath == null)
        {
            return value;
        }

        var path = new AgentFilePath(relativePath);
        if (!fileAccessor.Exists(path))
        {
            return value;
        }

        return await fileAccessor.ReadStringAsync(path, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> ReadConnectorIconAsync(IFileAccessor fileAccessor, string connectorFolder, string? value, CancellationToken cancellationToken)
    {
        var relativePath = TryResolveConnectorRelativePath(connectorFolder, value);
        if (relativePath == null)
        {
            return value;
        }

        var path = new AgentFilePath(relativePath);
        if (!fileAccessor.Exists(path))
        {
            return value;
        }

        var bytes = await fileAccessor.ReadBytesAsync(path, cancellationToken).ConfigureAwait(false);
        return Convert.ToBase64String(bytes);
    }

    private static string? TryResolveConnectorRelativePath(string connectorFolder, string? value)
    {
        if (value is null || string.IsNullOrWhiteSpace(value) || !value.StartsWith($"{CustomConnectorLayout.FolderName}/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var normalizedValue = value.Replace('\\', '/');
        if (normalizedValue.Split('/').Any(segment => segment == ".." || segment == "."))
        {
            return null;
        }

        var normalizedFolder = connectorFolder.Replace('\\', '/').TrimEnd('/');
        if (!normalizedValue.StartsWith($"{normalizedFolder}/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return normalizedValue;
    }

    internal static string SanitizeConnectorFolderName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsWhiteSpace(ch) || Array.IndexOf(invalid, ch) >= 0)
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }
        var trimmed = sb.ToString().Trim('.', '_', ' ');
        return string.IsNullOrEmpty(trimmed) ? "connector" : trimmed;
    }

    public async Task<ImmutableArray<DirectoryPath>> CloneAllAssetsAsync(
        DirectoryPath rootFolder,
        AgentSyncInfo syncInfo,
        AssetsToClone assetsToClone,
        AgentInfo agentInfo,
        IOperationContextProvider operationContextProvider,
        ISyncDataverseClient dataverseClient,
        CancellationToken cancellationToken)
    {
        if (assetsToClone.CloneAgent)
        {
            AgentIsManagedException.ThrowIfManaged(agentInfo);
        }

        var referenceTracker = new ReferenceTracker();
        var allOperations = await operationContextProvider.GetAllAsync(syncInfo, assetsToClone).ConfigureAwait(false);
        var workspaceFolders = ImmutableArray.CreateBuilder<DirectoryPath>();

        foreach (var operationContext in allOperations)
        {
            string displayName;
            switch (operationContext)
            {
                case BotComponentCollectionAuthoringOperationContext cc:
                    var collectionInfo = agentInfo.ComponentCollections.FirstOrDefault(c => c.Id == cc.BotComponentCollectionReference.CdsId);
                    displayName = collectionInfo?.DisplayName ?? cc.BotComponentCollectionReference.CdsId.ToString();
                    break;
                case AuthoringOperationContext:
                    displayName = agentInfo.DisplayName;
                    break;
                default:
                    throw new InvalidOperationException($"Unknown operation context type {operationContext.GetType()}.");
            }

            var folderName = SanitizeFolderName(displayName);
            if (string.IsNullOrWhiteSpace(folderName))
            {
                throw new InvalidOperationException($"Display name '{displayName}' is not valid for a folder name.");
            }

            var folder = rootFolder.GetChildDirectoryPath(folderName);
            if (this.OpenWorkspace(folder).ListFiles().Any())
            {
                throw new InvalidOperationException($"Destination path '{folder}' already exists and is not an empty directory.");
            }

            workspaceFolders.Add(folder);

            await SaveSyncInfoAsync(folder, syncInfo).ConfigureAwait(false);
            await CloneChangesAsync(folder, referenceTracker, operationContext, dataverseClient, syncInfo, cancellationToken).ConfigureAwait(false);
        }

        // Second pass: fill in cross-workspace reference paths now that all workspaces exist.
        foreach (var folder in workspaceFolders)
        {
            await ApplyTouchupsAsync(folder, referenceTracker, cancellationToken).ConfigureAwait(false);
        }

        return workspaceFolders.ToImmutable();
    }

    /// <summary>
    /// Sanitizes a display name for use as a folder name.
    /// Keeps alphanumeric, underscore, hyphen, space, and Unicode above 128.
    /// Percent-encodes other ASCII characters.
    /// Ported from CloneAgentHandler.SanitizeFolderName in the extension.
    /// </summary>
    internal static string SanitizeFolderName(string displayName)
    {
        displayName = displayName.Trim();

        bool hasValidCharacters = displayName.Any(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' || c > 128);
        if (!hasValidCharacters) return string.Empty;

        return System.Text.RegularExpressions.Regex.Replace(displayName, @"[\u0000-\u007F]", match =>
        {
            char c = match.Value[0];
            if (char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == ' ')
                return c.ToString();
            else
                return "%" + ((int)c).ToString("x2");
        });
    }

    private sealed class ChildAgentFolderCorrelation
    {
        public string FolderName { get; set; } = string.Empty;

        public string Schema { get; set; } = string.Empty;

        public string CurrentFolder { get; set; } = string.Empty;

        public string TargetFolder { get; set; } = string.Empty;

        public bool AmbiguousTarget { get; set; }
    }
}
