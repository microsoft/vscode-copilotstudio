# Sync Semantics Reference

> How the `CopilotStudio.Sync` library lays a Copilot Studio agent out on disk and keeps it in
> step with the cloud: workspace kinds, file types, naming, the clone, pull and push pipeline,
> hidden state, read-only components, change detection, and merge. The folder-by-folder file
> inventories are split by agent shape.
>
> Source of truth is the code in this directory and in `CopilotStudio.McsCore`. Update these
> documents in the same change as the behavior they describe (see
> [Keeping these documents current](#keeping-these-documents-current)).

---

## Document map

| Document | Covers |
|---|---|
| This file | The shared mechanics: workspace kinds, the tools that share the layout (VS Code extension, pac, msagent), file types, `mcs.metadata`, naming, operations, `.mcs/` hidden state, read-only components, change detection, merge and conflicts, and standalone workflow projects. |
| [SYNC-SEMANTICS-CLI.md](./SYNC-SEMANTICS-CLI.md) | The complete CLI agent layout: `settings.mcs.yml` as identity, the `agent.sync.yaml` marker, `behaviors/`, `capabilities/`, `hooks/` and `infrastructure/connections/`. |
| [SYNC-SEMANTICS-CLASSIC.md](./SYNC-SEMANTICS-CLASSIC.md) | The classic agent and component collection layout, with a per-element reference. |

Classic and CLI agents share most of the sync mechanics and differ mainly in where files live. The
disk path of each element is keyed on the agent's `AuthoringShape`: the CLI rules
(`LspProjection.CliRules`) are consulted only for CLI agents, so the classic layout stays
byte-identical. A few mechanics also differ for CLI agents: connection references are one
`.sync.yaml` file per reference and are diffed on push and pull (the classic
`connectionreferences.mcs.yml` is rewritten from the definition and not diffed); new local files
are picked up only in the CLI folders; skill folders become skills; `settings.mcs.yml` must keep
the cloud's schema name; and clone writes no default `agent.mcs.yml`. The
[CLI reference](./SYNC-SEMANTICS-CLI.md#classic-and-cli-differences) lists them.

---

## Workspace kinds

| Kind | Recognized by | Layout |
|---|---|---|
| Classic agent | `settings.mcs.yml` whose entity has no `agentSettings` and no `cliagent-` template | [classic](./SYNC-SEMANTICS-CLASSIC.md) |
| CLI agent | `settings.mcs.yml` whose entity has `agentSettings` or a `cliagent-` template | [CLI](./SYNC-SEMANTICS-CLI.md) |
| Component collection | `collection.mcs.yml` | the classic folders, since a collection has no entity |
| Standalone workflow project | `workflow.sync.yaml` | [below](#standalone-workflow-projects) |

`settings.mcs.yml`, `agent.mcs.yml` or `collection.mcs.yml` (or their `.mcs.yaml` forms) at the
root make a folder an agent or collection project, which takes precedence over
`workflow.sync.yaml` (`WorkspaceClassifier`). How the shape is read from the entity is described
in the [CLI reference](./SYNC-SEMANTICS-CLI.md#how-a-cli-agent-is-detected). Push and reattach
refuse a workspace whose shape isn't recognized (`AuthoringSupportGate`); clone and pull stay
available.

---

## Tools that share this layout

The VS Code extension, the pac CLI and msagent all read and write agent workspaces in this
layout, so a workspace cloned by one tool can be pulled and pushed by another. In the extension,
clone is the Clone Agent command and pull and push are Get and Apply in the Agent Changes view.
The extension's real-tenant interop suite, under
`src/vscode-extensions/microsoft-powerplatformlang-extension/client/src/tests/ui/`, drives pac and
msagent with these commands (`lib/external.ts`):

```
pac copilot clone --bot <agent id> --environment <environment id> --output-dir <folder> --display-name <name>
pac copilot pull --project-dir <folder>
pac copilot push --project-dir <folder>

msagent agent create --agent-type MCSAgent --project <folder> --environment-id <environment id> --mcs-clone-agent-id <agent id> --mcs-clone-environment-id <environment id> --non-interactive
msagent agent pull --project <folder> --non-interactive
msagent agent deploy --project <folder> [--deployment-name <name>] --overwrite --non-interactive
```

- msagent has to adopt a workspace it didn't create before it can sync it:
  `msagent agent init --agent-type MCSAgent --agent-name <name> --mcs-agent-source <folder> --non-interactive`,
  then `msagent deployment create --project <folder> --deployment-name <name> --deployment-type dev --non-interactive`.
  pac needs no adoption step.
- pac and msagent can leave `.mcs/conn.json` fields unset that the extension needs, and the
  extension can't sync such a workspace until they're filled. The interop suite copies them from
  a workspace the extension cloned (`repairExternalConnection`).
- All three write no files for components this version can't read, record them in
  `.mcs/.readonly-components.json`, and leave them in the cloud (see
  [Cache-only components](#cache-only-components)).
- A cloud cache written by a newer version of any of the three can stop an older one; see
  "Unreadable cloud cache" under [Cache-only components](#cache-only-components).

The interop suite (`npm run test:ui:interop`, `scenarios/groupC.test.ts`) runs each scenario for a
classic agent and a CLI agent; standalone workflow projects aren't covered:

| Scenario | Journey |
|---|---|
| C-01 | cloned by pac, pulled and pushed by VS Code |
| C-02 | cloned by msagent, pulled and pushed by VS Code |
| C-03 | cloned by VS Code, pulled and pushed by msagent |
| C-04 | cloned by VS Code, pulled and pushed by pac |
| C-05 | legacy and newer-kind components stay read-only in VS Code, pac and msagent |

---

## File types

| File | Format | Used by | Meaning |
|---|---|---|---|
| `*.mcs.yml` | YAML read and written by the ObjectModel serializer (`CodeSerializer`), after `McsYamlValidator` rejects malformed files | sync, language server | An agent file: a component (with a `kind`), the agent entity (`settings.mcs.yml`), a collection, collection or connection references, or an environment variable. The language server also accepts `.mcs.yaml`. |
| `*.sync.yaml` | generic YAML, never parsed as an agent file | sync | A sync overlay: `agent.sync.yaml` (layout marker), `workflow.sync.yaml` (standalone workflow marker) or `infrastructure/connections/*.sync.yaml` (connection references). |
| `SKILL.md` | Markdown with YAML front matter | sync | A CLI skill's instructions. |
| `workflow.json` | JSON | sync | A cloud flow definition. |
| `prompt.json` | JSON | sync | An AI Builder prompt definition. |
| `metadata.yml` | YAML; JSON for connectors | sync | The Dataverse record of the flow, prompt or connector beside it. |
| `openapidefinition.json`, `connectionparameters.json`, `policytemplateinstances.json`, `iconblob.png` | JSON, PNG | sync | The parts of a custom connector. |
| `icon.png` | PNG | sync, language server | The agent icon. |
| knowledge and skill files | any | sync | Uploaded file content, named by its display name. |
| `.mcs/*` | JSON, YAML, text | sync | [Hidden sync state](#hidden-state-mcs). |
| `*.fx1` | Power Fx | language server | Power Fx documents opened for editing; never synced. |
| other `*.yml` and `*.yaml` | YAML | language server | Generic YAML editing support; never synced. |

### The `mcs.metadata` header

A component file can start with an `mcs.metadata` block that carries what the component row
stores outside its YAML body:

| Key | Meaning |
|---|---|
| `componentName` | The display name. |
| `description` | The description. |
| `schemaName` | The schema name. Written for files under `behaviors/` and for sub-agent `agent.mcs.yml` files, where it ties the file to its component wherever the file sits. |
| `bundle` | A packaged CLI skill's bundle schema name. |
| `manifestSchemaName` | The schema name of a packaged CLI skill's `SKILL.md`. |

The block is stripped before content is compared or uploaded (`WithoutMcsMetadata`); display name
and description are compared on their own. When pull can't merge a display name or description,
the block holds both values between conflict markers.

### Naming: schema names and paths

- A component's schema name is `{agent schema name}{infix}{short name}` and its file is
  `{sub-agent folder}{folder}{short name}.mcs.yml`. The shape documents list each element's
  infix and folder. Reading a file reverses this: the folder and `kind` give the element type,
  which gives the infix.
- A schema name that doesn't start with the agent's schema name, such as a component from another
  agent or a collection, keeps the full schema name as its file name
  (`topics/otherbot.topic.Shared.mcs.yml`). A file name that already contains its infix is read as
  a full schema name.
- A schema name without its element's infix, as Copilot Studio gives some components, also keeps
  the full schema name: a knowledge source named `{bot}.topic.Book2xlsx_…` is written as
  `knowledge/{bot}.topic.Book2xlsx_….mcs.yml`, and a global variable named
  `{bot}.GlobalVariableComponent.GlobalVar1` as
  `variables/{bot}.GlobalVariableComponent.GlobalVar1.mcs.yml`.
- Topics and global variables whose short name is `agent` or `settings` keep the full schema name,
  so they're never mistaken for root files (`topics/agent1.topic.agent.mcs.yml`).
- A topic whose schema name ends in a locale (`Greeting.pt-BR`) is a translation and goes to
  `translations/`. Earlier versions also wrote other dialog kinds, such as tools and hooks, into
  `translations/`; the next sync that writes the workspace moves them to their current path
  (`TranslationsFolderMigration`).
- Sub-agent and CLI skill folders are named from display names and are sticky; see the shape
  documents.
- Flow, prompt and connector folders are `{name}-{ID}`: a path-safe form of the record's name and
  its GUID, which is the identity. A flow or prompt renamed in Copilot Studio has its folder moved
  on pull; a connector keeps its folder.

---

## Operations overview

### Clone

Entry points: `CloneChangesAsync` (one agent or collection) and `CloneAllAssetsAsync` (an agent and
its component collections, each in its own folder).

1. Fetch the agent's flows from Dataverse and write `workflows/` (`GetWorkflowsAsync`). Flows
   aren't part of the Island control plane component set.
2. Get the full component set from the Island control plane (`GetComponentsAsync` with no change
   token) and apply it to an empty `BotDefinition` or `BotComponentCollectionDefinition`.
3. Fetch the AI prompts the components reference by `aIModelId` (all of the agent's prompts when
   none do), write `prompts/`, and delete the folders of prompts that weren't returned.
4. Write `.mcs/.gitignore`, the cloud cache `.mcs/botdefinition.json` and `.mcs/changetoken.txt`.
5. Write the workspace: `settings.mcs.yml` and `icon.png` (plus `agent.sync.yaml` for a CLI agent)
   or `collection.mcs.yml`; the connection references; `references.mcs.yml`; every component file;
   and the environment variables. Then record read-only components and the references baseline,
   and write `connectors/`.
6. Download the uploaded knowledge files.
7. For a classic agent without a `GptComponent`, write an empty `agent.mcs.yml`.
8. For a multi-asset clone, `ApplyTouchupsAsync` replaces each collection's schema name in
   `references.mcs.yml` with the relative path to its sibling workspace.

The host saves `.mcs/conn.json` with `SaveSyncInfoAsync`.

### Pull

Entry point: `PullExistingChangesAsync`.

1. Read the cloud cache and get the remote changes since `.mcs/changetoken.txt`.
2. Find uploaded knowledge files the cloud deleted after they were edited locally. By default
   they're kept as new local files; discarding them needs approval.
3. Fetch the flows, write `workflows/`, and remove the folders of flows deleted in the cloud.
4. Compute the local changes (workspace against cloud cache) and the remote changes.
5. Fetch the AI prompts referenced by the cached components with the remote changes applied, as
   clone does, and write `prompts/`.
6. Merge the two sides three ways (see [Merge and conflicts](#merge-and-conflicts)), then drop
   components identical to the pre-pull cache, so a server that returns the full component set
   instead of a delta can't overwrite local edits.
7. Download changed knowledge files, 5 at a time.
8. Write the workspace as clone does, including layout migrations and deletes, and write each
   conflicted file with conflict markers.
9. Write the new cloud cache, the read-only record and the change token, then `connectors/`.

### Push

The language server's push (`SyncPushHandler`) runs these steps:

1. Check that the shape is recognized (`AuthoringSupportGate`) and that the workspace is valid. A
   file that can't be read, including one with unresolved conflict markers, blocks the push.
2. Push the custom connectors edited since the last sync (`PushCustomConnectorsAsync`), then create
   the connection references the environment doesn't have yet (`ProvisionConnectionReferencesAsync`).
3. Upload changed flows (`UpsertWorkflowForAgentAsync`) and AI prompts
   (`UpsertAIPromptsForAgentAsync`).
4. Push the components (`PushLocalChangesAsync`): detect new local skills and knowledge files,
   compute the local changes, and send them to the Island control plane in one atomic save
   (`SaveChangesAsync`). The response confirms each change with its new version and a new change
   token. Sync writes the returned components to the workspace first, then the cloud cache, the
   read-only record and the change token, so a failure while writing files leaves the cache as it
   was. Components whose parent is created in the same push go in a later pass, and a concurrency
   conflict is retried after a refresh.

Knowledge file contents are uploaded separately (`UploadKnowledgeFilesAsync`, 5 at a time, up to
125 MB each); the extension calls it right after push. A component collection uploads them as part
of the push.

### Reattach and retarget

Reattach binds a workspace to an agent in a chosen environment, creating the agent when needed,
and writes `.mcs/conn.json`. When the workspace was bound elsewhere (a retarget), it first captures
the remote binding state (the `.mcs/` sync files, `conn.json`, workflow `metadata.yml` files and
environment variable files), deletes the `.mcs/` sync files, and saves the capture to
`.mcs/.retarget-backup.json`; otherwise it only clears the connector, prompt, knowledge and
environment variable baselines (`ClearComponentSyncBaselines`). It then pushes connectors,
connection references, flows and prompts, and rebuilds the cloud cache from the target. The client
follows with a push; if that push fails, `FinalizeRetarget` restores the capture, and either way it
deletes the backup.

---

## Hidden state (`.mcs/`)

The `.mcs/` folder is the sync system's bookkeeping. `.mcs/.gitignore` contains `*`, so git
ignores the whole folder. Files that describe the cloud are written only from what the cloud
returned, never from local edits.

| File | Format | Holds |
|---|---|---|
| `conn.json` | JSON (`AgentSyncInfo`) | The Dataverse endpoint, environment ID and display name, account, agent or collection ID, solution versions, and optionally the Island management endpoint and authoring shape. The host writes it on clone, reattach and standalone workflow download (`SaveSyncInfoAsync`); every operation reads it, and without it sync asks for a new clone or reattach. Its endpoints are used only when they are Microsoft hosts reached over HTTPS on the default port: a Dataverse organization under `crm*.dynamics.com`, `crmtest.dynamics.com` or a sovereign Dataverse zone, and an Island gateway under `island.powerapps.com`, `island.powerapps.us`, `island.appsplatform.us` or `island.powerapps.cn` (`SyncEndpointTrust`). The extension also requires the endpoint to spell out `https://` followed directly by the host, so authentication reads the host that was checked. Any other endpoint, whether read from the file or sent in a request, is refused before an access token is sent or anything is changed; a reattach rewrites it, including one that refreshes from the same environment, which also rewrites the component collections the agent references there. A blank Island endpoint counts as unset. |
| `.gitignore` | text | `*`. |
| `botdefinition.json` | JSON (`DefinitionBase`) | The cloud cache: the agent or collection as the cloud last returned it, with components, flows, connection references, environment variables and AI model definitions. It's the base of every three-way merge and local change check, and it's updated after every clone, pull and push. |
| `botdefinition.yml` | YAML | The cloud cache in its old format, read only when `botdefinition.json` is missing; never written. |
| `changetoken.txt` | text | The Island control plane delta token. Pull sends it to get only what changed since; clone sends none. |
| `.readonly-components.json` | JSON map: component ID → schema name | The components this version can't read; see [Cache-only components](#cache-only-components). |
| `.references-cache.yml` | YAML | The component collection references as of the last sync, so editing `references.mcs.yml` shows as a local change. Deleted when the agent references no collections. |
| `.connections-cache.json` | JSON (`ConnectionsCacheFile`) | The connection management view: each connection reference with its connector, bound connection, candidate connections and usages, and each flow's state. |
| `.connectors-sync.json` | JSON map: connector ID → SHA-256 | Each custom connector's content as last synced, to find local edits in `connectors/`. |
| `.connectors-download.json` | JSON map: connector ID → version | The version of each custom connector last downloaded, to find remote edits. |
| `.connectors-cache.json` | JSON map: file schema name → content | The cloud copy of each custom connector file, for diffs and conflict checks. |
| `.aiprompts-sync.json` | JSON map: AI model ID → SHA-256 | Each prompt's files as last synced, to find local edits in `prompts/`. |
| `.aiprompts-cache.json` | JSON map: file schema name → content | The cloud copy of each prompt file. |
| `.knowledge-sync.json` | JSON map: knowledge file component ID → SHA-256 | Each uploaded knowledge file as last downloaded or uploaded, to find files to upload. |
| `.environmentvariables-sync.json` | JSON map: schema name → definition ID | The owned environment variables last written, so a deleted file (which deletes the variable on push) can be told apart from one never written. |
| `.retarget-backup.json` | JSON array of `{ Path, Content }`, content in Base64 | The remote binding state captured by reattach; deleted when the retarget finishes. |
| `.retarget-uploaded-environmentvariables.json` | JSON array of schema names | The environment variables uploaded during a retarget; deleted when the retarget finishes. |

Agent sync writes `workflow.json` and `metadata.yml` in `workflows/`, `prompt.json` and
`metadata.yml` in `prompts/`, a custom connector's text files (`metadata.yml`,
`openapidefinition.json`, `connectionparameters.json` and `policytemplateinstances.json`),
`.readonly-components.json` and `.connections-cache.json` to a temporary `*.tmp` file that then
replaces the target, so an interrupted write leaves the previous file whole. Every other file is
overwritten in place, and an interrupted write can leave it truncated: the cloud cache, component
files, a connector's `iconblob.png` (`WriteBytesIfChangedAsync`), and a standalone workflow
project's `workflow.json` and `metadata.yml` (`StandaloneWorkflowSynchronizer`). Knowledge
downloads stage through `<file>.<random hex>.download.tmp` beside the file. None of the temporary
files is meant to persist.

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

Local change detection (`GetLocalChanges`) compares the workspace with the cloud cache.

- **Components.** Each component the cache projects is read from its path and compared
  structurally (`NodeComparison.Structural`, after stripping `mcs.metadata`), so formatting and
  comments don't count. Display name and description are compared separately, trimmed, unquoted and
  with line endings unified.
- **Inserts.** A classic agent reads every `.mcs.yml` file in the workspace that no cached component
  claims. A CLI agent reads only new files in its CLI folders, plus skill folders and knowledge
  files (see the [CLI reference](./SYNC-SEMANTICS-CLI.md#authoring-locally-what-a-cli-agent-picks-up)).
  Two files with the same schema name are reported instead of inserted twice.
- **Deletes.** A cached component whose file is missing is deleted, unless the read-only record
  protects it, the workspace still has an older CLI layout, or it belongs to a component
  collection the agent references. A component collection workspace never deletes an uploaded
  knowledge file this way.
- **Environment variables** are compared by schema name and content. A missing file deletes an
  owned variable only when `.mcs/.environmentvariables-sync.json` shows sync wrote it and the
  variable has a current value; otherwise the next pull writes the file again.
- **Connection references** are diffed only for CLI agents (see the CLI reference).
- **Flows, prompts and connectors** are compared with their cloud copies: flows against the cloud
  cache, prompts and connectors by content hash against their `.mcs/` baselines.
- **Settings and icon.** The entity is pushed when the authored settings or the icon differ.

Remote change detection (`GetRemoteChangesAsync`) asks the Island control plane for the changes
since the change token and compares the flows, prompts and connectors in Dataverse with their
baselines, without writing the workspace.

---

## Merge and conflicts

Pull merges a component edited on both sides three ways, with the cloud cache as the base:

- **Content.** The YAML text is merged line by line (`MergeFinder`/`MergeOutput`). Lines changed on
  only one side merge cleanly; lines changed differently on both sides are written with git-style
  markers (`<<<<<<<`, `=======`, `>>>>>>>`) and the file is kept as edited.
- **Display name and description.** A value changed on one side takes that side's value; changed
  differently on both sides, the `mcs.metadata` block holds both values between markers.
- **Deleted in the cloud, edited locally.** The file is kept, wrapped in markers with an empty cloud
  side.
- **Settings.** `settings.mcs.yml` is merged the same way, and everything outside the authored
  settings, including the icon, comes from the cloud entity.
- **Environment variables** are merged the same way into their files.
- **Skills.** A CLI skill's text (`SKILL.md`) is merged separately from its anchor.
- **Uploaded knowledge files** aren't merged; their descriptions are.

A file with unresolved markers can't be read: sync reports "Unresolved merge conflict. Choose one
side, remove the conflict markers, then sync again." and push is blocked until the markers are
gone.

---

## Standalone workflow projects

A cloud flow that belongs to no agent can be cloned into a project of its own:

```
<project>/
├── workflow.sync.yaml                     standalone workflow marker
├── agent.sync.yaml                        layout marker (layoutVersion: 1)
├── workflows/
│   └── <name>-<workflow id>/              the project's one flow
│       ├── workflow.json                  flow definition
│       └── metadata.yml                   Dataverse workflow record
├── infrastructure/
│   └── connections/                       connection references the flow uses
│       └── <logical name>.sync.yaml       one connection reference per file
└── .mcs/
    ├── conn.json                          environment binding, without an agent ID
    └── botdefinition.json                 the flow as the cloud last returned it
```

- `workflow.sync.yaml` is generic YAML holding `workflowProjectVersion: 1`. It marks the folder as
  a standalone workflow project; adding agent project files supersedes it.
- A project holds exactly one flow. The project folder is named after the flow, with the flow ID
  added when that folder is already taken.
- The connection reference files are derived from `workflow.json`. Push creates any reference the
  environment doesn't have yet, and a flow whose references aren't bound can be saved as a draft.
- The cache shares `.mcs/botdefinition.json` with agent sync, so a project that later gains an agent
  keeps its flow copies. Unlike agent sync, `workflow.json` and `metadata.yml` are written without a
  byte order mark.
- New flows can be scaffolded from the template in `Templates/mcs-workflow/` (`WorkflowScaffolder`).

---

## Pac parity notes

The original QA pass recorded two capabilities the library (ported from the extension) had that
the pac CLI of the time didn't. Both describe pac before it consumed this library and haven't been
re-checked; for how pac, msagent and the extension share the layout today, see
[Tools that share this layout](#tools-that-share-this-layout):

1. **Component collections.** The library clones collection contents into sibling workspaces with
   cross-references; pac recorded only the collection's schema name.
2. **Environment variable definitions.** The library projects agent-scoped variables to
   `environmentvariables/*.mcs.yml`; pac didn't project them.

---

## Keeping these documents current

These three documents describe behavior that lives in code, so they drift unless they change with
it. Update them in the same change whenever you:

- add or change a projection rule, folder or schema name infix (`LspProjection.Rules`,
  `LspProjection.CliRules`, ObjectModel projector updates) → the shape documents;
- add, rename or remove a workspace file, a `.mcs/` file, or a sync overlay (`*.sync.yaml`) → this
  file and the shape documents;
- change how clone, pull, push, merge, change detection, or read-only components behave → this
  file;
- change CLI detection, the layout marker, skill folders, connection references or the CLI new-file
  scan → [SYNC-SEMANTICS-CLI.md](./SYNC-SEMANTICS-CLI.md);
- change the pac or msagent commands or scenarios of the interop suite (`lib/external.ts`,
  `scenarios/groupC.test.ts`) → the [Tools that share this layout](#tools-that-share-this-layout)
  section.

Describe what the code does today, name the type or method that does it, and mark observations
that weren't re-verified as such.
