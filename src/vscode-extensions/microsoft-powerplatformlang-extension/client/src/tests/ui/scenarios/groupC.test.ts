import { describe, test } from 'node:test';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { SHAPES, variantLine, variantFragment, runsScenario, type ShapeDescriptor } from '../lib/shapes';
import { runScenario, settings, dataverseToken, workPathFor, extensionApi, waitForWorkspace, recordLedger, type SeededAgent } from '../lib/run';
import { cloneInto, adoptExternalClone, trackedWorkspace, type WorkingCopy } from '../lib/workingCopies';
import { pushWorkspace, runCommand, GET_COMMAND, GET_DONE_TEXT } from '../lib/commands';
import { assertThat, detail } from '../lib/log';
import { readLine, replaceLine } from '../lib/lineEdit';
import { findAgentRoot, listFiles, relativePosix } from '../lib/tree';
import { componentContent, componentStates, createRow, describeComponentDrift, type ComponentState } from '../lib/dataverse';
import { deleteDependencies } from '../lib/cleanup';
import { cloneArgs, initArgs, deploymentArgs, deploymentNameFor, pullArgs, pushArgs, requireExternal, repairExternalConnection, type ExternalTool } from '../lib/external';

type Agent = 'vscode' | ExternalTool;

interface Interop {
    id: string;
    name: string;
    clonedBy: Agent;
    syncedBy: Agent;
}

interface ReadOnlyComponent {
    id: string;
    schemaName: string;
    marker: string;
}

const JOURNEYS: readonly Interop[] = [
    { id: 'C-01', name: 'cloned by pac, pulled and pushed by vscode', clonedBy: 'pac', syncedBy: 'vscode' },
    { id: 'C-02', name: 'cloned by msagent, pulled and pushed by vscode', clonedBy: 'msagent', syncedBy: 'vscode' },
    { id: 'C-03', name: 'cloned by vscode, pulled and pushed by msagent', clonedBy: 'vscode', syncedBy: 'msagent' },
    { id: 'C-04', name: 'cloned by vscode, pulled and pushed by pac', clonedBy: 'vscode', syncedBy: 'pac' },
];

const READ_ONLY_SCENARIO = { id: 'C-05', name: 'legacy and new-kind components stay read-only in vscode, pac and msagent' };
const READ_ONLY_TOOLS: readonly Agent[] = ['vscode', 'pac', 'msagent'];
const READ_ONLY_RECORD = path.join('.mcs', '.readonly-components.json');

const readOnlyRowsFor = (seed: SeededAgent): { schemaName: string; marker: string; row: Record<string, unknown> }[] => [
    { schemaName: `${seed.schemaName}.legacy.lspe2e`, marker: 'lspe2e legacy content', row: { componenttype: 7, content: '# lspe2e legacy content' } },
    { schemaName: `${seed.schemaName}.topic.LspE2EFuture`, marker: 'LspE2EFutureTool', row: { componenttype: 9, data: 'kind: LspE2EFutureTool\nmodelDescription: lspe2e new kind\n' } },
];

const cloneWith = async (agent: Agent, root: string, agentId: string, displayName: string, label: string): Promise<string> => {
    fs.mkdirSync(root, { recursive: true });

    if (agent === 'vscode') {
        return (await cloneInto(agentId, root)).agentRoot;
    }

    await requireExternal(agent, cloneArgs(agent, { agentId, environmentId: settings.environmentId, projectDirectory: root, displayName }), `${agent} clone for ${label}`);

    return findAgentRoot(root);
};

const pullWith = async (agent: Agent, agentRoot: string, agentId: string, copy: WorkingCopy | undefined, label: string): Promise<void> => {
    if (agent === 'vscode') {
        await runCommand(GET_COMMAND, await trackedWorkspace(copy!), { timeoutMs: 900_000, label: `${GET_COMMAND} (${label})`, awaitMessage: GET_DONE_TEXT });
        return;
    }

    await requireExternal(agent, pullArgs(agent, { agentId, projectDirectory: agentRoot }), `${agent} pull for ${label}`);
};

const pushWith = async (agent: Agent, agentRoot: string, agentId: string, copy: WorkingCopy | undefined, label: string, deploymentName?: string): Promise<void> => {
    if (agent === 'vscode') {
        await pushWorkspace(await trackedWorkspace(copy!), label);
        return;
    }

    await requireExternal(agent, pushArgs(agent, { agentId, projectDirectory: agentRoot, deploymentName }), `${agent} push for ${label}`);
};

