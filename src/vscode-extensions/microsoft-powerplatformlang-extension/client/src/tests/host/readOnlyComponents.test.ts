import * as assert from 'node:assert';
import { afterEach, beforeEach, describe, test } from 'node:test';
import * as vscode from 'vscode';
import { createOpenInCopilotStudioActions, createReadOnlyDiagnostic, OPEN_IN_COPILOT_STUDIO_ACTION, READ_ONLY_COMPONENT_SCHEME, READ_ONLY_SOURCES_GLOB, reconcileReadOnlyListings, ReadOnlyComponentFileSystem, ReadOnlyComponentTreeDataProvider, ReadOnlyFolderDecorationProvider, ReadOnlyTreeNode, ReadOnlyWorkspaceSource, refreshReadOnlyComponents, toReadOnlyComponentUri, watchReadOnlyDocuments } from '../../readOnlyComponents/readOnlyComponents';
import { registerReadOnlyFileSystem } from '../../sync/readOnlyFileSystem';
import { CopilotStudioWorkspace } from '../../sync/localWorkspaces';
import { CoreServicesClusterCategory, LspMethods } from '../../constants';
import { ReadOnlyComponentCause, ReadOnlyComponentInfo } from '../../types';
import logger, { prepareLogData } from '../../services/logger';
import { AuthError } from '../../clients/account';
import { UntrustedEndpointError } from '../../utils/endpointTrust';

const createWorkspace = (clusterCategory: CoreServicesClusterCategory, folder = '/agents/contoso', agentId = 'agent-1'): CopilotStudioWorkspace => ({
	workspaceUri: vscode.Uri.file(folder).toString(),
	displayName: 'Contoso',
	syncInfo: {
		agentId,
		environmentId: 'environment-1',
		dataverseEndpoint: 'https://contoso.crm.dynamics.com',
		agentManagementEndpoint: 'https://contoso.agentmanagement.com',
		accountInfo: { accountId: 'account.tenant', accountEmail: 'dev@contoso.com', tenantId: 'tenant', clusterCategory },
	},
} as unknown as CopilotStudioWorkspace);

const legacy: ReadOnlyComponentInfo = { id: 'legacy-1', schemaName: 'contoso.legacy.TransferCall', displayName: 'TransferCall', cause: ReadOnlyComponentCause.Legacy, label: 'Language generation' };
const futureTool: ReadOnlyComponentInfo = { id: 'future-1', schemaName: 'contoso.tool.Future', displayName: 'Future', cause: ReadOnlyComponentCause.Newer, label: 'FutureTool' };
const anotherFutureTool: ReadOnlyComponentInfo = { id: 'future-2', schemaName: 'contoso.tool.Another', displayName: 'Another', cause: ReadOnlyComponentCause.Newer, label: 'FutureTool' };
const unreadable: ReadOnlyComponentInfo = { id: 'broken-1', schemaName: 'contoso.gpt.Broken', displayName: 'Broken', cause: ReadOnlyComponentCause.Unreadable, label: 'Custom GPT' };

const createContext = (): vscode.ExtensionContext => {
	const state = new Map<string, unknown>();
	return { subscriptions: [], workspaceState: { get: (key: string) => state.get(key), update: async (key: string, value: unknown) => { state.set(key, value); } } } as unknown as vscode.ExtensionContext;
};

const createWorkspaceSource = (listWorkspaces: () => CopilotStudioWorkspace[], workspaceListeners: (() => void)[] = []): ReadOnlyWorkspaceSource => ({
	listWorkspaces,
	onDidChangeWorkspaces: listener => {
		workspaceListeners.push(listener);
		return new vscode.Disposable(() => undefined);
	},
});

const settle = (): Promise<void> => new Promise(resolve => setImmediate(resolve));

const heldListingTimeout = { timeout: 10_000 };

const listedComponentNames = (provider: ReadOnlyComponentTreeDataProvider): unknown[] =>
	provider.getChildren().flatMap(group => provider.getChildren(group)).flatMap(labelNode => provider.getChildren(labelNode)).map(node => provider.getTreeItem(node).label);

