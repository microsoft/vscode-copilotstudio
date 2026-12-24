import * as vscode from 'vscode';
import { addWorkspaceChangeSubscription, CopilotStudioWorkspace, findWorkspaceForUri, getAllWorkspaces, getWorkspaceByUri, tryRepairAgentManagementEndpoint } from '../sync/localWorkspaces';
import { ReadOnlyFileSystem, registerReadOnlyFileSystem } from '../sync/readOnlyFileSystem';
import { buildLspRequestPayload, lspClient } from '../services/lspClient';
import logger, { formatPii, PiiRedactionType } from '../services/logger';
import { DefaultCoreServicesClusterCategory, LspMethods, TelemetryEventsKeys } from '../constants';
import { GetFileResponse, ListReadOnlyComponentsRequest, ListReadOnlyComponentsResponse, ReadOnlyComponentCause, ReadOnlyComponentInfo, ReadOnlyComponentRequest, RemoteApiRequest } from '../types';
import { buildAgentPortalUrl } from '../clone/agentIdentifier';
import { AuthError, isIdentityUnbound } from '../clients/account';
import { toFolderUri } from '../utils/genericUtils';
import { UntrustedEndpointError } from '../utils/endpointTrust';

export const READ_ONLY_COMPONENT_SCHEME = 'mcs-readonly';
export const OPEN_IN_COPILOT_STUDIO_ACTION = 'Open in Copilot Studio';
export const READ_ONLY_SOURCES_GLOB = '**/.mcs/{.readonly-components.json,botdefinition.json}';

const SEEN_COMPONENTS_KEY_PREFIX = 'readOnlyComponents.seen:';

export interface ReadOnlyGroupNode {
  kind: 'readOnlyGroup';
  workspace: CopilotStudioWorkspace;
  components: ReadOnlyComponentInfo[];
}

export interface ReadOnlyLabelNode {
  kind: 'readOnlyLabel';
  group: ReadOnlyGroupNode;
  label: string;
  components: ReadOnlyComponentInfo[];
}

export interface ReadOnlyComponentNode {
  kind: 'readOnlyComponent';
  labelNode: ReadOnlyLabelNode;
  component: ReadOnlyComponentInfo;
}

export type ReadOnlyTreeNode = ReadOnlyGroupNode | ReadOnlyLabelNode | ReadOnlyComponentNode;

/** Supplies the workspaces the Read-only Components view lists and tells when they change. */
export interface ReadOnlyWorkspaceSource {
  listWorkspaces: () => readonly CopilotStudioWorkspace[];
  onDidChangeWorkspaces: (listener: () => void) => { dispose(): unknown };
}

interface ReadOnlyListing {
  identity: string;
  components: ReadOnlyComponentInfo[];
}

interface FolderRefresh {
  identity: string;
  workspace: CopilotStudioWorkspace;
  rerun: boolean;
  completion: Promise<void>;
}

const listingsByFolder = new Map<string, ReadOnlyListing>();
const refreshesByFolder = new Map<string, FolderRefresh>();
const listingChanged = new vscode.EventEmitter<string>();

/**
 * Builds the read-only document URI of a component.
 * @param workspace The workspace the component belongs to.
 * @param component The component to open.
 */
export const toReadOnlyComponentUri = (workspace: CopilotStudioWorkspace, component: ReadOnlyComponentInfo): vscode.Uri => vscode.Uri.from({
  scheme: READ_ONLY_COMPONENT_SCHEME,
  path: `/${toPathSegment(workspace.displayName)}/${toPathSegment(component.label)}/${toPathSegment(component.displayName)}.mcs.yml`,
  query: new URLSearchParams({ workspace: workspace.workspaceUri, id: component.id, cause: String(component.cause), label: component.label }).toString(),
});

/**
 * Lists a workspace's read-only components one listing at a time per agent folder, so the latest listing always wins, and logs them when they changed.
 * @param context The extension context that remembers which components were logged.
 * @param workspace The workspace to refresh.
 */
export function refreshReadOnlyComponents(context: vscode.ExtensionContext, workspace: CopilotStudioWorkspace): Promise<void> {
  const folderKey = toFolderKey(workspace.workspaceUri);
  const identity = describeIdentity(workspace);
  const running = refreshesByFolder.get(folderKey);
  if (running?.identity === identity) {
    running.workspace = workspace;
    running.rerun = true;
    return running.completion;
  }

  const refresh: FolderRefresh = { identity, workspace, rerun: true, completion: Promise.resolve() };
  refreshesByFolder.set(folderKey, refresh);
  refresh.completion = runFolderRefresh(context, folderKey, refresh);
  return refresh.completion;
}