const publishFromSeed = async (seedPath: string, shape: ShapeDescriptor, value: string, label: string): Promise<void> => {
    const seedWorkspace = await waitForWorkspace(await extensionApi(), seedPath, 120_000);
    await runCommand(GET_COMMAND, seedWorkspace, { timeoutMs: 900_000, label: `${GET_COMMAND} (${label} refresh)`, awaitMessage: GET_DONE_TEXT });

    replaceLine(path.join(seedPath, ...shape.targetRelativePath.split('/')), shape.targetKey, value);
    await pushWorkspace(seedWorkspace, label);
};

const runJourney = async (journey: Interop, shape: ShapeDescriptor, seed: SeededAgent, root: string, afterClone: (agentRoot: string) => void = () => undefined): Promise<void> => {
    const label = `${journey.id} [${shape.id}]`;
    const agentRoot = await cloneWith(journey.clonedBy, root, seed.agentId, seed.displayName, label);
    assertThat(`${journey.clonedBy} produced a workspace`, 'present', fs.existsSync(path.join(agentRoot, '.mcs', 'conn.json')) ? 'present' : 'absent', fs.existsSync(path.join(agentRoot, '.mcs', 'conn.json')));

    const targetPath = path.join(agentRoot, ...shape.targetRelativePath.split('/'));
    assertThat(`${journey.clonedBy} brought down ${shape.targetRelativePath}`, 'present', fs.existsSync(targetPath) ? 'present' : 'absent', fs.existsSync(targetPath));
    afterClone(agentRoot);

    let copy: WorkingCopy | undefined;

    if (journey.syncedBy === 'vscode') {
        const repaired = repairExternalConnection(agentRoot, seed.seedPath);

        if (repaired.length > 0) {
            detail('connection repaired', `${journey.clonedBy} left ${repaired.join(', ')} unset; the extension cannot sync the workspace until they are filled`);
        }

        copy = await adoptExternalClone(agentRoot);
    }

    const remoteFragment = variantFragment(shape, `${journey.id} remote ${settings.suffix}`);
    await publishFromSeed(seed.seedPath, shape, variantLine(shape, `${journey.id} remote ${settings.suffix}`), `${label} seed edit`);
    detail('cloud moved', `${shape.targetRelativePath} → ${remoteFragment}; the clone is now behind, so its pull has something to bring down`);

    let deploymentName: string | undefined;

    if (journey.syncedBy !== 'vscode' && journey.syncedBy !== journey.clonedBy) {
        const register = initArgs(journey.syncedBy, { agentName: seed.displayName, projectDirectory: agentRoot });

        if (register.length > 0) {
            detail('registering', `${journey.syncedBy} did not create this project, so it must adopt it before it can sync`);
            await requireExternal(journey.syncedBy, register, `${journey.syncedBy} init for ${label}`);

            deploymentName = deploymentNameFor(settings.suffix, shape.id);
            detail('deployment', `${deploymentName} — an adopted project has no slot to deploy into until one is created`);
            await requireExternal(journey.syncedBy, deploymentArgs(journey.syncedBy, { projectDirectory: agentRoot, deploymentName }), `${journey.syncedBy} deployment for ${label}`);
        }
    }

    await pullWith(journey.syncedBy, agentRoot, seed.agentId, copy, label);

    assertThat(
        `the pull ${journey.syncedBy} ran brought down the change made after the clone`,
        remoteFragment,
        readLine(targetPath, shape.targetKey).includes(remoteFragment) ? 'present' : 'absent',
        readLine(targetPath, shape.targetKey).includes(remoteFragment));

    const value = variantLine(shape, `${journey.id} ${settings.suffix}`);
    const fragment = variantFragment(shape, `${journey.id} ${settings.suffix}`);
    replaceLine(targetPath, shape.targetKey, value);
    detail('edit', `${shape.targetRelativePath} → ${value}`);

    await pushWith(journey.syncedBy, agentRoot, seed.agentId, copy, label, deploymentName);

    const content = await componentContent(seed.connection, await dataverseToken(seed.connection.DataverseEndpoint), shape.componentName);
    assertThat(`the edit ${journey.syncedBy} pushed reached the cloud`, fragment, content.includes(fragment) ? 'present' : 'absent', content.includes(fragment));
};

