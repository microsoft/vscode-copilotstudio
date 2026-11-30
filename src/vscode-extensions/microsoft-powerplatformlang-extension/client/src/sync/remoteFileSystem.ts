import { Uri } from "vscode";
import { RemoteFileRequest, GetFileResponse } from '../types';
import { findWorkspaceForUri, tryRepairAgentManagementEndpoint } from './localWorkspaces';
import { lspClient, buildLspRequestPayload } from "../services/lspClient";
import { LspMethods, TelemetryEventsKeys } from "../constants";
import logger, { formatPii, PiiRedactionType } from "../services/logger";
import { toFileBytes, toSchemaName } from "./virtualFilePath";
import { ReadOnlyFileSystem } from "./readOnlyFileSystem";

export const REMOTE_STATE_SCHEME = 'mcs-remote';

export class RemoteFileSystem extends ReadOnlyFileSystem {
    async readFile(uri: Uri): Promise<Uint8Array> {
        let agentName: string | undefined;
        try {
            const workspace = findWorkspaceForUri(uri.query);
            if (!workspace) {
                logger.logError(TelemetryEventsKeys.GetRemoteFileError, undefined, {
                    message: `Error fetching file: could not locate workspace for file ${formatPii(String(uri), PiiRedactionType.FileUri)}`,
                });
                return new Uint8Array();
            }
            agentName = workspace.displayName;

            const { syncInfo, workspaceUri } = workspace;
            if (!syncInfo) {
                logger.logError(TelemetryEventsKeys.GetRemoteFileError, `Error fetching file: connection file .mcs::conn.json is missing, please clone again.`);
                return new Uint8Array();
            }

            // Defensive repair for the active remote-file path.
            if (!syncInfo.agentManagementEndpoint) {
                await tryRepairAgentManagementEndpoint(syncInfo, workspaceUri);
            }

            const schemaName = toSchemaName("Remote", uri.path);

            const request: RemoteFileRequest = {
                ...(await buildLspRequestPayload(syncInfo)),
                schemaName: schemaName,
                workspaceUri
            };

            const result = await lspClient.sendRequest<GetFileResponse>(LspMethods.GET_REMOTE_FILE, request);
            return toFileBytes(schemaName, result.content);
        } catch (error) {
            logger.logError(TelemetryEventsKeys.GetRemoteFileError, 'Error fetching file', { error });
            return new Uint8Array();
        }
    }
}