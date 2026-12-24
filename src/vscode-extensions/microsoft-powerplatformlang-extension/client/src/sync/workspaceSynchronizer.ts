import * as vscode from 'vscode';
import { resetAccount, hasUsableTenantId, isIdentityUnbound, resolveAccountIdentity } from '../clients/account';
import { AccountInfo, EnvironmentInfo, SyncRequest, SyncResponse, WorkflowResponse, AIPromptResponse } from '../types';
import { CopilotStudioWorkspace, getAccountRepairFailureMessage, isAccountBound, persistWorkspaceConnection, readWorkspaceConnection, repairAccountInfo, resolveAgentManagementEndpoint, tryRepairAgentManagementEndpoint, WorkspaceType } from './localWorkspaces';
import { uploadKnowledgeFiles } from '../knowledgeFiles/uploadKnowledgeFiles';
import { virtualKnowledgeFileSystemProvider } from '../knowledgeFiles/virtualKnowledgeFile';
import { knowledgeTreeDataProvider } from '../knowledgeFiles/knowledgeFileTree';
import { getConnectorOrPromptAssetSchemaName, isConnectorOrPromptSchemaName, LspMethods, TelemetryEventsKeys } from '../constants';
import { lspClient, buildLspRequestPayload, LspRequestError, LSP_UNPUSHED_LOCAL_CHANGES, LSP_LOCAL_CHANGES_DELETED_REMOTELY, LSP_UNKEEPABLE_LOCAL_CHANGES_DELETED_REMOTELY } from '../services/lspClient';
import { replaceLocalChanges, replaceRemoteChanges } from './workspaceScm';
import logger, { formatPii, PiiRedactionType, stripPiiTags } from '../services/logger';

let treeDataProvider: knowledgeTreeDataProvider | undefined;

const map = new Map<string, WorkspaceSynchronizer>();

const errorsShownToTheUser = new WeakSet<Error>();

export enum SyncState {
  Idle,
  Fetching,
  Pulling,
  Pushing,
}

/** Global event fired whenever sync activity changes. Used to refresh UI. */
const _onAnySyncStateChanged = new vscode.EventEmitter<void>();
export const onAnySyncStateChanged = _onAnySyncStateChanged.event;

/** workspaceUri of the workspace currently inside `withSyncCommandBusy`. */
let _activeSyncUri: string | undefined;

/** Returns the workspaceUri of the workspace currently being synced, or undefined. */
export function getActiveSyncUri(): string | undefined {
  return _activeSyncUri;
}

/** Returns the synchronizer's current SyncState for `workspaceUri`, or Idle if none. */
export function getSyncStateFor(workspaceUri: string): SyncState {
  return map.get(workspaceUri)?.syncState ?? SyncState.Idle;
}

/**
 * Wrap a sync command's body so the busy state is held for the full duration
 * across multiple fetch/pull/push steps. Surfaces a native progress bar at
 * the top of the Agent Changes tree view and disables sync buttons via the
 * `mcs.isSyncing` context key.
 *
 * Reentrancy is not supported: if a sync is already running, this throws.
 * UI entry points are gated by `!mcs.isSyncing`, so re-entry can only happen
 * from extension code calling `commands.executeCommand` for a sync command
 * while another sync is in flight -- which is always a bug.
 */
export async function withSyncCommandBusy<T>(workspaceUri: string, body: () => Promise<T>): Promise<T> {
  if (_activeSyncUri !== undefined) {
    throw new Error(`A sync is already in progress for ${_activeSyncUri}; cannot start another for ${workspaceUri}.`);
  }
  _activeSyncUri = workspaceUri;
  _onAnySyncStateChanged.fire();
  try {
    return await vscode.window.withProgress(
      { location: { viewId: 'agent-changes' } },
      body
    );
  } finally {
    _activeSyncUri = undefined;
    _onAnySyncStateChanged.fire();
  }
}

export interface PushOptions {
    suppressErrorNotification?: boolean;
    suppressSuccessNotification?: boolean;
    suppressDisabledWorkflowWarnings?: boolean;
    draftConnectionReferenceWorkflows?: boolean;
    requireNoUnpulledChanges?: boolean;
    approvedEnvironmentVariableOverwrites?: string[];
}

