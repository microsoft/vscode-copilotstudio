import * as assert from 'node:assert';
import { describe, test } from 'node:test';
import { buildAgentPortalUrl, tryGetAgentIdentifier } from '../../clone/agentIdentifier';
import { CoreServicesClusterCategory, DefaultCoreServicesClusterCategory } from '../../constants';

const ENV = 'fa5c1b48-9fac-e55e-a7f2-f6d063859d08';
const AGENT = '42245493-2af3-4f5f-818a-bf77523e21d3';

describe('tryGetAgentIdentifier', () => {
	test('reads an agent id from the /agents/ portal url', () => {
		const result = tryGetAgentIdentifier(`https://copilotstudio.microsoft.com/environments/${ENV}/agents/${AGENT}`);

		assert.strictEqual(result?.environmentId, ENV);
		assert.strictEqual(result?.agentId, AGENT);
	});

	test('reads an agent id from the legacy /bots/ portal url', () => {
		const result = tryGetAgentIdentifier(`https://copilotstudio.microsoft.com/environments/${ENV}/bots/${AGENT}`);

		assert.strictEqual(result?.environmentId, ENV);
		assert.strictEqual(result?.agentId, AGENT);
	});

	test('keeps the realm cluster when the url is a preview portal /agents/ link', () => {
		const result = tryGetAgentIdentifier(`https://copilotstudio.preview.microsoft.com/environments/${ENV}/agents/${AGENT}`);

		assert.strictEqual(result?.environmentId, ENV);
		assert.strictEqual(result?.agentId, AGENT);
		assert.strictEqual(result?.clusterCategory, CoreServicesClusterCategory.FirstRelease);
	});

	test('ignores trailing path segments and query strings', () => {
		assert.strictEqual(tryGetAgentIdentifier(`https://copilotstudio.microsoft.com/environments/${ENV}/agents/${AGENT}/overview`)?.agentId, AGENT);
		assert.strictEqual(tryGetAgentIdentifier(`https://copilotstudio.microsoft.com/environments/${ENV}/agents/${AGENT}?tab=canvas`)?.agentId, AGENT);
		assert.strictEqual(tryGetAgentIdentifier(`https://copilotstudio.microsoft.com/environments/${ENV}/bots/${AGENT}/overview`)?.agentId, AGENT);
	});

	test('tolerates surrounding whitespace from a clipboard copy', () => {
		assert.strictEqual(tryGetAgentIdentifier(`  https://copilotstudio.microsoft.com/environments/${ENV}/agents/${AGENT}\n`)?.agentId, AGENT);
	});

	test('returns the environment with no agent when the url points at the environment only', () => {
		const result = tryGetAgentIdentifier(`https://copilotstudio.microsoft.com/environments/${ENV}`);

		assert.strictEqual(result?.environmentId, ENV);
		assert.strictEqual(result?.agentId, undefined);
	});

	test('defaults to the production cluster when no realm is present', () => {
		assert.strictEqual(
			tryGetAgentIdentifier(`https://copilotstudio.microsoft.com/environments/${ENV}/agents/${AGENT}`)?.clusterCategory,
			DefaultCoreServicesClusterCategory);
	});

	test('returns null for urls that are not Copilot Studio portal links', () => {
		assert.strictEqual(tryGetAgentIdentifier('https://example.invalid/environments/abc/agents/def'), null);
		assert.strictEqual(tryGetAgentIdentifier('just some copied text'), null);
		assert.strictEqual(tryGetAgentIdentifier(''), null);
	});
});

describe('buildAgentPortalUrl', () => {
	const portalUrls: [CoreServicesClusterCategory, string][] = [
		[CoreServicesClusterCategory.Prod, `https://copilotstudio.microsoft.com/environments/${ENV}/agents/${AGENT}`],
		[CoreServicesClusterCategory.FirstRelease, `https://copilotstudio.preview.microsoft.com/environments/${ENV}/agents/${AGENT}`],
		[CoreServicesClusterCategory.Preprod, `https://copilotstudio.preprod.microsoft.com/environments/${ENV}/agents/${AGENT}`],
		[CoreServicesClusterCategory.Test, `https://copilotstudio.test.microsoft.com/environments/${ENV}/agents/${AGENT}`],
		[CoreServicesClusterCategory.Gov, `https://gcc.powerva.microsoft.us/environments/${ENV}/agents/${AGENT}`],
		[CoreServicesClusterCategory.High, `https://high.powerva.microsoft.us/environments/${ENV}/agents/${AGENT}`],
	];

	for (const [clusterCategory, expected] of portalUrls) {
		test(`builds the portal url of cluster ${CoreServicesClusterCategory[clusterCategory]}`, () => {
			assert.strictEqual(buildAgentPortalUrl({ clusterCategory, environmentId: ENV, agentId: AGENT }), expected);
		});
	}

	test('a commercial portal url parses back to the same agent', () => {
		for (const clusterCategory of [CoreServicesClusterCategory.Prod, CoreServicesClusterCategory.FirstRelease, CoreServicesClusterCategory.Preprod, CoreServicesClusterCategory.Test]) {
			assert.deepStrictEqual(tryGetAgentIdentifier(buildAgentPortalUrl({ clusterCategory, environmentId: ENV, agentId: AGENT }) ?? ''), { clusterCategory, environmentId: ENV, agentId: AGENT });
		}
	});

	test('builds no url for a cluster without a known portal or an agent without an id', () => {
		assert.strictEqual(buildAgentPortalUrl({ clusterCategory: CoreServicesClusterCategory.DoD, environmentId: ENV, agentId: AGENT }), undefined);
		assert.strictEqual(buildAgentPortalUrl({ clusterCategory: CoreServicesClusterCategory.Mooncake, environmentId: ENV, agentId: AGENT }), undefined);
		assert.strictEqual(buildAgentPortalUrl({ clusterCategory: CoreServicesClusterCategory.Prod, environmentId: ENV }), undefined);
	});
});
