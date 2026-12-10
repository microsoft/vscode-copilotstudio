# Sync Semantics Reference — CLI agent layout

> The complete on-disk reference for **CLI agents** (`AuthoringShape.CliCopilot`): every folder
> and file a CLI agent workspace can contain, what each one means, and how sync reads and
> writes it.
>
> Classic agents use the historical layout: see [SYNC-SEMANTICS-CLASSIC.md](./SYNC-SEMANTICS-CLASSIC.md).
> The shape-neutral mechanics (workspace kinds, file types, naming, operations, `.mcs/` hidden
> state, read-only components, change detection, merge and conflicts) live in
> [SYNC-SEMANTICS.md](./SYNC-SEMANTICS.md). The VS Code extension, pac and msagent all read and
> write this layout; see [Tools that share this layout](./SYNC-SEMANTICS.md#tools-that-share-this-layout).
>
> Source of truth is the code: chiefly `CopilotStudio.McsCore/LspProjection.cs` (`CliRules` and
> `Rules`), `SkillLayout.cs`, `AgentClassifier.cs`, and `CopilotStudio.Sync/WorkspaceSynchronizer.cs`.
> Update this file in the same change as any of them (see `AGENTS.md`).

---

## How a CLI agent is detected

Three signals are involved, and they're deliberately kept apart:

| Signal | Decided by | What it controls |
|---|---|---|
| Authoring shape | `AgentClassifier.ClassifyCloud` on the agent's `BotEntity` | which projection rules apply (CLI or classic) |
| Workspace layout | the `agent.sync.yaml` marker, corroborated by `settings.mcs.yml` | whether the on-disk CLI layout is trusted |
| Workspace kind | `WorkspaceClassifier.DetectKind` | agent project or standalone workflow project |

**Authoring shape.** A `BotEntity` is `CliCopilot` when its configuration has a typed
`agentSettings` block, or, without one, when its `template` starts with `cliagent-`. Every other
well-formed entity is `Classic`: the template is a gallery name (`default-`, `websiteqna-`,
`empty-`, …), not a shape, so an unfamiliar template never blocks an agent (issue #292).
`Unknown` means there's no entity at all. Both shapes keep the entity in `settings.mcs.yml`, so
no file name tells them apart; only its content does.

**Layout marker.** `agent.sync.yaml` is written for CLI agents, never for classic ones, every time
sync writes the entity (clone, pull and push). It's generic YAML that is never parsed as an agent
file, and it holds only the layout version:

```yaml
# Workspace layout marker (Sync overlay; generic YAML, never MCS-parsed).
# Declares the on-disk layout version only; identity lives in settings.mcs.yml.
layoutVersion: 1
```

- It declares the layout, never the shape. A `layoutVersion: 1` marker over a non-CLI
  `settings.mcs.yml` resolves the layout to `Unknown` instead of trusting the marker (D29).
- A `layoutVersion` higher than this tooling knows makes push refuse to run ("Workspace uses a
  newer layout …"), since a newer layout could move or drop files.
- The language server reports no YAML diagnostics for it, and push never uploads it.
- Standalone workflow projects also carry it (see [SYNC-SEMANTICS.md](./SYNC-SEMANTICS.md#standalone-workflow-projects)).

**Workspace kind.** A folder holding `settings.mcs.yml`, `agent.mcs.yml` or `collection.mcs.yml`
(or their `.mcs.yaml` forms) is an agent or collection project; this takes precedence over a
`workflow.sync.yaml` standalone workflow marker.

---

## Workspace layout

```
<agent>/
├── settings.mcs.yml                       agent identity and configuration (BotEntity)
├── agent.sync.yaml                        layout marker (layoutVersion: 1)
├── icon.png                               agent icon (when set)
├── references.mcs.yml                     component collection references (when used)
├── behaviors/                             skills
│   ├── <skill folder>/                    one folder per inline skill (InlineAgentSkill)
│   │   ├── skill.mcs.yml                  skill anchor: identity and description
│   │   ├── SKILL.md                       skill instructions
│   │   ├── <file>                         a file of a packaged skill, such as text.md
│   │   ├── <file>.mcs.yml                 metadata sidecar for that file
│   │   └── <subfolder>/                   a folder of a packaged skill, such as scripts/
│   │       ├── <file>                     a file in it, such as Get-UsWeather.ps1
│   │       └── <file>.mcs.yml             metadata sidecar for that file
│   └── <name>.mcs.yml                     imported package skill (ImportedPackageSkill)
├── capabilities/
│   ├── tools/                             tools and connected agents
│   │   └── <name>.mcs.yml
│   └── knowledge/                         knowledge sources
│       ├── <name>.mcs.yml
│       └── files/                         uploaded knowledge files
│           ├── <name>.mcs.yml             metadata of an uploaded file
│           └── <display name>             the uploaded file itself
├── hooks/                                 agent hooks (AgentHook)
│   └── <name>.mcs.yml
├── infrastructure/
│   └── connections/                       connection references
│       └── <logical name>.sync.yaml       one connection reference per file
├── agents/                                sub-agents
│   └── <sub-agent folder>/                one folder per sub-agent
│       ├── agent.mcs.yml                  sub-agent (AgentDialog)
│       └── <folder>/                      the sub-agent's own components, in the folders
│           └── <name>.mcs.yml             shown here, such as capabilities/tools/
├── settings/                              bot settings components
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
├── <classic folder>/                      a cloud component type without a CLI rule keeps
│   └── <name>.mcs.yml                     its classic folder, such as topics/ or actions/
│                                          (see "Folders shared with classic agents")
└── .mcs/                                  hidden sync state (see SYNC-SEMANTICS.md)
```

A real example: the `FoodLogger` test fixture cloned by this library (an inline skill, three
tools, two knowledge sources, one uploaded file and two connection references):

```
agent.sync.yaml
settings.mcs.yml
icon.png
behaviors/log-meal/SKILL.md
behaviors/log-meal/skill.mcs.yml
capabilities/knowledge/Default_draft_rxzs_q.SufficiencyVortexTXTtxt_lZ7GtxMb3nLo0b01_4isC.mcs.yml
capabilities/knowledge/Default_draft_rxzs_q.httpsenwikipediaorgwikiSodium_qRKEmXp4wGO79Q8Y85dSP.mcs.yml
capabilities/knowledge/files/crc3f710_fooddata_central_foundation_food_json_20_64a3c9526c5e.mcs.yml
capabilities/tools/ClassifySodiumlevel.mcs.yml                                (WorkflowTool)
capabilities/tools/Default_draft_Qf4YAH.mcs.yml                               (ConnectedAgentTool)
capabilities/tools/WorkIQSharePointPreview-WorkIQSharePointPreview.mcs.yml    (McpTool)
infrastructure/connections/Default_draft_rxzs_q.cr.shared_workiqsharepoint.020c62e5181149bc8c90e45269f66dce.sync.yaml
infrastructure/connections/new_sharedcommondataserviceforapps_6480c125.sync.yaml
.mcs/botdefinition.json
.mcs/changetoken.txt
```

A full clone also downloads the uploaded knowledge file beside its metadata and writes the other
`.mcs/` files (`conn.json`, `.gitignore`, and the sync baselines).

---

## Root files

| File | Format | Meaning and sync behavior |
|---|---|---|
| `settings.mcs.yml` | agent YAML (`BotEntity`, no `kind`) | The agent's identity (`displayName`, `schemaName`, `language`, `template`) and configuration (`recognizer: CLICopilotRecognizer` and `agentSettings`, which carries the model and the instructions). Written from the entity's authored settings, without the publish timestamp. On read it's laid over the cloud entity (`CliAgentBotEntityReader`): a missing or unreadable file stops the operation, and so does a `schemaName` that's missing or differs from the cloud's, because renaming an agent is a cloud-side operation that re-roots every path. Pull merges it three ways and writes any conflict into the file. |
| `agent.sync.yaml` | generic YAML | The layout marker described above. |
| `icon.png` | PNG | The agent icon (`BotEntity.IconBase64`). Rewritten with the entity, deleted when the cloud agent has no icon, and read back into the entity on push. |
| `references.mcs.yml` | agent YAML | The component collections the agent references, each by schema name or by the relative directory of a sibling collection workspace. See the classic reference, which CLI agents share. |
| `agent.mcs.yml` | agent YAML (`GptComponentMetadata`) | Normally absent. Clone never writes a default one for a CLI agent, because that would create a phantom `GptComponent`. It appears only when the cloud agent really has a `GptComponent`, which projects here in any shape. |
| `connectionreferences.mcs.yml` | — | Not used by CLI agents. A leftover from an earlier classic-shaped clone is deleted after the per-reference connection files are written. |

---

## Skills — `behaviors/`

An inline skill (`InlineAgentSkill`, schema name `{bot}.skill.{name}`) is a folder:

| Path | Format | Meaning |
|---|---|---|
| `behaviors/<folder>/skill.mcs.yml` | agent YAML, `kind: InlineAgentSkill` | The skill's anchor. Its `mcs.metadata` holds `componentName` (display name), `description` and `schemaName`, plus `bundle` and `manifestSchemaName` for a packaged skill. The skill's text isn't stored here. |
| `behaviors/<folder>/SKILL.md` | Markdown with YAML front matter | The skill's instructions. For a single-file skill this text is the skill's `content`; for a packaged skill it's uploaded as the skill's manifest file. |
| `behaviors/<folder>/<file path>` | any | Each other file of a packaged skill: a `FileAttachmentComponent` parented to the skill, whose display name is the path inside the folder. That path can include subfolders, which are real folders on disk: `scripts/Get-UsWeather.ps1` is `behaviors/<folder>/scripts/Get-UsWeather.ps1`. |
| `behaviors/<folder>/<file path>.mcs.yml` | agent YAML, `kind: FileAttachmentComponentMetadata` | The sidecar for that file: `componentName` (the path inside the folder) and `schemaName` (`{bot}.file.…`). `SKILL.md` has no sidecar; the anchor's `manifestSchemaName` names it. |
| `behaviors/<name>.mcs.yml` | agent YAML | An imported package skill (`ImportedPackageSkill`), a single file. |

```yaml
# behaviors/get-us-weather/skill.mcs.yml
mcs.metadata:
  componentName: get-us-weather
  description: Get the current weather.
  schemaName: crf9a_nagentn1_T2U1EY.skill.get-us-weather_e1W
  bundle: crf9a_nagentn1_T2U1EY.file.getusweatherzip_hq06y
  manifestSchemaName: crf9a_nagentn1_T2U1EY.file.skillmd_49zNm
kind: InlineAgentSkill
```

```yaml
# behaviors/get-us-weather/scripts/Get-UsWeather.ps1.mcs.yml
mcs.metadata:
  componentName: scripts/Get-UsWeather.ps1
  schemaName: crf9a_nagentn1_T2U1EY.file.scriptsgetusweatherps1_GNNvS
kind: FileAttachmentComponentMetadata
```

- **Folder name.** The skill's display name made path-safe: spaces are kept, characters other than
  letters, digits, `_`, `-` and non-ASCII are dropped, the name is cut to 100 characters, and
  Windows device names (`CON`, `COM1`, …) get a trailing `_`. When two skills would share a
  folder, or nothing usable remains, the folder is the schema short name (the text after
  `.skill.`). Folders are sticky: sync finds a folder by the `schemaName` in its anchor (or a
  legacy link file, or a matching folder or display name) and keeps using it, so renaming the
  folder or the display name doesn't recreate the skill.
- **Single-file and packaged skills.** A folder holding only `SKILL.md` (and the anchor) is a
  single-file skill: `SKILL.md` is the skill's `content`. A folder holding more files is a packaged
  skill: every file, `SKILL.md` included, is uploaded as a file attachment parented to the skill,
  and the skill's `content` becomes a bundle marker `<!-- bic:bundle={bundle schema name} -->`
  whose name the anchor records as `bundle`.
- **Creating a skill locally.** Add a folder `behaviors/<name>/` holding `SKILL.md` (a
  `skill.mcs.yml` anchor alone also counts). The next read creates a skill named `<name>` with
  schema name `{bot}.skill.{name}`; the anchor, when present, supplies its description. A folder
  with neither `SKILL.md` nor an anchor, a `SKILL.md` nested deeper, and skill folders inside a
  sub-agent folder don't create skills.
- **Deleting.** Deleting the folder deletes the skill on push; a skill deleted in Copilot Studio
  has its folder removed on pull.
- **Merging.** Pull merges the skill text (`SKILL.md`) separately from the anchor YAML.
- **Legacy layout.** Earlier versions wrote the anchor beside the folder
  (`behaviors/<folder>.mcs.yml`), a hidden link file `behaviors/<folder>/.skill.json`
  (`{"schemaName": …, "folderName": …}`), and sidecars named after the schema
  (`scriptsgetusweatherps1_GNNvS.mcs.yml`). Both forms are read, and the next sync that writes the
  workspace (clone, pull or push) moves the anchor to `skill.mcs.yml`, writes one sidecar per file
  and deletes the legacy files (`SkillLayoutMigration`).

---

## Tools — `capabilities/tools/`

| Element types | Schema name infix | File |
|---|---|---|
| `ConnectorTool`, `WorkflowTool`, `McpTool`, `BrokeredMcpTool`, `PackagedMcpTool`, `PackagedBrokeredMcpTool`, `FabricTool`, `IQCapability` | `.tool.` | `capabilities/tools/{short name}.mcs.yml` |
| Connected agents: `ConnectedAgentTool`, `AgentToAgentTool`, `SDKAgentTool`, `FoundryAgentTool` | `.tool.connected-agent.` | `capabilities/tools/{short name}.mcs.yml` |

- The short name is the schema name without the bot prefix and infix:
  `{bot}.tool.AgentFlow1` is `capabilities/tools/AgentFlow1.mcs.yml`.
- A tool created in Copilot Studio can carry a `{bot}.action.{name}` schema name; its file is
  `capabilities/tools/action.{name}.mcs.yml`, which reads back to the same schema name. A nested
  `{bot}.tool.{bot}.action.{name}` name gets the same short file name, so file names never repeat
  the bot prefix.
- A file already named with the full schema name (`{bot}.tool.X.mcs.yml`) keeps that name.
- Classic agents put the same tools in `tools/` and connected agents in `agents/`.

## Hooks — `hooks/`

`AgentHook` dialogs use the `.tool.` infix and live in `hooks/` in both shapes:
`{bot}.tool.Onsessionstart_aLf` is `hooks/Onsessionstart_aLf.mcs.yml`.

## Knowledge — `capabilities/knowledge/`

| Path | Element | Meaning |
|---|---|---|
| `capabilities/knowledge/{short name}.mcs.yml` | `KnowledgeSourceConfiguration` (infix `.knowledge.`) | A knowledge source: website, SharePoint, Dataverse table, uploaded-file source, and so on. |
| `capabilities/knowledge/files/{short name}.mcs.yml` | `FileAttachmentComponentMetadata` (infix `.file.`) | An uploaded knowledge file's metadata; `mcs.metadata.componentName` is the file's display name. |
| `capabilities/knowledge/files/{display name}` | any | The uploaded file itself, downloaded beside its metadata. The display name can include subfolders. |

- Knowledge sources named in Copilot Studio often have schema names like `{bot}.Book2xlsx_TZ6…`
  with no infix; those files keep the full schema name (as in the FoodLogger example), as do
  underscore-bearing names without the bot prefix.
- Clone and pull download changed files from storage (up to 5 at a time, up to 125 MB each)
  through a `<file>.<random hex>.download.tmp` staging file beside the target. Push uploads new or changed files;
  changes are found by a SHA-256 hash against `.mcs/.knowledge-sync.json`.
- **Adding a file.** Drop it into `capabilities/knowledge/files/`. The next push creates its
  metadata file and uploads it. Files over 125 MB are skipped.
- **Deleting.** Deleting both the metadata file and the file deletes the knowledge file on push.
  Deleting only the metadata file isn't enough: the next push picks up the file left behind as a
  new knowledge file and writes its metadata again. If Copilot Studio deletes a file that was
  edited locally, pull keeps the edit as a new local file by default.

## Connection references — `infrastructure/connections/`

Each connection reference is its own file, `infrastructure/connections/{logical name}.sync.yaml`,
written by `CliAgentConnectionsWriter`. It's generic YAML that is never parsed as an agent file,
and it holds the portable fields of one reference:

```yaml
connectionReferences:
  - connectionReferenceLogicalName: new_sharedcommondataserviceforapps_6480c125
    connectorId: /providers/Microsoft.PowerApps/apis/shared_commondataserviceforapps
```

The file declares which connector a reference targets, not which connection it's bound to; the
binding lives in the environment (see connection management in [SYNC-SEMANTICS.md](./SYNC-SEMANTICS.md)).
Unlike the classic flat file, CLI connection references take part in the push and pull diff:

- **Read.** Files on disk are laid over the cloud cache's references, so cloud fields the file
  doesn't carry are kept, and references only on disk are added.
- **Push diff.** A new file inserts a reference; a changed `connectorId` updates it. A missing file
  deletes the reference only once `settings.mcs.yml` exists, so an older clone can never produce a
  phantom delete (D32). Push also creates any reference that doesn't exist in the environment yet.
- **Pull preview.** The new cloud state is authoritative: a reference gone from the cloud is an
  incoming delete, and a file deleted only locally isn't an incoming change (D32).
- **Write order.** The writer first removes files for references that no longer exist and writes
  the current set, and only then deletes a leftover `connectionreferences.mcs.yml`, so an
  interrupted write never leaves both missing (D33).

## Sub-agents — `agents/`

A sub-agent (`AgentDialog`) is a folder:

| Path | Meaning |
|---|---|
| `agents/<folder>/agent.mcs.yml` | The sub-agent dialog (`kind: AgentDialog`); its `mcs.metadata` carries the `schemaName` (`{bot}.agent.{name}`). |
| `agents/<folder>/<component path>` | The sub-agent's own components, under the same CLI rules as the top level, such as `agents/<folder>/capabilities/knowledge/files/…` or `agents/<folder>/capabilities/tools/…`. |
| `agents/<folder>/behaviors/<name>.mcs.yml` | A sub-agent's skill, written as a single file rather than a folder. |

- The folder name is the display name made path-safe with spaces kept (for example
  `agents/Transfer Funds/`), or the schema short name when nothing usable remains. Unlike skills,
  two sub-agents with the same display name don't get separate folders. Folders are sticky: sync
  finds a folder by the `schemaName` in its `agent.mcs.yml` and keeps using it.
- Earlier versions linked the folder through a hidden `agents/<folder>/.agent.json` file
  (`{"schemaName": …, "folderName": …}`); the next sync that writes the workspace moves that
  name into `agent.mcs.yml` and deletes the link.
- A sub-agent deleted in Copilot Studio has its folder removed on pull once it's empty.

## Folders shared with classic agents

Element types without a CLI rule keep their classic folder and behave as in the
[classic reference](./SYNC-SEMANTICS-CLASSIC.md):

| Folder | Content |
|---|---|
| `topics/` | topics (`AdaptiveDialog`) |
| `actions/` | task dialogs (`TaskDialog`): flow, connector, AI prompt and plugin actions |
| `translations/` | localized topics and component text (`{name}.{locale}.mcs.yml`) |
| `variables/` | global variables |
| `settings/` | bot settings components (`BotSettingsComponent`); also a CLI rule, so new files are picked up |
| `entities/` | custom entities |
| `trigger/` | external trigger configurations |
| `skills/` | Bot Framework skills (`SkillComponent`, `kind: SkillDefinition`), which differ from the inline skills in `behaviors/` |
| `custommetrics/` | custom metric definitions |
| `testcases/` | test cases (`TestCaseComponent`, ObjectModel's default projection) |
| `environmentvariables/` | environment variable definitions owned by or used by the agent |
| `workflows/` | the agent's cloud flows |
| `prompts/` | the agent's AI Builder prompts |
| `connectors/` | the custom connectors the agent uses |

---

## Authoring locally: what a CLI agent picks up

Sync reads every file it projected from the cloud. New local files are discovered only where the
CLI layout allows them (D30):

| You add | Result on the next push |
|---|---|
| `behaviors/<name>/` with `SKILL.md` or a `skill.mcs.yml` anchor (plus any files) | a new inline skill |
| a `.mcs.yml` file directly in `behaviors/`, `capabilities/tools/`, `capabilities/knowledge/`, `hooks/` or `settings/` | a new component of the type its `kind` and folder give it |
| a file in `capabilities/knowledge/files/`, in a sub-agent's knowledge files folder, or in a skill folder | a new uploaded file |
| `infrastructure/connections/<logical name>.sync.yaml` | a new connection reference |
| `environmentvariables/<schema name>.mcs.yml` | a new environment variable, when the part of its schema name before the first dot is the agent's schema name or a component references it |
| `workflows/<name>-<new id>/` with `workflow.json` and `metadata.yml` | a new cloud flow |

The scanned folders are derived from `LspProjection.CliRules` (`CliComponentBodyFolders`), so
adding a CLI rule extends the scan. A new `.mcs.yml` file in `topics/`, `actions/`, `agents/` or
another folder isn't picked up for a CLI agent: the end-to-end suite's CLI shape declares
`supportsTopics: false`. Deleting any projected file still deletes its component.

`.yaml` (not `.mcs.yml`) component files in the CLI folders mark an early pre-release layout.
While any remain, missing `.mcs.yml` files aren't treated as deletes, so that layout is never
wiped; a fresh clone moves it to the current layout.

## Classic and CLI differences

| | Classic | CLI |
|---|---|---|
| Layout marker | none | `agent.sync.yaml` |
| `agent.mcs.yml` | always present (clone writes a default) | only for a real `GptComponent` |
| Inline skills | `skills/{name}.mcs.yml` | `behaviors/<folder>/` (anchor, `SKILL.md`, files) |
| Tools | `tools/` | `capabilities/tools/` |
| Connected agents | `agents/{name}.mcs.yml` | `capabilities/tools/` |
| Knowledge sources | `knowledge/` | `capabilities/knowledge/` |
| Uploaded files | `knowledge/files/` | `capabilities/knowledge/files/` |
| Connection references | `connectionreferences.mcs.yml`, not diffed | `infrastructure/connections/*.sync.yaml`, diffed |
| New local files | any `.mcs.yml` file | only in the CLI folders above |
| Hooks and everything else | same folders | same folders |

All other mechanics — the changeset pipeline, three-way merge, read-only components, workflows,
prompts, connectors and environment variables — are shared and described in
[SYNC-SEMANTICS.md](./SYNC-SEMANTICS.md).

---

## Test coverage

- Projection rules: `CliProjectionRuleTests`, `ClassicToolProjectionTests` and
  `CliProjectionShapeTests` in `PowerPlatformLS.UnitTests/Contracts.FileLayout/`.
- Sync: the `CliAgent*Tests`, `NewLocalSkillTests` and `PackagedSkill*Tests` classes in
  `CopilotStudio.Sync.UnitTests/`, built on the `TestData/CliAgentFixtures` agents.
- Real tenant: the `cli-agent` shape of the extension's end-to-end suite
  (`src/vscode-extensions/microsoft-powerplatformlang-extension/client/src/tests/ui/lib/shapes.ts`,
  `npm run test:ui`) clones, edits, pushes and pulls a CLI
  agent's skills and knowledge files.