const assertReadOnlyComponentsStayInTheCloud = (tool: Agent, agentRoot: string, components: readonly ReadOnlyComponent[]): void => {
    const written = listFiles(agentRoot).filter(file => {
        const text = fs.readFileSync(file, 'utf8');
        return components.some(component => text.includes(component.marker));
    }).map(file => relativePosix(agentRoot, file));
    assertThat(`${tool} wrote no file for the read-only components`, 'none', written.join(', ') || 'none', written.length === 0);

    const recordPath = path.join(agentRoot, READ_ONLY_RECORD);
    const recorded = fs.existsSync(recordPath) ? Object.keys(JSON.parse(fs.readFileSync(recordPath, 'utf8'))).map(id => id.toLowerCase()) : [];
    const unrecorded = components.filter(component => !recorded.includes(component.id.toLowerCase())).map(component => component.schemaName);
    assertThat(`${tool} recorded the read-only components`, 'all recorded', unrecorded.join(', ') || 'all recorded', unrecorded.length === 0);
};

describe('lspE2E group C interop', () => {
    for (const shape of SHAPES) {
        for (const journey of JOURNEYS) {
            if (!runsScenario(shape, journey.id)) {
                continue;
            }

            test(`${journey.id} [${shape.id}] ${journey.name}`, { timeout: 2_400_000 }, async () => {
                await runScenario(journey.id, journey.name, shape, seed => runJourney(journey, shape, seed, path.join(workPathFor(journey.id.toLowerCase()), shape.id)));
            });
        }
    }
});

describe('lspE2E group C read-only components', () => {
    for (const shape of SHAPES) {
        if (!runsScenario(shape, READ_ONLY_SCENARIO.id)) {
            continue;
        }

        test(`${READ_ONLY_SCENARIO.id} [${shape.id}] ${READ_ONLY_SCENARIO.name}`, { timeout: 7_200_000 }, async () => {
            await runScenario(READ_ONLY_SCENARIO.id, READ_ONLY_SCENARIO.name, shape, async seed => {
                const dataverseUrl = seed.connection.DataverseEndpoint;
                const components: ReadOnlyComponent[] = [];
                const injectedStates = async (): Promise<ComponentState[]> =>
                    (await componentStates(seed.connection, await dataverseToken(dataverseUrl))).filter(state => components.some(component => component.id.toLowerCase() === state.id.toLowerCase()));

                try {
                    for (const { schemaName, marker, row } of readOnlyRowsFor(seed)) {
                        const id = await createRow(dataverseUrl, await dataverseToken(dataverseUrl), 'botcomponents', { name: schemaName.split('.').pop(), schemaname: schemaName, 'parentbotid@odata.bind': `/bots(${seed.agentId})`, ...row });
                        recordLedger({ kind: 'dependency', dependencyKind: 'botcomponent', id, name: schemaName, shape: shape.id });
                        components.push({ id, schemaName, marker });
                        detail('injected', `${schemaName} (${id})`);
                    }

                    const before = await injectedStates();
                    const failures: string[] = [];

                    for (const tool of READ_ONLY_TOOLS) {
                        try {
                            await runJourney({ id: `${READ_ONLY_SCENARIO.id} ${tool}`, name: READ_ONLY_SCENARIO.name, clonedBy: tool, syncedBy: tool }, shape, seed, path.join(workPathFor(READ_ONLY_SCENARIO.id.toLowerCase()), shape.id, tool), agentRoot => assertReadOnlyComponentsStayInTheCloud(tool, agentRoot, components));
                        } catch (error) {
                            failures.push(`${tool}: ${(error as Error).message ?? String(error)}`);
                        }
                    }

                    const drift = describeComponentDrift(before, await injectedStates());
                    assertThat('the read-only components are unchanged in the cloud', 'no drift', drift.join(', ') || 'no drift', drift.length === 0);
                    assertThat('vscode, pac and msagent each cloned, pulled and pushed the agent', 'no failures', failures.join(' | ') || 'no failures', failures.length === 0);
                } finally {
                    const removed = await deleteDependencies(dataverseUrl, await dataverseToken(dataverseUrl), components.map(component => ({ kind: 'botcomponent' as const, id: component.id, name: component.schemaName })));
                    detail('removed', [...removed.deleted, ...removed.failed.map(failure => `${failure.name} FAILED ${failure.error}`)].join(', ') || 'nothing');
                }
            });
        });
    }
});
