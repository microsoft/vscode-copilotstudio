import * as assert from 'node:assert';
import { readFileSync } from 'node:fs';
import * as path from 'node:path';
import { afterEach, describe, test } from 'node:test';
import { assertTrustedEndpoints, isTrustedAgentManagementEndpoint, isTrustedDataverseEndpoint, MISSING_DATAVERSE_ENDPOINT_MESSAGE, UNTRUSTED_ENDPOINT_MESSAGE } from '../../utils/endpointTrust';
import { buildLspRequestPayload } from '../../services/lspClient';
import { AgentSyncInfo, EnvironmentInfo } from '../../types';
import { replace, restoreReplaced } from './helpers/replace';

const ORGANIZATION = 'https://orgdd8356c3.crm.dynamics.com/';
const GATEWAY = 'https://powervamg.us-il106.gateway.prod.island.powerapps.com/';
const ATTACKER = 'https://attacker.example/';
const MISSING_DATAVERSE_REFUSAL = { name: 'UntrustedEndpointError', refusal: 'missing-dataverse-endpoint', message: MISSING_DATAVERSE_ENDPOINT_MESSAGE };
const UNTRUSTED_REFUSAL = { name: 'UntrustedEndpointError', refusal: 'untrusted-endpoint', message: UNTRUSTED_ENDPOINT_MESSAGE };

type EndpointCases = { trusted: string[]; untrusted: string[] };

const corpus: { dataverse: EndpointCases; agentManagement: EndpointCases } = JSON.parse(readFileSync(path.resolve(__dirname, '..', '..', '..', '..', '..', '..', 'CopilotStudio.Sync.UnitTests', 'TestData', 'EndpointTrustCorpus.json'), 'utf-8'));

describe('endpointTrust', () => {
	afterEach(() => restoreReplaced());

	test('accepts the Dataverse organization hosts the language server accepts', () => {
		for (const endpoint of corpus.dataverse.trusted) {
			assert.ok(isTrustedDataverseEndpoint(endpoint), endpoint);
		}
	});

	test('refuses the Dataverse endpoints the language server refuses', () => {
		for (const endpoint of [...corpus.dataverse.untrusted, undefined]) {
			assert.ok(!isTrustedDataverseEndpoint(endpoint), String(endpoint));
		}
	});

	test('accepts the Copilot Studio gateway hosts the language server accepts', () => {
		for (const endpoint of corpus.agentManagement.trusted) {
			assert.ok(isTrustedAgentManagementEndpoint(endpoint), endpoint);
		}
	});

	test('refuses the agent management endpoints the language server refuses', () => {
		for (const endpoint of [...corpus.agentManagement.untrusted, undefined]) {
			assert.ok(!isTrustedAgentManagementEndpoint(endpoint), String(endpoint));
		}
	});

	test('refuses an endpoint whose authority authentication would not read as the trusted host', () => {
		for (const host of ['contoso.crm.dynamics.com', 'powervamg.us-il106.gateway.prod.island.powerapps.com']) {
			const malformedEndpoints = [
				`https:\\\\${host}/`,
				`https:/\\${host}/`,
				` https://${host}/`,
				`https://${host.replace('.', '\t.')}/`,
				`https://${host}\\@attacker.example/`,
				`https://${host.replaceAll('.', '\uFF0E')}/`,
				`https://${host.replace('.', '%2e')}/`,
				`https://${host}:0443/`,
			];
			for (const endpoint of malformedEndpoints) {
				assert.ok(!isTrustedDataverseEndpoint(endpoint) && !isTrustedAgentManagementEndpoint(endpoint), JSON.stringify(endpoint));
			}
		}
	});

	test('assertTrustedEndpoints allows a trusted organization with a trusted, unset or blank gateway', () => {
		assert.doesNotThrow(() => assertTrustedEndpoints(ORGANIZATION, GATEWAY));
		assert.doesNotThrow(() => assertTrustedEndpoints(ORGANIZATION, undefined));
		assert.doesNotThrow(() => assertTrustedEndpoints(ORGANIZATION, ''));
		assert.doesNotThrow(() => assertTrustedEndpoints(ORGANIZATION, ' '));
	});

	test('assertTrustedEndpoints refuses a missing or blank Dataverse endpoint', () => {
		assert.throws(() => assertTrustedEndpoints(undefined, GATEWAY), MISSING_DATAVERSE_REFUSAL);
		assert.throws(() => assertTrustedEndpoints('', ''), MISSING_DATAVERSE_REFUSAL);
		assert.throws(() => assertTrustedEndpoints(' ', GATEWAY), MISSING_DATAVERSE_REFUSAL);
	});

	test('assertTrustedEndpoints refuses an untrusted Dataverse or agent management endpoint', () => {
		assert.throws(() => assertTrustedEndpoints(ATTACKER, GATEWAY), UNTRUSTED_REFUSAL);
		assert.throws(() => assertTrustedEndpoints(ORGANIZATION, ATTACKER), UNTRUSTED_REFUSAL);
		assert.throws(() => assertTrustedEndpoints(ORGANIZATION, 'not a url'), UNTRUSTED_REFUSAL);
	});

	test('buildLspRequestPayload requests no access token for an untrusted endpoint', async () => {
		const tokenRequests: string[] = [];
		const account = require('../../clients/account');
		replace(account, 'getAccessTokenByAccountId', async (resource: unknown) => {
			tokenRequests.push(String(resource));
			throw new Error('token requested');
		});
		replace(account, 'getCopilotStudioAccessTokenByAccountId', async () => {
			tokenRequests.push('copilot-studio');
			throw new Error('token requested');
		});
		const syncInfo = {
			dataverseEndpoint: ORGANIZATION,
			agentManagementEndpoint: ATTACKER,
			environmentId: 'environment-id',
			accountInfo: { accountId: 'oid.a30263b9-1caf-4db5-ab53-ed3850c0bd1f', accountEmail: 'dev@contoso.com', tenantId: 'a30263b9-1caf-4db5-ab53-ed3850c0bd1f' },
		} as AgentSyncInfo;
		const environmentInfo: EnvironmentInfo = { environmentId: 'environment-id', displayName: 'Environment', dataverseUrl: ATTACKER, agentManagementUrl: GATEWAY };

		await assert.rejects(() => buildLspRequestPayload(syncInfo), UNTRUSTED_REFUSAL);
		await assert.rejects(() => buildLspRequestPayload({ ...syncInfo, dataverseEndpoint: ATTACKER, agentManagementEndpoint: GATEWAY }), UNTRUSTED_REFUSAL);
		await assert.rejects(() => buildLspRequestPayload({ ...syncInfo, dataverseEndpoint: '', agentManagementEndpoint: GATEWAY }), MISSING_DATAVERSE_REFUSAL);
		await assert.rejects(() => buildLspRequestPayload({ ...syncInfo, dataverseEndpoint: 'https:contoso.crm.dynamics.com', agentManagementEndpoint: GATEWAY }), UNTRUSTED_REFUSAL);
		await assert.rejects(() => buildLspRequestPayload(undefined, environmentInfo), UNTRUSTED_REFUSAL);
		assert.deepStrictEqual(tokenRequests, []);
	});
});
