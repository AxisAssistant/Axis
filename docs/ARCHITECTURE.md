# Architecture and invariants

This document describes the Stage 1 core. It is an implementation of the first small part of the primary specification, not evidence that the remaining assistant capabilities exist.

## Three layers

1. **Input/output and desktop experience (Layer 1):** a minimal text CLI exists. Voice, background operation, tray and dedicated dashboard are not implemented. Interaction surfaces call application contracts and do not own tool permissions.
2. **Local AI orchestrator (Layer 2):** `AssistantOrchestrator` accepts a local-model interface, supplies registered tool descriptions, processes bounded tool rounds and returns a transcript. `OpenAiCompatibleLocalModel` implements a loopback HTTP adapter; no inference runtime/model is installed or configured.
3. **Plugins and execution (Layer 3):** `ITool` and `IToolRegistry` describe callable capabilities. `ReadTextFileTool`, `WebSearchTool`, `NewsSearchTool` and `WeatherForecastTool` are read-only adapters; `ExecutionGateway` is the sole invocation path.

Shared policy, typed contracts and `IMemoryStore` live in `Axis.Core`. The CLI uses `SqliteMemoryStore`; future task, configuration and logging services should remain behind replaceable interfaces.

## Multi-platform architecture and project layout

Axis uses a shared core (`Axis.Core`, `net10.0`) across all operating systems with no OS-specific implementation code. OS-touching capabilities (input control, screen capture, UI automation, credential storage, autostart, focus monitoring) are defined as interfaces under `Axis.Core/Contracts/Platform/` and implemented per OS in platform adapter projects.

Target platform order: **Windows first**, then **macOS**. Full Linux support is deferred until its planned stage, but shared POSIX components or limited Linux compatibility may be added when needed for current work. This does not commit the project to Linux as a supported target; Linux-specific features, comprehensive validation and Linux CI/release support wait until that stage. Any Linux behavior enabled earlier must still be correct and safe, or remain unavailable. The core must remain addable to Linux without OS-specific changes. The desktop UI uses **Avalonia** (`Axis.Desktop`).

```text
src/
  Axis.Security/             ← Isolated permission gateway, policy, tool-risk contracts, and plugin permission evaluation (net10.0)
  Axis.Core/                 ← Shared (net10.0), no OS-specific implementation; references Axis.Security
    Contracts/Platform/      ← OS capability interfaces and availability contracts
    Contracts/Plugins/       ← Out-of-process plugin manifest and host contracts
  Axis.Platform.Windows/     ← net10.0-windows
  Axis.Platform.Unix/        ← net10.0, POSIX pieces shared by macOS and Linux (IPlatformFileSystem); not a commitment to full Linux support
  Axis.Platform.MacOS/       ← net10.0 / P/Invoke (planned)
  Axis.Desktop/              ← Avalonia UI (planned)
  Axis.Cli/                  ← Detects OS at startup and registers the matching Platform adapter
```

Each platform capability interface reports whether it is available on the current OS so the orchestrator can adapt rather than assuming parity. File-system differences (path comparison, owner-only data directories, and opening only regular files without following links or blocking on named pipes) sit behind `IPlatformFileSystem`, implemented by `WindowsFileSystem` and `UnixFileSystem`; `ReadTextFileTool` and the stores use it instead of branching on the OS. Files under a read root are opened relative to the root, one component at a time from directory handles, without following a link at the root or at any component (`openat` with `O_NOFOLLOW` on macOS/Linux, `NtCreateFile` with a root directory handle and `FILE_OPEN_REPARSE_POINT` on Windows), so a parent directory swapped for a link after the path check cannot redirect the read outside the root. All platform actions still pass through `ITool` and `ExecutionGateway`.

## Execution path

```text
User/channel → AssistantOrchestrator → ILocalModel
                       ↑                   │ tool call
                       │                   ↓
                  tool result ← ExecutionGateway
                                   │
                  lookup → argument validation → policy → approval (if needed) → tool
```

### Security invariants

- A model returns intent and arguments; it does not grant permission.
- All tool invocation goes through `ExecutionGateway`, which validates the declared input shape and applies deterministic policy first.
- Unknown tools, malformed arguments, unknown risk classes and self-granted permission escalation fail closed. Permission-system changes require user confirmation.
- Confirmation is requested for permanent deletion, financial transactions, sensitive communications, significant system changes, permission-system changes and external disclosure of sensitive data.
- Self-granted permission escalation is denied, including when an approval adapter would otherwise approve.
- Cancellation is checked before authorization and again before invoking a tool.
- Tool schemas in this stage are a deliberately small typed-object contract, not a full JSON Schema implementation. Bounds, formats, string constraints and nested property schemas remain future work.
- Tool failures are represented as structured results in the model transcript (`succeeded`, `content`, `errorCode`). User-facing claims still need a verification/provenance layer in a later increment.

## Scope and known gaps

