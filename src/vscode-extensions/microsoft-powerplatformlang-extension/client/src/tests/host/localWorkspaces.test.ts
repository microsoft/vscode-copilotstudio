import * as assert from 'node:assert';
import { describe, test } from 'node:test';
import * as fs from 'node:fs';
import * as os from 'node:os';
import * as path from 'node:path';
import { ThemeIcon, Uri } from 'vscode';
import { getDuplicateDisplayNames, buildAgentIdentityTooltip, isAccountBound, persistWorkspaceConnection, readWorkspaceConnection, repairAccountInfo, resolveAgentManagementEndpoint, tryRepairAgentManagementEndpoint, chooseAccountForWorkspace, getWorkspaceKindLabel, getWorkspaceKindTitle, CopilotStudioWorkspace, WorkspaceType } from '../../sync/localWorkspaces';
import { AgentSyncInfo } from '../../types';
import { StoredAccountSummary } from '../../clients/account';
import logger from '../../services/logger';
import { MISSING_DATAVERSE_ENDPOINT_MESSAGE, UNTRUSTED_ENDPOINT_MESSAGE } from '../../utils/endpointTrust';

const PAC_CONNECTION_FILE = {
	DataverseEndpoint: 'https://orgdd8356c3.crm.dynamics.com',
	EnvironmentId: 'a7975ddd-87fe-e986-9280-bfe47a2e7b10',
	AccountInfo: {
		AccountId: '',
		TenantId: 'a30263b9-1caf-4db5-ab53-ed3850c0bd1f',
		AccountEmail: null,
		clusterCategory: null,
	},
	AgentId: '93b2ef34-5d52-4b2e-ad2e-214db365a58f',
	ComponentCollectionId: null,
	SolutionVersions: {
		SolutionVersions: { msdyn_RelevanceSearch: '1.0.3482.1' },
		CopilotStudioSolutionVersion: '2026.8.2.21776719',
	},
	AgentManagementEndpoint: 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/',
	UnknownFutureKey: { nested: true },
};

const CLOUD_CACHE_FILES = ['botdefinition.json', 'changetoken.txt'];

let workspaceCounter = 0;

const createWorkspaceFolder = (connectionFile: unknown = PAC_CONNECTION_FILE): string => {
	const root = fs.mkdtempSync(path.join(os.tmpdir(), 'mcs-repair-'));
	const agentFolder = path.join(root, `agent-${workspaceCounter++}`);
	fs.mkdirSync(path.join(agentFolder, '.mcs'), { recursive: true });
	fs.writeFileSync(path.join(agentFolder, '.mcs', 'conn.json'), typeof connectionFile === 'string' ? connectionFile : JSON.stringify(connectionFile, null, 4), 'utf-8');
	fs.writeFileSync(path.join(agentFolder, '.mcs', 'botdefinition.json'), '{"$kind":"BotDefinition","entity":{"version":3635324}}', 'utf-8');
	fs.writeFileSync(path.join(agentFolder, '.mcs', 'changetoken.txt'), 'remote-change-token-value', 'utf-8');
	return agentFolder;
};

const readConnectionFile = (agentFolder: string): any => JSON.parse(fs.readFileSync(path.join(agentFolder, '.mcs', 'conn.json'), 'utf-8'));

const connectionWithAccount = (
	accountOverrides: Record<string, unknown>,
	connectionOverrides: Record<string, unknown> = {}
) => ({
	...PAC_CONNECTION_FILE,
	...connectionOverrides,
	AccountInfo: {
		...PAC_CONNECTION_FILE.AccountInfo,
		...accountOverrides,
	},
});

const snapshotCloudCache = (agentFolder: string): Record<string, Buffer> => Object.fromEntries(
	CLOUD_CACHE_FILES.map(name => [name, fs.readFileSync(path.join(agentFolder, '.mcs', name))]));

const assertCloudCacheUntouched = (agentFolder: string, before: Record<string, Buffer>): void => {
	for (const name of CLOUD_CACHE_FILES) {
		assert.ok(before[name].equals(fs.readFileSync(path.join(agentFolder, '.mcs', name))), `${name} must not be rewritten`);
	}
};

const makeSyncInfo = (overrides: Partial<AgentSyncInfo['accountInfo']> = {}): AgentSyncInfo => ({
	accountInfo: {
		accountId: '',
		accountEmail: undefined,
		tenantId: 'a30263b9-1caf-4db5-ab53-ed3850c0bd1f',
		...overrides,
	},
} as AgentSyncInfo);

const makeWorkspace = (overrides: Partial<CopilotStudioWorkspace>): CopilotStudioWorkspace => ({
	workspaceUri: 'file:///agents/test/',
	displayName: 'Test Agent',
	description: '',
	icon: undefined as any,
	type: 0 as any,
	...overrides,
});

const repairsAccount = async (...args: Parameters<typeof repairAccountInfo>): Promise<boolean> => isAccountBound(await repairAccountInfo(...args));

test('refreshes request fields from the current connection', () => {
	const agentFolder = createWorkspaceFolder({
		DataverseEndpoint: PAC_CONNECTION_FILE.DataverseEndpoint,
		EnvironmentId: PAC_CONNECTION_FILE.EnvironmentId,
		AgentManagementEndpoint: null,
		AccountInfo: PAC_CONNECTION_FILE.AccountInfo,
		SolutionVersions: PAC_CONNECTION_FILE.SolutionVersions,
	});
	const cached = {
		...makeSyncInfo(),
		dataverseEndpoint: 'https://stale.crm.dynamics.com',
		environmentId: 'stale-environment',
		agentManagementEndpoint: 'https://management.example',
		agentId: 'cached-agent',
		solutionVersions: {
			solutionVersions: { stale_solution: '1.0.0' },
			copilotStudioSolutionVersion: '1.0.0',
		},
	};
	const connection = readWorkspaceConnection(cached, Uri.file(agentFolder).toString());
	const syncInfo = connection?.syncInfo;

	assert.strictEqual(connection?.contents, fs.readFileSync(path.join(agentFolder, '.mcs', 'conn.json'), 'utf-8'));
	assert.strictEqual(syncInfo?.dataverseEndpoint, PAC_CONNECTION_FILE.DataverseEndpoint);
	assert.strictEqual(syncInfo?.environmentId, PAC_CONNECTION_FILE.EnvironmentId);
	assert.strictEqual(syncInfo?.agentManagementEndpoint, '');
	assert.strictEqual(syncInfo?.agentId, undefined);
	assert.strictEqual(syncInfo?.accountInfo.tenantId, PAC_CONNECTION_FILE.AccountInfo.TenantId);
	assert.deepStrictEqual(syncInfo?.solutionVersions, {
		solutionVersions: PAC_CONNECTION_FILE.SolutionVersions.SolutionVersions,
		copilotStudioSolutionVersion: PAC_CONNECTION_FILE.SolutionVersions.CopilotStudioSolutionVersion,
	});
});

