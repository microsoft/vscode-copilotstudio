import * as assert from 'node:assert';
import * as fs from 'node:fs';
import * as os from 'node:os';
import * as path from 'node:path';
import { afterEach, describe, test } from 'node:test';
import * as vscode from 'vscode';
import {
	askRemoteChangeResolution,
	createSyncSuccessLog,
	getActiveSyncUri,
	getOrAddSynchronizer,
	getSyncStateFor,
	holdsUnpushedLocalChanges,
	logSyncConflicts,
	logWorkflowIssues,
	onAnySyncStateChanged,
	RemoteOverwriteRequestedError,
	removeSynchronizer,
	reportSyncError,
	sync,
	SyncState,
	withSyncCommandBusy,
} from '../../sync/workspaceSynchronizer';
import { registerSyncCommands, requestsRemoteOverwrite, resolveWorkspaceArg } from '../../commands/syncWorkspace';
import { AIPromptSchemaNamePrefix, CustomConnectorSchemaNamePrefix, LspMethods } from '../../constants';
import logger, { formatFileName, formatPii, PiiRedactionType, prepareLogData, sanitizeErrorDetails, stripPiiTags } from '../../services/logger';
import { LspRequestError, LSP_LOCAL_CHANGES_DELETED_REMOTELY, LSP_UNKEEPABLE_LOCAL_CHANGES_DELETED_REMOTELY, LSP_UNPUSHED_LOCAL_CHANGES } from '../../services/lspClient';
import type { AgentSyncInfo, EnvironmentInfo, SyncRequest, SyncResponse, WorkflowResponse } from '../../types';
import { MISSING_DATAVERSE_ENDPOINT_MESSAGE, UNTRUSTED_ENDPOINT_MESSAGE } from '../../utils/endpointTrust';
import { replace, restoreReplaced } from './helpers/replace';

import { ThemeIcon } from 'vscode';
import { WorkspaceType, type CopilotStudioWorkspace } from '../../sync/localWorkspaces';

function createMockWorkspace(agentName: string): CopilotStudioWorkspace {
	return {
		workspaceUri: 'file:///c%3A/tmp',
		displayName: agentName,
		description: '',
		icon: new ThemeIcon('hubot'),
		type: WorkspaceType.Agent,
	};
}

const workflowSyncInfo = {
	accountInfo: { accountId: 'account-id', accountEmail: 'user@example.com', tenantId: 'tenant-id' },
	agentManagementEndpoint: 'https://api.example.com',
	dataverseEndpoint: 'https://org.example.com',
	environmentId: 'environment-id',
} as NonNullable<CopilotStudioWorkspace['syncInfo']>;

const createWorkflowWorkspace = (folderName: string): CopilotStudioWorkspace => ({
	...createMockWorkspace(folderName),
	workspaceUri: `file:///c%3A/tmp/${folderName}`,
	type: WorkspaceType.StandaloneWorkflow,
	syncInfo: workflowSyncInfo,
});

const runProgressInline = () => replace(vscode.window as any, 'withProgress', async (_options: unknown, task: () => Promise<unknown>) => await task());

const replaceLanguageServer = (sendRequest: (method: string, request: SyncRequest) => Promise<unknown>) => {
	replace(require('../../sync/localWorkspaces'), 'repairAccountInfo', async () => 'already-bound');
	replace(require('../../sync/localWorkspaces'), 'readWorkspaceConnection', () => ({ syncInfo: workflowSyncInfo, contents: 'connection' }));
	replace(require('../../services/lspClient'), 'buildLspRequestPayload', async () => ({ accountInfo: workflowSyncInfo.accountInfo }));
	replace(require('../../services/lspClient'), 'lspClient', { sendRequest });
};

const arrangeSyncCommands = () => {
	const handlers = new Map<string, (arg?: unknown) => Promise<void>>();
	replace(vscode.commands as any, 'registerCommand', (id: string, handler: (arg?: unknown) => Promise<void>) => {
		handlers.set(id, handler);
		return { dispose: () => undefined };
	});
	runProgressInline();
	replace(vscode.workspace as any, 'findFiles', async () => []);
	replace(require('../../knowledgeFiles/virtualKnowledgeFile'), 'registerVirtualKnowledgeProvider', async () => undefined);
	registerSyncCommands({ subscriptions: [] } as unknown as vscode.ExtensionContext);
	return async (command: string, arg: unknown) => {
		const handler = handlers.get(command);
		assert.ok(handler, `${command} was not registered`);
		await handler(arg);
	};
};

describe('workspaceSynchronizer: unpushed local workflow changes', () => {
	test('recognises the refusal the server returns for unpushed local edits', () => {
		const refusal = new LspRequestError(LSP_UNPUSHED_LOCAL_CHANGES, "'My Flow-1' holds changes the environment has not seen.");

		assert.strictEqual(holdsUnpushedLocalChanges(refusal), true);
		assert.strictEqual(refusal.code, 409);
		assert.ok(refusal instanceof Error);
		assert.strictEqual(refusal.message, "'My Flow-1' holds changes the environment has not seen.");
	});

	test('does not treat another server failure as a local-change refusal', () => {
		assert.strictEqual(holdsUnpushedLocalChanges(new LspRequestError(400, 'Bad request')), false);
		assert.strictEqual(holdsUnpushedLocalChanges(new LspRequestError(500, 'Server error')), false);
	});

	test('does not treat a plain error or a non-error as a local-change refusal', () => {
		assert.strictEqual(holdsUnpushedLocalChanges(new Error('boom')), false);
		assert.strictEqual(holdsUnpushedLocalChanges('409'), false);
		assert.strictEqual(holdsUnpushedLocalChanges(undefined), false);
	});

	test('a server-tagged folder name reads plainly for the user but is redacted in telemetry', () => {
		const tagged = `${formatPii('MyFlow-a1b2', PiiRedactionType.WorkflowNames)} holds changes the environment has not seen.`;

		assert.strictEqual(stripPiiTags(tagged), 'MyFlow-a1b2 holds changes the environment has not seen.');
		assert.strictEqual(
			prepareLogData(undefined, { error: sanitizeErrorDetails(tagged, [], PiiRedactionType.WorkflowNames) }).telemetryProperties['error'],
			'[REDACTED WORKFLOW NAMES] holds changes the environment has not seen.');
	});

	test('the LSP middleware boundary redacts a tagged refusal even though it knows no workflow names', () => {
		const serverMessage = `${formatPii('PayrollApprovals-a1b2', PiiRedactionType.WorkflowNames)} holds changes the environment has not seen.`;
		const refusal = new LspRequestError(LSP_UNPUSHED_LOCAL_CHANGES, serverMessage);

		const logged = prepareLogData(undefined, { errorMessage: sanitizeErrorDetails(refusal.message) });

		assert.strictEqual(logged.telemetryProperties['errorMessage'], '[REDACTED WORKFLOW NAMES] holds changes the environment has not seen.');
		assert.strictEqual(stripPiiTags(refusal.message), 'PayrollApprovals-a1b2 holds changes the environment has not seen.');
	});

	test('an untagged folder the server derived from a punctuated name reaches telemetry', () => {
		const refusal = new LspRequestError(LSP_UNPUSHED_LOCAL_CHANGES, "'PayrollApprovals-a1b2' holds changes the environment has not seen.");

		assert.ok(prepareLogData(undefined, { errorMessage: sanitizeErrorDetails(refusal.message) })
			.telemetryProperties['errorMessage']
			.includes('PayrollApprovals-a1b2'));
	});
});

