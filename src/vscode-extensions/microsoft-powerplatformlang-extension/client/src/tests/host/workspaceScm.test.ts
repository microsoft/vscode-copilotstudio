import * as assert from 'node:assert';
import { afterEach, describe, test } from 'node:test';
import * as vscode from 'vscode';

import * as virtualKnowledgeModule from '../../knowledgeFiles/virtualKnowledgeFile';
import { LspMethods } from '../../constants';
import * as lspClientModule from '../../services/lspClient';
import * as localWorkspacesModule from '../../sync/localWorkspaces';
import { CopilotStudioWorkspace, WorkspaceType } from '../../sync/localWorkspaces';
import { getWorkspaceChanges, pullsBeforePush, pushNewWorkspace, refreshInitialLocalChanges, refreshWorkspaces, scheduleLocalChangeRefresh } from '../../sync/workspaceScm';
import * as workspaceSynchronizerModule from '../../sync/workspaceSynchronizer';
import { getOrAddSynchronizer, PushOptions, removeSynchronizer } from '../../sync/workspaceSynchronizer';
import logger from '../../services/logger';
import { AgentSyncInfo, Change, ChangeType, RemoteApiRequest } from '../../types';
import { replace, restoreReplaced } from './helpers/replace';

describe('workspaceScm: pull before push', () => {
	test('pulls an agent workspace before pushing it', () => {
		assert.strictEqual(pullsBeforePush(WorkspaceType.Agent), true);
	});

	test('pulls a workspace of an unknown kind before pushing it', () => {
		assert.strictEqual(pullsBeforePush(WorkspaceType.Unknown), true);
	});

	test('skips the pull for a component collection workspace', () => {
		assert.strictEqual(pullsBeforePush(WorkspaceType.ComponentCollection), false);
	});

	test('skips the pull for a standalone workflow workspace', () => {
		assert.strictEqual(pullsBeforePush(WorkspaceType.StandaloneWorkflow), false);
	});
});

describe('workspaceScm: upload of a reattached workspace', () => {
	afterEach(() => restoreReplaced());

	test('hands the environment variable overwrites the reattach approved to the upload', async () => {
		const workspace = { workspaceUri: 'file:///c%3A/reattach-upload-test/Agent', displayName: 'Agent', type: WorkspaceType.Agent } as CopilotStudioWorkspace;
		const pushes: PushOptions[] = [];
		replace(localWorkspacesModule as any, 'updateWorkspaceCache', async () => [workspace]);
		replace(virtualKnowledgeModule as any, 'registerVirtualKnowledgeProvider', async () => undefined);
		replace(workspaceSynchronizerModule as any, 'getOrAddSynchronizer', () => ({
			pull: async () => ({ localChanges: [] }),
			push: async (options: PushOptions) => {
				pushes.push(options);
				return { localChanges: [] };
			},
		}));

		await pushNewWorkspace({} as vscode.ExtensionContext, workspace, true, ['cr9f2_shared']);

		assert.deepStrictEqual(pushes.map(options => options.approvedEnvironmentVariableOverwrites), [['cr9f2_shared']]);
	});
});