export interface PullOptions {
    suppressErrorNotification?: boolean;
    suppressSuccessNotification?: boolean;
    account?: Partial<AccountInfo>;
    environment?: EnvironmentInfo;
    offerRemoteOverwrite?: boolean;
}

export type RemoteChangeOptions = Pick<PushOptions, 'requireNoUnpulledChanges' | 'approvedEnvironmentVariableOverwrites'> & Pick<PullOptions, 'offerRemoteOverwrite' | 'environment'> & { keepLocalChanges?: boolean; approvedKnowledgeFileDeletions?: string[]; connectionSnapshot?: string };

export type ConflictResolution = 'getRemoteChanges' | 'replaceLocalChanges' | 'overwriteRemoteChanges' | 'keepLocalChanges' | 'deleteLocalFiles';

export class RemoteOverwriteRequestedError extends Error {
  public constructor() {
    super('Applying the local changes over the remote changes was requested.');
    this.name = 'RemoteOverwriteRequestedError';
  }
}

export interface WorkspaceSynchronizer {
    workspace: CopilotStudioWorkspace;
    syncState: SyncState;
    push: (options?: PushOptions) => Promise<SyncResponse | undefined>;
    pull: (virtualProvider: virtualKnowledgeFileSystemProvider, options?: PullOptions) => Promise<SyncResponse | undefined >;
    fetch: () => Promise<void>;
    subscribe: (listener: SyncStateListener) => () => void;
}

interface SyncStateListener {
  (state: SyncState): void | Promise<void>;
}


export function createSyncSuccessLog(workspace: CopilotStudioWorkspace, syncOperation: string, durationMs: number): {
  message: string;
  data: { agentId: string; environmentId: string; syncOperation: string; durationMs: number };
} {
  const protectedAgentName = formatPii(workspace.displayName, PiiRedactionType.AgentName);
  return {
    message: `Completed ${syncOperation} for ${protectedAgentName}`,
    data: {
      agentId: workspace.syncInfo?.agentId ?? '',
      environmentId: workspace.syncInfo?.environmentId ?? '',
      syncOperation,
      durationMs,
    },
  };
}

export function getOrAddSynchronizer(ws: CopilotStudioWorkspace): WorkspaceSynchronizer {
  const uri = ws.workspaceUri.toString();
  const existing = map.get(uri);
  if (existing) {
    existing.workspace = ws;
    return existing;
  }

  const synchronizer = getSynchronizer(ws);
  map.set(uri, synchronizer);
  return synchronizer;
}

export function removeSynchronizer(workspaceUri: string): void {
  map.delete(workspaceUri);
}

