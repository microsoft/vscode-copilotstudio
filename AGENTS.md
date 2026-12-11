# AGENTS.md

This file provides guidance to AI coding agents and automation harnesses when working with code in this repository.

## Project Overview

This is the Copilot Studio Extension for Visual Studio Code - a hybrid TypeScript/C# project that provides a full-featured VS Code extension for editing Microsoft Copilot Studio agents. The extension enables developers to clone agents locally, edit components (topics, triggers, actions, knowledge sources) in YAML format, and sync changes bidirectionally with cloud environments. IntelliSense is powered by a Language Server Protocol (LSP) backend written in C#.

**Current State:** Generally Available (GA)

**Documentation:** https://learn.microsoft.com/en-us/microsoft-copilot-studio/visual-studio-code-extension-overview

**Build constraint:** Full .NET restore/build currently depends on internal `Microsoft.Agents.*` NuGet packages. Migration from the internal Dataverse authoring SDK to PAC CLI delegation is in progress to make external builds reproducible.

## Build and Test Commands

### TypeScript / VS Code Extension

The `package.json` is located at `src/vscode-extensions/microsoft-powerplatformlang-extension/package.json`. All npm commands must be run from that directory.

```bash
# Change to the extension directory first
cd src/vscode-extensions/microsoft-powerplatformlang-extension

# Install dependencies
npm install

# The parent src/vscode-extensions/.npmrc sets omit-lockfile-registry-resolved=true
# so lockfile updates omit registry/feed-specific resolved URLs. Do not add
# registry or feed URLs to committed .npmrc or package-lock.json files;
# registry/feed/auth configuration belongs in user npm config or CI restore-time
# configuration.

# Build everything (LSP + type check + esbuild bundle)
npm run compile

# Build only the C# language server for current platform
npm run buildLsp

# Watch LSP for changes (rebuilds on save)
npm run watchLsp

# Type check only (no emit)
npm run check-types

# Lint
npm run lint

# Run VS Code extension tests
npm test

# Package a target-specific pre-release VSIX (default target: win32-x64)
npm run package -- --target win32-x64

# Watch TypeScript compilation
npm run watch
```

### VSIX Packaging

Packaging requires the same internal NuGet restore access as the .NET build. The `npm run package` script publishes the target language server, runs TypeScript type checking, bundles production JavaScript, and invokes `vsce` for the requested VS Code target.

```bash
cd src/vscode-extensions/microsoft-powerplatformlang-extension
npm install
npm run package -- --target win32-x64
```

Supported targets:

| .NET runtime | VS Code target |
|--------------|----------------|
| `win-x64` | `win32-x64` |
| `win-arm64` | `win32-arm64` |
| `linux-x64` | `linux-x64` |
| `linux-arm64` | `linux-arm64` |
| `osx-x64` | `darwin-x64` |
| `osx-x64` | `darwin-arm64` |

```bash
npm run package -- --target <vs-code-target>
```

The package script cleans `lspOut/` before publishing, so repeat `npm run package -- --target <vs-code-target>` for each VSIX target you need. Use `--out <path>` to choose the VSIX output path, `--version <x.y.z>` to stamp the VSIX version (default `0.0.1`), `--configuration Debug` for a Debug LSP publish, or `--no-pre-release` to omit the VSIX pre-release flag (VSIXes are marked pre-release by default).

#### Prompt example: producing a VSIX

Ask the harness in plain language, naming the VS Code target. Example prompts:

> Generate a VSIX for `darwin-arm64`.

> Build a `win32-x64` VSIX at version 1.4.0.

The agent should:

1. Map the requested target to a supported VS Code target in the table above. If the request names something that isn't a valid VS Code target (e.g. `ios-x64`), stop and ask which target was meant rather than guessing.
2. Run the package script from the extension directory, passing `--version` when the user specified one (otherwise the `0.0.1` default applies):

   ```bash
   cd src/vscode-extensions/microsoft-powerplatformlang-extension
   npm run package -- --target darwin-arm64 --version 1.4.0
   ```

