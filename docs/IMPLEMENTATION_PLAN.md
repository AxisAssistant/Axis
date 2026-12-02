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

- **Multi-platform structure:** Core (`Axis.Core`, `net10.0`) is shared across all OSes with no OS-specific code. OS-touching functionality lives behind interfaces in `Axis.Core/Contracts/Platform/` and is implemented per OS (`Axis.Platform.Windows` first, then `Axis.Platform.MacOS`; Linux is deferred without requiring core changes). Each platform adapter reports capability availability on the current OS, and all execution still passes through the core permission gateway.
- **Desktop UI:** **Avalonia** (`Axis.Desktop`) for both the tray experience and dedicated-mode dashboard. WPF, WinUI, and MAUI are not used.
- **Plugins (Issue #2):** Out-of-process plugins (MCP is the first candidate protocol). Every plugin declares its required permissions and is restricted at runtime to that declaration.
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
| Core/orchestrator | C# on .NET 10 LTS (decided) | Shared `Axis.Core` (`net10.0`) across all OSes with strong async/concurrency support and typed contracts; OS-touching features isolated in per-OS adapters (`Axis.Platform.Windows` first, then `Axis.Platform.MacOS`; Linux deferred without changing Core) | Platform adapters must report capability availability per OS rather than assuming feature parity across Windows/macOS/Linux. |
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

### Stage 3 — Durable state (memory slice implemented)

- Added SQLite-backed explicit memory notes with fact/preference/routine/procedure categories, listing/search, edit/delete, and prompt recall across process restarts. The database is local; raw conversation turns are not stored.
- Added checks for persistence, correction/deletion, search and parameterized queries.
- Remaining: semantic relevance, retention and backup policy, encryption strategy, task repository, recurring scheduling, checkpoints, idempotent retry behavior and background task lifecycle.

### Multi-platform & plugin foundation tracker

1. [x] **Documentation update:** Align `docs/IMPLEMENTATION_PLAN.md`, `docs/ARCHITECTURE.md`, and `README.md` with the shared-core + per-OS adapter architecture (Windows first, then macOS, Linux deferred), Avalonia UI, and Issue #2 decisions recorded in `AI_ASSISTANT_SPEC.md`.
2. [x] **Existing code fixes for macOS/Linux:** Create `SqliteMemoryStore` data directories with owner-only (`0700`) permissions on macOS/Linux; verify target is a regular file before reading in `ReadTextFileTool`.
3. [x] **Platform interfaces:** Define OS-touching interfaces and capability-availability reporting under `Axis.Core/Contracts/Platform/`.
4. [x] **Plugin contracts:** Define out-of-process plugin contracts including declared permission manifests in `Axis.Core`. (The permission types and install-time evaluation later moved to `Axis.Security`; see item 9.)
5. [x] **Permission isolation:** Separate `ExecutionGateway`, `PermissionPolicy`, `ExternalDataSensitivity`, and permission contracts into `Axis.Security` (`src/Axis.Security/`) outside assistant-modifiable scope *(approved by user)*.
6. [x] **Platform.Windows & DI registration:** Create `Axis.Platform.Windows` (`net10.0-windows`) and register the active platform adapter in `Axis.Cli` based on OS detection.
7. [x] **CI:** Run build and tests on both Windows and macOS via `.github/workflows/ci.yml`.
8. [x] **macOS launch scripts:** Add `run-axis.sh` and `searxng/start.sh` / `searxng/stop.sh`.
9. [x] **Plugin permission evaluation isolation:** Move `PluginPermission`, `PluginPermissionGrant`, `PluginInstallDecision`, and `PluginPermissionEvaluator` into `Axis.Security` (`src/Axis.Security/Contracts/Plugins/PluginPermission.cs`) with `EvaluateInstallation(string pluginId, IReadOnlyCollection<PluginPermission> requiredPermissions, IReadOnlyCollection<PluginPermissionGrant> grantedPermissions)` so `Axis.Security` does not reference `Axis.Core`. Grantable risk classes are an explicit allowlist (a `ToolRisk` value added later is prohibited for plugins until classified), and null permission entries are rejected (Issue #15) *(approved by user)*.
10. [x] **Plugin host and model discovery (Issue #34):** The official MCP C# SDK (stdio stream transport) discovers server tools dynamically with pagination and preserves each JSON schema for the local model. Every discovered tool is an `ITool` through `ExecutionGateway`; Axis-owned classifications determine baseline risk, while unclassified tools and MCP annotations that are not explicitly low-risk require confirmation. The gateway's current validator represents flat primitive properties; startup rejects schemas it cannot validate. Windows launches each plugin in its own AppContainer with no capabilities, verifies the suspended process's AppContainer and package SID before resuming, and passes only the required inherited handles. Existing file, search and weather tools are exposed through an Axis-owned MCP helper on Windows; a private broker forwards a call only when it matches the active gateway-authorized tool and arguments. No filesystem/network capabilities are granted; OS mapping of declared scopes remains limited to the AppContainer baseline. macOS uses signed App Sandbox `.app` bundles with a strict entitlement allowlist and per-plugin container, preserves MCP stdio, and brokers Axis-owned helper calls over a peer-identity-checked, token-authenticated Unix-domain socket. macOS CI covers direct file/network denial and gateway authorization; a physical macOS run is still required before release. See `docs/MACOS_PLUGIN_SANDBOX_DESIGN.md`.
11. [x] **Plugin management and persistence:** Store manifests and per-plugin grants in `plugins.db` under the Axis data directory. CLI commands support install, list, start, stop and remove. On Windows, covered installations can proceed without another confirmation after AppContainer support; new grants require the gateway confirmation path. Platforms without a sandbox still require install confirmation. Process start remains confirmation-gated every session.

### Remaining plugin boundary work

- **Typed plugin permission design proposed; implementation remains deferred and fail-closed.** See [Plugin permission design proposal](PLUGIN_PERMISSION_DESIGN.md). The current permission contract has a tool `Scope`, a `ToolRisk`, and an optional string `Target`; it does not say whether the target is a file path, network host, or another resource, nor whether access is read, write, or connect. The proposal keeps direct OS file/network access denied because that would bypass `ExecutionGateway`; brokered resource operations require a separately approved change to the protected `src/Axis.Security/` contracts and gateway-backed implementations. Do not infer semantics from existing `Target` strings.
- **XPC transport is not implemented.** The macOS adapter uses signed App Sandbox bundles while retaining MCP stdio and its authenticated broker socket. A true XPC transport would be a separate transport/package design; it is not needed to keep MCP stdio inside the current sandbox boundary.
- **Production notarization is scripted, not exercised.** Development signing remains ad hoc. Production signing uses `AXIS_MACOS_SIGNING_IDENTITY`; notarization uses a preconfigured `notarytool` Keychain profile via `scripts/notarize-macos-app.sh`. Apple Developer credentials are not stored in the repository, and a physical Mac release check remains outstanding.
- **Package size:** the self-contained helper is about 115 MB on the macOS ARM CI runner. Native AOT may reduce this, but should be considered only after MCP SDK trimming compatibility and runtime behavior are proven.

### Stage 4 — Desktop and voice

- Prototype coexistence without focus/cursor theft and dedicated dashboard with explicit control reclaim.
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

Multi-platform architecture (shared `Axis.Core` with per-OS adapters: Windows first, then macOS, Linux deferred), C#/.NET 10, Avalonia for the desktop UI, out-of-process plugins with declared permissions, MCP stdio for the initial plugin transport, and provider-independent delegation (Codex CLI first, unlimited budget by default) are decided for the current implementation. Still open: local model benchmarking and final runtime selection, additional plugin transports, ambient/remote privacy and authentication policies, external side-effect scopes and confirmation thresholds, and memory encryption/retention policies.
