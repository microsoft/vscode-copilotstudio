# Sync Semantics Reference — Classic layout

> The on-disk layout and per-element reference for **classic agents** (`AuthoringShape.Classic`)
> and **component collections**, which always use the classic folders.
>
> CLI agents use a different layout: see [SYNC-SEMANTICS-CLI.md](./SYNC-SEMANTICS-CLI.md). The
> shape-neutral mechanics (workspace kinds, file types, naming, operations, `.mcs/` hidden state,
> read-only components, change detection, merge and conflicts) live in
> [SYNC-SEMANTICS.md](./SYNC-SEMANTICS.md). The VS Code extension, pac and msagent all read and
> write classic agent workspaces; see [Tools that share this layout](./SYNC-SEMANTICS.md#tools-that-share-this-layout).
>
> Source of truth is the code: chiefly `CopilotStudio.McsCore/LspProjection.cs` (`Rules`), the
> ObjectModel default projectors it falls back to, and `CopilotStudio.Sync/WorkspaceSynchronizer.cs`.
> Update this file in the same change as any of them (see `AGENTS.md`).

---

## Workspace layout

```
<agent>/
├── agent.mcs.yml                          agent instructions and orchestration (GptComponent)
├── settings.mcs.yml                       agent identity and settings (BotEntity)
├── icon.png                               agent icon (when set)
├── connectionreferences.mcs.yml           connection references (when any)
├── references.mcs.yml                     component collection references (when used)
├── topics/                                topics (AdaptiveDialog)
│   └── <name>.mcs.yml
├── actions/                               actions (TaskDialog)
│   └── <name>.mcs.yml
├── agents/                                sub-agents and connected agents
│   ├── <sub-agent folder>/                one folder per sub-agent
│   │   ├── agent.mcs.yml                  sub-agent (AgentDialog)
│   │   └── <folder>/                      the sub-agent's own components, in the folders
│   │       └── <name>.mcs.yml             shown here, such as actions/ or knowledge/
│   └── <name>.mcs.yml                     connected agent
├── tools/                                 tools (ConnectorTool, McpTool, WorkflowTool, …)
│   └── <name>.mcs.yml
├── hooks/                                 agent hooks (AgentHook)
│   └── <name>.mcs.yml
├── skills/                                Bot Framework skills and agent skills
│   └── <name>.mcs.yml
├── knowledge/                             knowledge sources
│   ├── <name>.mcs.yml
│   └── files/                             uploaded knowledge files
│       ├── <name>.mcs.yml                 metadata of an uploaded file
│       └── <display name>                 the uploaded file itself
├── variables/                             global variables
│   └── <name>.mcs.yml
├── settings/                              bot settings components
│   └── <name>.mcs.yml
├── entities/                              custom entities
│   └── <name>.mcs.yml
├── trigger/                               external trigger configurations
│   └── <name>.mcs.yml
├── translations/                          localized topics and component text
│   └── <name>.<locale>.mcs.yml
├── custommetrics/                         custom metric definitions
│   └── <name>.mcs.yml
├── testcases/                             test cases
│   └── <name>.mcs.yml
├── environmentvariables/                  environment variable definitions
│   └── <schema name>.mcs.yml
├── workflows/                             cloud flows
│   └── <name>-<workflow id>/              one folder per flow
│       ├── workflow.json                  flow definition
│       └── metadata.yml                   Dataverse workflow record
├── prompts/                               AI Builder prompts
│   └── <name>-<AI model id>/              one folder per prompt
│       ├── prompt.json                    prompt definition
│       └── metadata.yml                   Dataverse AI model record
├── connectors/                            custom connectors
│   └── <name>-<connector id>/             one folder per connector
│       ├── metadata.yml                   connector record (JSON)
│       ├── openapidefinition.json         OpenAPI definition (when present)
│       ├── connectionparameters.json      connection parameters
│       ├── policytemplateinstances.json   policy template instances
│       └── iconblob.png                   connector icon (when present)
└── .mcs/                                  hidden sync state (see SYNC-SEMANTICS.md)
```

Folders appear only when the agent has something to put in them. A sub-agent folder repeats the
same component layout for the sub-agent's own components, for example
`agents/Transfer Funds/actions/ContosoBankingAPI-Transferfundsbetweenaccounts.mcs.yml`.

### Component collections

A component collection gets its own workspace, cloned as a sibling of the agents that use it:

```
<collection>/
├── collection.mcs.yml                     collection metadata (BotComponentCollection)
├── <folder>/                              the collection's components, in the classic
│   └── <name>.mcs.yml                     folders above, such as topics/ or knowledge/
├── workflows/                             the collection's cloud flows, as for an agent
├── prompts/                               the collection's AI Builder prompts, as for an agent
├── connectors/                            the collection's custom connectors, as for an agent
├── environmentvariables/                  variables the collection owns or its components
│   └── <schema name>.mcs.yml              reference
└── .mcs/                                  hidden sync state
```

A collection has no `BotEntity`, so it always uses the classic projection, even when a CLI agent
references it. Components that belong to a collection aren't written into the agent workspace.

---

## Element reference

| Element | Path | Schema name infix | Notes |
|---|---|---|---|
| Topics (`AdaptiveDialog`) | `topics/{name}.mcs.yml` | `.topic.` | Locale-suffixed schema names go to `translations/`. |
| Actions (`TaskDialog`) | `actions/{name}.mcs.yml` | `.action.` | Flow, connector, AI prompt and plugin actions. |
| Connected agent actions (`TaskDialog` with `InvokeConnectedAgentTaskAction`) | `agents/{name}.mcs.yml` | `.InvokeConnectedAgentTaskAction.` | Routed to `agents/`, not `actions/`. |
| Connected agents (`ConnectedAgentTool`, `AgentToAgentTool`, `SDKAgentTool`, `FoundryAgentTool`) | `agents/{name}.mcs.yml` | `.tool.connected-agent.` | |
| Sub-agents (`AgentDialog`) | `agents/<folder>/agent.mcs.yml` | `.agent.` | Folder named from the display name; see below. |
| Agent metadata (`GptComponent`) | `agent.mcs.yml` | `.gpt.` | Always `{bot}.gpt.default`. |
| Agent settings (`BotEntity`) | `settings.mcs.yml` | — | Not a component; see below. |
| Icon | `icon.png` | — | From `BotEntity.IconBase64`. |
| Tools (`ConnectorTool`, `WorkflowTool`, `McpTool`, `BrokeredMcpTool`, `PackagedMcpTool`, `PackagedBrokeredMcpTool`, `FabricTool`, `IQCapability`) | `tools/{name}.mcs.yml` | `.tool.` | CLI agents use `capabilities/tools/`. |
| Agent hooks (`AgentHook`) | `hooks/{name}.mcs.yml` | `.tool.` | Same folder in both shapes. |
| Bot Framework skills (`SkillComponent`) | `skills/{name}.mcs.yml` | `.skill.` | `kind: SkillDefinition`. |
| Agent skills (`InlineAgentSkill`, `ImportedPackageSkill`) | `skills/{name}.mcs.yml` | `.skill.` | One file each; CLI agents use `behaviors/`. |
| Knowledge sources (`KnowledgeSourceComponent`) | `knowledge/{name}.mcs.yml` | `.knowledge.` | |
| Uploaded knowledge files (`FileAttachmentComponent`) | `knowledge/files/{name}.mcs.yml` plus the file | `.file.` | |
| Global variables (`GlobalVariableComponent`) | `variables/{name}.mcs.yml` | `.globalvariable.` | |
| Bot settings components (`BotSettingsComponent`) | `settings/{name}.mcs.yml` | `.BotSettingsComponent.` | |
| Custom entities (`CustomEntityComponent`) | `entities/{name}.mcs.yml` | `.entity.` | |
| External triggers (`ExternalTriggerComponent`) | `trigger/{name}.mcs.yml` | `.ExternalTriggerComponent.` | |
| Translations (`TranslationsComponent`) | `translations/{name}.{locale}.mcs.yml` | `.topic.` | |
| Custom metrics (`CustomMetricDefinitionComponent`) | `custommetrics/{name}.mcs.yml` | `.custommetric.` | |
| Test cases (`TestCaseComponent`) | `testcases/{name}.mcs.yml` | `.testcase.` | ObjectModel's default projection; no `LspProjection` rule. |
| Environment variable definitions | `environmentvariables/{schema name}.mcs.yml` | — | Not components; see below. |
| Cloud flows | `workflows/{name}-{workflow id}/` | — | Synced with Dataverse, not the component set. |
| AI Builder prompts | `prompts/{name}-{AI model id}/` | — | Synced with Dataverse. |
| Custom connectors | `connectors/{name}-{connector id}/` | — | Synced with Dataverse. |
| Connection references | `connectionreferences.mcs.yml` | — | One file for all references. |
| Component collection references | `references.mcs.yml` plus sibling workspaces | — | |
| Dataverse table search configuration | not projected | — | Cloud cache only. |
| Legacy, unknown and newer component kinds | not projected | — | Read-only; see SYNC-SEMANTICS.md. |

A dialog kind without any rule would fall back to `dialogs/{name}.mcs.yml` (`.dialog.`); every
current dialog kind has a rule. A `TaskDialog` whose schema name carries `.topic.` is written as
`agents/topic.{name}.mcs.yml`.

Topics, actions, sub-agents, tools, hooks, skills, knowledge sources, variables, settings,
entities, triggers, translations, custom metrics and test cases all go through the same component
pipeline: clone writes them from the changeset, pull merges them three ways, and push sends inserts,
updates and deletes in one changeset. The sections below cover the elements that differ.

---

## Agent metadata — `agent.mcs.yml`

The `GptComponent`: instructions, orchestration and model settings. Its schema name is always
`{bot}.gpt.default`. When the agent has none (a new agent), clone writes an empty
`GptComponentMetadata` so the file always exists for classic agents.

## Agent settings — `settings.mcs.yml`

The `BotEntity`: display name, schema name, language, template, recognizer and other authored
settings, written without the publish timestamp (`WithOnlyAuthoredSettingsProperties`). Push sends
the entity only when the settings or the icon changed. Pull merges the settings YAML three ways
and restores everything else, including the icon, from the cloud entity; a conflict is written into
the file with conflict markers.

## Icon — `icon.png`

Decoded from `BotEntity.IconBase64` whenever the entity is written, deleted when the cloud agent has
no icon, and read back into the entity on push.

## Sub-agents — `agents/<folder>/`

- `agent.mcs.yml` holds the `AgentDialog`, with its schema name (`{bot}.agent.{name}`) in
  `mcs.metadata.schemaName`.
- The folder is the display name made path-safe, spaces kept (`agents/Transfer Funds/`), or the
  schema short name when nothing usable remains. Folders are sticky: sync finds a folder by the
  schema name in its `agent.mcs.yml` and keeps using it.
- A new folder with an `agent.mcs.yml` creates a sub-agent. Its schema name is the
  `mcs.metadata.schemaName` in that file when present; otherwise it's `{bot}.agent.{folder}` with
  spaces and characters other than letters, digits, `_`, `-` and non-ASCII removed.
- Earlier versions linked the folder through a hidden `agents/<folder>/.agent.json`
  (`{"schemaName": …, "folderName": …}`); the next sync that writes the workspace moves the name
  into `agent.mcs.yml` and deletes the link.
- The sub-agent's components nest under its folder in the same layout (`actions/`, `topics/`,
  `knowledge/`, …). A sub-agent deleted in Copilot Studio has its folder removed on pull once it's
  empty.