3. Report the full path of the produced `.vsix` (written to the extension directory as `vscode-copilotstudio-<target>-<version>.vsix` unless `--out` is given).

The MSBuild `extension.proj` contains the internal multi-platform packaging flow. It publishes self-contained language server binaries for all six targets and then packages each VSIX, but its `VSIXPack` target currently expects `vsce` at `src/vscode-extensions/node_modules/.bin/vsce`; prefer `npm run package -- --target <vs-code-target>` for harness-driven single-target packaging.

### .NET / Language Server

```bash
# Restore, build, and test the same traversal project used by PR CI
dotnet restore src/build.proj
dotnet build src/build.proj --no-restore --configuration Debug -p:langversion=preview
dotnet test src/build.proj --no-build --no-restore --configuration Debug

# Build the language server solution
dotnet build src/LanguageServers/PowerPlatformLS/PowerPlatformLS.sln

# Run all .NET unit tests
dotnet test src/LanguageServers/PowerPlatformLS/PowerPlatformLS.sln

# Run a single test by filter
dotnet test --filter "FullyQualifiedName~Namespace.ClassName.MethodName" src/LanguageServers/PowerPlatformLS/PowerPlatformLS.sln

# Create NuGet packages
dotnet pack --no-build --no-restore -c debug src/LanguageServers/PowerPlatformLS/PowerPlatformLS.sln
```

### LSP Journal Tests

```bash
# Run one journal test
dotnet run --project src/LanguageServers/PowerPlatformLS/Tools/LspJournalCli -- lifecycle

# Run all journal tests
dotnet run --project src/LanguageServers/PowerPlatformLS/Tools/LspJournalCli -- --all

# Accept pending journal changes
dotnet run --project src/LanguageServers/PowerPlatformLS/Tools/LspJournalCli -- accept lifecycle

# List pending journal changes
dotnet run --project src/LanguageServers/PowerPlatformLS/Tools/LspJournalCli -- pending
```

### Development Workflow

1. Open the repo in VS Code
2. Press **F5** to launch the Extension Development Host
3. The extension activates and starts the language server automatically
4. For .NET language server debugging, attach to the `LanguageServerHost` process

### Prerequisites

- .NET 10.0 SDK (specified in `global.json`)
- Node.js 22 LTS
- VS Code 1.108.0+

## Architecture

### High-Level Communication Flow

```
VS Code Extension (TypeScript)
    |
    | JSON-RPC over named pipe (Windows) / Unix socket (macOS/Linux)
    v
LanguageServerHost.exe (C# / .NET 10)
    |
    | DI-based handler routing
    v
Language Implementations + Sync services (MCS / PowerFx / YAML / CopilotStudio.Sync)
    |
    | Pluggable rules
    v
Completions, Diagnostics, Semantic Tokens, Go-to-Definition
```

### TypeScript Extension (`src/vscode-extensions/microsoft-powerplatformlang-extension/`)

**Entry Point:** `client/src/extension.ts`

Initialization sequence:
1. Generate session ID (UUID) for telemetry
2. Initialize logger with session context
3. Register auth commands (signIn, resetAccount, reportIssue) - no LSP dependency
4. Initialize and start LSP client (blocking - all downstream features depend on this)
5. Register LSP-dependent features: tree views, SCM, workspace management, sync commands
6. Run post-open async workflow (e.g., open cloned `.mcs.yml` file)

**Directory Structure:**

| Directory | Purpose |
|-----------|---------|
| `client/src/commands/` | Command handlers (clone, sync, reattach, auth) |
| `client/src/services/` | Core services: LSP client singleton, logger, telemetry |
| `client/src/clone/` | Agent cloning: remote tree view, environment/agent picker, workspace creation |
| `client/src/sync/` | Workspace sync: change tracking, SCM integration, local/remote file providers |
| `client/src/clients/` | External API clients: Dataverse, BAP (Business Application Platform), auth/account |
| `client/src/knowledgeFiles/` | Knowledge source management: virtual filesystem, upload/download, diff |
| `client/src/botComponents/` | Bot component APIs: Dataverse HTTP wrapper, schema name utilities |
| `client/src/generated/` | Generated TypeScript models |
| `client/src/startup/` | Post-activation logic (open cloned file after workspace add) |
| `client/src/tests/` | VS Code host tests |
| `client/src/utils/` | Utilities: URI comparison, cluster lookup |

