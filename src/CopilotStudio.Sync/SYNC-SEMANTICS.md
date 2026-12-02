# Sync Semantics Reference

> Definitive reference for how each entity type behaves on clone, push, and pull
> in the `CopilotStudio.Sync` shared library.
>
> Source of truth: the `CopilotStudio.Sync` library source code in this directory, cross-checked
> against the project's QA boundary map (19 entity types) and per-entity-type live-test findings
> (maintained outside this repository).

---

## How to read this document

Each entity type gets a section describing three things: where it lives on disk,
how it gets there, and what happens when you push it back. If a flow has a known
behavioral boundary (server silently rejects the change, for instance), the
boundary is stated inline with the flow description — not in a footnote, not in
a caveat appendix.

The audience is a developer who is intelligent but not yet familiar with this
codebase. If you already know how `PvaComponentChangeSet` works, the per-type
sections will be fast reading. If you don't, start with the operations overview.

---

## Document map

The on-disk layout and per-entity-type disk paths are **keyed on `AuthoringShape`** (TDD D19/D20).
Classic and CLI agents share **most** of the sync mechanics and differ mainly in *where* files live.
The one mechanics exception is **connection references**: for CLI they are a per-reference
`.sync.yaml` overlay that participates in the push/pull diff (overlay-on-read, directional delete
detection D32, atomic write ordering D33), whereas the classic flat `connectionreferences.mcs.yml`
is rewritten from the definition and not diffed the same way (see the CLI doc). To avoid one
document straddling both shapes, the layout / entity reference is split by shape:

- **[Classic layout & entity reference](./SYNC-SEMANTICS-CLASSIC.md)** — `AuthoringShape.Classic`
  (`agent.mcs.yml`, `connectionreferences.mcs.yml`, `knowledge/`, `actions/`, `skills/`, …),
  byte-identical to the historical layout.
- **[CLI-layered layout & entity reference](./SYNC-SEMANTICS-CLI.md)** — `AuthoringShape.CliCopilot`
  (the three-layer `behaviors/` · `capabilities/` · `infrastructure/` layout, `settings.mcs.yml`
  as identity, the `agent.sync.yaml` marker, and the `.sync.yaml` connection overlay).

Shape is derived from `settings.mcs.yml` content by `AgentClassifier` (typed `AgentSettings`
presence, with a template-prefix fallback — see the CLI doc; D19/D25); the `agent.sync.yaml` marker
declares the workspace **layout** (D29), not identity. Location is shape-keyed — *not* a one-way classic→CLI conversion; classic stays
byte-identical.

The per-entity-type sections (the "three things: where it lives, how it gets there, what push does"
format) live in the two shape docs above. **This file holds the shape-neutral mechanics shared by
both shapes**: the operations pipeline, hidden state (`.mcs/`), reusable/managed-component
filtering, change detection (except the CLI connection-reference diff — see the CLI doc), and pac
parity gaps. Where the pipeline below shows concrete filenames
it uses the classic layout; see the CLI doc for CLI paths and the marker / connection-overlay /
atomic-write divergences.

---

## Operations overview

### Clone

Entry point: `CloneChangesAsync` (single agent) or `CloneAllAssetsAsync` (agent + component collections).

1. Call Island Control Plane `GetComponentsAsync` with `changeToken: null` to get the full component set.
2. Apply the changeset to an empty `BotDefinition` or `BotComponentCollectionDefinition`.
3. Write hidden state: `.mcs/botdefinition.json` (cloud cache), `.mcs/changetoken.txt`, `.mcs/conn.json`, `.mcs/.gitignore`.
4. Write workspace files: `settings.mcs.yml`, `icon.png`, `agent.mcs.yml`, `connectionreferences.mcs.yml`, `references.mcs.yml`, all component `.mcs.yml` files, environment variables, and workflows.
5. If no `GptComponentMetadata` component exists in the changeset (newly created agent with no metadata), write a default empty `agent.mcs.yml`.
6. For multi-asset clones: second pass calls `ApplyTouchupsAsync` to resolve cross-workspace relative paths in `references.mcs.yml`.

Workflows are fetched from Dataverse separately (`GetWorkflowsAsync`) because they are not part of the Island Control Plane component set. Each workflow produces a `workflows/{name}-{guid}/` directory containing `metadata.yml` and `workflow.json`.

### Pull

Entry point: `PullExistingChangesAsync`.

