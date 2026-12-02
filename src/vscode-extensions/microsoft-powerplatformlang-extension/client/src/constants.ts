export const LspMethods = {
  AGENT_DIRECTORY_CHANGE: "powerplatformls/onAgentDirectoryChange",
  CLONE_AGENT: "powerplatformls/cloneAgent",
  DISCARD_LOCAL_CHANGES: "powerplatformls/discardLocalChanges",
  GET_AGENT: "powerplatformls/getAgent",
  GET_CACHED_FILE: "powerplatformls/getCachedFile",
  GET_ENVIRONMENT: "powerplatformls/getEnvironment",
  GET_LOCAL_CHANGES: "powerplatformls/getLocalChanges",
  GET_REMOTE_CHANGES: "powerplatformls/getRemoteChanges",
  GET_REMOTE_FILE: "powerplatformls/getRemoteFile",
  GET_WORKSPACE_DETAILS: "powerplatformls/getWorkspaceDetails",
  IDENTIFY_AGENT: "powerplatformls/identifyAgent",
  LIST_AGENTS: "powerplatformls/listAgents",
  LIST_KNOWLEDGE_FILES: "powerplatformls/listKnowledgeFiles",
  LIST_READ_ONLY_COMPONENTS: "powerplatformls/listReadOnlyComponents",
  GET_READ_ONLY_COMPONENT: "powerplatformls/getReadOnlyComponent",
  DOWNLOAD_KNOWLEDGE_FILES: "powerplatformls/downloadKnowledgeFiles",
  UPLOAD_KNOWLEDGE_FILES: "powerplatformls/uploadKnowledgeFiles",
  LIST_ENVIRONMENTS: "powerplatformls/listEnvironments",
  LIST_WORKSPACES: "workspace/listWorkspaces",
  REATTACH_AGENT: "powerplatformls/reattachAgent",
  FINALIZE_RETARGET: "powerplatformls/finalizeRetarget",
  SYNC_PULL: "powerplatformls/syncPull",
  SYNC_PUSH: "powerplatformls/syncPush",
  LIST_AGENT_CONNECTIONS: "powerplatformls/listAgentConnections",
  APPLY_CONNECTION_BINDINGS: "powerplatformls/applyConnectionBindings",
  LIST_WORKFLOW_STATUS: "powerplatformls/listWorkflowStatus",
  SET_WORKFLOW_STATES: "powerplatformls/setWorkflowStates",
  DECLARE_CONNECTION_REFERENCES: "powerplatformls/declareConnectionReferences",
  REMOVE_CONNECTION_REFERENCE: "powerplatformls/removeConnectionReference",
  LIST_CONNECTORS: "powerplatformls/listConnectors",
  CREATE_CONNECTION_REFERENCE: "powerplatformls/createConnectionReference",
  LIST_STANDALONE_WORKFLOWS: "powerplatformls/listStandaloneWorkflows",
  CLONE_STANDALONE_WORKFLOW: "powerplatformls/cloneStandaloneWorkflow",
  CREATE_STANDALONE_WORKFLOW: "powerplatformls/createStandaloneWorkflow",
  DELETE_STANDALONE_WORKFLOW: "powerplatformls/deleteStandaloneWorkflow",
  GET_STANDALONE_WORKFLOW_AGENT_USE: "powerplatformls/getStandaloneWorkflowAgentUse",
} as const;

export enum CoreServicesClusterCategory {
  Exp = 0,
  Dev = 1,
  Test = 2,
  Preprod = 3,
  FirstRelease = 4,
  Prod = 5,
  Gov = 6,
  High = 7,
  DoD = 8,
  Mooncake = 9,
  Ex = 10,
  Rx = 11,
  Prv = 12,
  Local = 13,
  GovFR = 14
}

export const DefaultCoreServicesClusterCategory = CoreServicesClusterCategory.Prod;

export const DEFAULT_DOTNET_VERSION = "8.0";

export const TELEMETRY_CONNECTION_STRING = "InstrumentationKey=97d065e0-07ee-4d5c-952d-0e03ae8fc0d3;IngestionEndpoint=https://westus-0.in.applicationinsights.azure.com/;LiveEndpoint=https://westus.livediagnostics.monitor.azure.com/;ApplicationId=d701ad1c-902d-4151-b350-3194b11daa36";