/**
 * Forgets the read-only components of removed or retargeted workspaces and lists those of workspaces that aren't listed yet.
 * @param context The extension context that remembers which components were logged.
 * @param workspaces The current workspaces.
 */
export async function reconcileReadOnlyListings(context: vscode.ExtensionContext, workspaces: readonly CopilotStudioWorkspace[]): Promise<void> {
  const identitiesByFolder = new Map(workspaces.map(workspace => [toFolderKey(workspace.workspaceUri), describeIdentity(workspace)]));
  for (const [folderKey, listing] of listingsByFolder) {
    if (identitiesByFolder.get(folderKey) !== listing.identity) {
      listingsByFolder.delete(folderKey);
      listingChanged.fire(folderKey);
    }
  }

  for (const folderKey of refreshesByFolder.keys()) {
    if (!identitiesByFolder.has(folderKey)) {
      refreshesByFolder.delete(folderKey);
    }
  }

  await Promise.all(workspaces.filter(workspace => !isListedOrListing(workspace)).map(workspace => refreshReadOnlyComponents(context, workspace)));
}

/**
 * Keeps the open read-only documents in step with their agent's listing.
 * @param fileSystem The file system that serves read-only documents.
 * @param diagnostics The diagnostics that tell why each document is read-only.
 * @param listOpenDocuments Lists the URIs of the open documents.
 */
export const watchReadOnlyDocuments = (fileSystem: ReadOnlyFileSystem, diagnostics: vscode.DiagnosticCollection, listOpenDocuments: () => readonly vscode.Uri[] = () => vscode.workspace.textDocuments.map(document => document.uri)): vscode.Disposable => listingChanged.event(folderKey => refreshReadOnlyDocuments(folderKey, listOpenDocuments(), fileSystem, diagnostics));

/** Lists each agent's read-only components in the Explorer, grouped by kind or type label. */
export class ReadOnlyComponentTreeDataProvider implements vscode.TreeDataProvider<ReadOnlyTreeNode>, vscode.Disposable {
  private readonly treeChanged = new vscode.EventEmitter<void>();
  private readonly subscriptions: vscode.Disposable;

  readonly onDidChangeTreeData = this.treeChanged.event;

  constructor(private readonly workspaceSource: ReadOnlyWorkspaceSource = { listWorkspaces: getAllWorkspaces, onDidChangeWorkspaces: addWorkspaceChangeSubscription }) {
    this.subscriptions = vscode.Disposable.from(this.treeChanged, listingChanged.event(() => this.refresh()), workspaceSource.onDidChangeWorkspaces(() => this.refresh()));
  }

  getTreeItem(node: ReadOnlyTreeNode): vscode.TreeItem {
    if (node.kind === 'readOnlyGroup') {
      const item = new vscode.TreeItem(`${node.workspace.displayName} (${node.components.length})`, vscode.TreeItemCollapsibleState.Expanded);
      item.id = `${node.workspace.workspaceUri}|readOnly`;
      item.iconPath = node.workspace.icon;
      item.tooltip = "Components this version of the extension can't edit. Edit them in Copilot Studio.";
      return item;
    }

    if (node.kind === 'readOnlyLabel') {
      const item = new vscode.TreeItem(`${node.label} (${node.components.length})`, vscode.TreeItemCollapsibleState.Expanded);
      item.id = `${node.group.workspace.workspaceUri}|readOnly|${node.label}`;
      return item;
    }

    const item = new vscode.TreeItem(node.component.displayName, vscode.TreeItemCollapsibleState.None);
    item.id = `${node.labelNode.group.workspace.workspaceUri}|readOnly|${node.labelNode.label}|${node.component.id}`;
    item.iconPath = new vscode.ThemeIcon('file-code');
    item.tooltip = describeReadOnlyCause(node.component.cause, node.component.label);
    item.command = { command: 'vscode.open', title: 'Open read-only component', arguments: [toReadOnlyComponentUri(node.labelNode.group.workspace, node.component)] };
    return item;
  }