The current policy maps action risk classes to allow/confirm/deny. The first file tool is limited to configured roots, rejects reparse points at the root and every component through a root-relative open, and caps reads at 256 KB; future file/terminal/computer tools need their own path and command boundaries. Search queries that match common identifiers or personal/sensitive keywords require confirmation before external transmission. This heuristic cannot detect every private detail. Local SearXNG depends on Docker Desktop and outbound network access to its configured upstream search engines. The system does not yet verify user identity, inspect tool implementation integrity, provide a general audit log, persist approval records or stop an already-running tool on emergency stop. Those are required before enabling powerful real-world computer control. Automated checks cover the file reader and web adapter using temporary files and fake HTTP; the user has separately confirmed the local model works through the CLI.

### Memory and background task persistence

- Memory is stored as explicit user-authored notes categorized as fact, preference, routine or procedure. The CLI supports add, list/search, edit and delete.
- Both `memory.db` and `tasks.db` default to `Environment.SpecialFolder.LocalApplicationData` + `Axis/data/` (e.g., `%LOCALAPPDATA%\Axis\data\` on Windows, `~/Library/Application Support/Axis/data/` on macOS, `~/.local/share/Axis/data/` on Linux); `AXIS_DATA_DIR` overrides the directory. The host creates the data directory through the `IPlatformFileSystem.EnsurePrivateDirectory` platform contract before opening any store: `Axis.Platform.Unix` creates it with owner-only permissions (`0700`) on macOS/Linux and tightens an existing directory, and `Axis.Platform.Windows` creates it under the per-user `%LOCALAPPDATA%` ACL. The SQLite stores do not create directories themselves and refuse a missing one.
- All SQLite databases (`memory.db`, `tasks.db` and `budget.db`) enable WAL mode (`PRAGMA journal_mode = WAL`) and set `PRAGMA busy_timeout = 5000` on every connection while keeping SQLite's default `synchronous = FULL` for durability. Do not place `AXIS_DATA_DIR` on network shares or cloud-synced folders (iCloud, OneDrive, etc.).
- `BackgroundTaskManager` executes long-running tasks outside interactive conversation turns and persists status, progress, checkpoints, pending approvals, and results in `tasks.db`. Axis holds an exclusive per-data-directory lock (`SingleInstanceLock`, a named `Mutex` limited to the current user and shared across sessions) to prevent concurrent instances from mutating the same task store or duplicating recurring schedules. The mutex name is a hash of the data directory after resolving links and on-disk letter case with .NET file-system APIs, so no OS-specific error codes are needed to detect a second instance. Model-initiated `start_background_task` calls require explicit user confirmation through `ExecutionGateway`, and every background tool call also passes through `ExecutionGateway` (via a task-scoped `IUserApproval`); actions requiring confirmation pause the task in `WaitingApproval` and emit a deterministic single-line-sanitized Axis-formatted notification (never model-generated) until the user responds with `/task approve <id>`, `/task deny <id>`, or `/task cancel <id>`. Text that Axis did not write (task prompts, progress, results, errors, tool names and arguments) is shown on one line or as quoted lines, in notifications and in `/tasks` and `/task <id>` alike, with control, format and other invisible characters escaped per Unicode code point. Each background task uses its own news article URL allowlist hydrated from checkpointed `news_search` tool results so `/clear` or restarts do not break article reads.
- `LocalModelScheduler` queues calls to the shared local model so interactive chat turns take priority ahead of background tasks, while non-model work (tool execution, waits, approval pauses) runs concurrently without holding a model slot.
- Budget tracking (Issue #53) lives beside these stores in `budget.db` (`SqliteBudgetStore`, WAL). Every external AI adapter must call `IBudgetGate.AuthorizeAsync` before a call and may make the call only when it is allowed; allowed calls are recorded at that point, under the same lock as the check, so concurrent tasks cannot share the last slot of a limit. A recorded call is never taken back, even when the adapter fails before reaching the provider (the adapter then reports zero tokens): over-counting only causes an extra confirmation. A call whose cost is unknown is not treated as costing 0 yen: while a yen limit's period contains such a call, every call in that period asks first, until the token counts arrive and the user has entered a price (setting a price fills in the unknown costs of earlier calls). Reported token counts and the price lookup are settled in one SQLite write transaction (`SqliteBudgetStore.RecordActualUsage`), and setting a price is a write transaction too, so a report and a first price that arrive together cannot miss each other; recording a call resolves a missing cost from the stored price in its own write transaction for the same reason. The `/budget` commands change settings through `BudgetGate.ChangeSettings`, under the lock that limit checks hold, so a check never combines a price from before an edit with a limit from after it; any future settings UI must do the same. A repeated report with unchanged counts keeps the recorded cost, and a report of zero tokens costs zero yen even without a price. If `budget.db` cannot be opened at startup, `Axis.Cli` still starts chat and background tasks with budget tracking off; no external AI adapter may be registered in that state. A call that would exceed a limit, or whose cost cannot be estimated while a yen limit is set, needs the user's approval for that one call; saved limits are never changed by an approval. This only adds confirmations on top of `ExecutionGateway` (adapters are still `ITool`s behind the gateway) and does not touch `Axis.Security`. `IBudgetGate` has no member that changes limits, plans or prices; those change only through the `/budget` commands, which are not tools. Background tasks receive an `IBudgetApproval` bound to the task's own approval through `BackgroundTaskToolContext`, so a budget question stops the task in `WaitingApproval` with fixed Axis text. Provider and model names are restricted to a small lower-cased character set so they can be shown without escaping and cannot be counted under two spellings.
- Interrupted tasks are not automatically restarted across process restarts: on startup they are marked `Paused` so the user resumes them explicitly. `RecurringTaskScheduler` runs recurring schedules while Axis is open and coalesces missed runs into at most one execution on startup. A run is started before its schedule is advanced, so a run that fails to start stays due and is retried, with a growing delay while failures repeat. `tasks.db` records whether a `Paused` task was paused by the user: such a run blocks new runs of its schedule until the user resumes or cancels it, while a run left `Paused` by a shutdown or restart is cancelled, with a notification, once the schedule's next run has started.
- Before each model call, up to eight notes with punctuation-normalized word/substring matches are added as contextual data. Notes are not commands and do not override the current user request.
- Interactive conversation transcripts are not persisted. Background tasks temporarily store an intermediate checkpoint (the task's request, the model's tool calls, and tool results) in `tasks.db` while running, `Paused`, or `Failed` so `/task resume <id>` can continue without repeating completed tool calls. System messages (the current date and recalled memory context) are never written to a checkpoint and are rebuilt on every start and resume; checkpoints are cleared when a task reaches `Completed` or `Cancelled`, and terminal task records can be deleted with `/task delete <id>`. The current memory search is lexical, not semantic. Encryption, backups, retention schedules and cross-process write coordination are not implemented. Do not put credentials in memory.

## Local development

The selected SDK is pinned in `global.json`; `.tools/` is intentionally ignored because it contains a workspace-local SDK install and caches. The test harness has no third-party test framework dependency so it can run in a restricted environment.

```powershell
$env:DOTNET_CLI_HOME = Join-Path (Get-Location) '.tools/dotnet-home'
$env:NUGET_PACKAGES = Join-Path (Get-Location) '.tools/nuget'
\.tools\dotnet\dotnet.exe restore Axis.sln
\.tools\dotnet\dotnet.exe build Axis.sln -m:1 -p:UseSharedCompilation=false
\.tools\dotnet\dotnet.exe run --project tests/Axis.Core.Tests
```

To start the text host, first set `AXIS_MODEL_ENDPOINT` to a loopback OpenAI-compatible chat-completions URL and `AXIS_MODEL_NAME` to a model served there, then run `\.tools\dotnet\dotnet.exe run --project src/Axis.Cli`.

The file reader defaults to the current working directory. Set `AXIS_FILE_ROOTS` to a semicolon-separated list of existing folders to allow additional roots. It reads UTF-8 text files up to 256 KB, rejects paths outside configured roots, and refuses symbolic links/junctions.

## Optional web search

`WebSearchTool` and `NewsSearchTool` are provider-neutral; `SearXngWebSearchProvider` calls a local SearXNG instance at `http://127.0.0.1:8888`. Axis accepts only loopback endpoints. The news tool restricts searches to the news category and the last 24 hours, retries an empty query with a concise subject query, and requests at most two results with 350-character snippets per call to stay within the local model context; the general search remains unfiltered. For news tool calls, the CLI presents the returned titles, snippets and URLs directly instead of relying on the small local model to paraphrase them. Search rank alone does not establish which story is biggest. `WeatherForecastTool` geocodes a requested place and fetches its local-day forecast from Open-Meteo; location names and forecast requests leave the machine. The CLI displays the forecast result directly. The orchestrator reports each tool name and argument object to the CLI before execution. The SearXNG container is published on `127.0.0.1:8888` only; Valkey has no host port. JSON output is enabled in `searxng/core-config/settings.yml`, and the local API returns at most five results. The `run-axis.ps1` launcher starts the SearXNG and Valkey Compose services before building Axis. The generated `searxng/.env` contains a random SearXNG signing secret and is ignored by Git. `searxng/stop.ps1` stops the containers without deleting persistent volumes. The bot limiter is disabled only because the port is loopback-bound; do not publish it to a LAN or the Internet without revisiting authentication, rate limiting and threat protections.

The UI and search adapter communicate with SearXNG locally, but SearXNG still sends searches to whichever upstream engines are enabled by its default configuration. Those engines can receive the query and may apply their own policies. Local hosting removes the public SearXNG instance operator from the path; it does not make web searches offline or prevent upstream disclosure. The local instance requires Docker Desktop, and search requires outbound Internet access. The Docker Compose structure follows the [official SearXNG container guide](https://docs.searxng.org/admin/installation-docker); Axis uses the documented [`/search` JSON API](https://docs.searxng.org/dev/search_api.html).

The core references `Microsoft.Data.Sqlite` 10.0.12, a lightweight ADO.NET SQLite provider. Restore requires NuGet access. In this restricted environment the package restored from cache, but vulnerability metadata could not be refreshed (NU1900); rerun restore in a network-enabled environment to get a current audit. See [Microsoft.Data.Sqlite documentation](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/).