export const TelemetryEventsKeys = {
  CopilotStudioStart: "CopilotStudioStart",
  LanguageServerInfo: "LanguageServerInfo",
  LanguageServerError: "LanguageServerError",
  CloneAgentClick: "CloneAgentClick",
  CloneAgentCancel: "CloneAgentCancel",
  CloneAgentSuccess: "CloneAgentSuccess",
  CloneAgentError: "CloneAgentError",
  UnixPlatformError: "UnixPlatformError",
  ResetAccountError: "ResetAccountError",
  SwitchAccountClick: "SwitchAccountClick",
  SwitchAccountSuccess: "SwitchAccountSuccess",
  SwitchAccountCancel: "SwitchAccountCancel",
  SwitchAccountError: "SwitchAccountError",
  RefreshAgentsClick: "RefreshAgentsClick",
  RefreshAgentsSuccess: "RefreshAgentsSuccess",
  RefreshAgentsError: "RefreshAgentsError",
  SignInError: "SignInError",
  RefreshKnowledgeFilesClick: "RefreshKnowledgeFilesClick",
  RefreshKnowledgeFilesSuccess: "RefreshKnowledgeFilesSuccess",
  RefreshKnowledgeFilesError: "RefreshKnowledgeFilesError",
  DownloadKnowledgeFileClick: "DownloadKnowledgeFileClick",
  DownloadKnowledgeFileSuccess: "DownloadKnowledgeFileSuccess",
  DownloadKnowledgeFileError: "DownloadKnowledgeFileError",
  VirtualKnowledgeFileError: "VirtualKnowledgeFileError",
  ReadOnlyComponentsChanged: "ReadOnlyComponentsChanged",
  ReadOnlyComponentsError: "ReadOnlyComponentsError",
  UploadKnowledgeFileSuccess: "UploadKnowledgeFileSuccess",
  OpenKnowledgeFileError: "OpenKnowledgeFileError",
  SyncWorkspaceClick: "SyncWorkspaceClick",
  SyncWorkspaceCancel: "SyncWorkspaceCancel",
  SyncWorkspaceSuccess: "SyncWorkspaceSuccess",
  SyncWorkspaceWarning: "SyncWorkspaceWarning",
  SyncWorkspaceError: "SyncWorkspaceError",
  GetRemoteFileError: "GetRemoteFileError",
  GetLocalFileError: "GetLocalFileError",
  ReattachAgentClick: "ReattachAgentClick",
  ReattachAgentSuccess: "ReattachAgentSuccess",
  ReattachAgentWarning: "ReattachAgentWarning",
  ReattachAgentError: "ReattachAgentError",
  ConnectionCreationInfo: "ConnectionCreationInfo",
  ConnectionCreationError: "ConnectionCreationError",
  LoadDeploymentsInfo: "LoadDeploymentsInfo",
  LoadDeploymentsError: "LoadDeploymentsError",
  PostOpenInstruction: "PostOpenInstruction",
  PostOpenError: "PostOpenError",
  LoadEnvironmentError: "LoadEnvironmentError",
  LoadEnvironmentSuccess: "LoadEnvironmentSuccess",
  LoadAgentsSuccess: "LoadAgentsSuccess",
  LoadAgentsError: "LoadAgentsError",
  LoadStandaloneWorkflowsSuccess: "LoadStandaloneWorkflowsSuccess",
  LoadStandaloneWorkflowsError: "LoadStandaloneWorkflowsError",
  WorkflowFocusNodeError: "WorkflowFocusNodeError",
  WorkflowEditEmbeddedJsonError: "WorkflowEditEmbeddedJsonError",
  WorkflowVisualizeClick: "WorkflowVisualizeClick",
  WorkflowVisualizeSuccess: "WorkflowVisualizeSuccess",
  WorkflowVisualizeError: "WorkflowVisualizeError",
  AuthPromptSuppressed: "AuthPromptSuppressed",
} as const;

export type TelemetryEventType = typeof TelemetryEventsKeys[keyof typeof TelemetryEventsKeys];

export const KnowledgeFileChangeKind = 'FileAttachmentComponent';

export function isKnowledgeFileChangeKind(changeKind: string): boolean {
  return changeKind === KnowledgeFileChangeKind;
}

export const CustomConnectorSchemaNamePrefix = 'Mcs.Connector.';

export const AIPromptSchemaNamePrefix = 'Mcs.AIPrompt.';

export const CustomConnectorIconSchemaNameSuffix = '.iconblob';

export const CustomConnectorIconFileExtension = '.png';

const GuidLength = 36;

export function isConnectorOrPromptSchemaName(schemaName: string): boolean {
  return schemaName.startsWith(CustomConnectorSchemaNamePrefix) || schemaName.startsWith(AIPromptSchemaNamePrefix);
}

export function getConnectorOrPromptAssetSchemaName(schemaName: string): string {
  const prefix = [CustomConnectorSchemaNamePrefix, AIPromptSchemaNamePrefix].find(candidate => schemaName.startsWith(candidate));
  return prefix === undefined ? schemaName : schemaName.slice(0, prefix.length + GuidLength);
}

export function isConnectorIconSchemaName(schemaName: string): boolean {
  return schemaName.startsWith(CustomConnectorSchemaNamePrefix) && schemaName.endsWith(CustomConnectorIconSchemaNameSuffix);
}

export enum LogLevel {
  Info = 'Info',
  Warning = 'Warning',
  Error = 'Error'
}