describe('workspaceSynchronizer: sync success telemetry', () => {

	test('keeps the agent name visible while redacting it from telemetry', () => {
		const successLog = createSyncSuccessLog(createMockWorkspace('Contoso Support'), 'applying changes', 42);
		const prepared = prepareLogData(successLog.message, {
			sessionId: 'test-session',
			agentId: successLog.data.agentId,
			syncOperation: successLog.data.syncOperation,
		});

		assert.strictEqual(prepared.displayMessage, 'Completed applying changes for Contoso Support');
		assert.strictEqual(prepared.telemetryProperties.message, 'Completed applying changes for [REDACTED AGENT NAME]');
		assert.strictEqual(prepared.telemetryProperties.syncOperation, 'applying changes');
	});

	test('does not allow PII values to close their redaction marker', () => {
		const agentName = 'Contoso </pii> alice@contoso.com';
		const successLog = createSyncSuccessLog(createMockWorkspace(agentName), 'applying changes', 42);
		const prepared = prepareLogData(successLog.message, {
			sessionId: 'test-session',
			agentId: successLog.data.agentId,
		});

		assert.strictEqual(prepared.displayMessage, `Completed applying changes for ${agentName}`);
		assert.strictEqual(
			prepared.telemetryProperties.message,
			'Completed applying changes for [REDACTED AGENT NAME]',
		);
	});

	test('identifies an MCS YAML file name while preserving a safe file error', () => {
		const message = `Error opening file ${formatFileName('C:\\agents\\contoso\\agent.mcs.yml')}: ${sanitizeErrorDetails('Access denied')}`;
		const prepared = prepareLogData(message, {
			sessionId: 'test-session',
			message,
		});

		assert.strictEqual(
			prepared.displayMessage,
			'Error opening file C:\\agents\\contoso\\agent.mcs.yml: Access denied',
		);
		assert.strictEqual(
			prepared.telemetryProperties.message,
			'Error opening file [REDACTED .MCS.YML FILE NAME]: Access denied',
		);
	});

	test('preserves filesystem error details for the user while redacting unsafe qualifiers', () => {
		const message = `Error opening file ${formatFileName('C:\\agents\\contoso\\agent.mcs.yml')}: ${sanitizeErrorDetails('Access denied by policy Contoso-Restricted')}`;
		const prepared = prepareLogData(message, { sessionId: 'test-session' });

		assert.strictEqual(
			prepared.displayMessage,
			'Error opening file C:\\agents\\contoso\\agent.mcs.yml: Access denied by policy Contoso-Restricted',
		);
		assert.strictEqual(
			prepared.telemetryProperties.message,
			'Error opening file [REDACTED .MCS.YML FILE NAME]: Access denied by policy Contoso-Restricted',
		);
	});

	test('preserves a file error reason while redacting its agent and MCS YAML file', () => {
		const message = `Error opening file ${formatFileName('C:\\agents\\contoso\\agent.mcs.yml')}: ${sanitizeErrorDetails('Agent Contoso could not open C:\\agents\\contoso\\topic.mcs.yml', ['Contoso'])}`;
		const prepared = prepareLogData(message, { sessionId: 'test-session' });

		assert.strictEqual(
			prepared.telemetryProperties.message,
			'Error opening file [REDACTED .MCS.YML FILE NAME]: Agent [REDACTED AGENT NAME] could not open [REDACTED .MCS.YML FILE NAME]',
		);
	});

	test('identifies an email address while preserving a safe rejection reason', () => {
		const message = `Re-authentication failed: ${sanitizeErrorDetails('alex@contoso.com was rejected')}`;
		const prepared = prepareLogData(message, { sessionId: 'test-session' });

		assert.strictEqual(prepared.displayMessage, 'Re-authentication failed: alex@contoso.com was rejected');
		assert.strictEqual(
			prepared.telemetryProperties.message,
			'Re-authentication failed: [REDACTED EMAIL ADDRESS] was rejected',
		);
	});

	test('preserves a re-authentication reason while redacting its PII', () => {
		const message = `Re-authentication failed: ${sanitizeErrorDetails('Agent Contoso could not open C:\\agents\\contoso\\agent.mcs.yml for alex@contoso.com', ['Contoso'])}`;
		const prepared = prepareLogData(message, { sessionId: 'test-session' });

		assert.strictEqual(
			prepared.telemetryProperties.message,
			'Re-authentication failed: Agent [REDACTED AGENT NAME] could not open [REDACTED .MCS.YML FILE NAME] for [REDACTED EMAIL ADDRESS]',
		);
	});

	test('sanitizes recognized PII while preserving the complete error reason', () => {
		const errorMessage = 'Agent Contoso Support could not open C:\\agents\\contoso\\topic.mcs.yaml for alex@contoso.com';
		const protectedMessage = sanitizeErrorDetails(errorMessage, ['Contoso Support']);
		const prepared = prepareLogData(protectedMessage, { sessionId: 'test-session' });

		assert.strictEqual(prepared.displayMessage, errorMessage);
		assert.strictEqual(
			prepared.telemetryProperties.message,
			'Agent [REDACTED AGENT NAME] could not open [REDACTED .MCS.YAML FILE NAME] for [REDACTED EMAIL ADDRESS]',
		);
	});

	test('leaves non-PII error details unchanged', () => {
		const errorMessage = 'Request timed out after 30 seconds';
		const prepared = prepareLogData(sanitizeErrorDetails(errorMessage), { sessionId: 'test-session' });

		assert.strictEqual(prepared.displayMessage, errorMessage);
		assert.strictEqual(prepared.telemetryProperties.message, errorMessage);
	});

	test('redacts complete emails with apostrophes and Windows paths with spaces', () => {
		const errorMessage = "Could not open C:\\Users\\John Doe\\agent.mcs.yml for o'connor@example.com";
		const prepared = prepareLogData(sanitizeErrorDetails(errorMessage), { sessionId: 'test-session' });

		assert.strictEqual(
			prepared.telemetryProperties.message,
			'Could not open [REDACTED .MCS.YML FILE NAME] for [REDACTED EMAIL ADDRESS]',
		);
	});

	test('redacts complete UNC MCS YAML paths with spaces', () => {
		const errorMessage = 'Could not open \\\\server\\John Doe\\agent.mcs.yml';
		const prepared = prepareLogData(sanitizeErrorDetails(errorMessage), { sessionId: 'test-session' });

		assert.strictEqual(
			prepared.telemetryProperties.message,
			'Could not open [REDACTED .MCS.YML FILE NAME]',
		);
	});

	test('redacts full URLs as a URL rather than mislabeling them as file names', () => {
		const errorMessage = 'Cannot reach https://contoso.crm.dynamics.com/api endpoint';
		const prepared = prepareLogData(sanitizeErrorDetails(errorMessage), { sessionId: 'test-session' });

		assert.strictEqual(prepared.displayMessage, errorMessage);
		assert.strictEqual(
			prepared.telemetryProperties.message,
			'Cannot reach [REDACTED URL] endpoint',
		);
	});

	test('redacts non-MCS file paths while disclosing the file extension', () => {
		const errorMessage = 'ENOENT: spawn C:\\Users\\alex\\.vscode\\extensions\\lspOut\\LanguageServerHost.exe';
		const prepared = prepareLogData(sanitizeErrorDetails(errorMessage), { sessionId: 'test-session' });

		assert.strictEqual(prepared.displayMessage, errorMessage);
		assert.strictEqual(
			prepared.telemetryProperties.message,
			'ENOENT: spawn [REDACTED .EXE FILE NAME]',
		);
	});

	test('redacts cached botdefinition paths disclosing the .json extension', () => {
		const errorMessage = 'Failed reading C:\\Users\\alex\\agents\\contoso\\.mcs\\botdefinition.json';
		const prepared = prepareLogData(sanitizeErrorDetails(errorMessage), { sessionId: 'test-session' });

		assert.strictEqual(
			prepared.telemetryProperties.message,
			'Failed reading [REDACTED .JSON FILE NAME]',
		);
	});

	test('redacts bare file names disclosing the file extension', () => {
		const errorMessage = 'Could not parse settings.mcs.yml';
		const prepared = prepareLogData(sanitizeErrorDetails(errorMessage), { sessionId: 'test-session' });

		assert.strictEqual(
			prepared.telemetryProperties.message,
			'Could not parse [REDACTED .MCS.YML FILE NAME]',
		);
	});

	test('uses original-string indices for Unicode agent-name matching', () => {
		const errorMessage = 'İssue for Contoso failed';
		const prepared = prepareLogData(sanitizeErrorDetails(errorMessage, ['Contoso']), {
			sessionId: 'test-session',
		});

		assert.strictEqual(
			prepared.telemetryProperties.message,
			'İssue for [REDACTED AGENT NAME] failed',
		);
	});

	test('does not redact short agent names inside words or status clauses as agent names', () => {
		const errorMessage = 'Validation failed. Agent failed to start.';
		const prepared = prepareLogData(sanitizeErrorDetails(errorMessage, ['AI']), {
			sessionId: 'test-session',
		});

		assert.strictEqual(prepared.telemetryProperties.message, errorMessage);
	});

	test('redacts multiline sensitive values without changing display text', () => {
		const message = 'Sync failed: <pii>Agent Contoso\nC:\\agents\\contoso</pii>';
		const prepared = prepareLogData(message, {
			sessionId: 'test-session',
			error: '<pii>Agent Contoso\nC:\\agents\\contoso</pii>',
		});

		assert.strictEqual(prepared.displayMessage, 'Sync failed: Agent Contoso\nC:\\agents\\contoso');
		assert.strictEqual(prepared.telemetryProperties.message, 'Sync failed: [REDACTED]');
		assert.strictEqual(prepared.telemetryProperties.error, '[REDACTED]');
	});

	test('does not re-wrap content a caller already tagged', () => {
		const tagged = `Could not parse ${formatFileName('topics/Goodbye.mcs.yml')}`;

		assert.strictEqual(sanitizeErrorDetails(tagged), tagged);
	});

	test('keeps a workspace validation error readable while redacting its file and detail', () => {
		const errorMessage = [
			'1 workspace file could not be read:',
			`  ${formatPii('topics/Jane Doe Onboarding.mcs.yml', 'WORKSPACE FILE DETAILS')}(12,5): ${formatPii("Duplicate key 'customer-private-key'.", 'WORKSPACE FILE DETAILS')}`,
		].join('\n');
		const prepared = prepareLogData('Failed to execute Apply operation', {
			sessionId: 'test-session',
			errorMessage: sanitizeErrorDetails(errorMessage),
		});

		assert.ok(prepared.displayMessage?.includes("topics/Jane Doe Onboarding.mcs.yml(12,5): Duplicate key 'customer-private-key'."));
		assert.strictEqual(
			prepared.telemetryProperties.errorMessage,
			'1 workspace file could not be read:\n  [REDACTED WORKSPACE FILE DETAILS](12,5): [REDACTED WORKSPACE FILE DETAILS]',
		);
	});
});

