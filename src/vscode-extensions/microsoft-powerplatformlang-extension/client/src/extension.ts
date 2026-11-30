// The module 'vscode' contains the VS Code extensibility API
// Import the module and reference it with the alias vscode in your code below
import * as vscode from 'vscode';
import { randomUUID } from "node:crypto";
import lspClientService from './services/lspClient';
import logger from './services/logger';
import { TelemetryEventsKeys } from './constants';
import { configureTreeView } from './clone/tree';
import { initializeAgentDirectoryHandler } from './clone/agentDirectory';
import { initializeWorkspaceManager } from './sync/workspaceManager';
import { initializeReadOnlyComponents } from './readOnlyComponents/readOnlyComponents';
import { initializeWorkspaceScm } from './sync/workspaceScm';
import { initializeAgentChangesTree } from './sync/agentChangesTreeProvider';
import { addWorkspaceChangeSubscription, getAllWorkspaces } from './sync/localWorkspaces';
import { readLocalChanges, readRemoteChanges } from './sync/changeQueries';
import { initializeVirtualKnowledgeTree } from './knowledgeFiles/virtualKnowledgeFile';
import { registerCloneAgentCommand } from './commands/cloneAgent';
import { registerCloneStandaloneWorkflowCommand } from './commands/cloneStandaloneWorkflow';
import { registerCreateStandaloneWorkflowCommand } from './commands/createStandaloneWorkflow';
import { registerDeleteStandaloneWorkflowCommand } from './commands/deleteStandaloneWorkflow';
import { registerSessionInfoCommand } from './commands/sessionInfo';
import { registerReportIssueCommand } from './commands/reportIssue';
import { registerOpenKnowledgeFileCommand } from './commands/openKnowledgeFile';
import { registerResetAccountCommand } from './commands/resetAccount';
import { registerSyncCommands } from './commands/syncWorkspace';
import { registerDiscardChangesCommand } from './commands/discardChanges';
import { registerReattachAgentCommand } from './commands/reattachAgent';
import { registerManageConnectionsCommand, registerDeclareConnectionReferenceCommand } from './commands/manageConnections';
import { registerCreateGlobalVariableCommand } from './commands/createGlobalVariable';
import { registerConnectionReferenceQuickFix } from './connections/connectionDiagnostics';
import { registerAddConnectionReferenceCommand } from './connections/addConnectionReferenceCommand';
import { registerTelemetrySettingsListeners } from './services/telemetry';
import { registerAgentStatusBar } from './services/agentStatusBar';
import { maybeOpenFileFromPostOpen } from './startup/postOpen';
import { registerSignInCommand } from './commands/signIn';
import { registerAuthStateRecovery } from './clients/account';
import { registerOriginalFileSystemProvider } from './commands/originalFileSystemProvider';
import { registerRemoteFileSystemProvider } from './commands/remoteFileSystemProvider';
import { initializeWorkflowFeatures } from './workflows';
import { initializeWorkflowVisualization } from './workflowVisualization';

// This method is called when your extension is activated
// Your extension is activated the very first time the command is executed
export async function activate(context: vscode.ExtensionContext) {
  const sessionId = randomUUID();
  const isDebugging = process.env.VSCODE_DEBUG === 'true';

  // Logger includes the sessionId and shows a message in the VS Code UI.
  logger.initialize(context, sessionId);
  logger.logInfo(TelemetryEventsKeys.CopilotStudioStart, undefined, { message: 'Copilot Studio Extension is starting' });

  // Register commands and features that do not depend on the LSP client
  registerSignInCommand(context);
  registerResetAccountCommand(context);
  registerReportIssueCommand(context, sessionId);
  context.subscriptions.push(registerAuthStateRecovery());

  // Create output channel for LSP logs.
  // Using `createLogOutputChannel` gives each line a timestamp and a color-coded
  // [error]/[warning]/[info] prefix.
  const outputChannel = vscode.window.createOutputChannel("Copilot Studio Language Server", { log: true });
  logger.setOutputChannel(outputChannel);
  if (isDebugging) {
    outputChannel.show();
  }

  // Initialize and start LSP client
  try {
    await lspClientService.initializeAndStart(context, outputChannel, sessionId);
  } catch (error) {
    return;
  }

  // Register commands and features that depend on the LSP client
  registerTelemetrySettingsListeners(context);
  initializeAgentDirectoryHandler(context);
  registerOriginalFileSystemProvider(context);
  registerRemoteFileSystemProvider(context);
  configureTreeView(context);
  initializeWorkspaceManager(context);
  initializeReadOnlyComponents(context);
  initializeWorkspaceScm(context);
  initializeAgentChangesTree(context);
  initializeVirtualKnowledgeTree(context);
  registerSyncCommands(context);
  registerDiscardChangesCommand(context);
  registerCloneAgentCommand(context);
  registerCloneStandaloneWorkflowCommand(context);
  registerCreateStandaloneWorkflowCommand(context);
  registerDeleteStandaloneWorkflowCommand(context);
  registerSessionInfoCommand(context, sessionId);
  registerOpenKnowledgeFileCommand(context);
  registerReattachAgentCommand(context);
  registerManageConnectionsCommand(context);
  registerDeclareConnectionReferenceCommand(context);
  registerCreateGlobalVariableCommand(context);
  registerConnectionReferenceQuickFix(context);
  registerAddConnectionReferenceCommand(context);
  registerAgentStatusBar(context);
  initializeWorkflowFeatures(context);
  initializeWorkflowVisualization(context);

  // We use a post-window-reload instruction to open the cloned agent file
  // after the workspace has been added to the window.
  // This is a one-shot operation, so we just fire-and-forget here.
  void maybeOpenFileFromPostOpen(context)
    .catch(error => {
      logger.logWarning(TelemetryEventsKeys.PostOpenError, undefined, {
        message: 'Post-open file logic failed',
        error,
      });
    });

  // expose test-friendly API
  return {
    addWorkspaceChangeSubscription,
    getAllWorkspaces,
    readLocalChanges,
    readRemoteChanges
  };
}

// This method is called when your extension is deactivated
export async function deactivate() {
  await lspClientService.dispose();
}