  getChildren(node?: ReadOnlyTreeNode): ReadOnlyTreeNode[] {
    if (!node) {
      return this.getGroups();
    }

    if (node.kind === 'readOnlyLabel') {
      return node.components.map(component => ({ kind: 'readOnlyComponent', labelNode: node, component }));
    }

    if (node.kind === 'readOnlyComponent') {
      return [];
    }

    const componentsByLabel = new Map<string, ReadOnlyComponentInfo[]>();
    for (const component of node.components) {
      const labelComponents = componentsByLabel.get(component.label) ?? [];
      labelComponents.push(component);
      componentsByLabel.set(component.label, labelComponents);
    }

    return [...componentsByLabel.entries()].sort(([left], [right]) => left.localeCompare(right)).map(([label, components]) => ({ kind: 'readOnlyLabel', group: node, label, components: components.sort((left, right) => left.displayName.localeCompare(right.displayName)) }));
  }

  getParent(node: ReadOnlyTreeNode): ReadOnlyTreeNode | undefined {
    return node.kind === 'readOnlyGroup' ? undefined : node.kind === 'readOnlyLabel' ? node.group : node.labelNode;
  }

  dispose(): void {
    this.subscriptions.dispose();
  }

  private getGroups(): ReadOnlyGroupNode[] {
    return this.workspaceSource.listWorkspaces().map((workspace): ReadOnlyGroupNode => ({ kind: 'readOnlyGroup', workspace, components: getListedComponents(workspace) })).filter(group => group.components.length > 0);
  }

  private refresh(): void {
    this.treeChanged.fire();
    void vscode.commands.executeCommand('setContext', 'mcs.hasReadOnlyComponents', this.getGroups().length > 0);
  }
}

/** Marks agent folders that have read-only components with a lock badge in the Explorer. */
export class ReadOnlyFolderDecorationProvider implements vscode.FileDecorationProvider, vscode.Disposable {
  private readonly decorationsChanged = new vscode.EventEmitter<vscode.Uri>();
  private readonly subscriptions = vscode.Disposable.from(this.decorationsChanged, listingChanged.event(folderKey => this.decorationsChanged.fire(vscode.Uri.parse(folderKey))));

  readonly onDidChangeFileDecorations = this.decorationsChanged.event;

  provideFileDecoration(uri: vscode.Uri): vscode.FileDecoration | undefined {
    const count = listingsByFolder.get(uri.toString())?.components.length;
    return count ? new vscode.FileDecoration('🔒', `${count === 1 ? '1 component' : `${count} components`} can't be edited in VS Code. See Read-only Components.`) : undefined;
  }

  dispose(): void {
    this.subscriptions.dispose();
  }
}

/**
 * Registers the Read-only Components view, the agent folder badges and the read-only documents with their actions, and keeps every workspace's list current.
 * @param context The extension context that owns the registrations.
 */
export function initializeReadOnlyComponents(context: vscode.ExtensionContext): void {
  const fileSystem = new ReadOnlyComponentFileSystem();
  registerReadOnlyFileSystem(context, READ_ONLY_COMPONENT_SCHEME, fileSystem);

  const treeDataProvider = new ReadOnlyComponentTreeDataProvider();
  const folderDecorations = new ReadOnlyFolderDecorationProvider();
  const diagnostics = vscode.languages.createDiagnosticCollection('copilot-studio-read-only');
  const showDiagnostic = (document: vscode.TextDocument): void => {
    if (document.uri.scheme === READ_ONLY_COMPONENT_SCHEME) {
      diagnostics.set(document.uri, [createReadOnlyDiagnostic(readComponentQuery(document.uri))]);
    }
  };
  vscode.workspace.textDocuments.forEach(showDiagnostic);

  const sourcesWatcher = vscode.workspace.createFileSystemWatcher(READ_ONLY_SOURCES_GLOB);
  const refreshSourceWorkspace = (sourceUri: vscode.Uri): void => {
    const workspace = getWorkspaceByUri(sourceUri);
    if (workspace) {
      void refreshReadOnlyComponents(context, workspace);
    }
  };

  context.subscriptions.push(
    treeDataProvider,
    vscode.window.createTreeView('read-only-components', { treeDataProvider, showCollapseAll: true }),
    folderDecorations,
    vscode.window.registerFileDecorationProvider(folderDecorations),
    diagnostics,
    watchReadOnlyDocuments(fileSystem, diagnostics),
    vscode.workspace.onDidOpenTextDocument(showDiagnostic),
    vscode.workspace.onDidCloseTextDocument(document => diagnostics.delete(document.uri)),
    vscode.languages.registerCodeActionsProvider({ scheme: READ_ONLY_COMPONENT_SCHEME }, { provideCodeActions: document => createOpenInCopilotStudioActions(findWorkspaceForUri(readComponentQuery(document.uri).workspaceUri), diagnostics.get(document.uri) ?? []) }, { providedCodeActionKinds: [vscode.CodeActionKind.QuickFix] }),
    sourcesWatcher,
    sourcesWatcher.onDidCreate(refreshSourceWorkspace),
    sourcesWatcher.onDidChange(refreshSourceWorkspace),
    sourcesWatcher.onDidDelete(refreshSourceWorkspace),
    addWorkspaceChangeSubscription(workspaces => void reconcileReadOnlyListings(context, workspaces)));

  void reconcileReadOnlyListings(context, getAllWorkspaces());
}

