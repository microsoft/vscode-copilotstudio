import { blankToUndefined } from './genericUtils';

const DATAVERSE_HOST_PATTERN = /^(?:[a-z0-9-]+\.)+(?:crmtest\.dynamics\.com|crm\d*\.(?:dynamics\.com|dynamics\.cn|microsoftdynamics\.us|appsplatform\.us|dynamics\.microsoft\.us|dynamics\.eaglex\.ic\.gov|dynamics\.microsoft\.scloud))$/;

const AGENT_MANAGEMENT_HOST_PATTERN = /^(?:[a-z0-9-]+\.)*island\.(?:powerapps\.com|powerapps\.us|powerapps\.cn|appsplatform\.us)$/;

const REATTACH_REMEDY = "Run 'Copilot Studio: Reattach' on the agent to connect it, and the component collections it references, to its environment again.";

export const UNTRUSTED_ENDPOINT_MESSAGE = `The agent's Dataverse or Copilot Studio endpoint is not a trusted Microsoft host, so no access token was requested for it. ${REATTACH_REMEDY}`;

export const MISSING_DATAVERSE_ENDPOINT_MESSAGE = `The agent's Dataverse endpoint is missing, so no access token was requested. ${REATTACH_REMEDY}`;

export type EndpointRefusal = 'missing-dataverse-endpoint' | 'untrusted-endpoint';

const ENDPOINT_REFUSAL_MESSAGES: Record<EndpointRefusal, string> = {
  'missing-dataverse-endpoint': MISSING_DATAVERSE_ENDPOINT_MESSAGE,
  'untrusted-endpoint': UNTRUSTED_ENDPOINT_MESSAGE,
};

/** Thrown when no access token may be requested because an endpoint is missing or not a trusted Microsoft host. */
export class UntrustedEndpointError extends Error {
  public constructor(public readonly refusal: EndpointRefusal) {
    super(ENDPOINT_REFUSAL_MESSAGES[refusal]);
    this.name = 'UntrustedEndpointError';
  }
}

const trustedHostOf = (endpoint: string | undefined): string => {
  try {
    const url = new URL(endpoint ?? '');
    return url.protocol === 'https:' && !url.username && !url.password && !url.port ? url.hostname.replace(/\.$/, '') : '';
  } catch {
    return '';
  }
};

/** Returns whether the endpoint is an HTTPS Dataverse organization host that may receive an access token. */
export const isTrustedDataverseEndpoint = (endpoint: string | undefined): boolean => DATAVERSE_HOST_PATTERN.test(trustedHostOf(endpoint));

/** Returns whether the endpoint is an HTTPS Copilot Studio agent management host that may receive an access token. */
export const isTrustedAgentManagementEndpoint = (endpoint: string | undefined): boolean => AGENT_MANAGEMENT_HOST_PATTERN.test(trustedHostOf(endpoint));

/** Returns why no access token may be requested, or undefined when the Dataverse endpoint is trusted and the agent management endpoint is blank or trusted. */
export const getEndpointRefusal = (dataverseEndpoint: string | undefined, agentManagementEndpoint: string | undefined): EndpointRefusal | undefined => {
  if (!blankToUndefined(dataverseEndpoint)) {
    return 'missing-dataverse-endpoint';
  }

  const agentManagement = blankToUndefined(agentManagementEndpoint);
  return isTrustedDataverseEndpoint(dataverseEndpoint) && (!agentManagement || isTrustedAgentManagementEndpoint(agentManagement)) ? undefined : 'untrusted-endpoint';
};

/** Returns the message that tells the user why no access token was requested and how to repair the connection. */
export const describeEndpointRefusal = (refusal: EndpointRefusal): string => ENDPOINT_REFUSAL_MESSAGES[refusal];

/** Throws an UntrustedEndpointError unless the Dataverse endpoint is trusted and the agent management endpoint is blank or trusted. */
export const assertTrustedEndpoints = (dataverseEndpoint: string | undefined, agentManagementEndpoint: string | undefined): void => {
  const refusal = getEndpointRefusal(dataverseEndpoint, agentManagementEndpoint);
  if (refusal) {
    throw new UntrustedEndpointError(refusal);
  }
};