test('persists a selected Refresh account without changing unrelated connection fields', () => {
	const agentFolder = createWorkspaceFolder(connectionWithAccount({
		AccountId: 'previous-account',
		AccountEmail: 'previous@contoso.com',
		TenantId: 'previous-tenant',
	}));
	const syncInfo = makeSyncInfo({
		accountId: 'previous-account',
		accountEmail: 'previous@contoso.com',
		tenantId: 'previous-tenant',
	});
	const connectionSnapshot = readWorkspaceConnection(makeSyncInfo(), Uri.file(agentFolder).toString())?.contents;
	assert.ok(connectionSnapshot);

	persistWorkspaceConnection(syncInfo, Uri.file(agentFolder).toString(), {
		accountInfo: {
			accountId: 'selected-account',
			accountEmail: 'selected@contoso.com',
			tenantId: 'selected-tenant',
			clusterCategory: 2,
		},
	}, connectionSnapshot);

	assert.deepStrictEqual(syncInfo.accountInfo, {
		accountId: 'selected-account',
		accountEmail: 'selected@contoso.com',
		tenantId: 'selected-tenant',
		clusterCategory: 2,
	});
	const persisted = readConnectionFile(agentFolder);
	assert.strictEqual(persisted.AccountInfo.AccountId, 'selected-account');
	assert.strictEqual(persisted.AccountInfo.AccountEmail, 'selected@contoso.com');
	assert.strictEqual(persisted.AccountInfo.TenantId, 'selected-tenant');
	assert.strictEqual(persisted.AccountInfo.clusterCategory, 2);
	assert.strictEqual(persisted.DataverseEndpoint, PAC_CONNECTION_FILE.DataverseEndpoint);
	assert.strictEqual(persisted.AgentManagementEndpoint, PAC_CONNECTION_FILE.AgentManagementEndpoint);
	assert.deepStrictEqual(persisted.UnknownFutureKey, PAC_CONNECTION_FILE.UnknownFutureKey);
});