describe('workspaceScm: remote changes from Preview', () => {
	const workspaceUri = 'file:///c%3A/preview-after-reattach/Agent';
	const context = { subscriptions: [] } as unknown as vscode.ExtensionContext;
	const staleSyncInfo = {
		accountInfo: { accountId: 'oid.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'dev@contoso.com', tenantId: 'a30263b9-1caf-4db5-ab53-ed3850c0bd1f' },
		dataverseEndpoint: 'https://orgstale.crm.dynamics.com',
		agentManagementEndpoint: 'https://powervamg.us-il101.gateway.prod.island.powerapps.com/',
		environmentId: 'environment-id',
	} as AgentSyncInfo;
	const reattachedSyncInfo = { ...staleSyncInfo, dataverseEndpoint: 'https://orgdd8356c3.crm.dynamics.com', agentManagementEndpoint: 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/' };
	const remoteChange: Change = { name: 'Greeting', schemaName: 'cre98_agent.topic.Greeting', uri: `${workspaceUri}/topics/Greeting.mcs.yml`, changeType: ChangeType.Update, changeKind: 'Topic' };

	const arrange = (sendRequest: (method: string, request: RemoteApiRequest) => Promise<unknown>) => {
		replace(localWorkspacesModule as any, 'hasConnectionFileInWorkspace', () => true);
		replace(localWorkspacesModule as any, 'repairAccountInfo', async () => 'already-bound');
		replace(localWorkspacesModule as any, 'readWorkspaceConnection', () => ({ syncInfo: reattachedSyncInfo, contents: 'connection' }));
		replace(lspClientModule as any, 'buildLspRequestPayload', async (syncInfo: AgentSyncInfo) => ({ accountInfo: syncInfo.accountInfo, environmentInfo: { dataverseUrl: syncInfo.dataverseEndpoint, agentManagementUrl: syncInfo.agentManagementEndpoint } }));
		replace(lspClientModule as any, 'lspClient', { sendRequest });
		replace(logger as any, 'logInfo', () => undefined);
	};

	const createWorkspace = (syncInfo: AgentSyncInfo) => ({ workspaceUri, displayName: 'Agent', description: '', type: WorkspaceType.Agent, syncInfo } as CopilotStudioWorkspace);

	const remoteChangeNames = () => getWorkspaceChanges(workspaceUri)?.remoteChanges.map(resource => resource.schemaName);

	afterEach(async () => {
		await refreshWorkspaces([], context);
		removeSynchronizer(workspaceUri);
		restoreReplaced();
	});

	test('keeps the changes Preview fetched from the reattached endpoints without fetching them again', async () => {
		const remoteChangeEndpoints: string[] = [];
		arrange(async (method, request) => {
			if (method !== LspMethods.GET_REMOTE_CHANGES) {
				return { localChanges: [] };
			}
			remoteChangeEndpoints.push(request.environmentInfo.dataverseUrl);
			return { localChanges: request.environmentInfo.dataverseUrl === reattachedSyncInfo.dataverseEndpoint ? [remoteChange] : [] };
		});
		const workspace = createWorkspace(staleSyncInfo);
		await refreshWorkspaces([workspace], context);

		await getOrAddSynchronizer(workspace).fetch();

		assert.deepStrictEqual(remoteChangeEndpoints, [staleSyncInfo.dataverseEndpoint, reattachedSyncInfo.dataverseEndpoint]);
		assert.deepStrictEqual(remoteChangeNames(), [remoteChange.schemaName]);
	});

	test('keeps the changes Preview fetched while change tracking is still being set up, even when its initial lookup fails', async () => {
		let releaseInitialLocalDiff: () => void = () => undefined;
		const initialLocalDiff = new Promise<void>(resolve => { releaseInitialLocalDiff = resolve; });
		let remoteLookups = 0;
		arrange(async method => {
			if (method !== LspMethods.GET_REMOTE_CHANGES) {
				await initialLocalDiff;
				return { localChanges: [] };
			}
			remoteLookups++;
			if (remoteLookups > 1) {
				throw new Error('initial remote lookup failed');
			}
			return { localChanges: [remoteChange] };
		});
		const workspace = createWorkspace(reattachedSyncInfo);
		const setup = refreshWorkspaces([workspace], context);

		const preview = getOrAddSynchronizer(workspace).fetch();
		await new Promise(resolve => setTimeout(resolve, 20));
		releaseInitialLocalDiff();
		await Promise.all([setup, preview]);

		assert.strictEqual(remoteLookups, 2);
		assert.deepStrictEqual(remoteChangeNames(), [remoteChange.schemaName]);
	});
});

describe('workspaceScm: initial local changes', () => {
	test('keeps setup alive when the initial local diff fails', async () => {
		let attempts = 0;

		await refreshInitialLocalChanges(async () => {
			attempts++;
			throw new Error('invalid local file');
		});

		assert.strictEqual(attempts, 1);
	});

	test('coalesces a burst of workspace changes into the latest local refresh', async () => {
		const calls: string[] = [];

		scheduleLocalChangeRefresh('workspace', async () => {
			calls.push('first');
		}, 5);
		scheduleLocalChangeRefresh('workspace', async () => {
			calls.push('latest');
		}, 5);

		await new Promise(resolve => setTimeout(resolve, 25));

		assert.deepStrictEqual(calls, ['latest']);
	});

	test('never runs two local refreshes at once and finishes with the newest state', async () => {
		const events: string[] = [];
		let running = 0;

		const refresh = (name: string, durationMs: number) => async () => {
			running++;
			assert.strictEqual(running, 1, `${name} started while another refresh was in flight`);
			events.push(`start:${name}`);
			await new Promise(resolve => setTimeout(resolve, durationMs));
			events.push(`end:${name}`);
			running--;
		};

		scheduleLocalChangeRefresh('serialized', refresh('slow', 40), 1);
		await new Promise(resolve => setTimeout(resolve, 10));
		scheduleLocalChangeRefresh('serialized', refresh('fast', 1), 1);

		await new Promise(resolve => setTimeout(resolve, 120));

		assert.deepStrictEqual(events, ['start:slow', 'end:slow', 'start:fast', 'end:fast']);
	});

	test('collapses events that arrive during a refresh into a single trailing refresh', async () => {
		const events: string[] = [];
		let releaseFirst: () => void = () => { };
		const firstStarted = new Promise<void>(resolveStarted => {
			scheduleLocalChangeRefresh('trailing', async () => {
				events.push('start:running');
				resolveStarted();
				await new Promise<void>(resolve => { releaseFirst = resolve; });
				events.push('end:running');
			}, 1);
		});

		await firstStarted;

		scheduleLocalChangeRefresh('trailing', async () => {
			events.push('start:stale');
		}, 1);
		scheduleLocalChangeRefresh('trailing', async () => {
			events.push('start:newest');
		}, 1);

		await new Promise(resolve => setTimeout(resolve, 30));
		assert.deepStrictEqual(events, ['start:running']);

		releaseFirst();
		await new Promise(resolve => setTimeout(resolve, 30));

		assert.deepStrictEqual(events, ['start:running', 'end:running', 'start:newest']);
	});

	test('keeps serializing refreshes after one of them fails', async () => {
		const events: string[] = [];
		let failFirst: (reason: Error) => void = () => { };
		const firstStarted = new Promise<void>(resolveStarted => {
			scheduleLocalChangeRefresh('failing', async () => {
				events.push('start:first');
				resolveStarted();
				await new Promise<void>((_, reject) => { failFirst = reject; });
			}, 1);
		});

		await firstStarted;

		scheduleLocalChangeRefresh('failing', async () => {
			events.push('start:second');
		}, 1);

		await new Promise(resolve => setTimeout(resolve, 30));
		assert.deepStrictEqual(events, ['start:first']);

		failFirst(new Error('local diff failed'));
		await new Promise(resolve => setTimeout(resolve, 30));

		assert.deepStrictEqual(events, ['start:first', 'start:second']);
	});
});
