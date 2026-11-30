import { Uri } from "vscode";
import { GetFileRequest, GetFileResponse } from "../types";
import { getWorkspaceByUri } from "./localWorkspaces";
import { lspClient } from "../services/lspClient";
import { LspMethods, TelemetryEventsKeys } from "../constants";
import logger, { formatPii, PiiRedactionType } from "../services/logger";
import { toFileBytes, toSchemaName } from "./virtualFilePath";
import { ReadOnlyFileSystem } from "./readOnlyFileSystem";

export const LOCAL_STATE_SCHEME = "mcs";

export class OriginalFileSystem extends ReadOnlyFileSystem {
    async readFile(uri: Uri): Promise<Uint8Array> {
        let agentName: string | undefined;
        try {
            const workspace = getWorkspaceByUri(uri);
            if (!workspace) {
                logger.logError(TelemetryEventsKeys.GetLocalFileError, undefined, {
                    message: `Error fetching file: could not locate workspace for file ${formatPii(String(uri), PiiRedactionType.FileUri)}`
                });
                return new Uint8Array();
            }
            agentName = workspace.displayName;

            const { workspaceUri } = workspace;
            const schemaName = toSchemaName("Local Cache", uri.path);

            const request: GetFileRequest = { workspaceUri, schemaName };
            const result = await lspClient.sendRequest<GetFileResponse>(LspMethods.GET_CACHED_FILE, request);

            return toFileBytes(schemaName, result.content);
        } catch (error) {
            logger.logError(TelemetryEventsKeys.GetLocalFileError, 'Error fetching file', { error });
            return new Uint8Array();
        }
    }
}