function getSynchronizer(ws: CopilotStudioWorkspace): WorkspaceSynchronizer {
  let currentWorkspace = ws;
  let currentState = SyncState.Idle;
  const listeners: SyncStateListener[] = [];

  async function updateSyncState(newState: SyncState) {
    currentState = newState;
    const results = await Promise.allSettled(listeners.map(listener => listener(newState)));
    for (const result of results) {
      if (result.status === 'rejected') {
        logger.logError(TelemetryEventsKeys.SyncWorkspaceError, undefined, {
          message: 'syncStateListener failed',
          error: result.reason,
        });
      }
    }
    _onAnySyncStateChanged.fire();
  }

  async function executeSyncOperation<T>(operation: () => Promise<T>, newState: SyncState): Promise<T> {
    // Prevent concurrent operations
    if (currentState !== SyncState.Idle) {
      throw new Error('Another sync operation is in progress');
    }

    try {
      await updateSyncState(newState);
      return await operation();
    } finally {
      await updateSyncState(SyncState.Idle);
    }
  }

  return {
    get workspace() { return currentWorkspace; },
    set workspace(next: CopilotStudioWorkspace) { currentWorkspace = next; },
    get syncState() { return currentState; },
    push: async (options: PushOptions = {}): Promise<SyncResponse> => {
      const {
        suppressErrorNotification = false,
        suppressSuccessNotification = false,
        suppressDisabledWorkflowWarnings = false,
        draftConnectionReferenceWorkflows = false,
        requireNoUnpulledChanges = false,
        approvedEnvironmentVariableOverwrites,
      } = options;
      return await executeSyncOperation(async () => {
        const workspace = currentWorkspace;
        const response = await sync(workspace, 'applying changes', LspMethods.SYNC_PUSH, false, suppressErrorNotification, suppressSuccessNotification, suppressDisabledWorkflowWarnings, draftConnectionReferenceWorkflows, true, undefined, false, { requireNoUnpulledChanges, approvedEnvironmentVariableOverwrites });
        replaceLocalChanges(workspace.workspaceUri, response.localChanges);
        await uploadKnowledgeFiles(workspace);
        return response;
      }, SyncState.Pushing);
    },
    pull: async (virtualProvider: virtualKnowledgeFileSystemProvider, options: PullOptions = {}): Promise<SyncResponse> => {
      return await executeSyncOperation(async () => {
        const workspace = currentWorkspace;
        const response = await sync(
          workspace,
          "getting changes",
          LspMethods.SYNC_PULL,
          false,
          options.suppressErrorNotification,
          options.suppressSuccessNotification,
          false,
          false,
          true,
          options.account,
          false,
          { offerRemoteOverwrite: options.offerRemoteOverwrite, environment: options.environment }
        );
        replaceLocalChanges(workspace.workspaceUri, response.localChanges);

        if (virtualProvider) {
          await virtualProvider.refresh();
          if (!treeDataProvider) {
            treeDataProvider = new knowledgeTreeDataProvider(virtualProvider);
            vscode.window.registerTreeDataProvider('virtual-knowledge-files', treeDataProvider);
          }
          treeDataProvider.refresh();
        }
        return response;
      }, SyncState.Pulling);
    },
    fetch: async () => {
      await executeSyncOperation(
        async () => {
          const workspace = currentWorkspace;
          const response = await sync(workspace, "previewing changes", LspMethods.GET_REMOTE_CHANGES, true);
          await replaceRemoteChanges(workspace.workspaceUri, response.localChanges);
        },
        SyncState.Fetching
      );
    },
    subscribe: (listener: SyncStateListener): () => void => {
      listeners.push(listener);
      return () => {
        const index = listeners.indexOf(listener);
        if (index !== -1) {
          listeners.splice(index, 1);
        }
      };
    }
  };
}

