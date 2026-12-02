import * as vscode from 'vscode';
import { REMOTE_STATE_SCHEME, RemoteFileSystem } from '../sync/remoteFileSystem';
import { registerReadOnlyFileSystem } from '../sync/readOnlyFileSystem';

export const registerRemoteFileSystemProvider = (context: vscode.ExtensionContext) => registerReadOnlyFileSystem(context, REMOTE_STATE_SCHEME, new RemoteFileSystem());