## Uploaded knowledge files — `knowledge/files/`

The metadata file `knowledge/files/{name}.mcs.yml` names the file in
`mcs.metadata.componentName`; the file itself is downloaded beside it under that display name,
which can include subfolders.

- Clone and pull download changed files from storage, up to 5 at a time and 125 MB each.
- A new file dropped into `knowledge/files/` (or a sub-agent's `knowledge/files/`) gets a metadata
  file and is uploaded on the next push. Changed files are found by SHA-256 against
  `.mcs/.knowledge-sync.json` and uploaded again.
- In an agent workspace, deleting both the metadata file and the file deletes the knowledge file
  on push. Deleting only the metadata file isn't enough: the next push picks up the file left
  behind as a new knowledge file and writes its metadata again. A component collection workspace
  never deletes an uploaded knowledge file on push. If Copilot Studio deletes a file that was
  edited locally, pull keeps the edit as a new local file by default.
- Pull merges description edits; file contents aren't merged.

## Environment variables — `environmentvariables/`

One `environmentvariables/{schema name}.mcs.yml` per `EnvironmentVariableDefinition`, holding the
definition: display name, schema name, type, default value and, when set, its current value.

- **Owned** variables, whose schema name before the first dot equals the agent's (or collection's)
  schema name, such as `cre4a_agentza-S19.skill.CopilotStudioEchoSkill.AppId` for the agent
  `cre4a_agentza-S19`, are always written.