1. Fetch workflows from Dataverse and merge into the definition.
2. Compute local changes (workspace files vs cloud cache) and remote changes (Island CP with change token).
3. Detect conflicts: components edited both locally and remotely (matching schema names).
4. For each conflict, perform a 3-way merge:
   - YAML content: structural diff/merge via `DiffFinder`/`MergeOutput` with whitespace-insensitive comparison.
   - DisplayName/Description metadata: if local unchanged from original → use remote; if remote unchanged → use local; if both changed → remote wins.
5. Handle BotEntity conflict separately: 3-way merge on settings YAML, then restore non-settings properties (including `IconBase64`) from the remote entity.
6. Filter out components structurally identical to the pre-pull cloud cache snapshot. This prevents silently overwriting local edits when the server returns a full component set instead of just deltas.
7. Download knowledge files (file attachments) from blob storage, max 5 parallel.
8. Update cloud cache, write new change token, write workspace files.

### Push

Entry point: `PushChangesetAsync`.

1. Call Island Control Plane `SaveChangesAsync` with the local changeset. This is atomic: the server receives inserts/updates/deletes and returns confirmation changes with new version numbers and a new change token.
2. Write updated workspace files from the returned changeset, then update the cloud cache and write the change token, so a failure while writing files leaves the cloud cache as it was.
3. Upload knowledge files (file attachments) to blob storage, max 5 parallel.

Workflows are pushed separately via `UpsertWorkflowForAgentAsync`, which reads each `workflows/{name}-{guid}/` folder and calls `UpdateWorkflowAsync` per workflow.

---

## Hidden state (`.mcs/`)

The `.mcs/` directory is the sync system's internal bookkeeping. It is gitignored (`.mcs/.gitignore` contains `*`).

**`conn.json`** — `AgentSyncInfo`: Dataverse endpoint URL, environment ID, account info, agent or component collection ID, solution versions, and (optionally) the Island Control Plane management endpoint. Written once on clone; read on every sync operation.

**`botdefinition.json`** — Cloud cache: the full `DefinitionBase` (including all components, flows, connection references, environment variables) serialized as JSON at the last sync point. Used as the "original" in 3-way merge and as the baseline for local change detection. Updated after every clone, push, and pull.

**`changetoken.txt`** — Opaque delta sync token from the Island Control Plane. Passed to `GetComponentsAsync` to receive only components that changed since the token was issued. A null token requests the full component set (used on clone).

**`.readonly-components.json`** — Read-only record: the IDs and schema names of cloud cache components this version can't read (see Cache-only components). Rewritten from the cloud cache on clone and pull only, and removed when no such component remains. It's written to a temporary file that then replaces the record, so it's never left half written, and a failed write fails the clone or pull. Retarget clears and restores it together with the cloud cache, so a failed retarget rolls both back.

**Legacy migration**: If `botdefinition.json` does not exist but `botdefinition.yml` does (old YAML format), `ReadCloudCacheSnapshot` reads the YAML file instead. New writes always use JSON.

---

## Cache-only components

Some components are never projected to workspace files. The filter (`CacheOnlyComponents.IsCacheOnly` in McsCore, shared by Sync and the language server) matches three cases:

1. **Reuse policy**: `ShareContext.ReusePolicy` is `Private` or `Public` (not `Unknown`).
2. **Managed and non-customizable**: `ManagedProperties.IsManaged == true && IsCustomizable == false`.
3. **No file projection**: `LegacyOrUnknownComponent`, a legacy (pre-V2) or unrecognized component type that the content service could not convert, such as shared Bot Framework Composer components installed by Dynamics 365 solutions; or a component whose root element is an ObjectModel unknown element (`IUnknownBotElement`, such as `UnknownDialogBase` for a dialog kind newer than this version).

These components remain in the cloud cache and in the `DefinitionBase` for ID tracking, but no `.mcs.yml` file is written. Clone, pull, preview, change detection and push skip them: they never appear as changes, are never deleted on either side, and a pull only refreshes their cloud cache entry. This prevents emitting content that the user should not edit and keeps unsupported component types from blocking sync.

**Read-only record**: components in case 3 are recorded in `.mcs/.readonly-components.json`. A recorded component whose file is missing is kept from the cloud cache instead of read as a local delete, so an update that makes its kind readable never pushes a delete. The next pull writes its file from the cloud cache and drops it from the record. Push adds the case 3 components that its save response or a concurrency refresh brings into the cloud cache and keeps every existing entry, so entries whose files haven't been written yet stay protected until that pull; a reattach that replaces the cloud cache without writing workspace files adds its case 3 components the same way. A record that exists but can't be read protects every component: each one whose file is missing is kept instead of deleted, push leaves the record as it is, the next pull writes all of those files (except components copied from a component collection) and rebuilds the record, and Sync reports why through `ISyncProgress`.