/**
 * Creates the Information diagnostic that tells why a read-only document can't be edited.
 * @param component The cause and kind or type label of the document's component.
 */
export const createReadOnlyDiagnostic = ({ cause, label }: Pick<ReadOnlyComponentInfo, 'cause' | 'label'>): vscode.Diagnostic => {
  const diagnostic = new vscode.Diagnostic(new vscode.Range(0, 0, 0, 0), describeReadOnlyCause(cause, label), vscode.DiagnosticSeverity.Information);
  diagnostic.source = 'Copilot Studio';
  return diagnostic;
};

/**
 * Creates the action that opens a workspace's agent in Copilot Studio, or none when its portal isn't known.
 * @param workspace The workspace the read-only document belongs to.
 * @param diagnostics The document's read-only diagnostics the action resolves.
 */
export const createOpenInCopilotStudioActions = (workspace: CopilotStudioWorkspace | undefined, diagnostics: readonly vscode.Diagnostic[]): vscode.CodeAction[] => {
  const portalUrl = workspace && getAgentPortalUrl(workspace);
  if (!portalUrl) {
    return [];
  }

  const action = new vscode.CodeAction(OPEN_IN_COPILOT_STUDIO_ACTION, vscode.CodeActionKind.QuickFix);
  action.command = { command: 'vscode.open', title: OPEN_IN_COPILOT_STUDIO_ACTION, arguments: [vscode.Uri.parse(portalUrl)] };
  action.diagnostics = [...diagnostics];
  return [action];
};

/** Serves read-only documents with a component's content from the cloud cache. */
export class ReadOnlyComponentFileSystem extends ReadOnlyFileSystem {
  async readFile(uri: vscode.Uri): Promise<Uint8Array> {
    const { workspaceUri, componentId } = readComponentQuery(uri);
    return Buffer.from((await lspClient.sendRequest<GetFileResponse>(LspMethods.GET_READ_ONLY_COMPONENT, { workspaceUri, componentId } satisfies ReadOnlyComponentRequest)).content, 'utf8');
  }
}

const describeReadOnlyCause = (cause: ReadOnlyComponentCause, label: string): string => {
  switch (cause) {
    case ReadOnlyComponentCause.Legacy:
      return 'Bot Framework Composer content; not editable in VS Code.';
    case ReadOnlyComponentCause.Unreadable:
      return "Content couldn't be read; open it in Copilot Studio to repair it.";
    default:
      return `${label} is a read-only component because it isn't supported in VS Code yet.`;
  }
};

const getAgentPortalUrl = (workspace: CopilotStudioWorkspace): string | undefined => workspace.syncInfo && buildAgentPortalUrl({ clusterCategory: workspace.syncInfo.accountInfo?.clusterCategory ?? DefaultCoreServicesClusterCategory, environmentId: workspace.syncInfo.environmentId, agentId: workspace.syncInfo.agentId });

const toPathSegment = (name: string): string => name.replace(/[\\/]/g, '-');

const readComponentQuery = (uri: vscode.Uri) => {
  const query = new URLSearchParams(uri.query);
  return { workspaceUri: query.get('workspace') ?? '', componentId: query.get('id') ?? '', cause: Number(query.get('cause')) as ReadOnlyComponentCause, label: query.get('label') ?? '' };
};

const toFolderKey = (workspaceUri: string): string => toFolderUri(workspaceUri).toString();

const describeIdentity = ({ syncInfo }: CopilotStudioWorkspace): string => [syncInfo?.environmentId, syncInfo?.agentId, syncInfo?.componentCollectionId].join('|');