- **Shared** variables are written only while an authored component references them and they aren't
  managed, and are removed again once nothing references them and the file is unedited.
- Push inserts, updates and deletes variables in the changeset. Deleting an owned variable's file
  deletes the variable when it has a current value; `.mcs/.environmentvariables-sync.json`
  records the owned variables sync last wrote, so a missing file can be told apart from one never
  written. Otherwise the next pull writes the file again.
- Pull merges three ways and writes conflicts into the file.

## Cloud flows — `workflows/`

Each flow the agent owns is a folder `workflows/{name}-{workflow id}/`. The name keeps only
characters a folder can hold on every platform, without whitespace; the trailing workflow ID is the
identity, and a folder renamed in Copilot Studio is moved on pull.

| File | Content |
|---|---|
| `workflow.json` | The flow definition (Dataverse `clientdata`), pretty-printed JSON. |
| `metadata.yml` | The Dataverse workflow record, under camel-cased keys rather than the Dataverse column names: `workflowId`, `name`, `description`, `stateCode`, `statusCode`, `category`, `type`, `modernFlowType`, `primaryEntity`, `jsonFileName`, `connectionReferences` and the other workflow columns. Sync reads it strictly: a key it doesn't know, such as the column name `statecode`, makes the workspace invalid and blocks the push. |