describe('read-only components', () => {
	const workspace = createWorkspace(CoreServicesClusterCategory.Prod);
	const lspModule = require('../../services/lspClient');
	const originalLspClient = lspModule.lspClient;
	const originalBuildLspRequestPayload = lspModule.buildLspRequestPayload;
	const originalShowInformationMessage = vscode.window.showInformationMessage;
	const originalLogInfo = logger.logInfo;
	const originalLogError = logger.logError;
	let listed: ReadOnlyComponentInfo[];
	let contentResponse: { code: number; content: string };
	let requests: { method: string; request: any }[];
	let announcements: { message: string; actions: string[] }[];
	let logged: any[];

	beforeEach(() => {
		listed = [];
		contentResponse = { code: 200, content: '' };
		requests = [];
		announcements = [];
		logged = [];
		lspModule.buildLspRequestPayload = async () => ({});
		lspModule.lspClient = {
			sendRequest: async (method: string, request: any) => {
				requests.push({ method, request });
				return method === LspMethods.LIST_READ_ONLY_COMPONENTS ? { code: 200, components: listed } : contentResponse;
			},
		};
		(vscode.window as any).showInformationMessage = async (message: string, ...actions: string[]) => {
			announcements.push({ message, actions });
			return undefined;
		};
		(logger as any).logInfo = (_event: string, _message: string | undefined, data: unknown) => { logged.push(data); };
		(logger as any).logError = () => undefined;
	});

	afterEach(() => {
		lspModule.lspClient = originalLspClient;
		lspModule.buildLspRequestPayload = originalBuildLspRequestPayload;
		(vscode.window as any).showInformationMessage = originalShowInformationMessage;
		(logger as any).logInfo = originalLogInfo;
		(logger as any).logError = originalLogError;
	});

	const holdListings = (): ((components: ReadOnlyComponentInfo[]) => void)[] => {
		const pending: ((components: ReadOnlyComponentInfo[]) => void)[] = [];
		lspModule.lspClient = {
			sendRequest: (method: string, request: any) => {
				requests.push({ method, request });
				return new Promise(resolve => pending.push(components => resolve({ code: 200, components })));
			},
		};
		return pending;
	};

	test('the Explorer section lists each agent that has read-only components, grouped by kind or type label', async () => {
		const slashTerminatedWorkspace = { ...workspace, workspaceUri: `${workspace.workspaceUri}/` };
		const agentWithoutReadOnlyComponents = { ...workspace, workspaceUri: vscode.Uri.file('/agents/woodgrove').toString(), displayName: 'Woodgrove' };
		listed = [legacy, futureTool, anotherFutureTool];
		await refreshReadOnlyComponents(createContext(), slashTerminatedWorkspace);
		const provider = new ReadOnlyComponentTreeDataProvider(createWorkspaceSource(() => [slashTerminatedWorkspace, agentWithoutReadOnlyComponents]));

		try {
			const agentNodes = provider.getChildren();
			const labelNodes = provider.getChildren(agentNodes[0]);
			const futureToolNodes = provider.getChildren(labelNodes[0]);
			const componentItem = provider.getTreeItem(futureToolNodes[0]);

			assert.deepStrictEqual(agentNodes.map(node => provider.getTreeItem(node).label), ['Contoso (3)']);
			assert.deepStrictEqual(labelNodes.map(node => provider.getTreeItem(node).label), ['FutureTool (2)', 'Language generation (1)']);
			assert.deepStrictEqual(futureToolNodes.map(node => provider.getTreeItem(node).label), ['Another', 'Future']);
			assert.strictEqual(componentItem.command?.command, 'vscode.open');
			assert.strictEqual((componentItem.command?.arguments?.[0] as vscode.Uri).scheme, READ_ONLY_COMPONENT_SCHEME);
			assert.strictEqual(provider.getParent(provider.getParent(futureToolNodes[0]) as ReadOnlyTreeNode), agentNodes[0]);
			assert.strictEqual(provider.getParent(agentNodes[0]), undefined);
		} finally {
			provider.dispose();
		}
	});

	test('the Explorer section shows only while an agent in the workspace has read-only components', async () => {
		const originalExecuteCommand = vscode.commands.executeCommand;
		const contextValues: unknown[] = [];
		(vscode.commands as any).executeCommand = async (command: string, key: string, value: unknown) => {
			if (command === 'setContext' && key === 'mcs.hasReadOnlyComponents') {
				contextValues.push(value);
			}
		};
		const workspaceListeners: (() => void)[] = [];
		let workspaces = [workspace];
		const provider = new ReadOnlyComponentTreeDataProvider(createWorkspaceSource(() => workspaces, workspaceListeners));
		let treeChanges = 0;
		provider.onDidChangeTreeData(() => { treeChanges++; });

		try {
			listed = [legacy];
			await refreshReadOnlyComponents(createContext(), workspace);
			workspaces = [];
			workspaceListeners.forEach(listener => listener());
			workspaces = [workspace];
			workspaceListeners.forEach(listener => listener());
			listed = [];
			await refreshReadOnlyComponents(createContext(), workspace);
		} finally {
			provider.dispose();
			(vscode.commands as any).executeCommand = originalExecuteCommand;
		}

		assert.strictEqual(treeChanges, 4);
		assert.deepStrictEqual(contextValues, [true, false, true, false]);
	});

	test('an agent folder with read-only components gets a lock badge that points to the Explorer section', async () => {
		const decorations = new ReadOnlyFolderDecorationProvider();
		const changedFolders: string[] = [];
		decorations.onDidChangeFileDecorations(uri => changedFolders.push(uri.toString()));
		const slashTerminatedWorkspace = { ...workspace, workspaceUri: `${vscode.Uri.file('/agents/litware').toString()}/` };

		try {
			listed = [legacy, futureTool];
			await refreshReadOnlyComponents(createContext(), workspace);
			listed = [legacy];
			await refreshReadOnlyComponents(createContext(), slashTerminatedWorkspace);
			const agentFolderDecoration = decorations.provideFileDecoration(vscode.Uri.file('/agents/contoso'));
			const slashTerminatedFolderDecoration = decorations.provideFileDecoration(vscode.Uri.file('/agents/litware'));
			const childFolderDecoration = decorations.provideFileDecoration(vscode.Uri.file('/agents/contoso/topics'));
			listed = [];
			await refreshReadOnlyComponents(createContext(), workspace);

			assert.deepStrictEqual([agentFolderDecoration?.badge, agentFolderDecoration?.tooltip], ['🔒', "2 components can't be edited in VS Code. See Read-only Components."]);
			assert.strictEqual(slashTerminatedFolderDecoration?.tooltip, "1 component can't be edited in VS Code. See Read-only Components.");
			assert.strictEqual(childFolderDecoration, undefined);
			assert.strictEqual(decorations.provideFileDecoration(vscode.Uri.file('/agents/contoso')), undefined);
			assert.deepStrictEqual(changedFolders, [vscode.Uri.file('/agents/contoso').toString(), vscode.Uri.file('/agents/litware').toString(), vscode.Uri.file('/agents/contoso').toString()]);
		} finally {
			decorations.dispose();
		}
	});

	test('a changed read-only list is logged once and never pops up a notification', async () => {
		const context = createContext();

		listed = [legacy];
		await refreshReadOnlyComponents(context, workspace);
		await refreshReadOnlyComponents(context, workspace);
		listed = [legacy, futureTool];
		await refreshReadOnlyComponents(context, workspace);
		listed = [];
		await refreshReadOnlyComponents(context, workspace);

		assert.deepStrictEqual(logged.map(entry => entry.readOnlyComponentCount), [1, 2, 0]);
		assert.deepStrictEqual(announcements, []);
	});

	test('a workspace is listed once even when the workspace list changes again before the listing returns', async () => {
		const context = createContext();
		const newWorkspace = { ...workspace, workspaceUri: `${vscode.Uri.file('/agents/fabrikam').toString()}/` };
		listed = [legacy];

		await Promise.all([reconcileReadOnlyListings(context, [newWorkspace]), reconcileReadOnlyListings(context, [newWorkspace])]);
		await reconcileReadOnlyListings(context, [newWorkspace]);

		assert.deepStrictEqual(requests.map(entry => entry.method), [LspMethods.LIST_READ_ONLY_COMPONENTS]);
	});

	test('a workspace whose listing failed is listed again on the next workspace change', async () => {
		const newWorkspace = { ...workspace, workspaceUri: vscode.Uri.file('/agents/northwind').toString() };
		lspModule.lspClient = {
			sendRequest: async (method: string, request: any) => {
				requests.push({ method, request });
				throw new Error('listing failed');
			},
		};

		await reconcileReadOnlyListings(createContext(), [newWorkspace]);
		await reconcileReadOnlyListings(createContext(), [newWorkspace]);

		assert.strictEqual(requests.length, 2);
	});

	test("a change to an agent's cloud cache or read-only record refreshes its list, and no other state file does", () => {
		const isWatched = (fileName: string): boolean => vscode.languages.match({ pattern: READ_ONLY_SOURCES_GLOB }, { uri: vscode.Uri.file(`/agents/contoso/.mcs/${fileName}`), languageId: 'json' } as vscode.TextDocument) > 0;

		assert.deepStrictEqual(['botdefinition.json', '.readonly-components.json', 'conn.json', 'changetoken.txt'].map(isWatched), [true, true, false, false]);
	});

	test('refreshes of one folder run one at a time, and the listing asked for last wins', heldListingTimeout, async () => {
		const context = createContext();
		const tailspin = createWorkspace(CoreServicesClusterCategory.Prod, '/agents/tailspin');
		const pending = holdListings();
		const provider = new ReadOnlyComponentTreeDataProvider(createWorkspaceSource(() => [tailspin]));

		try {
			const refreshes = [refreshReadOnlyComponents(context, tailspin), refreshReadOnlyComponents(context, tailspin), refreshReadOnlyComponents(context, tailspin)];
			await settle();
			const requestsWhileTheFirstIsPending = requests.length;
			pending[0]([legacy]);
			await settle();
			pending[1]([futureTool]);
			await Promise.all(refreshes);

			assert.strictEqual(requestsWhileTheFirstIsPending, 1);
			assert.strictEqual(requests.length, 2);
			assert.deepStrictEqual(listedComponentNames(provider), ['Future']);
		} finally {
			provider.dispose();
		}
	});

	test("a folder retargeted to another agent shows only the new agent's components, even when the old listing returns last", heldListingTimeout, async () => {
		const context = createContext();
		const retargeted = createWorkspace(CoreServicesClusterCategory.Prod, '/agents/contoso', 'agent-2');
		listed = [anotherFutureTool];
		await refreshReadOnlyComponents(context, workspace);
		const pending = holdListings();
		const provider = new ReadOnlyComponentTreeDataProvider(createWorkspaceSource(() => [retargeted]));

		try {
			const shownBeforeTheNewListing = listedComponentNames(provider);
			const oldListing = refreshReadOnlyComponents(context, workspace);
			await settle();
			const newListing = reconcileReadOnlyListings(context, [retargeted]);
			await settle();
			pending[1]([futureTool]);
			await newListing;
			pending[0]([legacy]);
			await oldListing;

			assert.deepStrictEqual(shownBeforeTheNewListing, []);
			assert.strictEqual(requests.length, 3);
			assert.deepStrictEqual(listedComponentNames(provider), ['Future']);
		} finally {
			provider.dispose();
		}
	});

	test('a removed folder forgets its components, drops a listing still in flight and is listed again when it comes back', heldListingTimeout, async () => {
		const context = createContext();
		const adventureWorks = createWorkspace(CoreServicesClusterCategory.Prod, '/agents/adventureworks');
		const folderUri = vscode.Uri.file('/agents/adventureworks');
		const decorations = new ReadOnlyFolderDecorationProvider();
		listed = [legacy];

		try {
			await reconcileReadOnlyListings(context, [adventureWorks]);
			const pending = holdListings();
			const inFlight = refreshReadOnlyComponents(context, adventureWorks);
			await settle();
			await reconcileReadOnlyListings(context, []);
			const decorationAfterRemoval = decorations.provideFileDecoration(folderUri);
			pending[0]([legacy]);
			await inFlight;
			const decorationAfterTheDroppedListing = decorations.provideFileDecoration(folderUri);
			const comesBack = reconcileReadOnlyListings(context, [adventureWorks]);
			await settle();
			pending[1]([legacy]);
			await comesBack;

			assert.strictEqual(decorationAfterRemoval, undefined);
			assert.strictEqual(decorationAfterTheDroppedListing, undefined);
			assert.ok(decorations.provideFileDecoration(folderUri));
			assert.strictEqual(requests.length, 3);
		} finally {
			decorations.dispose();
		}
	});

	test('a workspace is listed from its local copy without a connection when it is not connected or no account can sign in', async () => {
		const signedOut = createWorkspace(CoreServicesClusterCategory.Prod, '/agents/signed-out');
		const notConnected = { ...createWorkspace(CoreServicesClusterCategory.Prod, '/agents/not-connected'), syncInfo: undefined };
		lspModule.buildLspRequestPayload = async () => {
			throw new AuthError('transient', 'Sign in to continue.');
		};
		listed = [legacy];
		const provider = new ReadOnlyComponentTreeDataProvider(createWorkspaceSource(() => [signedOut, notConnected]));

		try {
			await reconcileReadOnlyListings(createContext(), [signedOut, notConnected]);

			assert.deepStrictEqual(requests.map(entry => entry.request).sort((left, right) => left.workspaceUri.localeCompare(right.workspaceUri)), [{ workspaceUri: notConnected.workspaceUri, connection: undefined }, { workspaceUri: signedOut.workspaceUri, connection: undefined }]);
			assert.deepStrictEqual(listedComponentNames(provider), ['TransferCall', 'TransferCall']);
		} finally {
			provider.dispose();
		}
	});

	test('a workspace whose connection names an untrusted endpoint is listed from its local copy without a connection', async () => {
		const untrusted = createWorkspace(CoreServicesClusterCategory.Prod, '/agents/untrusted');
		lspModule.buildLspRequestPayload = async () => {
			throw new UntrustedEndpointError('untrusted-endpoint');
		};
		listed = [legacy];
		const provider = new ReadOnlyComponentTreeDataProvider(createWorkspaceSource(() => [untrusted]));

		try {
			await reconcileReadOnlyListings(createContext(), [untrusted]);

			assert.deepStrictEqual(requests.map(entry => entry.request), [{ workspaceUri: untrusted.workspaceUri, connection: undefined }]);
			assert.deepStrictEqual(listedComponentNames(provider), ['TransferCall']);
		} finally {
			provider.dispose();
		}
	});

	test('open read-only documents reload from the new listing, or are marked deleted when their component is gone', async () => {
		const fileSystem = new ReadOnlyComponentFileSystem();
		const diagnostics = vscode.languages.createDiagnosticCollection('read-only-components-test');
		const events: vscode.FileChangeEvent[] = [];
		fileSystem.onDidChangeFile(changes => events.push(...changes));
		const wingtip = createWorkspace(CoreServicesClusterCategory.Prod, '/agents/wingtip');
		const kept = toReadOnlyComponentUri(wingtip, futureTool);
		const removed = toReadOnlyComponentUri(wingtip, legacy);
		const watcher = watchReadOnlyDocuments(fileSystem, diagnostics, () => [kept, removed, toReadOnlyComponentUri(workspace, legacy), vscode.Uri.file('/agents/wingtip/topics/Greeting.mcs.yml')]);
		listed = [{ ...futureTool, label: 'FutureToolV2' }];

		try {
			await refreshReadOnlyComponents(createContext(), wingtip);

			assert.deepStrictEqual(events.map(event => [event.type, event.uri.toString()]), [[vscode.FileChangeType.Changed, kept.toString()], [vscode.FileChangeType.Deleted, removed.toString()]]);
			assert.deepStrictEqual(diagnostics.get(kept)?.map(diagnostic => diagnostic.message), ["FutureToolV2 is a read-only component because it isn't supported in VS Code yet."]);
			assert.strictEqual(diagnostics.has(removed), false);
		} finally {
			watcher.dispose();
			diagnostics.dispose();
		}
	});

	test('the output names the kind of each newer component, which telemetry redacts', async () => {
		listed = [{ ...futureTool, label: 'ContosoPayrollInternal' }];
		await refreshReadOnlyComponents(createContext(), createWorkspace(CoreServicesClusterCategory.Prod, '/agents/telemetry'));

		const { outputMessage, telemetryProperties } = prepareLogData(undefined, logged[0]);

		assert.ok(outputMessage?.includes("ContosoPayrollInternal is a read-only component because it isn't supported in VS Code yet."), outputMessage);
		assert.ok(!telemetryProperties.message.includes('ContosoPayrollInternal'), telemetryProperties.message);
	});

	test('the output lists each read-only component with its schema name marked as personal data', async () => {
		listed = [legacy];
		await refreshReadOnlyComponents(createContext(), workspace);

		const [entry] = logged;
		assert.strictEqual(entry.readOnlyComponentCount, 1);
		assert.ok(entry.message.includes('<pii type="COMPONENT SCHEMA NAME" encoded="true">contoso.legacy.TransferCall</pii>: Bot Framework Composer content; not editable in VS Code.'), entry.message);
	});

	test('a read-only document shows the cloud content of its component and refuses writes', async () => {
		const fileSystem = new ReadOnlyComponentFileSystem();
		const uri = toReadOnlyComponentUri(workspace, legacy);
		contentResponse = { code: 200, content: 'kind: LegacyOrUnknownComponent' };

		const content = await fileSystem.readFile(uri);

		assert.strictEqual(Buffer.from(content).toString('utf8'), 'kind: LegacyOrUnknownComponent');
		assert.deepStrictEqual(requests.at(-1), { method: LspMethods.GET_READ_ONLY_COMPONENT, request: { workspaceUri: workspace.workspaceUri, componentId: legacy.id } });
		assert.throws(() => fileSystem.writeFile());
	});

	test('read-only file systems are registered as read-only', () => {
		const originalRegister = vscode.workspace.registerFileSystemProvider;
		const registrations: { scheme: string; options: unknown }[] = [];
		(vscode.workspace as any).registerFileSystemProvider = (scheme: string, _provider: unknown, options: unknown) => {
			registrations.push({ scheme, options });
			return new vscode.Disposable(() => undefined);
		};

		try {
			registerReadOnlyFileSystem(createContext(), READ_ONLY_COMPONENT_SCHEME, new ReadOnlyComponentFileSystem());
		} finally {
			(vscode.workspace as any).registerFileSystemProvider = originalRegister;
		}

		assert.deepStrictEqual(registrations, [{ scheme: READ_ONLY_COMPONENT_SCHEME, options: { isReadonly: true } }]);
	});

	test('each read-only document explains why with an Information diagnostic', () => {
		const messages = [legacy, futureTool, unreadable].map(component => createReadOnlyDiagnostic(component));

		assert.ok(messages.every(diagnostic => diagnostic.severity === vscode.DiagnosticSeverity.Information));
		assert.deepStrictEqual(messages.map(diagnostic => diagnostic.message), [
			'Bot Framework Composer content; not editable in VS Code.',
			"FutureTool is a read-only component because it isn't supported in VS Code yet.",
			"Content couldn't be read; open it in Copilot Studio to repair it.",
		]);
	});

	test('the Open in Copilot Studio action opens the agent in its cluster portal', () => {
		const diagnostic = createReadOnlyDiagnostic(futureTool);

		const [action] = createOpenInCopilotStudioActions(workspace, [diagnostic]);

		assert.strictEqual(action.title, OPEN_IN_COPILOT_STUDIO_ACTION);
		assert.strictEqual(action.command?.command, 'vscode.open');
		assert.strictEqual((action.command?.arguments?.[0] as vscode.Uri).toString(true), 'https://copilotstudio.microsoft.com/environments/environment-1/agents/agent-1');
		assert.deepStrictEqual(action.diagnostics, [diagnostic]);
		assert.deepStrictEqual(createOpenInCopilotStudioActions(createWorkspace(CoreServicesClusterCategory.DoD), [diagnostic]), []);
		assert.deepStrictEqual(createOpenInCopilotStudioActions(undefined, [diagnostic]), []);
	});
});