**Read-only list and summary**: `IReadOnlyComponentReader` lists the components in case 3 that aren't also in case 1 or 2 (`CacheOnlyComponents.IsListedReadOnly`), with a cause (`Legacy` for component types 0–8, `Unreadable` for a known type whose data failed to parse, `Newer` for a later type or an unknown root kind) and a label: the root's `kind` for an unknown kind, otherwise the environment's componenttype label, read once per environment only when a listed row needs one (`IComponentTypeLabelOperations`; concurrent reads share one request, a failed read is retried next time, and each caller can stop waiting on its own). Without a Dataverse client the list still comes from the local cloud cache, and labels show the type number, as they do when reading the labels fails or times out; cancelling the request still stops the listing. `GetCloudComponentContent` serializes a cached component without resolving a file path. Clone and pull report one summary line through `ISyncProgress` when the list isn't empty, starting with the fixed prefix `Read-only components:` so hosts can always show it; shared and managed, non-customizable components are never counted.

**Local files whose cloud copy can't be read**: a local file whose cloud match (by schema name, ID, the path its cloud copy projects to, or the projection rules of the folder that directly contains it) is in case 3, such as a stale file, a `dialogs/` file guessed by an older version, or a file written by a newer tool, is never pushed. A file that names its schema name in `mcs.metadata` matches only by that name, and a file of a known kind matches only by the schema name its kind and path give it, so a path never ties a file to another component; only files of an unknown kind are matched by path and folder rules. A file whose cloud copy belongs to a component in case 3, such as a file of a skill, is read-only the same way, and push never deletes such a cloud copy. A CLI skill folder (`behaviors/<folder>/`) whose anchor or link names a component in case 3, or that matches one by folder or display name the way a readable skill's folder does when its anchor is deleted, is read-only as a whole, even when the cloud has other readable skills: skill detection never creates a skill for it or scans it for new files, a skill compiled from it is left out of the push, and reading the workspace reports it once, by its anchor or, without one, by its folder. Each one is reported through `ISyncProgress`, and the language server marks it with a Warning that neither push gate counts and reports no ObjectModel diagnostics for it, even when its content compiles. Sync deletes such a file only when its cloud match is deleted in Copilot Studio: the pull or push that applies the delete removes each file that no remaining component owns and that matched the deleted component by the same rules, and for a CLI agent each skill folder (`behaviors/<folder>/`) that the same skill folder rules tie to the deleted component, so a later push can't recreate the component from them. It removes them before it writes the cloud cache, so if removing them fails, the component stays cached and its files stay protected.

**Unreadable cloud cache**: a cloud cache holding a component kind this version doesn't know (`UnknownBotComponentBase`, written by a newer extension, PAC or msagent) has no usable ID or schema name. Every operation that reads the cache stops with `UnreadableCloudCacheException`, which asks the user to update the tool, and leaves the cache untouched. Clone writes a fresh cache and is not affected.

---

## Change detection

Local change detection (`GetLocalChanges`) compares workspace files to the cloud cache:

- **Structural comparison**: `RootElement.Equals(other, NodeComparison.Structural)` after stripping `mcs.metadata`. This ignores formatting differences and YAML comment changes.
- **Metadata comparison**: `DisplayName` and `Description` are compared separately (normalized: trimmed, quotes stripped, line endings unified).
- **Insert**: component exists locally but not in cloud cache.
- **Update**: component exists in both but differs structurally or in metadata.
- **Delete**: component exists in cloud cache but not locally (file was deleted).

File attachment components are excluded from delete detection — deleting a `.mcs.yml` metadata file does not trigger a server-side delete of the knowledge file.

---

## Pac parity gaps

Two confirmed divergences where the shared library (ported from the extension) provides capabilities that pac does not:

1. **Component collections**: The library clones collection contents into sibling workspaces with cross-references. Pac records only the collection schema name.

2. **Environment variable definitions**: The library projects agent-scoped env vars as `environmentvariables/*.mcs.yml`. Pac does not project them.

These are not defects — they are feature gaps in pac that the shared library already handles correctly.