- Clone and pull fetch flows from Dataverse, not the component set, and remove the folder of a flow
  deleted in the cloud. Agent sync writes both files with a UTF-8 byte order mark.
- Push uploads each folder whose files differ from the cloud cache, creating the flow when it
  doesn't exist yet. Depending on the activation mode, a flow whose connections aren't bound is
  saved as a draft.
- The action that calls a flow is a separate `TaskDialog` in `actions/`.

## AI Builder prompts — `prompts/`

Each prompt the agent uses is a folder `prompts/{name}-{AI model id}/`:

| File | Content |
|---|---|
| `prompt.json` | The prompt definition (the AI model's custom configuration). |
| `metadata.yml` | The Dataverse AI model record, under camel-cased keys: `aIModelId`, `name` and `templateId`. Keys are case-sensitive and unknown keys are ignored, so a value under a misspelled key such as `templateid` is lost. |

Clone and pull write the prompts any of the agent's components reference by `aIModelId` (all of
the agent's prompts when none do) and delete the folders of prompts that weren't returned. Push
uploads prompt folders edited since the last sync, refusing to overwrite a prompt that changed in
the cloud unless told to.
`.mcs/.aiprompts-sync.json` and `.mcs/.aiprompts-cache.json` hold the baseline hashes and the cloud
copies. The action that runs a prompt is a separate `TaskDialog` in `actions/`.

## Custom connectors — `connectors/`

Each custom connector the agent's connection references use is a folder
`connectors/{name}-{connector id}/`:

| File | Content |
|---|---|
| `metadata.yml` | The Dataverse connector record as JSON (`connectorid`, `name`, `displayname`, `description`, `connectorinternalid`, `versionnumber`, …), with `openapidefinition`, `connectionparameters`, `policytemplateinstances` and `iconblob` pointing at the files below. |
| `openapidefinition.json` | The OpenAPI definition, when the connector has one. |
| `connectionparameters.json` | The connection parameters (`{}` when none). |
| `policytemplateinstances.json` | The policy template instances (`{}` when none). |
| `iconblob.png` | The connector icon, when it has one. |

Push sends connectors edited since the last sync before anything else, refusing to overwrite one
that changed in the cloud unless told to. `.mcs/.connectors-sync.json`,
`.connectors-download.json` and `.connectors-cache.json` hold the content hashes, downloaded
versions and cloud copies. The action that calls a connector is a separate `TaskDialog` in
`actions/`.

## Connection references — `connectionreferences.mcs.yml`

The references the agent's actions and flows use, in one file:

```yaml
connectionReferences:
  - connectionReferenceLogicalName: new_sharedcommondataserviceforapps_6480c125
    connectorId: /providers/Microsoft.PowerApps/apis/shared_commondataserviceforapps
```

- Clone and pull rewrite the file from the definition, merging references from the component set
  and from the agent's flows. It's removed when there are none.
- The file isn't diffed: push never deletes a reference because it's missing here. Push does create
  any reference listed here that doesn't exist in the environment yet, and connection management can
  add references to the file.
- CLI agents and standalone workflow projects use one `infrastructure/connections/*.sync.yaml` file
  per reference instead; writing either layout removes the other.

## Component collection references — `references.mcs.yml`

The component collections the agent uses. Agent-only clones record each collection by schema
name. A multi-asset clone (`CloneAllAssetsAsync`) also clones each collection into a sibling
workspace, and a second pass (`ApplyTouchupsAsync`) replaces the schema name with the relative path
to that workspace. `.mcs/.references-cache.yml` keeps the references as of the last sync, so adding
or removing a reference shows as a local change.

## Dataverse table search

`DataverseTableSearchs` and its entity, glossary and column-synonym configurations are kept only in
`.mcs/botdefinition.json`. The knowledge source that uses them is projected to `knowledge/`.