**Key Services:**

- **`services/lspClient.ts`** - Singleton proxy pattern for the LSP `LanguageClient`. Wraps all LSP requests with telemetry middleware (logs method + response code, throws on non-200). Must initialize before other features load.
- **`services/logger.ts`** - Unified logger with PII redaction (`<pii>text</pii>` → `[REDACTED]` in telemetry). Sends to Application Insights and shows VS Code UI messages.
- **`clients/account.ts`** - Microsoft auth via VS Code's built-in auth provider. Supports cluster-specific token scopes (Prod, GCC High, Mooncake, etc.). Uses coalesced async pattern to prevent concurrent auth dialogs.
- **`clients/dataverseClient.ts`** - OData client for agent listing, solution versions, WhoAmI. Caches per environment, marks 403 failures as permanent.
- **`clients/bapClient.ts`** - Environment discovery by SKU (Developer, Trial, Sandbox, etc.) with progressive loading and cancellation support.

**Command Registration Pattern:**
```typescript
export const registerXCommand = (context: ExtensionContext) => {
  const command = commands.registerCommand('microsoft-copilot-studio.x', async (params?) => {
    // Handle logic
  });
  context.subscriptions.push(command);
};
```

**Tree Views:**

1. **Remote Agents Tree** (`clone/tree.ts`) - Hierarchical browser: SKU sections → Environments (lazy-loaded) → Agents. Uses discriminated unions with type guards for exhaustive pattern matching. Debounced refresh, cached environments per SKU.
2. **Agent Changes Tree** (`sync/agentChangesTreeProvider.ts`) - Three-level hierarchy: Agent → ChangeGroup (Local/Remote) → ChangeItem. Color-coded icons (green=create, blue=update, red=delete). Context values (`changeGroup-local`, `changeGroup-remote`) control menu visibility.
3. **Workspace Agents Tree** (`clone/agentDirectory.ts`) - Shows locally connected agent workspaces.
4. **Remote Knowledge Files Tree** (`knowledgeFiles/`) - Shows remote knowledge file entries through a virtual filesystem provider.

**Clone Workflow:**
1. User invokes Clone Agent → QuickPick for environment/agent (or paste URL)
2. LSP `powerplatformls/cloneAgent` request fetches agent
3. Writes `.mcs/conn.json` (connection metadata) to workspace
4. Adds workspace folder to VS Code, triggers post-open instruction

**Sync Operations (Agent Changes view + state machine):**
- **Preview (Fetch)** - `powerplatformls/getRemoteChanges` - read-only diff, no file writes
- **Get (Pull)** - `powerplatformls/syncPull` - downloads remote components to local
- **Apply (Push)** - fetches first, blocks if diagnostics have errors or non-knowledge remote changes exist, then uploads local changes via `powerplatformls/syncPush`
- States: `Idle → Fetching/Pulling/Pushing` - prevents concurrent operations and drives the `mcs.isSyncing` context key
- Classic SCM mode is deprecated in favor of the Agent Changes tree; related SCM code remains for backward compatibility but is not the active UX.

**File System Providers for Diffs:**
- `mcs-local://` - Original local file (from last sync)
- `mcs-remote://` - Current remote state
- `virtualKnowledge://` - Remote knowledge files
- VS Code's built-in diff view compares them

**Implemented LSP Custom Methods / Notifications:**
```
powerplatformls/onAgentDirectoryChange
powerplatformls/cloneAgent
powerplatformls/getCachedFile
powerplatformls/getLocalChanges
powerplatformls/getRemoteChanges
powerplatformls/getRemoteFile
powerplatformls/getWorkspaceDetails
powerplatformls/reattachAgent
powerplatformls/syncPull
powerplatformls/syncPush
workspace/listWorkspaces
```

### C# Language Server (`src/LanguageServers/`)