const getListedComponents = (workspace: CopilotStudioWorkspace): ReadOnlyComponentInfo[] => {
  const listing = listingsByFolder.get(toFolderKey(workspace.workspaceUri));
  return listing?.identity === describeIdentity(workspace) ? listing.components : [];
};

const isListedOrListing = (workspace: CopilotStudioWorkspace): boolean => {
  const folderKey = toFolderKey(workspace.workspaceUri);
  const identity = describeIdentity(workspace);
  return listingsByFolder.get(folderKey)?.identity === identity || refreshesByFolder.get(folderKey)?.identity === identity;
};

const runFolderRefresh = async (context: vscode.ExtensionContext, folderKey: string, refresh: FolderRefresh): Promise<void> => {
  try {
    while (refresh.rerun && refreshesByFolder.get(folderKey) === refresh) {
      refresh.rerun = false;
      const workspace = refresh.workspace;
      try {
        const components = (await lspClient.sendRequest<ListReadOnlyComponentsResponse>(LspMethods.LIST_READ_ONLY_COMPONENTS, { workspaceUri: workspace.workspaceUri, connection: await tryConnect(workspace) } satisfies ListReadOnlyComponentsRequest)).components;
        if (refreshesByFolder.get(folderKey) === refresh) {
          await recordListing(context, folderKey, refresh.identity, workspace, components);
        }
      } catch (error) {
        logger.logError(TelemetryEventsKeys.ReadOnlyComponentsError, undefined, { message: `Couldn't list the read-only components of ${formatPii(workspace.displayName, PiiRedactionType.AgentName)}.`, error });
      }
    }
  } finally {
    if (refreshesByFolder.get(folderKey) === refresh) {
      refreshesByFolder.delete(folderKey);
    }
  }
};

const tryConnect = async ({ syncInfo, workspaceUri }: CopilotStudioWorkspace): Promise<RemoteApiRequest | undefined> => {
  if (!syncInfo?.dataverseEndpoint || isIdentityUnbound(syncInfo.accountInfo?.accountId, syncInfo.accountInfo?.accountEmail)) {
    return undefined;
  }

  try {
    return syncInfo.agentManagementEndpoint || await tryRepairAgentManagementEndpoint(syncInfo, workspaceUri) ? await buildLspRequestPayload(syncInfo) : undefined;
  } catch (error) {
    if (error instanceof AuthError || error instanceof UntrustedEndpointError) {
      return undefined;
    }

    throw error;
  }
};

const recordListing = async (context: vscode.ExtensionContext, folderKey: string, identity: string, workspace: CopilotStudioWorkspace, components: ReadOnlyComponentInfo[]): Promise<void> => {
  listingsByFolder.set(folderKey, { identity, components });
  listingChanged.fire(folderKey);

  const seenKey = SEEN_COMPONENTS_KEY_PREFIX + folderKey;
  const componentIds = components.map(component => component.id).sort().join(',');
  if ((context.workspaceState.get<string>(seenKey) ?? '') === componentIds) {
    return;
  }

  await context.workspaceState.update(seenKey, componentIds);
  logger.logInfo(TelemetryEventsKeys.ReadOnlyComponentsChanged, undefined, { message: [`Read-only components in ${formatPii(workspace.displayName, PiiRedactionType.AgentName)}: ${components.length}`, ...components.map(component => `  ${formatPii(component.schemaName, PiiRedactionType.ComponentSchemaName)}: ${describeReadOnlyCause(component.cause, formatPii(component.label, PiiRedactionType.ComponentKind))}`)].join('\n'), readOnlyComponentCount: components.length });
};

const refreshReadOnlyDocuments = (folderKey: string, documentUris: readonly vscode.Uri[], fileSystem: ReadOnlyFileSystem, diagnostics: vscode.DiagnosticCollection): void => {
  const listedById = new Map((listingsByFolder.get(folderKey)?.components ?? []).map(component => [component.id, component]));
  const changes: vscode.FileChangeEvent[] = [];
  for (const uri of documentUris.filter(candidate => candidate.scheme === READ_ONLY_COMPONENT_SCHEME)) {
    const { workspaceUri, componentId } = readComponentQuery(uri);
    if (toFolderKey(workspaceUri) !== folderKey) {
      continue;
    }

    const component = listedById.get(componentId);
    diagnostics.set(uri, component && [createReadOnlyDiagnostic(component)]);
    changes.push({ type: component ? vscode.FileChangeType.Changed : vscode.FileChangeType.Deleted, uri });
  }

  fileSystem.reportChanges(changes);
};