export async function sync(workspace: CopilotStudioWorkspace, displayText: string, methodName: string, silent: boolean, suppressErrorNotification = false, suppressSuccessNotification = false, suppressDisabledWorkflowWarnings = false, draftConnectionReferenceWorkflows = false, retryOnUserNotMember = true, accountOverride?: Partial<AccountInfo>, overwriteLocalChanges = false, remoteChanges: RemoteChangeOptions = {}): Promise<SyncResponse> {
  const { workspaceUri } = workspace;
  if (!workspace.syncInfo) {
    throw new Error(`${displayText} failed. Connection file .mcs::conn.json is missing, please clone again.`);
  }

  const hasIdentityOverride = accountOverride !== undefined
    && (!isIdentityUnbound(accountOverride.accountId, accountOverride.accountEmail)
      || hasUsableTenantId(accountOverride.tenantId));
  const overrideIdentity = hasIdentityOverride
    ? resolveAccountIdentity(accountOverride)
    : {};
  const hasAccountOverride = hasIdentityOverride
    && !isIdentityUnbound(overrideIdentity.accountId, overrideIdentity.accountEmail);
  if (!hasAccountOverride) {
    let repairOutcome = await repairAccountInfo(workspace.syncInfo, workspaceUri);
    if (repairOutcome === 'stale') {
      repairOutcome = await repairAccountInfo(workspace.syncInfo, workspaceUri);
    }
    if (!isAccountBound(repairOutcome)) {
      throw new Error(getAccountRepairFailureMessage(displayText, repairOutcome));
    }
  }

  const connection = readWorkspaceConnection(workspace.syncInfo, workspaceUri);
  if (!connection) {
    throw new Error(`${displayText} failed. Connection file .mcs::conn.json is missing or invalid, please clone again.`);
  }

  const { syncInfo } = connection;
  const { environment, connectionSnapshot = connection.contents } = remoteChanges;
  const persistsConnection = accountOverride !== undefined || environment !== undefined;
  if ((environment && environment.environmentId !== syncInfo.environmentId) || (persistsConnection && connection.contents !== connectionSnapshot)) {
    throw new Error(`${displayText} failed because the connection changed. Try again.`);
  }

  const requestSyncInfo = persistsConnection
    ? {
      ...syncInfo,
      ...(environment ? { dataverseEndpoint: environment.dataverseUrl, agentManagementEndpoint: environment.agentManagementUrl } : {}),
      accountInfo: accountOverride
        ? {
          ...syncInfo.accountInfo,
          ...accountOverride,
          ...(hasAccountOverride
            ? {
              accountId: overrideIdentity.accountId,
              accountEmail: overrideIdentity.accountEmail,
              tenantId: overrideIdentity.tenantId ?? '',
            }
            : {}),
        }
        : syncInfo.accountInfo,
    }
    : syncInfo;

  // On-demand repair: resolve missing agentManagementEndpoint from BAP single-environment lookup.
  // PAC-cloned workspaces may have null endpoint when user lacks PP admin role.
  if (!requestSyncInfo.agentManagementEndpoint) {
    if (persistsConnection) {
      requestSyncInfo.agentManagementEndpoint = await resolveAgentManagementEndpoint(requestSyncInfo) ?? '';
    } else {
      await tryRepairAgentManagementEndpoint(requestSyncInfo, workspaceUri);
    }
  }

  const { accountInfo, agentManagementEndpoint, dataverseEndpoint, environmentId } = requestSyncInfo;
  if (!dataverseEndpoint || !environmentId) {
    throw new Error(`${displayText} failed. Connection settings in .mcs::conn.json are incomplete or invalid, please clone again.`);
  }

  if (!agentManagementEndpoint) {
    throw new Error(`${displayText} failed. The Copilot Studio endpoint for environment ${environmentId} could not be resolved. Confirm you have access to that environment with the signed-in account, then try again.`);
  }

  const resolvedIdentity = resolveAccountIdentity(accountInfo);
  if (isIdentityUnbound(resolvedIdentity.accountId, resolvedIdentity.accountEmail)) {
    throw new Error(`${displayText} failed. Could not determine which account this agent belongs to. Select the account that owns it and try again.`);
  }

  workspace.syncInfo = syncInfo;
  const request: SyncRequest = {
    ...await buildLspRequestPayload(requestSyncInfo, undefined, undefined, true),
    workspaceUri,
    draftConnectionReferenceWorkflows,
    overwriteLocalChanges,
    keepLocalChanges: remoteChanges.keepLocalChanges ?? false,
    requireNoUnpulledChanges: remoteChanges.requireNoUnpulledChanges ?? false,
    approvedEnvironmentVariableOverwrites: remoteChanges.approvedEnvironmentVariableOverwrites,
    approvedKnowledgeFileDeletions: remoteChanges.approvedKnowledgeFileDeletions,
  };

  try {
    const startTime = Date.now();
    const result = silent
      ? await lspClient.sendRequest<SyncResponse>(methodName, request)
      : await vscode.window.withProgress({ location: vscode.ProgressLocation.SourceControl }, async () => {
        return await lspClient.sendRequest<SyncResponse>(methodName, request);
      });
    if (persistsConnection) {
      persistWorkspaceConnection(syncInfo, workspaceUri, { accountInfo: accountOverride ? request.accountInfo : undefined, dataverseEndpoint, agentManagementEndpoint }, connectionSnapshot);
    }
    const durationMs = Date.now() - startTime;
    const workflowErrorsFound = logWorkflowIssues(result.workflowResponse, suppressDisabledWorkflowWarnings);
    if (!workflowErrorsFound && !suppressSuccessNotification) {
      const successLog = createSyncSuccessLog(workspace, displayText, durationMs);
      logger.logInfo(TelemetryEventsKeys.SyncWorkspaceSuccess, successLog.message, successLog.data);
    }
    logAIPromptIssues(result.aiPromptResponse);
    logSyncConflicts(result.message);
    return result;
  } catch (error) {
    const errorMessage = error instanceof Error ? error.message : String(error);
    if (!overwriteLocalChanges && !remoteChanges.keepLocalChanges && (holdsUnpushedLocalChanges(error) || holdsLocalChangesDeletedRemotely(error))) {
      const resolution = holdsUnpushedLocalChanges(error) ? await askLocalChangeResolution(errorMessage, remoteChanges.offerRemoteOverwrite ?? false) : await askDeletedLocalChangeResolution(errorMessage, !holdsUnkeepableLocalChangesDeletedRemotely(error));
      if (resolution === 'replaceLocalChanges' || resolution === 'keepLocalChanges' || resolution === 'deleteLocalFiles') {
        return await sync(workspace, displayText, methodName, silent, suppressErrorNotification, suppressSuccessNotification, suppressDisabledWorkflowWarnings, draftConnectionReferenceWorkflows, retryOnUserNotMember, accountOverride, resolution === 'replaceLocalChanges', { ...remoteChanges, connectionSnapshot, keepLocalChanges: resolution === 'keepLocalChanges', approvedKnowledgeFileDeletions: resolution === 'deleteLocalFiles' ? getKnowledgeFileDeletions(error) : undefined });
      }

      if (resolution === 'overwriteRemoteChanges') {
        throw new RemoteOverwriteRequestedError();
      }

      logger.logWarning(TelemetryEventsKeys.SyncWorkspaceWarning, `${displayText} was cancelled to keep local changes.`);
      markShownToTheUser(error);
      throw error;
    }

    if (retryOnUserNotMember && errorMessage.includes("UserNotMemberOfOrg")) {
      const accountIdentifier = `(${request.accountInfo.accountEmail ?? request.accountInfo.accountId})`;
      const permissionMessage = `Your current account does not have permission. Please sign in with the account ${formatPii(accountIdentifier, PiiRedactionType.AccountIdentifier)} to perform this operation.`;
      logger.logError(
        TelemetryEventsKeys.SyncWorkspaceError,
        suppressErrorNotification ? undefined : permissionMessage,
        suppressErrorNotification ? { message: permissionMessage } : undefined,
      );
      try {
        resetAccount();
        return await sync(workspace, displayText, methodName, silent, suppressErrorNotification, suppressSuccessNotification, suppressDisabledWorkflowWarnings, draftConnectionReferenceWorkflows, false, accountOverride, false, { ...remoteChanges, connectionSnapshot });
      } catch (error) {
        reportSyncError('Re-authentication failed', error, suppressErrorNotification);
        throw error;
      }
    } else {
      reportSyncError(`Error ${displayText}`, error, suppressErrorNotification);
      throw error;
    }
  }
}

