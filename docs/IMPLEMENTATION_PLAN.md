# Implementation plan and environment assessment

## 1. Authority and requirement status

`AI_ASSISTANT_SPEC.md` is the primary specification. This plan does not promote a Desired or Proposed feature into a confirmed requirement.

### Confirmed requirements

- Three distinct layers: (1) input/output and desktop experience, (2) local AI orchestrator, and (3) plugins/computer/web/delegated execution. Shared infrastructure serves all three.
- Bilingual English/Japanese text and voice interaction; follow-up conversation without a permanently open app window.
- Both coexistence and dedicated desktop operating modes, with voice retained and remote access if implemented.
- Central orchestration runs locally, understands context, selects plugins/functions and decides when to delegate harder work.
- Extensible integrations, general computer and web execution, and stronger-model delegation interfaces.
- Persistent recall across sessions/restarts, including recurring tasks/routines.
- Approved broad autonomy policy and independent enforcement across tools, plugins, computer control, terminal and delegated workers. External content is untrusted. User can interrupt. Confirmation is required for the consequential actions listed in the spec.

### Desired goals

- Ambient context awareness and useful proactive behavior, without treating every overheard statement as a command.
- Remote calling/messaging and remote task control.
- Self-update (create and test modifications on a branch, apply only after user approval with rollback; permission system cannot be modified by the assistant) and self-authored plugins (autonomous install when no new permissions are required; confirmation required for new permissions).

### Approved architectural decisions