/**
 * Tests for the command-level busy tracking exposed by workspaceSynchronizer.
 *
 * Covers the "isSyncing" model that drives the `mcs.isSyncing` context key
 * and the per-workspace spinner / auto-expand behavior in the Agent Changes
 * tree view.
 */
describe('workspaceSynchronizer: withSyncCommandBusy', () => {

	test('getActiveSyncUri is undefined when no sync is running', () => {
		assert.strictEqual(getActiveSyncUri(), undefined);
	});

	test('getActiveSyncUri returns the workspace uri while body runs, undefined after', async () => {
		const uri = 'file:///test/agent-a';
		assert.strictEqual(getActiveSyncUri(), undefined);

		let observedDuringBody: string | undefined;
		await withSyncCommandBusy(uri, async () => {
			observedDuringBody = getActiveSyncUri();
		});

		assert.strictEqual(observedDuringBody, uri);
		assert.strictEqual(getActiveSyncUri(), undefined);
	});

	test('getActiveSyncUri is cleared when body throws', async () => {
		const uri = 'file:///test/agent-throws';
		await assert.rejects(
			withSyncCommandBusy(uri, async () => {
				assert.strictEqual(getActiveSyncUri(), uri);
				throw new Error('boom');
			}),
			/boom/,
		);
		assert.strictEqual(getActiveSyncUri(), undefined);
	});

	test('withSyncCommandBusy returns the body result', async () => {
		const result = await withSyncCommandBusy('file:///test/agent-result', async () => 42);
		assert.strictEqual(result, 42);
	});

	test('onAnySyncStateChanged fires at start and end of withSyncCommandBusy', async () => {
		const events: (string | undefined)[] = [];
		const sub = onAnySyncStateChanged(() => events.push(getActiveSyncUri()));
		try {
			await withSyncCommandBusy('file:///test/agent-event', async () => { /* no-op */ });
		} finally {
			sub.dispose();
		}
		// Expect at least one "start" event with the uri set, then a "clear" event.
		assert.ok(events.includes('file:///test/agent-event'), `expected start event, got ${JSON.stringify(events)}`);
		assert.strictEqual(events[events.length - 1], undefined, 'last event should observe cleared state');
	});

	test('throws when re-entered while another sync is in progress', async () => {
		const outerUri = 'file:///test/agent-outer';
		const innerUri = 'file:///test/agent-inner';
		await assert.rejects(
			withSyncCommandBusy(outerUri, async () => {
				await withSyncCommandBusy(innerUri, async () => { /* unreachable */ });
			}),
			/sync is already in progress/i,
		);
		// Outer's finally still runs, clearing the state.
		assert.strictEqual(getActiveSyncUri(), undefined);
	});

	test('same-uri re-entry also throws (no implicit reuse)', async () => {
		const uri = 'file:///test/agent-same';
		await assert.rejects(
			withSyncCommandBusy(uri, async () => {
				await withSyncCommandBusy(uri, async () => { /* unreachable */ });
			}),
			/sync is already in progress/i,
		);
		assert.strictEqual(getActiveSyncUri(), undefined);
	});
});

describe('workspaceSynchronizer: getSyncStateFor', () => {

	test('returns Idle for an unknown workspace uri', () => {
		assert.strictEqual(getSyncStateFor('file:///nonexistent/workspace'), SyncState.Idle);
	});

	test('returns Idle for a workspace not currently syncing', () => {
		// withSyncCommandBusy alone does not create a per-workspace synchronizer
		// entry; that only happens via getOrAddSynchronizer. So a workspace that
		// has only been wrapped by withSyncCommandBusy should still report Idle.
		assert.strictEqual(getSyncStateFor('file:///test/agent-never-synced'), SyncState.Idle);
	});
});

describe('workspaceSynchronizer: SyncState enum', () => {

	test('SyncState.Idle is the default / zero value', () => {
		assert.strictEqual(SyncState.Idle, 0);
	});

	test('SyncState has distinct values for each operation', () => {
		const values = new Set([SyncState.Idle, SyncState.Fetching, SyncState.Pulling, SyncState.Pushing]);
		assert.strictEqual(values.size, 4, 'all SyncState values must be distinct');
	});
});

describe('workspaceSynchronizer: logWorkflowIssues', () => {

	function captureLogs(run: () => void): { warnings: string[]; errors: string[] } {		const warnings: string[] = [];
		const errors: string[] = [];
		const originalWarn = logger.logWarning;
		const originalError = logger.logError;
		logger.logWarning = ((_event: unknown, message?: string) => { if (message) { warnings.push(message); } }) as typeof logger.logWarning;
		logger.logError = ((_event: unknown, message?: string) => { if (message) { errors.push(message); } }) as typeof logger.logError;
		try {
			run();
		} finally {
			logger.logWarning = originalWarn;
			logger.logError = originalError;
		}
		return { warnings, errors };
	}

	test('reports a failed workflow as an error even when a disabled workflow is present', () => {
		const workflows: WorkflowResponse[] = [
			{ workflowId: '11111111-1111-1111-1111-111111111111', workflowName: 'Draft WF', isDisabled: true },
			{ workflowId: '22222222-2222-2222-2222-222222222222', workflowName: 'Bad WF', isDisabled: true, errorMessage: 'Failed to update workflow: boom' },
		];

		let returnedHasErrors = false;
		const { warnings, errors } = captureLogs(() => { returnedHasErrors = logWorkflowIssues(workflows); });

		assert.strictEqual(returnedHasErrors, true, 'logWorkflowIssues must return true when a workflow error is present');
		assert.strictEqual(errors.length, 1, `expected one error log, got ${JSON.stringify(errors)}`);
		assert.ok(errors[0].includes('Bad WF: Failed to update workflow: boom'), errors[0]);
		assert.strictEqual(warnings.length, 1, `expected one warning log, got ${JSON.stringify(warnings)}`);
		assert.ok(warnings[0].includes('Draft WF'), warnings[0]);
	});

	test('a workflow that is only disabled with no error is reported as a warning, not an error', () => {
		const workflows: WorkflowResponse[] = [
			{ workflowId: '11111111-1111-1111-1111-111111111111', workflowName: 'Draft Only', isDisabled: true },
		];

		let returnedHasErrors = true;
		const { warnings, errors } = captureLogs(() => { returnedHasErrors = logWorkflowIssues(workflows); });

		assert.strictEqual(returnedHasErrors, false, 'logWorkflowIssues must return false when there are no workflow errors');
		assert.strictEqual(errors.length, 0, `expected no error log, got ${JSON.stringify(errors)}`);
		assert.strictEqual(warnings.length, 1);
		assert.ok(warnings[0].includes('Draft Only'));
	});

	test('suppressDisabledWarnings hides the disabled warning but still logs errors', () => {
		const workflows: WorkflowResponse[] = [
			{ workflowId: '11111111-1111-1111-1111-111111111111', workflowName: 'Draft WF', isDisabled: true },
			{ workflowId: '22222222-2222-2222-2222-222222222222', workflowName: 'Bad WF', isDisabled: true, errorMessage: 'Failed to update workflow: boom' },
		];

		let returnedHasErrors = false;
		const { warnings, errors } = captureLogs(() => { returnedHasErrors = logWorkflowIssues(workflows, true); });

		assert.strictEqual(returnedHasErrors, true, 'errors must still be reported (returned) when warnings are suppressed');
		assert.strictEqual(warnings.length, 0, `expected no warning when suppressed, got ${JSON.stringify(warnings)}`);
		assert.strictEqual(errors.length, 1, `errors must still log when warnings are suppressed, got ${JSON.stringify(errors)}`);
		assert.ok(errors[0].includes('Bad WF: Failed to update workflow: boom'), errors[0]);
	});

	test('workflows sharing a display name are reported separately and stay distinguishable by id', () => {
		const workflows: WorkflowResponse[] = [
			{ workflowId: '11111111-1111-1111-1111-111111111111', workflowName: 'Shared', isDisabled: true },
			{ workflowId: '22222222-2222-2222-2222-222222222222', workflowName: 'Shared', isDisabled: true },
		];

		const { warnings } = captureLogs(() => { logWorkflowIssues(workflows); });

		assert.strictEqual(warnings.length, 1, `expected one warning log, got ${JSON.stringify(warnings)}`);
		assert.strictEqual((warnings[0].match(/Shared/g) ?? []).length, 2, warnings[0]);

		const byId = new Map(workflows.map(workflow => [workflow.workflowId, workflow]));
		assert.strictEqual(byId.size, 2);
	});

	test('reports a pull that left merge conflicts as a warning', () => {
		const message = 'Resolve them before pushing:\n  <pii type="WORKSPACE FILE DETAILS" encoded="true">topics/Jane Doe.mcs.yml</pii>(3,1)';

		let reported = false;
		const { warnings } = captureLogs(() => { reported = logSyncConflicts(message); });

		assert.strictEqual(reported, true);
		assert.strictEqual(warnings.length, 1, `expected one warning log, got ${JSON.stringify(warnings)}`);
		assert.strictEqual(warnings[0], message);
	});

	test('does not warn when the pull reported no conflicts', () => {
		let reported = true;
		const emptyWarnings = captureLogs(() => { reported = logSyncConflicts(''); }).warnings;

		assert.strictEqual(reported, false);
		assert.strictEqual(emptyWarnings.length, 0);
		assert.strictEqual(logSyncConflicts(undefined), false);
	});

	test('keeps conflicted file names out of telemetry while showing them to the user', () => {
		const message = 'Resolve them before pushing:\n  <pii type="WORKSPACE FILE DETAILS" encoded="true">topics/Jane Doe.mcs.yml</pii>(3,1)';

		const prepared = prepareLogData(message, { sessionId: 'test-session' });

		assert.ok(prepared.displayMessage?.includes('topics/Jane Doe.mcs.yml'), prepared.displayMessage);
		assert.ok(!prepared.telemetryProperties.message.includes('Jane Doe'), prepared.telemetryProperties.message);
		assert.ok(prepared.telemetryProperties.message.includes('[REDACTED WORKSPACE FILE DETAILS]'), prepared.telemetryProperties.message);
	});
});