export function reportSyncError(message: string, error: unknown, suppressErrorNotification = false, data?: Parameters<typeof logger.logError>[2]): void {
  const showsTheError = !suppressErrorNotification && !(error instanceof Error && errorsShownToTheUser.has(error));
  logger.logError(TelemetryEventsKeys.SyncWorkspaceError, showsTheError ? message : undefined, { message, error, ...data });
  if (showsTheError) {
    markShownToTheUser(error);
  }
}

function markShownToTheUser(error: unknown): void {
  if (error instanceof Error) {
    errorsShownToTheUser.add(error);
  }
}

/**
 * Whether the server refused an operation because the workspace holds a workflow edit the
 * environment has not seen.
 */
export function holdsUnpushedLocalChanges(error: unknown): boolean {
  return error instanceof LspRequestError && error.code === LSP_UNPUSHED_LOCAL_CHANGES;
}

function holdsLocalChangesDeletedRemotely(error: unknown): boolean {
  return (error instanceof LspRequestError && error.code === LSP_LOCAL_CHANGES_DELETED_REMOTELY) || holdsUnkeepableLocalChangesDeletedRemotely(error);
}

function holdsUnkeepableLocalChangesDeletedRemotely(error: unknown): boolean {
  return error instanceof LspRequestError && error.code === LSP_UNKEEPABLE_LOCAL_CHANGES_DELETED_REMOTELY;
}

function getKnowledgeFileDeletions(error: unknown): string[] {
  return (error instanceof LspRequestError ? (error.response as SyncResponse | undefined)?.knowledgeFileDeletions : undefined) ?? [];
}

async function askDeletedLocalChangeResolution(reason: string, canKeep: boolean): Promise<ConflictResolution | undefined> {
  return await askConflictResolution(
    stripPiiTags(reason),
    {
      modal: true,
      detail: canKeep
        ? 'Keep local change keeps your copy as a new local file that applying your changes adds back. Delete local file removes your copy.'
        : "Your copy can't be kept: its content was never downloaded, the agent or skill it belongs to was deleted, or a file with the same name replaced it. Delete local file removes your copy.",
    },
    [...(canKeep ? [['Keep local change', 'keepLocalChanges'] as const] : []), ['Delete local file', 'deleteLocalFiles']]);
}

