import * as vscode from 'vscode';
import { LOCAL_STATE_SCHEME, OriginalFileSystem } from '../sync/originalFileSystem';
import { registerReadOnlyFileSystem } from '../sync/readOnlyFileSystem';

export const registerOriginalFileSystemProvider = (context: vscode.ExtensionContext) => registerReadOnlyFileSystem(context, LOCAL_STATE_SCHEME, new OriginalFileSystem());