describe('workspaceSynchronizer: workspace binding', () => {
	const bindingUri = 'file:///c%3A/tmp/binding-agent';

	const workspaceWithAccount = (accountId: string): CopilotStudioWorkspace => ({
		...createMockWorkspace('Binding Agent'),
		workspaceUri: bindingUri,
		syncInfo: { accountInfo: { accountId, accountEmail: undefined, tenantId: '' } } as any,
	});

	const captureOverrideAccountInfo = async (
		accountOverride: Parameters<typeof sync>[9]
	): Promise<Record<string, unknown>> => {
		const persistedSyncInfo = {
			accountInfo: {
				accountId: 'persisted-account-id',
				accountEmail: 'persisted@example.com',
				tenantId: 'persisted-tenant-id',
				clusterCategory: 2,
			},
			agentManagementEndpoint: 'https://api.example.com',
			dataverseEndpoint: 'https://org.example.com',
			environmentId: 'environment-id',
		} as NonNullable<CopilotStudioWorkspace['syncInfo']>;
		const workspace = {
			...createMockWorkspace('Override Agent'),
			syncInfo: persistedSyncInfo,
		};
		let capturedAccountInfo: Record<string, unknown> | undefined;

		replace(require('../../sync/localWorkspaces'), 'repairAccountInfo', async () => 'already-bound');
		replace(require('../../sync/localWorkspaces'), 'readWorkspaceConnection', () => ({ syncInfo: persistedSyncInfo, contents: 'connection-snapshot' }));
		replace(require('../../services/lspClient'), 'buildLspRequestPayload', async (syncInfo: CopilotStudioWorkspace['syncInfo']) => {
			capturedAccountInfo = syncInfo?.accountInfo as unknown as Record<string, unknown>;
			throw new Error('captured override identity');
		});

		try {
			await assert.rejects(
				() => sync(workspace, 'Refresh', 'test/sync', true, false, false, false, false, true, accountOverride),
				/captured override identity/,
			);
			assert.ok(capturedAccountInfo);
			return capturedAccountInfo;
		} finally {
			restoreReplaced();
		}
	};

	test('does not retain a persisted account id or tenant for an email-only override', async () => {
		const accountInfo = await captureOverrideAccountInfo({
			accountEmail: 'selected@example.com',
		});

		assert.deepStrictEqual(accountInfo, {
			accountId: undefined,
			accountEmail: 'selected@example.com',
			tenantId: '',
			clusterCategory: 2,
		});
	});

	test('does not retain a persisted email or tenant for an id-only override', async () => {
		const accountInfo = await captureOverrideAccountInfo({
			accountId: 'selected-account-id',
		});

		assert.deepStrictEqual(accountInfo, {
			accountId: 'selected-account-id',
			accountEmail: undefined,
			tenantId: '',
			clusterCategory: 2,
		});
	});

	test('retains persisted identity for an override containing only account metadata', async () => {
		const accountInfo = await captureOverrideAccountInfo({
			clusterCategory: 3,
		});

		assert.deepStrictEqual(accountInfo, {
			accountId: 'persisted-account-id',
			accountEmail: 'persisted@example.com',
			tenantId: 'persisted-tenant-id',
			clusterCategory: 3,
		});
	});

	test('adopts the latest workspace object instead of keeping the one it was created with', () => {
		removeSynchronizer(bindingUri);
		const stale = workspaceWithAccount('');
		const created = getOrAddSynchronizer(stale);

		const repaired = workspaceWithAccount('chosen.tenant');
		const reused = getOrAddSynchronizer(repaired);

		assert.strictEqual(reused, created, 'the cached synchronizer instance must be reused');
		assert.strictEqual(reused.workspace, repaired);
		assert.strictEqual(reused.workspace.syncInfo?.accountInfo.accountId, 'chosen.tenant');
		removeSynchronizer(bindingUri);
	});

	test('retries account repair once when a concurrent startup repair changes the connection', async () => {
		const localWorkspaces = require('../../sync/localWorkspaces') as typeof import('../../sync/localWorkspaces');
		const originalRepairAccountInfo = localWorkspaces.repairAccountInfo;
		let repairCalls = 0;
		localWorkspaces.repairAccountInfo = async () => {
			repairCalls++;
			return repairCalls === 1 ? 'stale' : 'inaccessible';
		};

		try {
			await assert.rejects(
				() => sync(workspaceWithAccount(''), 'Preview', 'test/sync', true),
				/Select an account with access, or add it if it is not listed/,
			);
			assert.strictEqual(repairCalls, 2);
		} finally {
			localWorkspaces.repairAccountInfo = originalRepairAccountInfo;
		}
	});

	test('returns to Idle and tells its listeners when an operation fails', async () => {
		removeSynchronizer(bindingUri);
		const synchronizer = getOrAddSynchronizer(workspaceWithAccount(''));
		const observed: SyncState[] = [];
		synchronizer.subscribe(state => { observed.push(state); });

		await assert.rejects(() => synchronizer.fetch());

		assert.deepStrictEqual(observed, [SyncState.Fetching, SyncState.Idle]);
		assert.strictEqual(synchronizer.syncState, SyncState.Idle);
		removeSynchronizer(bindingUri);
	});
});