#### CLaSP Framework (`CLaSP/`)

Common Language Server Protocol Framework providing core abstractions:

- **`AbstractLanguageServer<TRequestContext>`** - Generic base implementing JSON-RPC communication. Manages request queue and handler provider lifecycle.
- **`IMethodHandler`** hierarchy - `IRequestHandler<TReq, TResp, TCtx>` (request/response), `INotificationHandler<TReq, TCtx>` (fire-and-forget). Routed by `LanguageServerEndpointAttribute` metadata.
- **`IRequestExecutionQueue<TRequestContext>`** - Serializes mutating requests, parallelizes read-only requests.
- **`HandlerProvider`** - Discovers handlers via reflection, routes by method name.
- **`ILspServices`** - Service container abstraction for DI.

#### PowerPlatformLS Solution (`PowerPlatformLS/`)

**Module Pattern:** Each language registers as an `ILspModule` with its own DI registrations:

| Module | Purpose |
|--------|---------|
| `CoreLspModule` | Base LSP infrastructure, shared handlers |
| `McsLspModule` | Copilot Studio language features |
| `PowerFxLspModule` | PowerFx expression support |
| `YamlLspModule` | YAML editing support |
| `PullAgentLspModule` | Agent sync and remote operations |

**Contract/Implementation Separation:**

| Project | Role |
|---------|------|
| `Contracts.FileLayout` | File path contracts (`AgentFilePath`), workspace interfaces (`IMcsWorkspace`), parser interfaces (`IMcsFileParser`) |
| `Contracts.Internal` | Core abstractions: `ILanguageAbstraction`, `RequestContext` (read-only struct), `LspDocument`, `Workspace` |
| `Contracts.LSP` | LSP model types, URI conversion utilities |
| `Impl.Core` | Language server host, request context resolution, core handlers (signature help, file watchers, code actions) |
| `Impl.Language.CopilotStudio` | MCS language: completion (BotElement schema), diagnostics, semantic tokens, go-to-definition |
| `Impl.Language.PowerFx` | PowerFx: expression completions, signature help, diagnostics |
| `Impl.Language.Yaml` | YAML: key/value completions, unique ID validation |
| `Impl.PullAgent` | Dataverse sync: clone, pull, push, remote file fetch, change detection |

#### Shared C# Sync/Core Projects (`src/`)

| Project | Role |
|---------|------|
| `CopilotStudio.McsCore` | Shared file-layout, projection, parsing, and path logic used by the LSP and sync layers |
| `CopilotStudio.Sync` | Reusable sync implementation for clone, pull, push, diffing, Dataverse access, and workspace projection |
| `CopilotStudio.Sync.UnitTests` / `CopilotStudio.Sync.E2ETests` / `CopilotStudio.Sync.TestHarness` | Tests and harnesses for the shared sync library |

**Authoring projection ownership:** ObjectModel owns agent primitives and their default file projection. `CopilotStudio.Sync` / `CopilotStudio.McsCore` owns VS Code and agent-specific projection behavior, including CliCopilot authoring-layout paths. Public Sync seams should expose that existing projection narrowly for consumers such as PAC; do not redesign projection or move PAC-owned Dataverse solution package emission into Sync.

**Language Routing:**
```
Request → LspUriFactory.FromJsonElement() → FileLspUri
       → WorkspacePath.TryGetLanguageType(filePath)
       → LanguageType (CopilotStudio | PowerFx | Yaml)
       → ILanguageAbstraction instance
       → Language-specific handler
```

**Pattern Detection:**
- `*.mcs.yml`, `*.mcs.yaml`, `botdefinition.json`, `icon.png` → Copilot Studio language
- `*.fx1`, PowerFx expressions in YAML properties → PowerFx language
- `*.yml`, `*.yaml` → YAML language

**Pluggable Rule Processors:**
- `CompletionRulesProcessor<DocType>` - Filters rules by trigger character, collects `CompletionItem[]`
- `ValidationRulesProcessor<DocType>` - Runs all rules, emits `Diagnostic[]` via `IDiagnosticsPublisher`
- Rules implement `ICompletionRule<T>` or `IValidationRule<T>` and are registered per document type

