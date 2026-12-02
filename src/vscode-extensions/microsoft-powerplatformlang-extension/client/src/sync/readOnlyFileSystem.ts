import { Disposable, EventEmitter, ExtensionContext, FileChangeEvent, FileStat, FileSystemProvider, FileType, Uri, workspace } from "vscode";

/** A file system whose files are fetched on demand and can never be written. */
export abstract class ReadOnlyFileSystem implements FileSystemProvider {
    private readonly _onDidChangeFile = new EventEmitter<FileChangeEvent[]>();
    readonly onDidChangeFile = this._onDidChangeFile.event;

    watch(): Disposable { return new Disposable(() => undefined); }

    async stat(): Promise<FileStat> {
        return {
            type: FileType.File,
            ctime: 0,
            mtime: Date.now(),
            size: 0
        };
    }

    abstract readFile(uri: Uri): Promise<Uint8Array>;

    readDirectory(): Promise<[string, FileType][]> { throw new Error("Not implemented"); }
    createDirectory(): void { throw new Error("Not implemented"); }
    writeFile(): void { throw new Error("Not implemented"); }
    delete(): void { throw new Error("Not implemented"); }
    rename(): void { throw new Error("Not implemented"); }

    /**
     * Tells VS Code that documents of this file system changed or were deleted.
     * @param changes The changed or deleted documents.
     */
    reportChanges(changes: FileChangeEvent[]): void {
        if (changes.length > 0) {
            this._onDidChangeFile.fire(changes);
        }
    }
}

/**
 * Registers a read-only file system for a URI scheme.
 * @param context The extension context that owns the registration.
 * @param scheme The URI scheme the file system serves.
 * @param fileSystem The file system to register.
 */
export const registerReadOnlyFileSystem = (context: ExtensionContext, scheme: string, fileSystem: ReadOnlyFileSystem): void => {
    context.subscriptions.push(workspace.registerFileSystemProvider(scheme, fileSystem, { isReadonly: true }));
};
