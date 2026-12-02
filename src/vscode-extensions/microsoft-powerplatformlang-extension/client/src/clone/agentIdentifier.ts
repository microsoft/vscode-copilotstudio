import { CoreServicesClusterCategory, DefaultCoreServicesClusterCategory } from "../constants";
import { AgentIdentifier} from "../types";

const portalUriRegex = new RegExp(
    /(?:https:\/\/)?(?:copilotstudio\.)(?<realm>\w+)?\.?microsoft\.com\/environments\/(?<environmentId>[\w-]+)(?:\/(?:bots|agents)\/)?(?<botId>[\w-]+)?/i
);

const realmToClusterCategory: Record<string, CoreServicesClusterCategory> = {
    "preview": CoreServicesClusterCategory.FirstRelease,
    "preprod": CoreServicesClusterCategory.Preprod,
    "test": CoreServicesClusterCategory.Test,
};

const portalHostByClusterCategory = new Map<CoreServicesClusterCategory, string>([
    [DefaultCoreServicesClusterCategory, "copilotstudio.microsoft.com"],
    ...Object.entries(realmToClusterCategory).map(([realm, clusterCategory]): [CoreServicesClusterCategory, string] => [clusterCategory, `copilotstudio.${realm}.microsoft.com`]),
    [CoreServicesClusterCategory.Gov, "gcc.powerva.microsoft.us"],
    [CoreServicesClusterCategory.High, "high.powerva.microsoft.us"],
]);

/**
 * Builds the Copilot Studio portal URL of an agent, or undefined when its cluster has no known portal.
 * @param agentIdentifier The agent, its environment and its cluster.
 */
export function buildAgentPortalUrl(agentIdentifier: AgentIdentifier): string | undefined {
    const host = portalHostByClusterCategory.get(agentIdentifier.clusterCategory);
    return host && agentIdentifier.agentId ? `https://${host}/environments/${agentIdentifier.environmentId}/agents/${agentIdentifier.agentId}` : undefined;
}

export function tryGetAgentIdentifier(portalUri: string): AgentIdentifier | null {
    const trimmed = portalUri.trim();
    const match = portalUriRegex.exec(trimmed);
    if (match) {
        // Access groups by index based on the regex capture order
        const realm = match[1]; // First capture group is the realm
        let clusterCategory = realmToClusterCategory[realm] || DefaultCoreServicesClusterCategory;

        const environmentId = match[2]; // Second capture group is environmentId
        let agentId: string | undefined = match[3] || undefined; // Third capture group is botId

        return {
            environmentId,
            agentId,
            clusterCategory
        };
    } else {
        return null;
    }
}