**Key Architectural Decisions:**
- `RequestContext` is a read-only struct (value semantics) preventing shared state mutations in async handlers
- Workspaces are resolved per agent directory with lazy document creation
- `LspUriFactory` abstracts URI scheme handling for future extensibility (git, ssh, vscode-remote)

#### LspJournalCli (`Tools/LspJournalCli/`)

Self-validating journal-based testing tool:
1. Load `.journal.json` (steps + expected responses)
2. Execute each step against a running LSP server
3. First run: RECORD baseline (creates `.pending/` shadow file)
4. Subsequent runs: PASS if actual matches expected
5. Material changes produce pending files for human review/acceptance

### Agent Workspace File Structure

The complete, code-verified inventory of every workspace file lives in `src/CopilotStudio.Sync/`:

- [`SYNC-SEMANTICS.md`](src/CopilotStudio.Sync/SYNC-SEMANTICS.md) - workspace kinds, file types, naming, clone/pull/push, `.mcs/` hidden state, read-only components, change detection, merge and conflicts, standalone workflow projects.
- [`SYNC-SEMANTICS-CLI.md`](src/CopilotStudio.Sync/SYNC-SEMANTICS-CLI.md) - CLI agents (`AuthoringShape.CliCopilot`).
- [`SYNC-SEMANTICS-CLASSIC.md`](src/CopilotStudio.Sync/SYNC-SEMANTICS-CLASSIC.md) - classic agents and component collections.

Summary (folders appear only when the agent has content for them):

```
agent-name/
  settings.mcs.yml        # Agent identity and settings (BotEntity), both shapes
  agent.mcs.yml           # Classic: instructions and orchestration (GptComponent)
  agent.sync.yaml         # CLI: layout marker (layoutVersion: 1)
  icon.png                # Agent icon
  references.mcs.yml      # Component collection references
  connectionreferences.mcs.yml             # Classic: all connection references
  infrastructure/connections/*.sync.yaml   # CLI: one connection reference per file
  topics/ actions/ agents/ hooks/ variables/ settings/ entities/ trigger/
  translations/ custommetrics/ testcases/ skills/  # Components, both shapes (skills/ = Bot Framework skills)
  tools/ knowledge/[files/]                # Classic: tools, knowledge sources and files; agent skills go in skills/
  behaviors/ capabilities/tools/ capabilities/knowledge/[files/]   # CLI: agent skills, tools, knowledge
  environmentvariables/   # Environment variable definitions
  workflows/<name>-<id>/  # Cloud flows (workflow.json, metadata.yml)
  prompts/<name>-<id>/    # AI Builder prompts (prompt.json, metadata.yml)
  connectors/<name>-<id>/ # Custom connectors
  .mcs/                   # Hidden sync state: conn.json, botdefinition.json (cloud cache),
                          # changetoken.txt, and per-asset baselines such as .knowledge-sync.json
```

Component collections are separate workspaces rooted at `collection.mcs.yml`, and standalone workflow projects are marked by `workflow.sync.yaml`. The VS Code extension, pac and msagent all read and write this layout; see "Tools that share this layout" in `SYNC-SEMANTICS.md`.

## Configuration

### Build Configuration

| File | Purpose |
|------|---------|
| `global.json` | .NET SDK 10.0.100, rollForward: latestFeature |
| `Directory.Build.props` | C# 12.0, nullable enable, implicit usings, docs generation |
| `Directory.Build.targets` | Central package management, assembly signing, Nullable.Extended.Analyzer |
| `src/Packages.props` | Centralized NuGet package versions |
| `version.json` | Nerdbank.GitVersioning: version 1.11, release branches `release/*` |
| `nuget.config` | NuGet package sources; currently lists nuget.org while some `Microsoft.Agents.*` dependencies still require internal restore access |
| `tsconfig.json` | TypeScript strict mode, ES2022 target, Node16 modules |
| `eslint.config.mjs` | Flat config: curly required, eqeqeq, no-throw-literal, semicolons |
| `esbuild.js` | Bundles `client/src/extension.ts` → `dist/extension.js` (CommonJS) |
| `extension.proj` | MSBuild targets for multi-platform LSP publish + VSIX packaging |