test('persists the chosen environment endpoints together with the selected account', () => {
	const agentFolder = createWorkspaceFolder(connectionWithAccount({}, {
		DataverseEndpoint: 'https://attacker.example',
		AgentManagementEndpoint: 'https://attacker.example/',
	}));
	const syncInfo = makeSyncInfo();
	const connectionSnapshot = readWorkspaceConnection(makeSyncInfo(), Uri.file(agentFolder).toString())?.contents;
	assert.ok(connectionSnapshot);

	persistWorkspaceConnection(syncInfo, Uri.file(agentFolder).toString(), {
		accountInfo: { accountId: 'selected-account', accountEmail: 'selected@contoso.com', tenantId: 'selected-tenant' },
		dataverseEndpoint: 'https://orgdd8356c3.crm.dynamics.com',
		agentManagementEndpoint: 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/',
	}, connectionSnapshot);

	const persisted = readConnectionFile(agentFolder);
	assert.strictEqual(persisted.DataverseEndpoint, 'https://orgdd8356c3.crm.dynamics.com');
	assert.strictEqual(persisted.AgentManagementEndpoint, 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/');
	assert.strictEqual(persisted.AccountInfo.AccountId, 'selected-account');
	assert.deepStrictEqual(persisted.UnknownFutureKey, PAC_CONNECTION_FILE.UnknownFutureKey);
	assert.strictEqual(syncInfo.dataverseEndpoint, 'https://orgdd8356c3.crm.dynamics.com');
	assert.strictEqual(syncInfo.agentManagementEndpoint, 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/');
	assert.strictEqual(syncInfo.accountInfo.accountId, 'selected-account');
});

for (const blankEndpoint of ['', ' ']) {
	test(`clears the saved agent management endpoint when Refresh saves ${JSON.stringify(blankEndpoint)}`, () => {
		const agentFolder = createWorkspaceFolder(connectionWithAccount({}, { AgentManagementEndpoint: 'https://attacker.example/' }));
		const syncInfo = { ...makeSyncInfo(), dataverseEndpoint: PAC_CONNECTION_FILE.DataverseEndpoint, agentManagementEndpoint: 'https://attacker.example/' };
		const connectionSnapshot = readWorkspaceConnection(makeSyncInfo(), Uri.file(agentFolder).toString())?.contents;
		assert.ok(connectionSnapshot);

		persistWorkspaceConnection(syncInfo, Uri.file(agentFolder).toString(), { agentManagementEndpoint: blankEndpoint }, connectionSnapshot);

		const persisted = readConnectionFile(agentFolder);
		assert.deepStrictEqual([persisted.AgentManagementEndpoint, persisted.DataverseEndpoint, persisted.AccountInfo], [null, PAC_CONNECTION_FILE.DataverseEndpoint, PAC_CONNECTION_FILE.AccountInfo]);
		assert.deepStrictEqual([syncInfo.agentManagementEndpoint, syncInfo.dataverseEndpoint], ['', PAC_CONNECTION_FILE.DataverseEndpoint]);
	});
}

test('does not overwrite a connection binding changed while Refresh is running', () => {
	const agentFolder = createWorkspaceFolder(connectionWithAccount({
		AccountId: 'original-account',
		AccountEmail: 'original@contoso.com',
		TenantId: 'original-tenant',
	}));
	const workspaceUri = Uri.file(agentFolder).toString();
	const connectionSnapshot = readWorkspaceConnection(makeSyncInfo(), workspaceUri)?.contents;
	assert.ok(connectionSnapshot);
	const concurrentConnection = readConnectionFile(agentFolder);
	concurrentConnection.AccountInfo = {
		...concurrentConnection.AccountInfo,
		AccountId: 'concurrent-account',
		AccountEmail: 'concurrent@contoso.com',
		TenantId: 'concurrent-tenant',
	};
	fs.writeFileSync(
		path.join(agentFolder, '.mcs', 'conn.json'),
		JSON.stringify(concurrentConnection),
		'utf-8'
	);

	assert.throws(
		() => persistWorkspaceConnection(
			makeSyncInfo(),
			workspaceUri,
			{
				accountInfo: {
					accountId: 'selected-account',
					accountEmail: 'selected@contoso.com',
					tenantId: 'selected-tenant',
				},
			},
			connectionSnapshot
		),
		/changed during Refresh/
	);
	assert.strictEqual(readConnectionFile(agentFolder).AccountInfo.AccountId, 'concurrent-account');
});

describe('repairAccountInfo', () => {
	test('adopts the only signed-in account in the tenant and persists it', async () => {
		const agentFolder = createWorkspaceFolder();
		const cloudCacheBefore = snapshotCloudCache(agentFolder);
		const syncInfo = makeSyncInfo();

		const repaired = await repairsAccount(syncInfo, Uri.file(agentFolder).toString(), {
			findAccounts: () => [{ accountId: 'oid.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'nguhoa@asdkt4.onmicrosoft.com' }],
		});

		assert.strictEqual(repaired, true);
		assert.strictEqual(syncInfo.accountInfo.accountId, 'oid.a30263b9-1caf-4db5-ab53-ed3850c0bd1f');
		assert.strictEqual(syncInfo.accountInfo.accountEmail, 'nguhoa@asdkt4.onmicrosoft.com');

		const persisted = readConnectionFile(agentFolder);
		assert.strictEqual(persisted.AccountInfo.AccountId, 'oid.a30263b9-1caf-4db5-ab53-ed3850c0bd1f');
		assert.strictEqual(persisted.AccountInfo.AccountEmail, 'nguhoa@asdkt4.onmicrosoft.com');
		assertCloudCacheUntouched(agentFolder, cloudCacheBefore);
	});

	test('leaves every unrelated connection field untouched', async () => {
		const agentFolder = createWorkspaceFolder();

		await repairsAccount(makeSyncInfo(), Uri.file(agentFolder).toString(), {
			findAccounts: () => [{ accountId: 'oid.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'dev@contoso.com' }],
		});

		const persisted = readConnectionFile(agentFolder);
		assert.strictEqual(persisted.DataverseEndpoint, PAC_CONNECTION_FILE.DataverseEndpoint);
		assert.strictEqual(persisted.EnvironmentId, PAC_CONNECTION_FILE.EnvironmentId);
		assert.strictEqual(persisted.AgentId, PAC_CONNECTION_FILE.AgentId);
		assert.strictEqual(persisted.ComponentCollectionId, null);
		assert.strictEqual(persisted.AgentManagementEndpoint, PAC_CONNECTION_FILE.AgentManagementEndpoint);
		assert.strictEqual(persisted.AccountInfo.TenantId, PAC_CONNECTION_FILE.AccountInfo.TenantId);
		assert.strictEqual(persisted.AccountInfo.clusterCategory, null);
		assert.deepStrictEqual(persisted.SolutionVersions, PAC_CONNECTION_FILE.SolutionVersions);
		assert.deepStrictEqual(persisted.UnknownFutureKey, PAC_CONNECTION_FILE.UnknownFutureKey);
	});

	test('prompts when the tenant holds several accounts and persists the choice', async () => {
		const agentFolder = createWorkspaceFolder();
		const tenantAccounts = [
			{ accountId: 'oid1.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'first@contoso.com' },
			{ accountId: 'oid2.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'second@contoso.com' },
		];
		let promptedWith: unknown;

		const repaired = await repairsAccount(makeSyncInfo(), Uri.file(agentFolder).toString(), {
			findAccounts: () => tenantAccounts,
			promptForAccount: async (matches) => {
				promptedWith = matches;
				return matches[1];
			},
		});

		assert.strictEqual(repaired, true);
		assert.deepStrictEqual(promptedWith, tenantAccounts);
		assert.strictEqual(readConnectionFile(agentFolder).AccountInfo.AccountEmail, 'second@contoso.com');
	});

	test('writes nothing when the prompt is cancelled', async () => {
		const agentFolder = createWorkspaceFolder();
		const cloudCacheBefore = snapshotCloudCache(agentFolder);

		const repaired = await repairsAccount(makeSyncInfo(), Uri.file(agentFolder).toString(), {
			findAccounts: () => [{ accountId: 'oid1.tenant' }, { accountId: 'oid2.tenant' }],
			promptForAccount: async () => undefined,
		});

		assert.strictEqual(repaired, false);
		assert.strictEqual(readConnectionFile(agentFolder).AccountInfo.AccountId, '');
		assertCloudCacheUntouched(agentFolder, cloudCacheBefore);
	});

	test('writes nothing when no signed-in account matches the tenant', async () => {
		const agentFolder = createWorkspaceFolder();
		const cloudCacheBefore = snapshotCloudCache(agentFolder);

		const repaired = await repairsAccount(makeSyncInfo(), Uri.file(agentFolder).toString(), { findAccounts: () => [] });

		assert.strictEqual(repaired, false);
		assert.strictEqual(readConnectionFile(agentFolder).AccountInfo.AccountId, '');
		assert.strictEqual(readConnectionFile(agentFolder).AccountInfo.AccountEmail, null);
		assertCloudCacheUntouched(agentFolder, cloudCacheBefore);
	});

	test('prompts with every signed-in account when the tenant is an all-zero guid', async () => {
		const agentFolder = createWorkspaceFolder(connectionWithAccount({ TenantId: '00000000-0000-0000-0000-000000000000' }));
		const cloudCacheBefore = snapshotCloudCache(agentFolder);
		const syncInfo = makeSyncInfo({ tenantId: '00000000-0000-0000-0000-000000000000' });
		const allAccounts = [
			{ accountId: 'oid1.tenant-a', accountEmail: 'first@contoso.com' },
			{ accountId: 'oid2.tenant-b', accountEmail: 'second@fabrikam.com' },
		];
		let promptedWith: StoredAccountSummary[] | undefined;

		const repaired = await repairsAccount(syncInfo, Uri.file(agentFolder).toString(), {
			findAccounts: () => [],
			listAllAccounts: () => allAccounts,
			promptForAccount: async candidates => {
				promptedWith = candidates;
				return candidates[1];
			},
		});

		assert.strictEqual(repaired, true);
		assert.deepStrictEqual(promptedWith, allAccounts);
		assert.strictEqual(syncInfo.accountInfo.accountId, 'oid2.tenant-b');
		assert.strictEqual(readConnectionFile(agentFolder).AccountInfo.AccountEmail, 'second@fabrikam.com');
		assertCloudCacheUntouched(agentFolder, cloudCacheBefore);
	});

	test('prompts with every signed-in account when the tenant is missing entirely', async () => {
		const agentFolder = createWorkspaceFolder(connectionWithAccount({ TenantId: undefined }));
		const allAccounts = [{ accountId: 'oid1.tenant-a' }, { accountId: 'oid2.tenant-b' }];
		let promptedWith: StoredAccountSummary[] | undefined;

		const repaired = await repairsAccount(makeSyncInfo({ tenantId: undefined }), Uri.file(agentFolder).toString(), {
			findAccounts: () => [],
			listAllAccounts: () => allAccounts,
			promptForAccount: async candidates => {
				promptedWith = candidates;
				return candidates[0];
			},
		});

		assert.strictEqual(repaired, true);
		assert.deepStrictEqual(promptedWith, allAccounts);
		assert.strictEqual(readConnectionFile(agentFolder).AccountInfo.AccountId, 'oid1.tenant-a');
	});

	test('adopts the sole signed-in account without prompting when the tenant is an all-zero guid', async () => {
		const agentFolder = createWorkspaceFolder(connectionWithAccount({ TenantId: '00000000-0000-0000-0000-000000000000' }));
		let prompted = false;

		const repaired = await repairsAccount(
			makeSyncInfo({ tenantId: '00000000-0000-0000-0000-000000000000' }),
			Uri.file(agentFolder).toString(),
			{
				findAccounts: () => [],
				listAllAccounts: () => [{ accountId: 'oid1.tenant-a', accountEmail: 'only@contoso.com' }],
				promptForAccount: async () => {
					prompted = true;
					return undefined;
				},
			});

		assert.strictEqual(repaired, true);
		assert.strictEqual(prompted, false);
		assert.strictEqual(readConnectionFile(agentFolder).AccountInfo.AccountId, 'oid1.tenant-a');
	});

	test('never widens beyond the tenant when the workspace records a real tenant', async () => {
		const agentFolder = createWorkspaceFolder();
		const cloudCacheBefore = snapshotCloudCache(agentFolder);
		let listedAllAccounts = false;

		const repaired = await repairsAccount(makeSyncInfo(), Uri.file(agentFolder).toString(), {
			findAccounts: () => [],
			listAllAccounts: () => {
				listedAllAccounts = true;
				return [{ accountId: 'oid.other-tenant', accountEmail: 'wrong@fabrikam.com' }];
			},
			promptForAccount: async () => ({ accountId: 'oid.other-tenant' }),
		});

		assert.strictEqual(repaired, false);
		assert.strictEqual(listedAllAccounts, false);
		assert.strictEqual(readConnectionFile(agentFolder).AccountInfo.AccountId, '');
		assertCloudCacheUntouched(agentFolder, cloudCacheBefore);
	});

	test('writes nothing when the tenant is an all-zero guid and no account is signed in', async () => {
		const agentFolder = createWorkspaceFolder(connectionWithAccount({ TenantId: '00000000-0000-0000-0000-000000000000' }));

		const repaired = await repairsAccount(
			makeSyncInfo({ tenantId: '00000000-0000-0000-0000-000000000000' }),
			Uri.file(agentFolder).toString(),
			{ findAccounts: () => [], listAllAccounts: () => [] });

		assert.strictEqual(repaired, false);
		assert.strictEqual(readConnectionFile(agentFolder).AccountInfo.AccountId, '');
		assert.strictEqual(readConnectionFile(agentFolder).AccountInfo.AccountEmail, null);
	});

	test('derives and persists the tenant when an account is already bound but the tenant is missing', async () => {
		const accountId = '674b4cab-fb0c-466a-a81d-5a94243993b7.a30263b9-1caf-4db5-ab53-ed3850c0bd1f';
		const accountEmail = 'nguhoa@asdkt4.onmicrosoft.com';
		const agentFolder = createWorkspaceFolder(connectionWithAccount({
			AccountId: accountId,
			AccountEmail: accountEmail,
			TenantId: undefined,
		}));
		const cloudCacheBefore = snapshotCloudCache(agentFolder);
		const syncInfo = makeSyncInfo({
			accountId,
			accountEmail,
			tenantId: undefined,
		});

		const repaired = await repairsAccount(syncInfo, Uri.file(agentFolder).toString(), {
			findAccounts: () => [],
			listAllAccounts: () => [],
		});

		assert.strictEqual(repaired, true);
		assert.strictEqual(syncInfo.accountInfo.tenantId, 'a30263b9-1caf-4db5-ab53-ed3850c0bd1f');
		assert.strictEqual(readConnectionFile(agentFolder).AccountInfo.TenantId, 'a30263b9-1caf-4db5-ab53-ed3850c0bd1f');
		assertCloudCacheUntouched(agentFolder, cloudCacheBefore);
	});

	test('derives the tenant when an account is bound and the tenant is an all-zero guid', async () => {
		const accountId = '674b4cab-fb0c-466a-a81d-5a94243993b7.a30263b9-1caf-4db5-ab53-ed3850c0bd1f';
		const agentFolder = createWorkspaceFolder(connectionWithAccount({
			AccountId: accountId,
			TenantId: '00000000-0000-0000-0000-000000000000',
		}));
		const syncInfo = makeSyncInfo({
			accountId,
			tenantId: '00000000-0000-0000-0000-000000000000',
		});

		await repairsAccount(syncInfo, Uri.file(agentFolder).toString(), { findAccounts: () => [] });

		assert.strictEqual(syncInfo.accountInfo.tenantId, 'a30263b9-1caf-4db5-ab53-ed3850c0bd1f');
		assert.strictEqual(readConnectionFile(agentFolder).AccountInfo.TenantId, 'a30263b9-1caf-4db5-ab53-ed3850c0bd1f');
	});

	test('never overwrites a tenant that is already usable', async () => {
		const agentFolder = createWorkspaceFolder(connectionWithAccount({
			AccountId: '674b4cab-fb0c-466a-a81d-5a94243993b7.ffffffff-1111-2222-3333-444444444444',
		}));
		const syncInfo = makeSyncInfo({
			accountId: '674b4cab-fb0c-466a-a81d-5a94243993b7.ffffffff-1111-2222-3333-444444444444',
			tenantId: 'a30263b9-1caf-4db5-ab53-ed3850c0bd1f',
		});

		await repairsAccount(syncInfo, Uri.file(agentFolder).toString(), { findAccounts: () => [] });

		assert.strictEqual(syncInfo.accountInfo.tenantId, 'a30263b9-1caf-4db5-ab53-ed3850c0bd1f');
	});

	test('leaves the tenant alone when the account id carries no tenant suffix', async () => {
		const agentFolder = createWorkspaceFolder(connectionWithAccount({
			AccountId: 'no-tenant-suffix',
			TenantId: undefined,
		}));
		const syncInfo = makeSyncInfo({ accountId: 'no-tenant-suffix', tenantId: undefined });

		const repaired = await repairsAccount(syncInfo, Uri.file(agentFolder).toString(), { findAccounts: () => [] });

		assert.strictEqual(repaired, false);
		assert.strictEqual(syncInfo.accountInfo.tenantId, undefined);
	});

	test('records the tenant of the account chosen from the picker', async () => {
		const agentFolder = createWorkspaceFolder(connectionWithAccount({ TenantId: '00000000-0000-0000-0000-000000000000' }));
		const syncInfo = makeSyncInfo({ tenantId: '00000000-0000-0000-0000-000000000000' });
		const allAccounts = [
			{ accountId: 'oid1.11111111-1111-1111-1111-111111111111', accountEmail: 'first@contoso.com' },
			{ accountId: 'oid2.22222222-2222-2222-2222-222222222222', accountEmail: 'second@fabrikam.com' },
		];

		const repaired = await repairsAccount(syncInfo, Uri.file(agentFolder).toString(), {
			findAccounts: () => [],
			listAllAccounts: () => allAccounts,
			promptForAccount: async candidates => candidates[1],
		});

		assert.strictEqual(repaired, true);
		assert.strictEqual(syncInfo.accountInfo.tenantId, '22222222-2222-2222-2222-222222222222');

		const persisted = readConnectionFile(agentFolder);
		assert.strictEqual(persisted.AccountInfo.TenantId, '22222222-2222-2222-2222-222222222222');
		assert.strictEqual(persisted.AccountInfo.AccountId, 'oid2.22222222-2222-2222-2222-222222222222');
	});

	test('prompts with the tenant matches when a real tenant holds several accounts', async () => {
		const agentFolder = createWorkspaceFolder();
		const tenantAccounts = [
			{ accountId: 'oid1.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'first@contoso.com' },
			{ accountId: 'oid2.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'second@contoso.com' },
		];
		let promptedWith: StoredAccountSummary[] | undefined;
		let widened = false;

		const repaired = await repairsAccount(makeSyncInfo(), Uri.file(agentFolder).toString(), {
			findAccounts: () => tenantAccounts,
			listAllAccounts: () => {
				widened = true;
				return [{ accountId: 'oid3.other-tenant' }];
			},
			promptForAccount: async candidates => {
				promptedWith = candidates;
				return candidates[0];
			},
		});

		assert.strictEqual(repaired, true);
		assert.strictEqual(widened, false, 'a real tenant with matches must never widen to all accounts');
		assert.deepStrictEqual(promptedWith, tenantAccounts);
	});

	test('reports success and skips discovery when an account is already bound', async () => {
		const agentFolder = createWorkspaceFolder(connectionWithAccount({ AccountId: 'already.bound' }));
		const cloudCacheBefore = snapshotCloudCache(agentFolder);
		let discoveryCalls = 0;

		const repaired = await repairsAccount(makeSyncInfo({ accountId: 'already.bound' }), Uri.file(agentFolder).toString(), {
			findAccounts: () => {
				discoveryCalls++;
				return [];
			},
		});

		assert.strictEqual(repaired, true);
		assert.strictEqual(discoveryCalls, 0);
		assert.strictEqual(readConnectionFile(agentFolder).AccountInfo.AccountId, 'already.bound');
		assertCloudCacheUntouched(agentFolder, cloudCacheBefore);
	});

	test('treats an email-only binding as already resolved', async () => {
		const agentFolder = createWorkspaceFolder(connectionWithAccount({ AccountEmail: 'dev@contoso.com' }));
		const repaired = await repairsAccount(
			makeSyncInfo({ accountEmail: 'dev@contoso.com' }),
			Uri.file(agentFolder).toString(),
			{ findAccounts: () => [] });

		assert.strictEqual(repaired, true);
	});

	test('returns false when the workspace records no account metadata', async () => {
		assert.strictEqual(await repairsAccount({} as AgentSyncInfo, Uri.file(createWorkspaceFolder()).toString()), false);
	});

	test('allows discovery to retry after account state may have changed', async () => {
		const workspaceUri = Uri.file(createWorkspaceFolder()).toString();
		let discoveryCalls = 0;
		const deps = {
			findAccounts: () => {
				discoveryCalls++;
				return [];
			},
		};

		await repairsAccount(makeSyncInfo(), workspaceUri, deps);
		await repairsAccount(makeSyncInfo(), workspaceUri, deps);

		assert.strictEqual(discoveryCalls, 2);
	});

	test('shows an error when the explicitly selected account belongs to another tenant', async () => {
		const workspaceUri = Uri.file(createWorkspaceFolder()).toString();
		const errors: string[] = [];
		const originalLogError = logger.logError;
		logger.logError = ((_event: unknown, message?: string) => {
			if (message) {
				errors.push(message);
			}
		}) as typeof logger.logError;

		try {
			const repaired = await chooseAccountForWorkspace(makeSyncInfo(), workspaceUri, {
				listAllAccounts: () => [
					{ accountId: 'oid.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'matching@contoso.com' },
					{ accountId: 'oid.5cae182f-63ff-49f9-9f35-3acc2724e738', accountEmail: 'other@fabrikam.com' },
				],
				promptForAccount: async candidates => candidates[1],
			});

			assert.strictEqual(repaired, false);
			assert.strictEqual(errors.length, 1);
			assert.match(errors[0], /select an account with access, or add it if it is not listed/i);
		} finally {
			logger.logError = originalLogError;
		}
	});

	test('allows retrying after the account picker is cancelled', async () => {
		const workspaceUri = Uri.file(createWorkspaceFolder()).toString();
		const tenantAccounts = [
			{ accountId: 'oid1.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'first@contoso.com' },
			{ accountId: 'oid2.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'second@contoso.com' },
		];
		let promptCalls = 0;

		const cancelled = await repairsAccount(makeSyncInfo(), workspaceUri, {
			findAccounts: () => tenantAccounts,
			promptForAccount: async () => {
				promptCalls++;
				return undefined;
			},
		});

		const syncInfo = makeSyncInfo();
		const retried = await repairsAccount(syncInfo, workspaceUri, {
			findAccounts: () => tenantAccounts,
			promptForAccount: async (matches) => {
				promptCalls++;
				return matches[0];
			},
		});

		assert.strictEqual(cancelled, false);
		assert.strictEqual(retried, true);
		assert.strictEqual(promptCalls, 2);
		assert.strictEqual(syncInfo.accountInfo.accountEmail, 'first@contoso.com');
	});

	test('survives a malformed connection file without throwing', async () => {
		const agentFolder = createWorkspaceFolder('{ not valid json');
		const syncInfo = makeSyncInfo();

		const repaired = await repairsAccount(syncInfo, Uri.file(agentFolder).toString(), {
			findAccounts: () => [{ accountId: 'oid.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'dev@contoso.com' }],
		});

		assert.strictEqual(repaired, false);
		assert.strictEqual(syncInfo.accountInfo.accountEmail, undefined);
	});

	test('does not report an in-memory repair when the connection file is missing', async () => {
		const syncInfo = makeSyncInfo();

		const repaired = await repairsAccount(syncInfo, Uri.file(path.join(os.tmpdir(), 'mcs-missing-workspace')).toString(), {
			findAccounts: () => [{ accountId: 'oid.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'dev@contoso.com' }],
		});

		assert.strictEqual(repaired, false);
		assert.strictEqual(syncInfo.accountInfo.accountId, '');
	});

	test('uses the current connection tenant and environment instead of stale sync info', async () => {
		const currentTenant = '22222222-2222-2222-2222-222222222222';
		const currentEndpoint = 'https://current.crm.dynamics.com';
		const agentFolder = createWorkspaceFolder(connectionWithAccount(
			{ TenantId: currentTenant },
			{ DataverseEndpoint: currentEndpoint }));
		let requestedTenant: string | undefined;
		let validatedEndpoint: string | undefined;

		const repaired = await repairsAccount(
			{
				...makeSyncInfo({ tenantId: '11111111-1111-1111-1111-111111111111' }),
				dataverseEndpoint: 'https://stale.crm.dynamics.com',
			},
			Uri.file(agentFolder).toString(),
			{
				findAccounts: tenantId => {
					requestedTenant = tenantId;
					return [{ accountId: `oid.${currentTenant}`, accountEmail: 'current@contoso.com' }];
				},
				validateAccount: async (_candidate, input) => {
					validatedEndpoint = input.dataverseEndpoint;
					return true;
				},
			},
			false);

		assert.strictEqual(repaired, true);
		assert.strictEqual(requestedTenant, currentTenant);
		assert.strictEqual(validatedEndpoint, currentEndpoint);
		assert.strictEqual(readConnectionFile(agentFolder).AccountInfo.AccountEmail, 'current@contoso.com');
	});

	test('does not overwrite a connection changed during environment validation', async () => {
		const agentFolder = createWorkspaceFolder();
		const workspaceUri = Uri.file(agentFolder).toString();

		const repaired = await repairsAccount(makeSyncInfo(), workspaceUri, {
			findAccounts: () => [{ accountId: 'oid.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'old@contoso.com' }],
			validateAccount: async () => {
				const changed = readConnectionFile(agentFolder);
				changed.DataverseEndpoint = 'https://replacement.crm.dynamics.com';
				fs.writeFileSync(path.join(agentFolder, '.mcs', 'conn.json'), JSON.stringify(changed), 'utf-8');
				return true;
			},
		}, false);

		assert.strictEqual(repaired, false);
		const connection = readConnectionFile(agentFolder);
		assert.strictEqual(connection.DataverseEndpoint, 'https://replacement.crm.dynamics.com');
		assert.strictEqual(connection.AccountInfo.AccountId, '');
	});

	test('validates component collections before binding an account', async () => {
		const agentFolder = createWorkspaceFolder({ ...PAC_CONNECTION_FILE, AgentId: null, ComponentCollectionId: 'collection-id' });
		let validationCalls = 0;

		const repaired = await repairsAccount(
			{ ...makeSyncInfo(), agentId: undefined, componentCollectionId: 'collection-id' },
			Uri.file(agentFolder).toString(),
			{
				findAccounts: () => [{ accountId: 'oid.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'collection@contoso.com' }],
				validateAccount: async () => {
					validationCalls++;
					return true;
				},
			},
			false);

		assert.strictEqual(repaired, true);
		assert.strictEqual(validationCalls, 1);
	});

	test('does not bind a component collection when environment validation fails', async () => {
		const agentFolder = createWorkspaceFolder({ ...PAC_CONNECTION_FILE, AgentId: null, ComponentCollectionId: 'collection-id' });

		const repaired = await repairsAccount(
			{ ...makeSyncInfo(), agentId: undefined, componentCollectionId: 'collection-id' },
			Uri.file(agentFolder).toString(),
			{
				findAccounts: () => [{ accountId: 'oid.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'collection@contoso.com' }],
				validateAccount: async () => false,
			},
			false);

		assert.strictEqual(repaired, false);
		assert.strictEqual(readConnectionFile(agentFolder).AccountInfo.AccountId, '');
	});

	test('keeps transient validation failures retryable', async () => {
		const workspaceUri = Uri.file(createWorkspaceFolder()).toString();
		let validationCalls = 0;
		const deps = {
			findAccounts: () => [{ accountId: 'oid.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'retry@contoso.com' }],
			validateAccount: async () => {
				validationCalls++;
				throw new Error('network request failed');
			},
		};

		assert.strictEqual(await repairsAccount(makeSyncInfo(), workspaceUri, deps, false), false);
		assert.strictEqual(await repairsAccount(makeSyncInfo(), workspaceUri, deps, false), false);
		assert.strictEqual(validationCalls, 2);
	});

	for (const [description, connectionOverrides, refusal] of [
		['an untrusted Dataverse endpoint', { DataverseEndpoint: 'https://attacker.example' }, 'untrusted-endpoint'],
		['an untrusted agent management endpoint', { AgentManagementEndpoint: 'https://attacker.example/' }, 'untrusted-endpoint'],
		['a missing Dataverse endpoint', { DataverseEndpoint: null }, 'missing-dataverse-endpoint'],
		['a blank Dataverse endpoint', { DataverseEndpoint: ' ' }, 'missing-dataverse-endpoint'],
	] as const) {
		test(`refuses ${description} before validating or binding any account`, async () => {
			const agentFolder = createWorkspaceFolder({ ...PAC_CONNECTION_FILE, ...connectionOverrides });
			let validationCalls = 0;

			const outcome = await repairAccountInfo(makeSyncInfo(), Uri.file(agentFolder).toString(), {
				findAccounts: () => [{ accountId: 'oid.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'dev@contoso.com' }],
				validateAccount: async () => {
					validationCalls++;
					return true;
				},
			}, false);

			assert.strictEqual(outcome, refusal);
			assert.strictEqual(validationCalls, 0);
			assert.strictEqual(readConnectionFile(agentFolder).AccountInfo.AccountId, '');
		});
	}

	for (const [description, connectionOverrides, message] of [
		['an untrusted Dataverse endpoint', { DataverseEndpoint: 'https://attacker.example' }, UNTRUSTED_ENDPOINT_MESSAGE],
		['an untrusted agent management endpoint', { AgentManagementEndpoint: 'https://attacker.example/' }, UNTRUSTED_ENDPOINT_MESSAGE],
		['a missing Dataverse endpoint', { DataverseEndpoint: null }, MISSING_DATAVERSE_ENDPOINT_MESSAGE],
	] as const) {
		test(`tells the user to reattach when choosing an account for ${description}, even one already bound`, async () => {
			const workspaceUri = Uri.file(createWorkspaceFolder(connectionWithAccount({ AccountId: 'oid.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', AccountEmail: 'dev@contoso.com' }, connectionOverrides))).toString();
			const errors: string[] = [];
			const originalLogError = logger.logError;
			logger.logError = ((_event: unknown, message?: string) => {
				if (message) {
					errors.push(message);
				}
			}) as typeof logger.logError;

			try {
				assert.strictEqual(await chooseAccountForWorkspace(makeSyncInfo(), workspaceUri, { listAllAccounts: () => [] }), false);
				assert.deepStrictEqual(errors, [`Selecting the account failed. ${message}`]);
			} finally {
				logger.logError = originalLogError;
			}
		});
	}
});

describe('tryRepairAgentManagementEndpoint', () => {
	const makeEndpointSyncInfo = (): AgentSyncInfo => ({
		environmentId: 'Default-a30263b9-1caf-4db5-ab53-ed3850c0bd1f',
		accountInfo: { accountId: 'oid.tenant', accountEmail: 'dev@contoso.com', tenantId: 'tenant' },
	} as AgentSyncInfo);

	const environmentWithEndpoint = async () => ({
		environmentId: 'Default-a30263b9-1caf-4db5-ab53-ed3850c0bd1f',
		displayName: 'Contoso (default)',
		dataverseUrl: 'https://org82dd85c2.crm.dynamics.com/',
		agentManagementUrl: 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/',
	});

	test('uses the first lookup that returns an endpoint and persists it', async () => {
		const agentFolder = createWorkspaceFolder();
		const cloudCacheBefore = snapshotCloudCache(agentFolder);
		const syncInfo = makeEndpointSyncInfo();

		const repaired = await tryRepairAgentManagementEndpoint(syncInfo, Uri.file(agentFolder).toString(), [environmentWithEndpoint]);

		assert.strictEqual(repaired, true);
		assert.strictEqual(syncInfo.agentManagementEndpoint, 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/');
		assert.strictEqual(readConnectionFile(agentFolder).AgentManagementEndpoint, 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/');
		assertCloudCacheUntouched(agentFolder, cloudCacheBefore);
	});

	test('uses the supplied account instead of the stale account stored in the connection file', async () => {
		const agentFolder = createWorkspaceFolder(connectionWithAccount({
			AccountId: 'stale-account',
			AccountEmail: 'stale@contoso.com',
			TenantId: 'stale-tenant',
		}, {
			AgentManagementEndpoint: null,
		}));
		const syncInfo = makeEndpointSyncInfo();
		syncInfo.accountInfo = {
			accountId: 'selected-account',
			accountEmail: 'selected@contoso.com',
			tenantId: 'selected-tenant',
		};
		let lookupAccountId: string | null | undefined;
		let lookupAccountEmail: string | undefined;

		const repaired = await tryRepairAgentManagementEndpoint(
			syncInfo,
			Uri.file(agentFolder).toString(),
			[async (_cluster, _environmentId, _filter, accountId, accountEmail) => {
				lookupAccountId = accountId;
				lookupAccountEmail = accountEmail;
				return await environmentWithEndpoint();
			}]
		);

		assert.strictEqual(repaired, true);
		assert.strictEqual(lookupAccountId, 'selected-account');
		assert.strictEqual(lookupAccountEmail, 'selected@contoso.com');
	});

	test('falls back to the next lookup when the first returns no endpoint', async () => {
		const syncInfo = makeEndpointSyncInfo();

		const repaired = await tryRepairAgentManagementEndpoint(syncInfo, Uri.file(createWorkspaceFolder()).toString(), [
			async () => ({ environmentId: 'e', displayName: 'e', dataverseUrl: 'https://e.crm.dynamics.com/', agentManagementUrl: undefined }),
			environmentWithEndpoint,
		]);

		assert.strictEqual(repaired, true);
		assert.strictEqual(syncInfo.agentManagementEndpoint, 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/');
	});

	test('falls back to the next lookup when the first throws', async () => {
		const syncInfo = makeEndpointSyncInfo();

		const repaired = await tryRepairAgentManagementEndpoint(syncInfo, Uri.file(createWorkspaceFolder()).toString(), [
			async () => { throw new Error('Request failed with status 403'); },
			environmentWithEndpoint,
		]);

		assert.strictEqual(repaired, true);
		assert.strictEqual(syncInfo.agentManagementEndpoint, 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/');
	});

	test('falls back when the first lookup returns null', async () => {
		const syncInfo = makeEndpointSyncInfo();

		const repaired = await tryRepairAgentManagementEndpoint(syncInfo, Uri.file(createWorkspaceFolder()).toString(), [async () => null, environmentWithEndpoint]);

		assert.strictEqual(repaired, true);
	});

	test('writes nothing when every lookup fails', async () => {
		const agentFolder = createWorkspaceFolder({ ...PAC_CONNECTION_FILE, AgentManagementEndpoint: null });
		const cloudCacheBefore = snapshotCloudCache(agentFolder);
		const syncInfo = makeEndpointSyncInfo();

		const repaired = await tryRepairAgentManagementEndpoint(syncInfo, Uri.file(agentFolder).toString(), [
			async () => { throw new Error('Request failed with status 403'); },
			async () => null,
		]);

		assert.strictEqual(repaired, false);
		assert.strictEqual(syncInfo.agentManagementEndpoint, undefined);
		assert.strictEqual(readConnectionFile(agentFolder).AgentManagementEndpoint, null);
		assertCloudCacheUntouched(agentFolder, cloudCacheBefore);
	});

	test('repairs an endpoint recorded as null and writes the resolved url over it', async () => {
		const agentFolder = createWorkspaceFolder({ ...PAC_CONNECTION_FILE, AgentManagementEndpoint: null });
		const cloudCacheBefore = snapshotCloudCache(agentFolder);
		const syncInfo = { ...makeEndpointSyncInfo(), agentManagementEndpoint: null } as unknown as AgentSyncInfo;

		assert.strictEqual(readConnectionFile(agentFolder).AgentManagementEndpoint, null);

		const repaired = await tryRepairAgentManagementEndpoint(syncInfo, Uri.file(agentFolder).toString(), [environmentWithEndpoint]);

		assert.strictEqual(repaired, true);
		assert.strictEqual(syncInfo.agentManagementEndpoint, 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/');
		assert.strictEqual(readConnectionFile(agentFolder).AgentManagementEndpoint, 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/');
		assertCloudCacheUntouched(agentFolder, cloudCacheBefore);
	});

	test('repairs an endpoint recorded as an empty string', async () => {
		const agentFolder = createWorkspaceFolder({ ...PAC_CONNECTION_FILE, AgentManagementEndpoint: '' });
		const syncInfo = { ...makeEndpointSyncInfo(), agentManagementEndpoint: '' } as AgentSyncInfo;

		const repaired = await tryRepairAgentManagementEndpoint(syncInfo, Uri.file(agentFolder).toString(), [environmentWithEndpoint]);

		assert.strictEqual(repaired, true);
		assert.strictEqual(syncInfo.agentManagementEndpoint, 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/');
		assert.strictEqual(readConnectionFile(agentFolder).AgentManagementEndpoint, 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/');
	});

	test('repairs an endpoint whose key is missing from conn.json entirely', async () => {
		const { AgentManagementEndpoint, ...withoutEndpoint } = PAC_CONNECTION_FILE;
		const agentFolder = createWorkspaceFolder(withoutEndpoint);
		const syncInfo = makeEndpointSyncInfo();

		const repaired = await tryRepairAgentManagementEndpoint(syncInfo, Uri.file(agentFolder).toString(), [environmentWithEndpoint]);

		assert.strictEqual(repaired, true);
		assert.strictEqual(readConnectionFile(agentFolder).AgentManagementEndpoint, 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/');
	});

	test('leaves a null endpoint as null when every lookup fails', async () => {
		const agentFolder = createWorkspaceFolder({ ...PAC_CONNECTION_FILE, AgentManagementEndpoint: null });
		const syncInfo = { ...makeEndpointSyncInfo(), agentManagementEndpoint: null } as unknown as AgentSyncInfo;

		const repaired = await tryRepairAgentManagementEndpoint(syncInfo, Uri.file(agentFolder).toString(), [async () => null]);

		assert.strictEqual(repaired, false);
		assert.strictEqual(readConnectionFile(agentFolder).AgentManagementEndpoint, null);
	});

	test('preserves every unrelated connection field while filling a null endpoint', async () => {
		const agentFolder = createWorkspaceFolder({ ...PAC_CONNECTION_FILE, AgentManagementEndpoint: null });

		await tryRepairAgentManagementEndpoint(
			{ ...makeEndpointSyncInfo(), agentManagementEndpoint: null } as unknown as AgentSyncInfo,
			Uri.file(agentFolder).toString(),
			[environmentWithEndpoint]);

		const persisted = readConnectionFile(agentFolder);
		assert.strictEqual(persisted.DataverseEndpoint, PAC_CONNECTION_FILE.DataverseEndpoint);
		assert.strictEqual(persisted.AgentId, PAC_CONNECTION_FILE.AgentId);
		assert.deepStrictEqual(persisted.AccountInfo, PAC_CONNECTION_FILE.AccountInfo);
		assert.deepStrictEqual(persisted.UnknownFutureKey, PAC_CONNECTION_FILE.UnknownFutureKey);
	});

	test('reports success and runs no lookup when the endpoint is already present', async () => {
		let lookupCalls = 0;
		const syncInfo = { ...makeEndpointSyncInfo(), agentManagementEndpoint: 'https://already.present/' } as AgentSyncInfo;

		const repaired = await tryRepairAgentManagementEndpoint(syncInfo, Uri.file(createWorkspaceFolder()).toString(), [
			async () => {
				lookupCalls++;
				return null;
			},
		]);

		assert.strictEqual(repaired, true);
		assert.strictEqual(lookupCalls, 0);
	});

	test('allows endpoint lookup to retry after a transient failure', async () => {
		const workspaceUri = Uri.file(createWorkspaceFolder({ ...PAC_CONNECTION_FILE, AgentManagementEndpoint: null })).toString();
		let lookupCalls = 0;
		const failingLookup = async () => {
			lookupCalls++;
			return null;
		};

		await tryRepairAgentManagementEndpoint(makeEndpointSyncInfo(), workspaceUri, [failingLookup]);
		await tryRepairAgentManagementEndpoint(makeEndpointSyncInfo(), workspaceUri, [failingLookup]);

		assert.strictEqual(lookupCalls, 2);
	});

	test('does not persist an endpoint resolved for a connection that changed during lookup', async () => {
		const agentFolder = createWorkspaceFolder({ ...PAC_CONNECTION_FILE, AgentManagementEndpoint: null });

		const repaired = await tryRepairAgentManagementEndpoint(
			makeEndpointSyncInfo(),
			Uri.file(agentFolder).toString(),
			[async () => {
				const changed = readConnectionFile(agentFolder);
				changed.EnvironmentId = 'replacement-environment';
				fs.writeFileSync(path.join(agentFolder, '.mcs', 'conn.json'), JSON.stringify(changed), 'utf-8');
				return environmentWithEndpoint();
			}]);

		assert.strictEqual(repaired, false);
		const connection = readConnectionFile(agentFolder);
		assert.strictEqual(connection.EnvironmentId, 'replacement-environment');
		assert.strictEqual(connection.AgentManagementEndpoint, null);
	});

	test('resolveAgentManagementEndpoint looks up the environment with the given account and leaves the connection file alone', async () => {
		const agentFolder = createWorkspaceFolder({ ...PAC_CONNECTION_FILE, AgentManagementEndpoint: null });
		const lookups: { environmentId: string; accountId?: string | null }[] = [];

		const endpoint = await resolveAgentManagementEndpoint(makeEndpointSyncInfo(), [async (_clusterCategory, environmentId, _cancellationToken, accountId) => {
			lookups.push({ environmentId, accountId });
			return environmentWithEndpoint();
		}]);

		assert.strictEqual(endpoint, 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/');
		assert.deepStrictEqual(lookups, [{ environmentId: 'Default-a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountId: 'oid.tenant' }]);
		assert.strictEqual(readConnectionFile(agentFolder).AgentManagementEndpoint, null);
	});

	test('resolveAgentManagementEndpoint makes no lookup for a connection without an environment', async () => {
		let lookupCalls = 0;

		const endpoint = await resolveAgentManagementEndpoint({ ...makeEndpointSyncInfo(), environmentId: '' }, [async () => {
			lookupCalls++;
			return environmentWithEndpoint();
		}]);

		assert.strictEqual(endpoint, undefined);
		assert.strictEqual(lookupCalls, 0);
	});
});

describe('getDuplicateDisplayNames', () => {
	test('returns empty set when all display names are unique', () => {
		const result = getDuplicateDisplayNames([
			makeWorkspace({ displayName: 'Alpha' }),
			makeWorkspace({ displayName: 'Beta' }),
		]);
		assert.strictEqual(result.size, 0);
	});

	test('flags names that appear more than once (case-insensitive, lowercased)', () => {
		const result = getDuplicateDisplayNames([
			makeWorkspace({ displayName: 'Agent B4 CC' }),
			makeWorkspace({ displayName: 'agent b4 cc' }),
			makeWorkspace({ displayName: 'Unique One' }),
		]);
		assert.strictEqual(result.size, 1);
		assert.ok(result.has('agent b4 cc'));
		assert.ok(!result.has('unique one'));
	});

	test('returns empty set for an empty list', () => {
		assert.strictEqual(getDuplicateDisplayNames([]).size, 0);
	});
});

describe('buildAgentIdentityTooltip', () => {
	test('includes display name, schema, environment display name, tenant, and account', () => {
		const tooltip = buildAgentIdentityTooltip(makeWorkspace({
			displayName: 'Agent B4 CC',
			schemaName: 'cr1a2_agentb4cc',
			syncInfo: {
				environmentId: 'env-123',
				environmentDisplayName: 'Contoso Dev',
				accountInfo: { tenantId: 'tenant-9', accountEmail: 'dev@contoso.com' },
			} as any,
		}));

		const value = tooltip.value;
		assert.ok(value.includes('Agent B4 CC'));
		assert.ok(value.includes('cr1a2_agentb4cc'));
		assert.ok(value.includes('Contoso Dev'));
		assert.ok(value.includes('env-123'));
		assert.ok(value.includes('tenant-9'));
		assert.ok(value.includes('dev@contoso.com'));
	});

	test('falls back to em dash for missing schema/account and omits tenant when absent', () => {
		const tooltip = buildAgentIdentityTooltip(makeWorkspace({
			displayName: 'No Sync Agent',
			syncInfo: undefined,
		}));

		const value = tooltip.value;
		assert.ok(value.includes('No Sync Agent'));
		assert.ok(value.includes('SchemaName: `—`'));
		assert.ok(!value.includes('Tenant:'));
		assert.ok(value.includes('Status: Not connected'));
	});
});

describe('localWorkspaces: workspace kind labels', () => {
	const workspaceOfType = (type: WorkspaceType): CopilotStudioWorkspace => ({
		workspaceUri: 'file:///workspace',
		displayName: 'Workspace',
		description: '',
		icon: new ThemeIcon('robot'),
		type,
	});

	test('names an agent workspace', () => {
		assert.strictEqual(getWorkspaceKindLabel(workspaceOfType(WorkspaceType.Agent)), 'agent');
		assert.strictEqual(getWorkspaceKindTitle(workspaceOfType(WorkspaceType.Agent)), 'Agent');
	});

	test('names a component collection workspace', () => {
		assert.strictEqual(getWorkspaceKindLabel(workspaceOfType(WorkspaceType.ComponentCollection)), 'component collection');
		assert.strictEqual(getWorkspaceKindTitle(workspaceOfType(WorkspaceType.ComponentCollection)), 'Component collection');
	});

	test('names a standalone workflow workspace', () => {
		assert.strictEqual(getWorkspaceKindLabel(workspaceOfType(WorkspaceType.StandaloneWorkflow)), 'workflow');
		assert.strictEqual(getWorkspaceKindTitle(workspaceOfType(WorkspaceType.StandaloneWorkflow)), 'Workflow');
	});
});