- **Multi-platform structure:** Core (`Axis.Core`, `net10.0`) is shared across all OSes with no OS-specific code. OS-touching functionality lives behind interfaces in `Axis.Core/Contracts/Platform/` and is implemented per OS (Windows first, then macOS). Full Linux support is deferred, though shared POSIX components or limited Linux compatibility may be added when needed for current work; this is not a Linux support commitment. Linux-specific features, comprehensive validation and Linux CI/release support wait until the planned Linux stage. Any Linux behavior enabled earlier must be correct and safe or remain unavailable. Each platform adapter reports capability availability on the current OS, and all execution still passes through the core permission gateway.
- **Desktop UI:** **Avalonia** (`Axis.Desktop`) for both the tray experience and dedicated-mode dashboard. WPF, WinUI, and MAUI are not used.
- **Plugins (Issue #2):** Out-of-process plugins (MCP is the first candidate protocol). Every plugin declares its required permissions and is restricted at runtime to that declaration.
- **MCP plugin host rebuild (Issue #34):** Use the official C# `ModelContextProtocol` SDK over stdio; discover tool names and JSON Schemas from the server; keep risk decisions in Axis/user policy; confirm each start; use Windows AppContainer with explicit filesystem and process-wide internet grants. Do not start plugins on macOS until a supported sandbox is selected.
- **External AI delegation (Issue #3, Backlog):** Provider-independent delegation interface supporting agent-type adapters (official CLI in a separate process and isolated working directory; Codex CLI first) and model-API-type adapters (starting with an OpenAI-compatible API adapter). Main orchestrator always stays local on loopback; budget is unlimited by default and user-configurable. Starts after plugin contracts, background task management, and budget tracking are in place.

### Proposed features, not commitments

- Automatic/mixed-language detection, interruption-aware speech, natural turn-taking, adjustable listening/retention controls.
- Dashboard status details beyond time and running tasks; preserved state during mode switches.
- Planner/decomposition, verification, recovery, routing policy, plugin discovery/lifecycle, multi-provider support.
- Memory categorization, consolidation/edit/delete/retention/backup, preference learning, persistent background task scheduling and recovery, resource monitoring, emergency stop, credential vault, central configuration, remote identity/context continuity and completion notifications.
- Specific languages, frameworks, databases, model runtimes/providers, UI frameworks, plugin protocols, remote providers and hardware thresholds.

## 2. Environment findings

Observed in this workspace on 2026-11-29:

- Windows host (`Microsoft Windows 10.0.26300` OS build string), PowerShell 7.6.9.
- Node.js v24.18.0 and system .NET SDK 9.0.321 are available; .NET 6–9 runtimes are present. A .NET 10.0.404 SDK was later installed under workspace `.tools`. Python resolves to a Windows Store alias that cannot launch. `ollama` was not found on PATH during initial inspection.
- WMI/CIM access is denied here. The user subsequently supplied CPU/RAM/GPU specs: Ryzen 5 3600X, 16 GB RAM, RTX 2060 Super with 8 GB VRAM.
- After the initial inspection, the user installed Ollama and confirmed that `qwen3.5:4b` works through the Axis CLI. Driver version and performance measurements are not available in this environment.
- Docker Desktop 4.100.1 is installed and its Linux engine is working. Docker Compose hosts local SearXNG and Valkey; no separate WSL distribution was present when checked.
- The initial repository directory contained the specification only and was not a Git repository. The existing `.git` path is read-only in this environment, so Git metadata could not be initialized.
- No system-level SDK installation was performed. NuGet dependency restore was completed, but refreshing NuGet vulnerability metadata failed because the feed was unreachable (NU1900).

.NET 9 support ended on 2026-11-10. Microsoft's current support table lists .NET 10 as LTS through 2028-11-14. The implementation targets .NET 10. Source: [Microsoft .NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy).

## 3. Proposed technology direction

All items in this section are recommendations, not new user requirements.

| Area | Initial recommendation | Why | Main trade-off / decision gate |
|---|---|---|---|
| Core/orchestrator | C# on .NET 10 LTS (decided) | Shared `Axis.Core` (`net10.0`) across all OSes with strong async/concurrency support and typed contracts; OS-touching features isolated in per-OS adapters (Windows first, then macOS). Full Linux support is deferred, while shared POSIX components or limited Linux compatibility may be added when needed without changing Core. | Platform adapters must report capability availability per OS rather than assuming feature parity across Windows/macOS/Linux. Linux-specific features and comprehensive validation wait for the Linux stage. |
| Process topology | User-session interaction host plus separate orchestration/execution host; local authenticated IPC (initially named pipes / Unix domain sockets) | Services cannot safely own an interactive desktop; separate session/UI from durable work and permission enforcement | Adds IPC, identity and lifecycle complexity. Decide service installation/elevation only after threat model and UX prototype. |
| Layer 1 | Start with text CLI/dev host; **Avalonia** (`Axis.Desktop`) decided for tray/voice surface and dedicated fullscreen dashboard | Enables testing core before UI build-out; Avalonia shares one codebase across Windows, macOS, and future Linux | CLI is a development surface, not the final natural voice experience. OS-specific window behavior (e.g., non-focus-stealing coexistence windows) stays in platform adapters. |
| Layer 2 | Local-model adapter interface; initial endpoint adapter for a local inference server using a documented HTTP/JSON contract | Keeps orchestration local (loopback-only) and allows runtime/model replacement | Endpoint compatibility and tool calling vary; do not bind permission decisions to model output. Choose runtime only after hardware benchmark and bilingual evaluation. |
| Layer 3 | Versioned typed tool contract and out-of-process plugin contract (MCP first candidate) with declared permissions, runtime enforcement, and provider-independent delegation adapters | Separates service-specific behavior from orchestration, isolates faulty plugins, and supports agent-type / model-API-type external AI workers | Dynamic plugin loading expands attack surface. Require declared permission manifests and runtime enforcement; defer external AI delegation until plugin, background task, and budget foundations exist. |
| Permission enforcement | Deterministic policy service in execution path; classify action and context, then allow/deny/require approval; tool execution cannot bypass it | Satisfies independent enforcement across model, terminal, browser, plugin, platform adapter, and delegated paths | Separate permission gateway/policy/approval from assistant-modifiable code. Tests must prove bypass resistance. |
| Memory/tasks | SQLite behind repository interfaces for local durable state; `ICredentialStore` platform adapter (Windows Credential Manager/DPAPI on Windows, Keychain on macOS) | Simple local deployment, transactions and restart recovery; user data stored under `LocalApplicationData` with owner-only (`0700`) permissions on macOS/Linux | SQLite is single-writer oriented; multi-process writes need a single owner/queue. Encryption and retention need design, not assumed. |
| Voice | Pluggable ASR/TTS interfaces; evaluate local bilingual engines first, cloud optional only with explicit data/budget policy | Supports English/Japanese and privacy-conscious routing without coupling core | Japanese quality, latency, interruption and hardware are empirical; ambient listening creates privacy and false-activation risk. |
| Computer/web execution | Prefer app APIs, browser automation in isolated profile/session, OS accessibility APIs; explicit desktop handoff for unavoidable user-session control | Reduces focus/cursor interference in coexistence mode | No architecture can guarantee unrestricted GUI concurrency or zero resource contention on one physical desktop. |
| Testing | .NET unit/integration test suite around contracts, policy, routing and persistence; simulated tools and local fake model | Makes the security boundary and retry/idempotency behavior testable without real accounts | End-to-end service/plugin tests need credentials, permissions and a controlled Windows session; these are later gates. |

## 4. Proposed module boundaries

```text
Layer 1: Interaction host (text first; later voice/tray/dashboard)
                         │ authenticated local IPC
Layer 2: Orchestrator (conversation, context, routing, model adapters)
                         │ typed intent; no direct side-effect escape hatch
Shared:   Memory/task/config/logging/resource state abstractions
                         │ policy checked at every execution boundary
Layer 3: Tool host (plugin adapters, web, computer, files, terminal, delegates)
```

Dependency rule: Layer 1 depends on public application contracts; Layer 2 depends on abstractions for models, memory and tools; Layer 3 implements tool/model adapters. Shared infrastructure exposes interfaces and policy but does not call upward into UI. The deterministic policy gate is invoked by the execution host immediately before side effects, regardless of which model or channel requested them.

### Issue #8 — First-release installation

- Scope: Windows and macOS user-selected scripts; Linux deferred. The scripts ask before installing .NET/Ollama or downloading the default `qwen3.5:4b` model.
- Search is optional and disabled by default. The user opts in and confirms before Docker/SearXNG setup; CLI tool registration is conditional. SearXNG remains loopback-only and may forward queries to upstream engines.
- Alternative search providers remain an extension point through the existing `IWebSearchProvider`/`INewsSearchProvider` contracts; no external provider is silently selected. macOS execution still requires validation on a physical macOS environment.

## 5. Incremental delivery plan

### Stage 0 — Environment and foundation (partly complete)

- Install/use the supported .NET 10 SDK; initialize version control before implementation. (The workspace-local .NET 10.0.404 SDK is installed; Git initialization is blocked by the read-only `.git` path.)
- Gather CPU, RAM, GPU/VRAM, storage and model-runtime inventory on the actual PC; record user-session vs service constraints. (CPU, RAM and GPU/VRAM supplied; storage and driver details remain unknown.)
- Establish solution layout, architecture/decision records, coding conventions and dependency/version policy.

### Stage 1 — Safe core skeleton (initial increment complete)

- Added typed conversation/model/tool/permission contracts and a bounded orchestrator shell.
- Implemented deterministic risk classification and a single execution gateway with cancellation checks and basic typed input validation.
- Added a local model/tool harness with checks for routing, malformed arguments, required confirmation, self-permission escalation, HTTP protocol, persistence and constrained file access.
- Added a minimal text CLI. It accepts only a loopback endpoint; the user confirmed Ollama + Qwen3.5 4B works through it.
- Added a read-only UTF-8 file tool. It is limited to configured roots, rejects reparse points, and caps reads at 256 KB.
- No voice, UI, system-control tools or external side effects are enabled.

### Stage 2 — Local orchestration and execution (text slice verified)

- User selected/installed Ollama with `qwen3.5:4b`; user confirmed the live Axis CLI works. This is a first configurable runtime/model choice, not a permanent requirement.
- Replaced the public SearXNG instance pool at the user's direction with a locally hosted SearXNG Docker Compose service. SearXNG is published only on `127.0.0.1:8888`, with Valkey available only on the Compose network; JSON search is enabled for Axis.
- Docker Desktop 4.100.1 and its Linux engine are present and working. The two official SearXNG and Valkey images were pulled, both containers started, and a local JSON search returned 30 results. Search terms still go from local SearXNG to its configured upstream engines. No account key is needed. The previously shared Ollama key is not used and should be revoked.
- A live current-news run showed that Qwen3.5 4B could distort search snippets and label old results as current. Added a last-24-hours news search path, concise-query retry, Japan-time guidance and direct display of returned article titles/snippets/URLs. Live CLI query now displays dated current search results without model-invented paraphrase.
- Fixed a follow-on conversation bug found during live testing: news formatting now examines only tool results from the current turn, and model history retains ordinary user/assistant messages without raw tool-call payloads. Verified a news query followed by arithmetic and a joke in one session; all 22 automated checks pass.
- A Japanese economic-news prompt triggered four bilingual/refinement searches and exposed Ollama's local context limit (HTTP 400). News calls now return at most two results with 350-character snippets; the same prompt completed successfully, with every tool call visible in the CLI. The model adapter now includes a capped error-body excerpt for local endpoint diagnostics.
- Improved news search for Issue #20: general headlines add bounded gossip/celebrity/tabloid exclusions unless explicitly disabled; headline text drops bare URLs and is capped at 120 characters; publication dates must be precise and fall inside the requested 1-hour-to-365-day window; previously returned articles can be read through a bounded, no-redirect tool that marks page text as untrusted. SearXNG remains loopback-only.
- News follow-ups for Issues #35, #36 and #37: news answers are built in `NewsTurnAnswer` (Axis.Core) so they are tested, and the shown answer is also what history keeps; on a news question, a model summary of an article is shown only when the user referred to a specific article (by name, position, pronoun, or URL), always next to the search results, and otherwise only the grounded results are shown with a note that a summary was withheld; questions that are not news questions keep the model answer; a failed read is reported once; the article reader follows at most three same-site redirects, checks and pins every hop, refuses redirects to the site's front page, and reports the final URL; article text prefers `<article>`/`<main>`; gossip exclusions are skipped when they would exceed the query limit.
- Remaining: evaluate bilingual quality, latency, sustained resource use and live model tool-call behavior through local SearXNG; add constrained writes and desktop adapters after policy and audit tests.
- Add delegated-model adapter with budget/privacy propagation and approval checks.

### Stage 3 — Durable state (memory, WAL, and background tasks implemented)

- Added SQLite-backed explicit memory notes with fact/preference/routine/procedure categories, listing/search, edit/delete, and prompt recall across process restarts. The database is local; raw conversation turns are not stored.
- Enabled SQLite WAL mode (`PRAGMA journal_mode = WAL`, `PRAGMA busy_timeout = 5000`, default `synchronous = FULL`) for both `memory.db` and `tasks.db` (Issue #44).
- Added durable background task execution and recurring task scheduling backed by `tasks.db` (`SqliteTaskStore`, `BackgroundTaskManager`, `OrchestratorBackgroundTaskRunner`, `RecurringTaskScheduler`, `LocalModelScheduler`, `ITaskNotifier`, `TurnAnswerFormatter`, `SingleInstanceLock`, and CLI `/tasks` / `/task` commands; Issue #43). Background tasks prioritize interactive chat turns on the shared local model, apply the same grounded weather/news answer formatting as interactive chat, route every tool call through `ExecutionGateway` with deterministic Axis-formatted approval notifications, mark interrupted tasks `Paused` on restart without auto-resume, allow manual checkpoint resume for `Paused` and `Failed` tasks while clearing checkpoints on completion/cancellation, and coalesce missed recurring runs to at most one execution on startup.
- Added checks for persistence, WAL concurrency, correction/deletion, search, parameterized queries, approval-gate enforcement, pause/resume/cancel/delete lifecycle, priority scheduling, and recurring catch-up behavior.
- Added budget tracking for external AI use (Issue #53): `budget.db` (`SqliteBudgetStore`, WAL) records each call (provider, model, task, tokens and yen cost when known) and the user's limits, plans and prices. `BudgetGate` (`IBudgetGate`) is the contract future external AI adapters call before every call: it allows the call, or asks the user through `IBudgetApproval` when a call/yen/plan-percent limit (per day, week, month or task) would be exceeded or when a yen limit is set and the cost cannot be estimated. An approval covers one call and never changes a saved limit. In background tasks the question goes through the task's own approval (`BudgetApprovalPrompt`), so the task stops in `WaitingApproval` with fixed Axis text. Limits change only through the CLI `/budget` commands (`BudgetCommandHandler`); no tool exposes them. Plan usage is an estimate from Axis call counts. No adapter exists yet, so nothing calls the gate in production; `Axis.Security` is unchanged.
- Remaining: semantic relevance, retention and backup policy, encryption strategy, automatic idempotent retry behavior, and live-model validation on an environment with Ollama installed.

### Multi-platform & plugin foundation tracker

1. [x] **Documentation update:** Align `docs/IMPLEMENTATION_PLAN.md`, `docs/ARCHITECTURE.md`, and `README.md` with the shared-core + per-OS adapter architecture (Windows first, then macOS; full Linux support deferred, with limited shared POSIX/Linux compatibility allowed when needed), Avalonia UI, and Issue #2 decisions recorded in `AI_ASSISTANT_SPEC.md`.
2. [x] **Existing code fixes for macOS/Linux:** Create `SqliteMemoryStore` data directories with owner-only (`0700`) permissions on macOS/Linux; verify target is a regular file before reading in `ReadTextFileTool`.
3. [x] **Platform interfaces:** Define OS-touching interfaces and capability-availability reporting under `Axis.Core/Contracts/Platform/`.
4. [x] **Plugin contracts:** Define out-of-process plugin contracts including declared permission manifests in `Axis.Core`. (The permission types and install-time evaluation later moved to `Axis.Security`; see item 9.)
5. [x] **Permission isolation:** Separate `ExecutionGateway`, `PermissionPolicy`, `ExternalDataSensitivity`, and permission contracts into `Axis.Security` (`src/Axis.Security/`) outside assistant-modifiable scope *(approved by user)*.
6. [x] **Platform.Windows & DI registration:** Create `Axis.Platform.Windows` (`net10.0-windows`) and register the active platform adapter in `Axis.Cli` based on OS detection.
7. [x] **CI:** Run build and tests on both Windows and macOS via `.github/workflows/ci.yml`.
8. [x] **macOS launch scripts:** Add `run-axis.sh` and `searxng/start.sh` / `searxng/stop.sh`.
9. [x] **Plugin permission evaluation isolation:** Move `PluginPermission`, `PluginPermissionGrant`, `PluginInstallDecision`, and `PluginPermissionEvaluator` into `Axis.Security` (`src/Axis.Security/Contracts/Plugins/PluginPermission.cs`) with `EvaluateInstallation(string pluginId, IReadOnlyCollection<PluginPermission> requiredPermissions, IReadOnlyCollection<PluginPermissionGrant> grantedPermissions)` so `Axis.Security` does not reference `Axis.Core`. Grantable risk classes are an explicit allowlist (a `ToolRisk` value added later is prohibited for plugins until classified), and null permission entries are rejected (Issue #15) *(approved by user)*.
10. [x] **MCP plugin host rebuild (Issue #34, PR #50; Windows preview):** Implement official SDK stdio transport, dynamic MCP schema discovery and validation, user-selected tool policies, gateway-mediated lifecycle/tools, SQLite plugin registry, CLI management commands, and a trusted Windows AppContainer broker with explicit grants. Brokered npx coverage runs only when an `npx.cmd` on PATH has `node.exe` and `node_modules/npm` beside it and `@modelcontextprotocol/server-everything` is already cached; otherwise the stage prints `[not run] brokered npx stage: ...` while its parent test still reports PASS. Count brokered npx coverage only when the parent test reports PASS and the output has no `[not run] brokered npx stage` message; a skipped or failed parent test does not count. Brokered AppContainer executable, `.cmd`, and npx process checks also require a Windows host that permits temporary directory ACL changes; this environment denies those changes, so the broker correctly refuses launch. macOS remains fail-closed. Remaining: verify a real `npx`-based MCP server inside AppContainer on a Windows host that allows it, and select a supported macOS sandbox before enabling plugin startup there.
11. [x] **Windows credential store (Issue #65, PR #66):** Implement `ICredentialStore` with Windows Credential Manager generic credentials, Axis-scoped targets, replacement/deletion, cancellation and input validation, and secret-buffer clearing. Register it in `WindowsPlatformAdapter` and add Windows integration coverage. The credential-store checks passed; the PR's full local suite had one unrelated AppContainer timeout. The merge commit's Windows and macOS CI jobs later passed.
12. [x] **Windows focus monitor backend:** Implement an on-demand foreground-window snapshot with a bounded title, process name and PID, cancellation handling, and a Windows capability status. The Windows test accepts no active window on a headless runner. Still required: confirm the result in the owner's interactive Windows session; do not enable continuous monitoring as part of this backend.

**Current Windows platform work:** `ICredentialStore` is complete. `IFocusMonitor`, `IInputController`, `IScreenCapture`, and `IUiAutomation` have on-demand Windows backends. An interactive Windows smoke test verified foreground detection, PNG capture, mouse clicks, Unicode typing, Ctrl+A and accessibility discovery/invocation against a temporary test window. Other applications and elevated windows remain unverified. Screen capture returns bounded PNG data for the virtual desktop or a region. Accessibility uses Microsoft Active Accessibility for direct children of the foreground window, with single-use IDs and a default action when supported. These backends are not registered as model tools. Defer `IAutostart` until the tray app and persistent configuration exist: today's CLI requires `AXIS_MODEL_ENDPOINT` and `AXIS_MODEL_NAME`, which `run-axis.ps1` sets only in its own process, so a direct Windows startup entry would not have the configuration it needs. GitHub Issue #70 still describes `ICredentialStore` as unimplemented, but that conflicts with merged PR #66 and the current `main` code, so reconcile the issue before using it as an open implementation task.

**Windows desktop verification:** The interactive test window passed basic input, capture and accessibility checks. A read-only probe of a foreground Firefox window returned 156 accessibility elements. Discovery traverses up to eight levels and 256 nodes, with a time budget and a bounded worker deadline. Numeric child IDs are exposed only when resolved to their own accessibility objects. Other applications and elevated windows remain unverified. Capture and input use a per-monitor DPI context. Verify alignment at 150% scaling and across monitors with different scaling settings. The latest Windows build passed; 162/163 local checks passed, with the unrelated brokered MCP executable check timing out.

**macOS platform work:** The adapter is registered on macOS and provides Keychain storage and an on-demand Accessibility-based foreground monitor. Accessibility permission is checked without prompting. Input posting, ScreenCaptureKit screenshots and Accessibility-based element discovery/press actions now have on-demand backends. Screen capture requires macOS 15.2 or later and Screen Recording permission. Input and UI automation require the corresponding macOS permissions. Element discovery walks the focused window's tree breadth-first and returns at most 256 named elements from at most 2,000 visited, within 1.5 seconds; when it reaches a limit it returns what it has found. Applications that do not publish their accessibility tree (seen with Firefox-based and Electron applications) still return almost nothing. Text entry, clicks and key chords are refused while the user holds a modifier key, and clicks outside every display are refused. An element is pressed only if its name, role and enabled state still match the listing. These backends are not registered as model tools. Before they are: treat element names and window titles as untrusted data, treat a press that timed out as possibly done, and note that Accessibility permission goes to the host terminal, and so to everything run in it, until Axis ships as a signed application. Set `AXIS_TEST_MACOS_KEYCHAIN=1` to opt into the Keychain round-trip test and `AXIS_TEST_MACOS_SCREEN=1` to opt into screenshot verification on a permitted Mac. Autostart remains deferred.

**macOS desktop verification:** Checked on macOS 27.2 with one application window made for the test: Unicode text including Return and Tab, arrow and function-key flags, chords followed at once by typing or a click, refusal while Shift is held, clicks, refusal of an off-screen click, element discovery and AXPress, and refusal to press a button renamed after discovery. The Keychain round trip and foreground detection also passed, including while the system-wide focus query was failing. Still unverified: screen capture (Screen Recording permission was not granted), including the Objective-C completion callback, Retina scaling and click alignment; multiple displays; typing into other applications; and behavior when a permission is denied.

**Current decisions and follow-ups from open issues:**

- **External AI delegation (Issues #3 and #69):** The owner approved the initial design in the Issue #69 comment. On Windows, launch Codex CLI through the AppContainer broker; work in a new scratch copy under the Axis data directory and copy in only selected files; present the resulting diff without applying it. Require confirmation for every delegation and show the full prompt, copied-file list, provider, and budget decision. Use the existing `ExternalSensitiveDisclosure` risk; add no `ToolRisk` and do not change `Axis.Security`. Before implementation, verify that Codex CLI can run on Windows without WSL if possible and inside the AppContainer; keep the capability unavailable if isolation cannot be demonstrated.
- **JsonSchema.Net terms (Issue #67):** The owner chose to keep the current dependency for now. Research alternatives that meet the required schema coverage and license conditions, then revisit the choice.
- **GUI (Issue #41):** The owner decided to start the Avalonia UI with the system tray. Conversation and dashboard surfaces remain later work.
- **Old glibc file-reading issue (Issue #49):** Add compatibility for older glibc and validate on the affected environment during the Linux support stage. Defer the fix until that stage.
- **AppContainer npx verification (Issue #68):** The owner attempted verification on Windows. Release build succeeded, but tests were 157/158 because AppContainer process launch failed with `Access is denied`; temporary ACL creation was refused. The official `server-everything` launch through the broker and CLI tool invocation remain unverified.
- **Credential-store duplicate (Issue #70):** This open issue still says `ICredentialStore` is unimplemented, conflicting with merged PR #66 and current `main`; reconcile the issue before treating it as implementation work.

### Stage 4 — Desktop and voice

- Start the Avalonia desktop surface with the system tray, as decided in Issue #41; then prototype coexistence without focus/cursor theft and the dedicated dashboard with explicit control reclaim.
- Integrate English/Japanese ASR/TTS; evaluate latency, turn-taking, interruption and resource contention.
- Add ambient listening only after controls, indication, retention rules and false activation evaluation are settled.

### Stage 5 — Integrations and remote access

- Add Spotify, Notion and Gmail adapters incrementally, with scopes and action-specific permissions.
- Add remote messaging/calling only after choosing platform, authentication, host availability strategy and external data boundaries.

### Stage 6 — Reliability and refinement

- Exercise outages, malformed model/tool output, crashes, duplicate-side-effect prevention, emergency stop and all confirmation paths.
- Benchmark resource use in gaming/programming and both desktop modes; document measured limitations.

Acceptance at each stage must be tied to demonstrated behavior. The spec's roadmap is a guide, not evidence that a feature exists.

## 6. Technical limitations and trade-offs to resolve

1. **Hardware unknown:** local model size, quantization, speed and voice quality cannot be responsibly selected without RAM/VRAM/GPU details and workload measurements. More capable local models use more memory and compete with foreground work.
2. **SDK mismatch:** only the unsupported .NET 9 SDK is installed; the recommended supported target is .NET 10 LTS. Retargeting to .NET 9 just to build now would increase maintenance risk.
3. **One interactive desktop:** GUI automation can conflict with user input and focus; services run outside the interactive session. Background APIs, browser isolation and explicit handoff reduce conflict but cannot promise unrestricted concurrent GUI control or zero performance impact.
4. **Autonomy/security tension:** broad tool access increases usefulness and blast radius. Model intent alone is not a security boundary; each tool must pass a deterministic policy check, validate inputs, and treat fetched content as untrusted. Unknown actions must not bypass policy.
5. **Voice/privacy/quality:** ambient speech discrimination is imperfect, especially with Japanese/English mixing and media. Persistent capture and remote transmission need explicit controls and retention boundaries; local processing may increase hardware needs.
6. **Remote reachability:** a home PC that is off or disconnected cannot serve requests without additional always-on relay, network configuration or wake infrastructure; each introduces cost and security exposure.
7. **Plugin/API drift:** service permissions, API quotas and endpoints change. Each integration needs versioning, scoped credentials, structured failures and maintenance; Gmail send is consequential and must honor confirmation policy.
8. **Persistence and secrets:** searchable memory and logs can expose sensitive context. Credentials must stay outside ordinary memory; encryption, backup, retention and deletion behavior need deliberate design.

## 7. Decisions intentionally left open

Multi-platform architecture (shared `Axis.Core` with per-OS adapters: Windows first, then macOS; full Linux support deferred, with shared POSIX components or limited Linux compatibility allowed when needed), C#/.NET 10, Avalonia for the desktop UI, official SDK MCP stdio for plugin hosting, and provider-independent delegation (Codex CLI first, unlimited budget by default) are decided in `AI_ASSISTANT_SPEC.md` and the approved Issue #34 design. Still open: local model benchmarking and final runtime selection, ambient/remote privacy and authentication policies, external side-effect scopes and confirmation thresholds, and memory encryption/retention policies.