### Multi-Platform Publishing

The extension publishes LSP binaries for 6 platforms via `extension.proj`:
- `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`
- Each publish uses `--self-contained` and `PublishSingleFile`
- macOS uses x64 binary for both x64 and arm64 targets

### LSP Transport

- Windows: Named pipes
- macOS/Linux: Unix domain sockets
- Also supports stdio and JSON file-based communication
- CLI args: `--sessionid`, `--enabletelemetry`, `--file`/`--pipe`/`--stdio`

## Testing Strategy

### .NET Tests
- Framework: xUnit 2.4.1 with Moq 4.16.1
- Locations: `src/LanguageServers/PowerPlatformLS/UnitTests/PowerPlatformLS.UnitTests/`, `src/CopilotStudio.Sync.UnitTests/`, and `src/CopilotStudio.Sync.E2ETests/`
- 530+ unit tests + 13 LSP journal tests
- Test data in `UnitTests/PowerPlatformLS.UnitTests/TestData/`

### TypeScript Tests
- Framework: Node test runner inside a VS Code Extension Host via `@vscode/test-electron`
- Location: `client/src/tests/host/`
- Test workspace: `LanguageServers/PowerPlatformLS/UnitTests/PowerPlatformLS.UnitTests/TestData/WorkspaceWithSubAgents`
- Runner: `scripts/runHostTests.js` loads `client/out/tests/host/runner.js`

### End-to-End Suite (real tenant)
Drives the real extension in a VS Code window, over the LSP client and server,
against a real Dataverse environment. Nothing in the product path is stubbed.

**Setup is one file.** Copy the committed template at the extension root and fill in your own
environment — it is gitignored and holds no secrets:

```bash
cd src/vscode-extensions/microsoft-powerplatformlang-extension
cp lspe2e.config.example.json lspe2e.config.json   # copy on Windows
```

`lspe2e.config.json` must sit next to `package.json` at the extension root. `environmentId`
identifies the development environment to use, and its Dataverse URL is resolved through BAP.
Running any `test:ui` script without it prints the full path, the template and these
instructions. A seeded sign-in is also required, plus
`msagent` signed in to that same environment for cleanup, and `pac`, `msagent` as well for the interop
group.

```bash
cd src/vscode-extensions/microsoft-powerplatformlang-extension
npm run test:ui:signin       # one-time: seed the cached sign-in
npm run test:ui:smoke        # 4 scenarios, 8 runs — clone, push, pull — ~3 min
npm run test:ui              # 28 scenarios, 52 runs — everything — ~20 min

npm run test:ui:vscode       # 20 scenarios, 40 runs — the extension on its own — ~14 min
npm run test:ui:workflow     # 4 scenarios, 4 runs — a standalone cloud flow — ~3 min
npm run test:ui:interop      # 4 scenarios, 8 runs — vscode / pac / msagent compatibility — ~3 min
npm run test:ui:clean        # delete leftover agents and cloud flows by name prefix
```