describe('workspaceSynchronizer: account or environment chosen for Refresh', () => {
	const organization = 'https://orgdd8356c3.crm.dynamics.com';
	const gateway = 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/';
	const untrusted = 'https://attacker.example/';
	const account = { accountId: 'oid.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'dev@contoso.com', tenantId: 'a30263b9-1caf-4db5-ab53-ed3850c0bd1f' };
	const environment: EnvironmentInfo = { environmentId: 'environment-id', displayName: 'Environment', dataverseUrl: organization, agentManagementUrl: gateway };
	const connection = {
		DataverseEndpoint: organization,
		EnvironmentId: environment.environmentId,
		AccountInfo: { AccountId: account.accountId, TenantId: account.tenantId, AccountEmail: account.accountEmail, clusterCategory: null },
		AgentId: '93b2ef34-5d52-4b2e-ad2e-214db365a58f',
		SolutionVersions: { SolutionVersions: { msdyn_RelevanceSearch: '1.0.3482.1' }, CopilotStudioSolutionVersion: '2026.8.2.21776719' },
		AgentManagementEndpoint: gateway,
	};
	const previousAccount = { AccountId: 'oid.5cae182f-63ff-49f9-9f35-3acc2724e738', TenantId: '5cae182f-63ff-49f9-9f35-3acc2724e738', AccountEmail: 'previous@fabrikam.com', clusterCategory: null };
	let folders: string[] = [];
	let payloadSyncInfos: AgentSyncInfo[] = [];
	let pullCount = 0;

	const connectionPath = (workspace: CopilotStudioWorkspace) => path.join(vscode.Uri.parse(workspace.workspaceUri).fsPath, '.mcs', 'conn.json');

	const readConnection = (workspace: CopilotStudioWorkspace) => JSON.parse(fs.readFileSync(connectionPath(workspace), 'utf-8'));

	const changeConnectionElsewhere = (workspace: CopilotStudioWorkspace) => {
		const changed = { ...readConnection(workspace), EnvironmentDisplayName: 'Changed elsewhere' };
		fs.writeFileSync(connectionPath(workspace), JSON.stringify(changed), 'utf-8');
		return changed;
	};

	const createAgent = (connectionOverrides: Record<string, unknown>): CopilotStudioWorkspace => {
		const folder = fs.mkdtempSync(path.join(os.tmpdir(), 'mcs-reattach-refresh-'));
		folders.push(folder);
		fs.mkdirSync(path.join(folder, '.mcs'));
		fs.writeFileSync(path.join(folder, '.mcs', 'conn.json'), JSON.stringify({ ...connection, ...connectionOverrides }), 'utf-8');
		return { ...createMockWorkspace('Reattached Agent'), workspaceUri: vscode.Uri.file(folder).toString(), syncInfo: { accountInfo: account } as AgentSyncInfo };
	};

	const arrange = (pull: () => Promise<unknown> = async () => ({ localChanges: [] })) => {
		payloadSyncInfos = [];
		pullCount = 0;
		replace(require('../../services/lspClient'), 'buildLspRequestPayload', async (syncInfo: AgentSyncInfo) => {
			payloadSyncInfos.push(syncInfo);
			return { accountInfo: syncInfo.accountInfo };
		});
		replace(require('../../services/lspClient'), 'lspClient', {
			sendRequest: async () => {
				pullCount++;
				return await pull();
			},
		});
		replace(logger as any, 'logInfo', () => undefined);
		replace(logger as any, 'logError', () => undefined);
	};

	const refreshFrom = (workspace: CopilotStudioWorkspace, chosenEnvironment: EnvironmentInfo = environment) => sync(workspace, 'Refresh', LspMethods.SYNC_PULL, true, true, true, false, false, true, account, false, { environment: chosenEnvironment });

	const refreshAs = (workspace: CopilotStudioWorkspace) => sync(workspace, 'Refresh', LspMethods.SYNC_PULL, true, true, true, false, false, true, account);

	afterEach(() => {
		restoreReplaced();
		folders.forEach(folder => fs.rmSync(folder, { recursive: true, force: true }));
		folders = [];
	});

	for (const [endpointName, untrustedConnection] of [['Dataverse', { DataverseEndpoint: untrusted }], ['agent management', { AgentManagementEndpoint: untrusted }]] as const) {
		test(`replaces an untrusted ${endpointName} endpoint with the chosen environment's once the pull succeeds`, async () => {
			arrange();
			const workspace = createAgent(untrustedConnection);

			await refreshFrom(workspace);

			assert.deepStrictEqual([payloadSyncInfos[0].dataverseEndpoint, payloadSyncInfos[0].agentManagementEndpoint], [organization, gateway]);
			const persisted = readConnection(workspace);
			assert.deepStrictEqual([persisted.DataverseEndpoint, persisted.AgentManagementEndpoint], [organization, gateway]);
			assert.deepStrictEqual([workspace.syncInfo?.dataverseEndpoint, workspace.syncInfo?.agentManagementEndpoint], [organization, gateway]);
		});
	}

	test('keeps the connection unchanged when the pull fails', async () => {
		arrange(async () => { throw new Error('pull failed'); });
		const workspace = createAgent({ DataverseEndpoint: untrusted });

		await assert.rejects(() => refreshFrom(workspace), /pull failed/);

		assert.strictEqual(readConnection(workspace).DataverseEndpoint, untrusted);
	});

	test('refuses an environment other than the one the connection names before sending anything', async () => {
		arrange();
		const workspace = createAgent({ DataverseEndpoint: untrusted });

		await assert.rejects(() => refreshFrom(workspace, { ...environment, environmentId: 'other-environment' }), /Refresh failed because the connection changed/);

		assert.strictEqual(payloadSyncInfos.length, 0);
		assert.strictEqual(pullCount, 0);
		assert.strictEqual(readConnection(workspace).DataverseEndpoint, untrusted);
	});

	test('saves an account chosen without an environment once the pull succeeds', async () => {
		arrange();
		const workspace = createAgent({ AccountInfo: previousAccount });

		await refreshAs(workspace);

		const persisted = readConnection(workspace);
		assert.deepStrictEqual([persisted.AccountInfo.AccountId, persisted.AccountInfo.AccountEmail, persisted.DataverseEndpoint, persisted.AgentManagementEndpoint], [account.accountId, account.accountEmail, organization, gateway]);
		assert.strictEqual(workspace.syncInfo?.accountInfo.accountId, account.accountId);
	});

	test('resolves a missing gateway for an account chosen without an environment and saves both in one write', async () => {
		arrange();
		replace(require('../../sync/localWorkspaces'), 'resolveAgentManagementEndpoint', async () => gateway);
		const workspace = createAgent({ AccountInfo: previousAccount, AgentManagementEndpoint: null });

		await refreshAs(workspace);

		assert.strictEqual(payloadSyncInfos[0].agentManagementEndpoint, gateway);
		const persisted = readConnection(workspace);
		assert.deepStrictEqual([persisted.AccountInfo.AccountId, persisted.AgentManagementEndpoint], [account.accountId, gateway]);
	});

	for (const [chosen, connectionOverrides, refresh] of [
		['environment', { DataverseEndpoint: untrusted }, refreshFrom],
		['account', { AccountInfo: previousAccount }, refreshAs],
	] as const) {
		test(`does not overwrite a connection changed while the pull for a chosen ${chosen} was running`, async () => {
			const workspace = createAgent(connectionOverrides);
			let changed: unknown;
			arrange(async () => {
				changed = changeConnectionElsewhere(workspace);
				return { localChanges: [] };
			});

			await assert.rejects(() => refresh(workspace), /changed during Refresh/);

			assert.deepStrictEqual(readConnection(workspace), changed);
		});

		test(`does not retry a chosen ${chosen} against a connection changed while the user resolved a conflict`, async () => {
			const workspace = createAgent(connectionOverrides);
			let changed: unknown;
			arrange(async () => { throw new LspRequestError(LSP_UNPUSHED_LOCAL_CHANGES, 'The workspace holds unpushed local changes.'); });
			replace(vscode.window as any, 'showWarningMessage', async () => {
				changed = changeConnectionElsewhere(workspace);
				return 'Replace local changes';
			});

			await assert.rejects(() => refresh(workspace), /Refresh failed because the connection changed/);

			assert.strictEqual(pullCount, 1);
			assert.deepStrictEqual(readConnection(workspace), changed);
		});

		test(`does not retry a chosen ${chosen} against a connection changed while the user signed in again`, async () => {
			const workspace = createAgent(connectionOverrides);
			let changed: unknown;
			arrange(async () => { throw new Error('UserNotMemberOfOrg'); });
			replace(require('../../clients/account'), 'resetAccount', () => { changed = changeConnectionElsewhere(workspace); });

			await assert.rejects(() => refresh(workspace), /Refresh failed because the connection changed/);

			assert.strictEqual(pullCount, 1);
			assert.deepStrictEqual(readConnection(workspace), changed);
		});
	}

	for (const [description, connectionOverrides, message] of [
		['the untrusted endpoint', { DataverseEndpoint: untrusted }, UNTRUSTED_ENDPOINT_MESSAGE],
		['the missing Dataverse endpoint', { DataverseEndpoint: null }, MISSING_DATAVERSE_ENDPOINT_MESSAGE],
	] as const) {
		test(`without a chosen environment, reports ${description} instead of a generic connection error`, async () => {
			arrange();
			const workspace = createAgent(connectionOverrides);

			await assert.rejects(() => sync(workspace, 'Refresh', LspMethods.SYNC_PULL, true), { message: `Refresh failed. ${message}` });

			assert.strictEqual(payloadSyncInfos.length, 0);
			assert.strictEqual(pullCount, 0);
		});
	}
});

describe('workspaceSynchronizer: remote change conflicts', () => {
	const workflowWorkspace = createWorkflowWorkspace('conflict-flow');
	const agentWorkspace = { ...workflowWorkspace, type: WorkspaceType.Agent };
	const refusal = `'${formatPii('MyFlow-1', PiiRedactionType.WorkflowNames)}' has conflict local changes, and a pull would replace them.`;
	const workflowChange = { schemaName: 'Mcs.Workflow.4f1d7c2e-8b3a-4c5d-9e6f-0a1b2c3d4e5f' };
	const topicChange = { schemaName: 'cre98_agent.topic.Greeting' };
	const connectorChange = { schemaName: `${CustomConnectorSchemaNamePrefix}6f1c2b3a-4d5e-4f60-8a9b-0c1d2e3f4a5b` };
	const promptChange = { schemaName: `${AIPromptSchemaNamePrefix}0b6e1f7c-2a3d-4e5f-9a8b-7c6d5e4f3a2b` };
	const cloudOnlyPromptChange = { schemaName: `${AIPromptSchemaNamePrefix}3b5436b4-d7b4-4c1e-9a2f-5e6d7c8b9a0f` };

	let prompts: { message: string; options: vscode.MessageOptions; items: string[] }[];
	let requests: { method: string; request: SyncRequest }[];

	const arrange = (answer?: string) => {
		prompts = [];
		requests = [];
		replaceLanguageServer(async (method: string, request: SyncRequest) => {
			requests.push({ method, request });
			if (method === LspMethods.SYNC_PULL && !request.overwriteLocalChanges) {
				throw new LspRequestError(LSP_UNPUSHED_LOCAL_CHANGES, refusal);
			}
			return { localChanges: [] };
		});
		runProgressInline();
		replace(vscode.window as any, 'showWarningMessage', async (message: string, options: vscode.MessageOptions, ...items: string[]) => {
			prompts.push({ message, options, items });
			return answer;
		});
		replace(logger as any, 'logInfo', () => undefined);
		replace(logger as any, 'logWarning', () => undefined);
		replace(logger as any, 'logError', () => undefined);
		removeSynchronizer(workflowWorkspace.workspaceUri);
	};

	const pull = (offerRemoteOverwrite?: boolean) => getOrAddSynchronizer(workflowWorkspace).pull(undefined as any, { offerRemoteOverwrite });

	afterEach(() => {
		restoreReplaced();
		removeSynchronizer(workflowWorkspace.workspaceUri);
	});

	test('a push requires that nothing is left to pull only when asked', async () => {
		arrange();
		const synchronizer = getOrAddSynchronizer(workflowWorkspace);

		await synchronizer.push({ requireNoUnpulledChanges: true });
		await synchronizer.push();

		assert.deepStrictEqual(requests.map(({ method, request }) => [method, request.requireNoUnpulledChanges]), [
			[LspMethods.SYNC_PUSH, true],
			[LspMethods.SYNC_PUSH, false],
		]);
	});

	test('a push sends the environment variable overwrites it was given, including none, and omits them otherwise', async () => {
		arrange();
		const synchronizer = getOrAddSynchronizer(workflowWorkspace);

		await synchronizer.push({ approvedEnvironmentVariableOverwrites: ['cr9f2_shared'] });
		await synchronizer.push({ approvedEnvironmentVariableOverwrites: [] });
		await synchronizer.push();

		assert.deepStrictEqual(requests.map(({ method, request }) => [method, request.approvedEnvironmentVariableOverwrites]), [
			[LspMethods.SYNC_PUSH, ['cr9f2_shared']],
			[LspMethods.SYNC_PUSH, []],
			[LspMethods.SYNC_PUSH, undefined],
		]);
	});

	test('a refused Get that may overwrite the cloud offers it and hands the overwrite to the caller', async () => {
		arrange('Overwrite cloud changes');

		await assert.rejects(() => pull(true), RemoteOverwriteRequestedError);

		assert.strictEqual(requests.length, 1);
		assert.deepStrictEqual(prompts, [{
			message: "'MyFlow-1' has conflict local changes, and a pull would replace them.",
			options: {
				modal: true,
				detail: "Replace local changes discards your edits and gets the cloud copy. Overwrite cloud changes applies your edits and discards the cloud's.",
			},
			items: ['Replace local changes', 'Overwrite cloud changes'],
		}]);
	});

	test('a refused Get that may overwrite the cloud still replaces the local changes when the user picks that', async () => {
		arrange('Replace local changes');

		await pull(true);

		assert.deepStrictEqual(requests.map(({ method, request }) => [method, request.overwriteLocalChanges, request.requireNoUnpulledChanges]), [
			[LspMethods.SYNC_PULL, false, false],
			[LspMethods.SYNC_PULL, true, false],
		]);
		assert.strictEqual(prompts.length, 1);
	});

	test('a refused Get that may overwrite the cloud keeps the local changes when the dialog is dismissed', async () => {
		arrange();

		await assert.rejects(() => pull(true), (error: unknown) => holdsUnpushedLocalChanges(error));

		assert.strictEqual(requests.length, 1);
	});

	test('a refused Get that may not overwrite the cloud offers only replacing the local changes', async () => {
		arrange();

		await assert.rejects(() => pull(), (error: unknown) => holdsUnpushedLocalChanges(error));

		assert.deepStrictEqual(prompts.map(({ options, items }) => [options.detail, items]), [
			['Getting the cloud copy discards these local changes. Apply them first to keep them.', ['Replace local changes']],
		]);
	});

	const getOrOverwriteDetail = 'Get Remote Changes replaces your local copies with the cloud copies. Overwrite remote changes replaces the cloud copies of what you changed with your local copies.';

	test('remote changes to a workflow can be got or overwritten and the dialog explains both', async () => {
		arrange('Overwrite remote changes');

		const resolution = await askRemoteChangeResolution(workflowWorkspace, [workflowChange], []);

		assert.strictEqual(resolution, 'overwriteRemoteChanges');
		assert.deepStrictEqual(prompts, [{
			message: 'The agent has 1 remote change that must be retrieved or overwritten before your local changes can be applied.',
			options: { modal: true, detail: getOrOverwriteDetail },
			items: ['Get Remote Changes', 'Overwrite remote changes'],
		}]);
	});

	test('remote changes to an agent that are all connectors or prompts the workspace also changed can be got or overwritten and the dialog explains both', async () => {
		arrange('Overwrite remote changes');

		const resolution = await askRemoteChangeResolution(agentWorkspace, [connectorChange, promptChange], [{ schemaName: `${connectorChange.schemaName}.openapidefinition` }, promptChange]);

		assert.strictEqual(resolution, 'overwriteRemoteChanges');
		assert.deepStrictEqual(prompts, [{
			message: 'The agent has 2 remote changes that must be retrieved or overwritten before your local changes can be applied.',
			options: { modal: true, detail: getOrOverwriteDetail },
			items: ['Get Remote Changes', 'Overwrite remote changes'],
		}]);
	});

	test('remote changes to an agent that are prompts, one of them changed only in the cloud, can be overwritten when the workspace also changed another', async () => {
		arrange('Overwrite remote changes');

		const resolution = await askRemoteChangeResolution(agentWorkspace, [promptChange, cloudOnlyPromptChange], [promptChange]);

		assert.strictEqual(resolution, 'overwriteRemoteChanges');
		assert.deepStrictEqual(prompts, [{
			message: 'The agent has 2 remote changes that must be retrieved or overwritten before your local changes can be applied.',
			options: { modal: true, detail: getOrOverwriteDetail },
			items: ['Get Remote Changes', 'Overwrite remote changes'],
		}]);
	});

	test('remote changes to an agent that are only to connectors or prompts the workspace did not change can only be got', async () => {
		arrange('Get Remote Changes');

		const resolution = await askRemoteChangeResolution(agentWorkspace, [connectorChange, cloudOnlyPromptChange], [topicChange, promptChange]);

		assert.strictEqual(resolution, 'getRemoteChanges');
		assert.deepStrictEqual(prompts, [{
			message: 'The agent has 2 remote changes that must be retrieved before your local changes can be applied.',
			options: { modal: true },
			items: ['Get Remote Changes'],
		}]);
	});

	test('remote changes to an agent that include a component can only be got', async () => {
		arrange('Get Remote Changes');

		const resolution = await askRemoteChangeResolution(agentWorkspace, [topicChange, connectorChange], [topicChange, connectorChange]);

		assert.strictEqual(resolution, 'getRemoteChanges');
		assert.deepStrictEqual(prompts, [{
			message: 'The agent has 2 remote changes that must be retrieved before your local changes can be applied.',
			options: { modal: true },
			items: ['Get Remote Changes'],
		}]);
	});

	test('a dismissed remote change dialog resolves nothing', async () => {
		arrange();

		assert.strictEqual(await askRemoteChangeResolution(workflowWorkspace, [workflowChange], []), undefined);
	});
});

describe('workspaceSynchronizer: local changes the environment deleted', () => {
	const agentWorkspace = { ...createWorkflowWorkspace('deleted-knowledge'), type: WorkspaceType.Agent };
	const refusedFile = 'knowledge/files/Jane Doe rules.txt';
	const otherRefusedFile = 'knowledge/files/Jane Doe parking.txt';
	const refusal = `A knowledge file you changed locally was deleted in the environment: ${formatPii(refusedFile, 'WORKSPACE FILE DETAILS')}`;

	let prompts: { message: string; options: vscode.MessageOptions; items: string[] }[];
	let requests: SyncRequest[];
	let warnings: string[];

	const arrange = (answers: string[] = [], { refuseEveryPull = false, refusalCode = LSP_LOCAL_CHANGES_DELETED_REMOTELY, refusedFiles = [[refusedFile]] }: { refuseEveryPull?: boolean; refusalCode?: number; refusedFiles?: string[][] } = {}) => {
		prompts = [];
		requests = [];
		warnings = [];
		replaceLanguageServer(async (_method: string, request: SyncRequest) => {
			requests.push(request);
			const knowledgeFileDeletions = refusedFiles[Math.min(requests.length, refusedFiles.length) - 1];
			if (refuseEveryPull || (!request.keepLocalChanges && !knowledgeFileDeletions.every(file => request.approvedKnowledgeFileDeletions?.includes(file)))) {
				const response: SyncResponse = { code: refusalCode, message: refusal, localChanges: [], workflowResponse: [], knowledgeFileDeletions };
				throw LspRequestError.fromResponse(response);
			}
			return { localChanges: [] };
		});
		runProgressInline();
		replace(vscode.window as any, 'showWarningMessage', async (message: string, options: vscode.MessageOptions, ...items: string[]) => {
			prompts.push({ message, options, items });
			return answers[prompts.length - 1];
		});
		replace(logger as any, 'logInfo', () => undefined);
		replace(logger as any, 'logWarning', (_key: string, message: string) => { warnings.push(message); });
		replace(logger as any, 'logError', () => undefined);
		removeSynchronizer(agentWorkspace.workspaceUri);
	};

	const pull = () => getOrAddSynchronizer(agentWorkspace).pull(undefined as any);
	const isRefusal = (error: unknown) => error instanceof LspRequestError && error.code === LSP_LOCAL_CHANGES_DELETED_REMOTELY;
	const describeRequests = () => requests.map(request => [request.overwriteLocalChanges, request.keepLocalChanges, request.approvedKnowledgeFileDeletions]);

	afterEach(() => {
		restoreReplaced();
		removeSynchronizer(agentWorkspace.workspaceUri);
	});

	test('a refusal keeps the response the server sent with it', () => {
		const response: SyncResponse = { code: LSP_LOCAL_CHANGES_DELETED_REMOTELY, message: refusal, localChanges: [], workflowResponse: [], knowledgeFileDeletions: [refusedFile] };

		const error = LspRequestError.fromResponse(response);

		assert.deepStrictEqual([error.code, error.message, error.response], [LSP_LOCAL_CHANGES_DELETED_REMOTELY, refusal, response]);
	});

	test('a refusal without a message names its status code', () => {
		assert.strictEqual(LspRequestError.fromResponse({ code: 500 }).message, 'Request failed with code 500');
	});

	test('a refused Get asks whether to keep the local change or delete the local file', async () => {
		arrange(['Keep local change']);

		await pull();

		assert.deepStrictEqual(prompts, [{
			message: 'A knowledge file you changed locally was deleted in the environment: knowledge/files/Jane Doe rules.txt',
			options: { modal: true, detail: 'Keep local change keeps your copy as a new local file that applying your changes adds back. Delete local file removes your copy.' },
			items: ['Keep local change', 'Delete local file'],
		}]);
	});

	test('keeping the local change gets the remote changes again while keeping it', async () => {
		arrange(['Keep local change']);

		await pull();

		assert.deepStrictEqual(describeRequests(), [[false, false, undefined], [false, true, undefined]]);
	});

	test('deleting the local file gets the remote changes again approving the deletion of only the files the refusal named', async () => {
		arrange(['Delete local file']);

		await pull();

		assert.deepStrictEqual(describeRequests(), [[false, false, undefined], [false, false, [refusedFile]]]);
	});

	test('a Get refused because the local change cannot be kept only offers to delete the local file', async () => {
		arrange(['Delete local file'], { refusalCode: LSP_UNKEEPABLE_LOCAL_CHANGES_DELETED_REMOTELY });

		await pull();

		assert.deepStrictEqual(prompts, [{
			message: 'A knowledge file you changed locally was deleted in the environment: knowledge/files/Jane Doe rules.txt',
			options: { modal: true, detail: "Your copy can't be kept: its content was never downloaded, the agent or skill it belongs to was deleted, or a file with the same name replaced it. Delete local file removes your copy." },
			items: ['Delete local file'],
		}]);
		assert.deepStrictEqual(describeRequests(), [[false, false, undefined], [false, false, [refusedFile]]]);
	});

	test('a Get refused again after deleting the local file asks again before deleting what else the environment changed', async () => {
		arrange(['Delete local file', 'Delete local file'], { refusedFiles: [[refusedFile], [refusedFile, otherRefusedFile]] });

		await pull();

		assert.strictEqual(prompts.length, 2);
		assert.deepStrictEqual(requests.map(request => request.approvedKnowledgeFileDeletions), [undefined, [refusedFile], [refusedFile, otherRefusedFile]]);
	});

	test('a Get refused again after deleting the local file deletes nothing more when the second dialog is dismissed', async () => {
		arrange(['Delete local file'], { refusedFiles: [[refusedFile], [refusedFile, otherRefusedFile]] });

		await assert.rejects(() => pull(), isRefusal);

		assert.strictEqual(prompts.length, 2);
		assert.strictEqual(requests.length, 2);
	});

	test('a dismissed dialog cancels the Get and changes nothing', async () => {
		arrange();

		await assert.rejects(() => pull(), isRefusal);

		assert.strictEqual(requests.length, 1);
		assert.deepStrictEqual(warnings, ['getting changes was cancelled to keep local changes.']);
	});

	test('a Get refused again after keeping the local change fails without asking twice', async () => {
		arrange(['Keep local change'], { refuseEveryPull: true });

		await assert.rejects(() => pull(), isRefusal);

		assert.strictEqual(prompts.length, 1);
		assert.strictEqual(requests.length, 2);
	});
});

describe('syncWorkspace: command argument resolution', () => {
	const workspace = createMockWorkspace('Arg Agent');

	test('resolves the workspace supplied by an explicit row command', () => {
		assert.strictEqual(resolveWorkspaceArg({ ws: workspace }), workspace);
	});

	test('resolves the tree element supplied by an inline or context menu', () => {
		assert.strictEqual(resolveWorkspaceArg({ kind: 1, workspace } as any), workspace);
	});

	test('resolves a bare workspace object', () => {
		assert.strictEqual(resolveWorkspaceArg(workspace), workspace);
	});

	test('returns undefined for palette invocation so the caller falls back to the picker', () => {
		assert.strictEqual(resolveWorkspaceArg(undefined), undefined);
		assert.strictEqual(resolveWorkspaceArg(null), undefined);
		assert.strictEqual(resolveWorkspaceArg({} as any), undefined);
	});

	test('reads a request to overwrite remote changes only from an explicit true flag', () => {
		assert.strictEqual(requestsRemoteOverwrite({ ws: workspace, overwriteRemoteChanges: true }), true);
		assert.strictEqual(requestsRemoteOverwrite({ ws: workspace }), false);
		assert.strictEqual(requestsRemoteOverwrite({ ws: workspace, overwriteRemoteChanges: 'true' }), false);
		assert.strictEqual(requestsRemoteOverwrite(workspace), false);
		assert.strictEqual(requestsRemoteOverwrite(undefined), false);
		assert.strictEqual(requestsRemoteOverwrite(null), false);
	});
});

describe('syncWorkspace: overwriting remote workflow changes', () => {
	const workflowWorkspace = createWorkflowWorkspace('command-flow');
	const overwritingApply = ['microsoft-copilot-studio.applyChanges', { ws: workflowWorkspace, overwriteRemoteChanges: true }];
	const checkedPush = ['push', { suppressDisabledWorkflowWarnings: true, requireNoUnpulledChanges: true }];
	const overwritingPush = ['push', { suppressDisabledWorkflowWarnings: true, requireNoUnpulledChanges: false }];
	const offeringPull = ['pull', { offerRemoteOverwrite: true }];

	let run: (command: string, arg: unknown) => Promise<void>;
	let calls: unknown[][];
	let executed: unknown[][];
	let prompts: string[][];
	let errors: (string | undefined)[];

	const arrange = ({ remoteChanges = 0, answer, pullFailure }: { remoteChanges?: number; answer?: string; pullFailure?: Error } = {}) => {
		calls = [];
		executed = [];
		prompts = [];
		errors = [];
		replace(vscode.commands as any, 'executeCommand', async (...args: unknown[]) => { executed.push(args); });
		replace(vscode.window as any, 'showWarningMessage', async (_message: string, _options: vscode.MessageOptions, ...items: string[]) => {
			prompts.push(items);
			return answer;
		});
		replace(require('../../sync/workspaceScm'), 'getWorkspaceChanges', () => ({
			localChanges: [],
			remoteChanges: Array.from({ length: remoteChanges }, () => ({ changeKind: 'Workflow' })),
		}));
		replace(require('../../sync/workspaceSynchronizer'), 'getOrAddSynchronizer', () => ({
			workspace: workflowWorkspace,
			fetch: async () => { calls.push(['fetch']); },
			pull: async (_provider: unknown, options: unknown) => {
				calls.push(['pull', options]);
				if (pullFailure) {
					throw pullFailure;
				}
			},
			push: async (options: unknown) => { calls.push(['push', options]); },
		}));
		replace(logger as any, 'logInfo', () => undefined);
		replace(logger as any, 'logWarning', () => undefined);
		replace(logger as any, 'logError', (_event: string, message?: string) => { errors.push(message); });
		run = arrangeSyncCommands();
	};

	afterEach(restoreReplaced);

	test('an Apply asked to overwrite remote changes pushes without checking for them first', async () => {
		arrange({ remoteChanges: 1 });

		await run('microsoft-copilot-studio.applyChanges', { ws: workflowWorkspace, overwriteRemoteChanges: true });

		assert.deepStrictEqual(calls, [overwritingPush]);
		assert.deepStrictEqual(prompts, []);
	});

	test('an Apply with nothing to get pushes while requiring that nothing is left to pull', async () => {
		arrange();

		await run('microsoft-copilot-studio.applyChanges', { ws: workflowWorkspace });

		assert.deepStrictEqual(calls, [['fetch'], checkedPush]);
	});

	test('an Apply over remote workflow changes overwrites them when the user picks that', async () => {
		arrange({ remoteChanges: 1, answer: 'Overwrite remote changes' });

		await run('microsoft-copilot-studio.applyChanges', { ws: workflowWorkspace });

		assert.deepStrictEqual(prompts, [['Get Remote Changes', 'Overwrite remote changes']]);
		assert.deepStrictEqual(calls, [['fetch'], overwritingPush]);
	});

	test('an Apply over remote workflow changes gets them instead of pushing when the user picks that', async () => {
		arrange({ remoteChanges: 1, answer: 'Get Remote Changes' });

		await run('microsoft-copilot-studio.applyChanges', { ws: workflowWorkspace });

		assert.deepStrictEqual(calls, [['fetch'], offeringPull]);
	});

	test('an Apply over remote workflow changes does nothing when the dialog is dismissed', async () => {
		arrange({ remoteChanges: 1 });

		await run('microsoft-copilot-studio.applyChanges', { ws: workflowWorkspace });

		assert.deepStrictEqual(calls, [['fetch']]);
		assert.deepStrictEqual(executed, []);
	});

	test('a Get the user turns into a cloud overwrite reruns Apply as an overwrite', async () => {
		arrange({ pullFailure: new RemoteOverwriteRequestedError() });

		await run('microsoft-copilot-studio.getChanges', { ws: workflowWorkspace });

		assert.deepStrictEqual(calls, [offeringPull]);
		assert.deepStrictEqual(executed, [overwritingApply]);
		assert.deepStrictEqual(errors, []);
	});

	test('a Get from the Apply check that the user turns into a cloud overwrite reruns Apply as an overwrite', async () => {
		arrange({ remoteChanges: 1, answer: 'Get Remote Changes', pullFailure: new RemoteOverwriteRequestedError() });

		await run('microsoft-copilot-studio.applyChanges', { ws: workflowWorkspace });

		assert.deepStrictEqual(calls, [['fetch'], offeringPull]);
		assert.deepStrictEqual(executed, [overwritingApply]);
		assert.deepStrictEqual(errors, []);
	});

	test('a failed Get is reported rather than turned into an overwrite', async () => {
		arrange({ pullFailure: new Error('Getting changes failed.') });

		await run('microsoft-copilot-studio.getChanges', { ws: workflowWorkspace });

		assert.deepStrictEqual(executed, []);
		assert.deepStrictEqual(errors, ['Failed to execute Get operation']);
	});
});

describe('sync commands: showing a failure once', () => {
	const workflowWorkspace = createWorkflowWorkspace('once-flow');
	const draftRefusal = "'S5D1 WF 1' has a draft version that was saved in Copilot Studio but not published, and the environment refuses to apply changes while it exists. Publish the draft in Copilot Studio, then use Get changes to get it, or Apply changes again and choose Overwrite remote changes to replace it.";

	let run: (command: string, arg: unknown) => Promise<void>;
	let errors: (string | undefined)[][];
	let warnings: (string | undefined)[];

	const arrange = (failures: Record<string, Error[]>) => {
		errors = [];
		warnings = [];
		replaceLanguageServer(async (method: string) => {
			const failure = failures[method]?.shift();
			if (failure) {
				throw failure;
			}
			return { localChanges: [] };
		});
		replace(vscode.window as any, 'showWarningMessage', async () => undefined);
		replace(require('../../clients/account'), 'resetAccount', () => undefined);
		replace(logger as any, 'logInfo', () => undefined);
		replace(logger as any, 'logWarning', (_event: string, message?: string) => { warnings.push(message); });
		replace(logger as any, 'logError', (_event: string, message?: string, data?: { message?: string }) => { errors.push([message, data?.message]); });
		removeSynchronizer(workflowWorkspace.workspaceUri);
		run = arrangeSyncCommands();
	};

	afterEach(() => {
		restoreReplaced();
		removeSynchronizer(workflowWorkspace.workspaceUri);
	});

	test('a refused Apply shows the refusal once and still records the failed command', async () => {
		arrange({ [LspMethods.SYNC_PUSH]: [new LspRequestError(400, draftRefusal)] });

		await run('microsoft-copilot-studio.applyChanges', { ws: workflowWorkspace });

		assert.deepStrictEqual(errors, [
			['Error applying changes', 'Error applying changes'],
			[undefined, 'Failed to execute Apply operation'],
		]);
	});

	test('a Get the user cancels to keep local changes is not reported again as an error', async () => {
		arrange({ [LspMethods.SYNC_PULL]: [new LspRequestError(LSP_UNPUSHED_LOCAL_CHANGES, "'MyFlow-1' has conflict local changes, and a pull would replace them.")] });

		await run('microsoft-copilot-studio.getChanges', { ws: workflowWorkspace });

		assert.deepStrictEqual(warnings, ['getting changes was cancelled to keep local changes.']);
		assert.deepStrictEqual(errors, [[undefined, 'Failed to execute Get operation']]);
	});

	test('an Apply that fails again after signing in shows that failure once', async () => {
		arrange({ [LspMethods.SYNC_PUSH]: [new Error('UserNotMemberOfOrg'), new LspRequestError(400, draftRefusal)] });

		await run('microsoft-copilot-studio.applyChanges', { ws: workflowWorkspace });

		assert.deepStrictEqual(errors, [
			[`Your current account does not have permission. Please sign in with the account ${formatPii('(user@example.com)', PiiRedactionType.AccountIdentifier)} to perform this operation.`, undefined],
			['Error applying changes', 'Error applying changes'],
			[undefined, 'Re-authentication failed'],
			[undefined, 'Failed to execute Apply operation'],
		]);
	});

	test('a failure the sync code kept quiet is still shown by the caller that reports it', async () => {
		arrange({ [LspMethods.SYNC_PUSH]: [new LspRequestError(400, draftRefusal)] });
		const failure = await getOrAddSynchronizer(workflowWorkspace).push({ suppressErrorNotification: true }).catch((error: unknown) => error);

		reportSyncError('Failed to execute Apply operation', failure);

		assert.deepStrictEqual(errors, [
			[undefined, 'Error applying changes'],
			['Failed to execute Apply operation', 'Failed to execute Apply operation'],
		]);
	});

	test('a failure that is not an error object is shown every time it is reported', () => {
		arrange({});

		reportSyncError('Error applying changes', 'refused');
		reportSyncError('Failed to execute Apply operation', 'refused');

		assert.deepStrictEqual(errors.map(([message]) => message), ['Error applying changes', 'Failed to execute Apply operation']);
	});
});