/** Asks whether the unpushed local workflow edits the server named may be replaced. */
async function askLocalChangeResolution(reason: string, offerRemoteOverwrite: boolean): Promise<ConflictResolution | undefined> {
  return await askConflictResolution(
    stripPiiTags(reason),
    {
      modal: true,
      detail: offerRemoteOverwrite
        ? "Replace local changes discards your edits and gets the cloud copy. Overwrite cloud changes applies your edits and discards the cloud's."
        : 'Getting the cloud copy discards these local changes. Apply them first to keep them.',
    },
    [['Replace local changes', 'replaceLocalChanges'], ...(offerRemoteOverwrite ? [['Overwrite cloud changes', 'overwriteRemoteChanges'] as const] : [])]);
}

export async function askRemoteChangeResolution(workspace: CopilotStudioWorkspace, remoteChanges: readonly { schemaName: string }[], localChanges: readonly { schemaName: string }[]): Promise<ConflictResolution | undefined> {
  const locallyChangedAssets = new Set(localChanges.map(change => getConnectorOrPromptAssetSchemaName(change.schemaName)));
  const offerRemoteOverwrite = workspace.type === WorkspaceType.StandaloneWorkflow || (remoteChanges.every(change => isConnectorOrPromptSchemaName(change.schemaName)) && remoteChanges.some(change => locallyChangedAssets.has(getConnectorOrPromptAssetSchemaName(change.schemaName))));
  return await askConflictResolution(
    `The agent has ${remoteChanges.length} remote change${remoteChanges.length === 1 ? '' : 's'} that must be retrieved${offerRemoteOverwrite ? ' or overwritten' : ''} before your local changes can be applied.`,
    offerRemoteOverwrite ? { modal: true, detail: 'Get Remote Changes replaces your local copies with the cloud copies. Overwrite remote changes replaces the cloud copies of what you changed with your local copies.' } : { modal: true },
    [['Get Remote Changes', 'getRemoteChanges'], ...(offerRemoteOverwrite ? [['Overwrite remote changes', 'overwriteRemoteChanges'] as const] : [])]);
}

async function askConflictResolution(message: string, options: vscode.MessageOptions, choices: readonly (readonly [string, ConflictResolution])[]): Promise<ConflictResolution | undefined> {
  const picked = await vscode.window.showWarningMessage(message, options, ...choices.map(([label]) => label));

  return choices.find(([label]) => label === picked)?.[1];
}

export function logSyncConflicts(message: string | undefined): boolean {  if (!message) {
    return false;
  }

  logger.logWarning(TelemetryEventsKeys.SyncWorkspaceWarning, message);
  return true;
}

export function logWorkflowIssues(workflows: WorkflowResponse[] | undefined, suppressDisabledWarnings = false): boolean {
  if (!workflows?.length) {
    return false;
  }

  const disabledWorkflows: string[] = [];
  const failedWorkflows: string[] = [];

  for (const w of workflows) {
    if (w.errorMessage) {
      failedWorkflows.push(`${w.workflowName}: ${w.errorMessage}`);
    }
    else if (w.isDisabled) {
      disabledWorkflows.push(w.workflowName);
    }
  }

  if (!suppressDisabledWarnings && disabledWorkflows.length > 0) {
    logger.logWarning(
      TelemetryEventsKeys.SyncWorkspaceError,
      `These workflows are disabled. Bind their connections, then enable them from the connection manager: ${formatPii(disabledWorkflows.join(", "), PiiRedactionType.WorkflowNames)}`,
    );
  }

  if (failedWorkflows.length > 0) {
    logger.logError(
      TelemetryEventsKeys.SyncWorkspaceError,
      `Workflow errors: ${formatPii(failedWorkflows.join(", "), PiiRedactionType.WorkflowErrorDetails)}`,
    );
    return true;
  }

  return false;
}

export function logAIPromptIssues(prompts: AIPromptResponse[] | undefined) {
  if (!prompts?.length) {
    return;
  }

  const failed: string[] = [];
  for (const p of prompts) {
    if (p.errorMessage) {
      failed.push(`${p.promptName}: ${p.errorMessage}`);
    }
  }

  if (failed.length > 0) {
    logger.logError(
      TelemetryEventsKeys.SyncWorkspaceError,
      `Failed to push AI Builder prompt(s): ${formatPii(failed.join('; '), PiiRedactionType.AiBuilderPromptDetails)}`
    );
  }
}