The scenario catalogue is `client/src/tests/ui/lib/groups.ts` and the shapes are
`client/src/tests/ui/lib/shapes.ts`; scenarios themselves live in
`client/src/tests/ui/scenarios/`. Report for each run — transcript, `run-report.json`,
`ledger.json`, per-failure logs and the cloned workspaces — are left in
`%TEMP%\mcs-lsp-e2e\<run>\`.

## CI/CD
- Pull requests to `main` run `.github/workflows/pr.yml`, which restores, builds, and tests `src/build.proj` in Debug configuration.
- Pushes to `main` are triggered directly by Azure DevOps using `.azdo/OneBranch.Push.yml`, which imports the existing build/sign/package/publish stages from `Microsoft.Botframework.Builds`.
- Native CI runs once per `main` push, including bot pushes; the former GitHub workflow excluded the Dependabot actor. PR validation and nightly scheduling are unchanged.
- Cutover requires merging the shared template in `Microsoft.Botframework.Builds` first, then configuring Azure DevOps pipeline `31673` (`Agents-VSIX-Push`) to use this repository and `.azdo/OneBranch.Push.yml` on `main`. Authorize the GitHub connection and shared template repository, use the YAML CI trigger without a UI override, and update any required GitHub checks. The merge that introduces this file needs a manually queued build if cutover occurs afterward.
- New issues are automatically labeled by `.github/workflows/auto-label-triage.yml`.
- `.github/workflows/issue-auto-analyser.md` uses Copilot to assess newly opened external bug reports, accepting equivalent section wording and requesting only clearly missing information. Public external inputs are enabled only for this repository, shell tools are disabled, threat detection fails closed, and diagnostic issue reporting is disabled. A custom `request_info` safe-output job requires successful assessment and detection, checks the opening-event title/body against current state and the absence of comments, posts the request before adding `Need Info`, and rechecks for intervening interactions before labeling. It can only comment and label the triggering issue; it cannot close issues. Only issues created on or after November 3, 2026 at 00:00 UTC-06 (06:00 UTC) are eligible. Install the official compiler with `gh extension install github/gh-aw --pin v1.0.1`, edit the Markdown source, then run `gh aw compile issue-auto-analyser` and include the generated `.lock.yml`. Organization Copilot policy must permit organization-billed CLI requests (`copilot-requests: write`); no personal token is configured.
- `.github/workflows/close-needs-info.yml` is a separate deterministic daily/manual sweep, disabled unless the repository Actions variable `ISSUE_ANALYSER_AUTO_CLOSE` equals `true`. It closes eligible post-cutoff `Need Info` issues as `not_planned` only after seven days with no interactions, using the latest issue update, comment creation/edit and issue-event timestamps, including bot activity. It rechecks immediately before closing. Assigned, locked, milestoned or otherwise classified issues are excluded; removing `Need Info` also excludes an issue. Enabling closure applies to all eligible post-cutoff `Need Info` issues, including ones labeled during rollout, so review them before enabling it. Validate with `gh aw compile issue-auto-analyser --no-emit` and `gh aw lint .github/workflows/issue-auto-analyser.md .github/workflows/issue-auto-analyser.lock.yml .github/workflows/close-needs-info.yml`.

## Important Notes
- Do not commit registry/feed URLs to npm config or lockfiles; committed npm lockfiles should stay independent of restore registry.
- Expect external .NET restores/builds to fail until the internal `Microsoft.Agents.*` dependency is removed or restore access is configured.
- `McsYamlReader` / `McsYamlWriter` (`src/CopilotStudio.McsCore/Yaml/`) parse and emit the YAML dialect these workspaces use, verified by differential tests against YamlDotNet. Anchors, aliases, tags, flow collections, block scalars and explicit keys are supported; multi-document streams, merge keys and non-text keys are rejected, and scalars are never type-coerced during parsing. Alias expansion is capped so a billion-laughs document fails fast.
- `YamlDotNet` is a **test-only** dependency. `src/CopilotStudio.Sync.UnitTests/Yaml/` uses it as the reference implementation for differential tests; no shipping project may reference it.
- Set `MCS_YAML_CORPUS_ROOT` to a folder of real agent workspaces to run the YAML corpus and byte-identity tests against real data.
- Keep `src/CopilotStudio.Sync/SYNC-SEMANTICS*.md` evergreen. A change that adds, moves, renames or removes a workspace file or folder, a `.mcs/` file or a `*.sync.yaml` overlay, or that changes a projection rule (`LspProjection.Rules`, `LspProjection.CliRules`), CLI detection, skill folders, connection references, or clone/pull/push/merge/change-detection behavior must update the matching document in the same PR (the "Keeping these documents current" section of `SYNC-SEMANTICS.md` maps changes to documents). Verify paths against the code rather than from memory; for example, project a test fixture with `CliAgentRoundTripReadTests.PushFixtureAsClone` and list the in-memory workspace.
