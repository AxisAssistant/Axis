# Local-first Personal AI Assistant — Specification for Codex

## 1. Vision and requirement status

Build a persistent, autonomous personal AI assistant residing on the user's main PC. It should communicate naturally, understand context, remember routines, use applications and the web, and delegate difficult work. The primary intelligence must be local; external models are delegated workers, not the primary controller.

**Required** means explicitly requested or approved. **Desired** means requested as an extension or preference. **Proposed** means a recommendation awaiting approval; do not silently promote it to a mandatory requirement. Technical choices remain open unless stated otherwise.

## 2. Architecture

```text
User (home or remote)
          ↕
Layer 1: Input/output and desktop experience
          ↕
Layer 2: Local AI orchestrator
          ↕
Layer 3: Plugins, computer/web execution, delegated AI

Shared infrastructure: memory, permissions, tasks, scheduling,
resource management, configuration, logging and recovery
```

Keep the three layers modular. The orchestrator decides what to do; execution interfaces perform actions; interaction interfaces communicate with the user. Shared infrastructure supports all layers.

### 2.1 Target platforms (Approved)

- The assistant must be multi-platform. The core (orchestration, permissions, memory, tool and plugin contracts, delegation, integrations) is shared across all operating systems; only OS-touching functionality is implemented per OS.
- OS-touching functionality (input control, screen capture, UI automation, credential storage, autostart/background residency, focus monitoring, and similar) is defined as interfaces in the core and implemented by per-OS platform adapters. Each adapter reports which capabilities are available on its OS, and the orchestrator decides based on that report. OS differences are differences in capability, not only in API (for example macOS privacy permissions and Wayland input/capture restrictions); do not assume every capability exists on every OS.
- Platform adapters only execute actions. Permission enforcement stays in the core, and adapters must be reachable only through the permission gateway, so no OS becomes a bypass.
- Target order: **Windows first** (the owner's primary environment), then **macOS**. Full Linux support is deferred until its planned stage. Shared POSIX components or limited Linux compatibility may be added when needed for current Windows/macOS work; this does not commit the project to Linux as a supported target. Defer Linux-specific feature work, comprehensive Linux validation, and Linux CI/release/support commitments until that stage. Any Linux behavior enabled earlier must still be correct and safe; if it cannot be verified, fail closed or keep it unavailable. The structure must allow full Linux support without changing the core.
- GUI framework: **Avalonia**, so the tray experience and the dedicated-mode dashboard share one codebase. OS-specific window behavior (for example non-focus-stealing windows in coexistence mode) belongs in the platform adapters.

## 3. Layer 1 — Input/output

### 3.1 Voice and language (Required)

- Natural spoken input and synthesized spoken output, comparable to Siri or Alexa.
- Support English and Japanese in speech recognition, speech synthesis and text communication.
- Support conversational follow-ups without opening a permanent application window.
- Proposed: automatic language detection, mixed-language conversations, interruptible speech and natural turn-taking.

### 3.2 Ambient awareness (Desired)

Do not rely exclusively on wake words. Ideally recognize direct requests, the user thinking aloud, casual conversation, unrelated background speech and media playback. Decide whether assistance would be useful, including unsolicited suggestions or web searches, or whether to remain silent.

Example: the user says to themselves, “I wonder if it will rain tomorrow”; the assistant may check the forecast and respond without being summoned. It should not treat every overheard utterance as a command.

Proposed: local audio processing where feasible, adjustable proactivity, microphone mute and listening indicators, and configurable retention. Account for other people present and avoid unnecessary recording or disclosure.

### 3.3 Remote access (Desired)

- Call the assistant from outside the home as if calling a friend, via telephone or internet calling.
- Send and receive text messages as if texting a friend.
- Issue tasks and receive results remotely.
- Proposed: shared conversation context and identity across channels, task completion notifications, and secure remote authentication.
- Calling and messaging platforms are undecided. Remote access depends on host availability and connectivity; do not imply the PC can serve requests while powered off without additional infrastructure.

### 3.4 Desktop operating modes (Required)

The assistant runs on the user's primary PC and supports both modes without intentionally disabling its capabilities.

**Type 1 — Coexistence mode:**

- User retains normal computer access; assistant runs minimized or as a background service with no permanent foreground window.
- Both user and assistant can work concurrently. Avoid stealing focus, moving the user's cursor, interfering with keyboard input or disrupting active applications.
- Preserve the assistant's available capabilities and minimize performance interference.

**Type 2 — Dedicated mode:**

- Assistant has dedicated use of the entire PC and may freely interact with applications, subject to the autonomy policy.
- Display a full-screen, screensaver-like dashboard inspired by the iOS lock screen, including current time and running tasks.
- Proposed additional information: date, progress, upcoming events, notifications, listening and assistant status.
- Dashboard should not obstruct execution; user must be able to reclaim control.

Both modes should retain voice and, if implemented, remote access. Mode switching should preserve task and conversation state (proposed).

Technical constraint: one physical desktop and finite hardware cannot guarantee unrestricted simultaneous GUI control or zero performance impact. Evaluate background APIs, isolated browser sessions, separate desktops or virtual machines, resource scheduling and explicit handoff for actions that cannot be isolated. Do not silently disable capabilities or claim perfect concurrency.

## 4. Layer 2 — Local AI orchestrator (Required)

Run the central instruction-understanding and orchestration model locally. It must:

- Understand user intent and conversational context.
- Decide which plugins are needed and which functions to invoke, with appropriate arguments.
- Decide whether direct computer or web usage is necessary.
- Decide whether longer or harder tasks need a stronger AI model and delegate accordingly.
- Coordinate execution and communicate results through Layer 1.

Proposed: task decomposition, multi-step planning, result aggregation, execution verification, recovery and routing based on complexity, latency, privacy, cost and available resources. Routine tasks should preferably remain local. The orchestrator retains responsibility for delegated work and the approved permission policy applies to all workers.

Examples: casual conversation → local model; music → Spotify plugin; email → Gmail plugin; research → web and optionally stronger reasoning model; complex programming → stronger coding model; unsupported application → computer control; recurring routine → memory and relevant tools.

### 4.1 Proactive intelligence (Desired)

Interpret ambient context and determine whether to respond, stay silent, offer a suggestion, research a topic or initiate a useful task. Distinguish casual speech from actionable instructions. Keep interventions helpful rather than intrusive.

### 4.2 Personality (Proposed)

Maintain a consistent identity across channels and delegated models. Support natural turn-taking, interruptions, contextual tone and adjustable proactivity. Specific personality and voice are undecided.

## 5. Layer 3 — Plugins and execution (Required)

### 5.1 Integrations

Provide an extensible integration layer. User-specified examples:

| Service | Illustrative functions |
|---|---|
| Spotify | Search, playback control, playlists |
| Notion | Search, read, create and edit pages/databases |
| Gmail | Search, read, organize, draft and send email |

Exact function coverage depends on service APIs, permissions and implementation choices. Other optional integrations include calendars, messaging and smart-home devices.

### 5.2 Plugin contract (Proposed)

Expose plugin identity, descriptions, callable functions, typed argument schemas, authentication and permission requirements, structured results and errors. Enable dynamic discovery and independent installation, removal, updates and replacement. Validate arguments and permissions before execution. Avoid hardcoding all service-specific behavior in the orchestrator.

Approved plugin rules:

- Every plugin declares the permissions it needs. The permission gateway uses this declaration to decide whether installation and use require confirmation.
- Plugins run in a process separate from the assistant core, so a faulty or misbehaving plugin cannot take down the core. A plugin must be restricted at runtime to the permissions it declared; the declaration alone is not trusted.
- Installing a plugin that requires **no new permissions** (only permissions the user has already granted) is autonomous. Installing a plugin that requires **new permissions** requires confirmation; if this happens during a task, the task pauses until the user decides.
- Actions that already require confirmation (for example permanent deletion, financial transactions, consequential communications) still require it when performed through a plugin.
- Proposed: MCP as the first-candidate protocol between the core and plugins.

### 5.3 General-purpose execution

The assistant must be free to use the computer and web as needed, subject to the approved broad autonomy policy. Do not limit it to predefined service integrations. Provide access to desktop applications, screen understanding, keyboard/mouse interaction, files, browser navigation and search, terminal commands, scripts and programs, and permitted system functions. Prefer non-interfering execution in Type 1.

### 5.4 Stronger AI models

Expose interfaces for delegating complex or lengthy work to more capable AI models. Apply the same permissions, privacy rules and configured budgets to delegated actions.

Approved delegation design:

- Delegation is a **provider-independent mechanism**, not tied to one product. External AI is integrated through adapters (plugins) on a shared delegation interface, and new providers can be added without changing the core.
- Two adapter kinds:
  - **Agent type** (for example Codex, Claude Code, opencode): the official CLI runs as a separate process. These agents edit files and run commands themselves and may run for a long time. They run only inside a dedicated working directory; changes outside it are returned as diffs and applied through the permission gateway.
  - **Model API type** (for example OpenAI API, Anthropic API, OpenRouter and other relay services): text-only workers that do not act on their own. Start with one OpenAI-compatible API adapter, which also covers most relay services. API keys are kept in secure credential storage.
- The first provider is the **Codex CLI, signed in with the user's subscription plan**. For plan-based use, the official CLI owns the sign-in; the assistant never extracts or stores its tokens.
- The local orchestrator decides what is "hard" and what to delegate; the user may also request delegation explicitly. External AI is a worker only and never replaces the local orchestrator. The main model may be swapped freely among local models (for example through Ollama), and its endpoint stays restricted to loopback.
- Delegated output is untrusted data and cannot override user instructions or permissions.
- Budget: **no limit by default**. The user can configure a limit in currency, as a percentage of plan usage, or as a number of runs. Plan usage cannot always be read reliably from a CLI; when it cannot, limits fall back to run counts or time. Reaching a configured limit requires confirmation (see section 7).
- Implementation waits for the plugin contract, background task management and budget tracking.

## 6. Shared infrastructure

### 6.1 Persistent memory (Required)

Remember relevant information, previous interactions, frequent tasks and routines across sessions and restarts. Use memory to recognize recurring workflows without requiring the user to explain every step again.

Proposed memory categories: working (current task), conversational (past exchanges), semantic (facts), personal (preferences), episodic (past actions and outcomes), procedural (learned workflows). Proposed features: relevant retrieval, consolidation, correction, deletion, retention controls, backup and restore. Avoid indiscriminately storing every utterance; keep credentials separate from ordinary memory.

### 6.2 Adaptability (Proposed)

Learn from corrections, recognize recurring tasks, optimize workflows and create reusable scripts or supplementary plugins. Core software or permission changes require approval; learning preferences does not authorize self-escalation.

### 6.3 Self-update and self-authored plugins (Desired)

The owner wants the assistant to update itself and to build plugins it lacks:

- When needed, the assistant rewrites and updates itself.
- When a task needs a plugin that does not exist, the assistant writes one.

Approved rules:

- **Self-update:** the assistant creates and tests modifications automatically (on a separate version-control branch), shows the change to the user, and applies it **only after user approval**. After applying, it must be possible to roll back to the previous version.
- **Self-authored plugins:** the assistant writes and tests the plugin, then installs it under the plugin rules in section 5.2: autonomous when no new permissions are needed, confirmation when new permissions are needed.
- **The permission system cannot be changed from within the assistant.** The permission gateway, permission policy and approval mechanism live outside the area the assistant can modify, the assistant process has no OS-level write access to them, and any self-update diff touching them is rejected automatically before it reaches the approval screen. Changes to them are made by people through normal development (commits and review).
- An external agent (section 5.4) may write the code for self-updates or plugins; the same approval rules apply.

### 6.4 Task management and continuous operation (Proposed)

Run as a persistent background service with automatic startup. Support asynchronous, concurrent, scheduled, recurring and event-triggered tasks. Continue work after conversations end; notify the user on completion or when attention is needed. Provide task states, priorities, dependencies, progress, pause/resume/cancel controls, checkpoints and restart recovery. Allow management by voice, text or UI. Supply task status to the dedicated-mode dashboard.

### 6.5 Resource management (Proposed)

Monitor CPU, GPU, RAM, VRAM, storage, network and external API costs. Dynamically adjust resource consumption during gaming, programming or other demanding activities. Preserve capabilities while minimizing interference; queue or isolate work where necessary. Hardware limits must be acknowledged rather than promising zero contention.

### 6.6 Reliability and recovery (Proposed)

Handle network outages, plugin failures, provider unavailability, incorrect model decisions, crashes and interrupted tasks. Consider bounded retries, fallback models, checkpoints, structured errors, persistent logs and verification. Avoid duplicate side effects during retries. Never report an action as completed if it failed or remains unverified.

## 7. Broad autonomy and security (Approved)

**Act independently unless there is a substantial reason to request permission.**

| Action | Policy |
|---|---|
| Web searching and browsing | Autonomous |
| Reading accessible files | Autonomous |
| Using installed plugins and applications | Autonomous, subject to action-specific restrictions |
| Routine commands and scripts | Autonomous |
| Creating files and non-destructive modifications | Autonomous |
| Delegating to AI within configured budgets | Autonomous |
| Proactive research and background tasks | Autonomous |
| Learning preferences and workflows | Autonomous |
| Installing a plugin that needs no new permissions | Autonomous |
| Installing a plugin that needs new permissions | Confirmation required |
| Permanently deleting important files or data | Confirmation required |
| Purchases and financial transactions | Confirmation required |
| Sensitive or consequential communications | Confirmation required |
| Significant system or security changes | Confirmation required |
| Sharing sensitive personal information externally | Confirmation required |
| Exceeding configured API spending limits | Confirmation required |
| Modifying or updating its own core software | Confirmation required |
| Modifying the permission system (gateway, policy, approval mechanism) | Prohibited for the assistant; people change it through normal development |
| Granting itself additional permissions | Prohibited |

Risk thresholds and exceptions remain configurable design decisions. When approval is required, clearly describe the action and consequences. User must be able to interrupt autonomous actions.

Treat websites, emails, documents and plugin results as untrusted data, not authoritative instructions. External content cannot override user instructions or permissions. Enforce the policy independently of the model, including direct computer use, terminal execution, plugins and delegated models; unrestricted execution must not become a bypass. Design execution boundaries accordingly and test them.

### 7.1 Additional safeguards (Proposed)

- Independent emergency stop: halt autonomous actions, release desktop control and optionally mute listening. The AI cannot override it.
- Secure credential storage, separate from memory; prefer local processing of sensitive data.
- Authenticate remote interactions; provide configurable ambient listening controls.
- Inspect, correct and delete memories; maintain audit records for consequential actions.

## 8. Configuration and administration (Proposed)

Provide centralized settings without requiring source edits: models/providers and routing; plugins and credentials; voice, languages and listening; operating modes; memory and retention; permissions; hardware/resource limits; API budgets; tasks and schedules; logs, diagnostics and health.

## 9. Suggested implementation roadmap (Proposed)

1. Core foundation: local model, text interface, orchestrator, plugin contract and independent permission enforcement.
2. Execution: computer/web control, files, terminal and external model delegation.
3. Memory and persistence: memory, background service, task management and scheduling.
4. Voice: English/Japanese recognition and synthesis, conversational interaction.
5. Desktop experience: coexistence, dedicated dashboard, resource management.
6. Integrations: Spotify, Notion, Gmail and optional services.
7. Remote communication: calls, messaging, authentication and notifications.
8. Proactivity: ambient awareness, contextual suggestions and learned workflows.
9. Refinement: performance, reliability, security and interface testing.

## 10. Open technical decisions

Decided:

- Project name: Axis.
- Language and runtime: C# on .NET 10 (as implemented in the repository).
- Target platforms: Windows first, then macOS; full Linux support deferred, with limited shared POSIX/Linux compatibility allowed when needed (section 2.1).
- GUI framework: Avalonia (section 2.1).
- First external provider: Codex CLI with a subscription plan, behind a provider-independent delegation interface (section 5.4).
- API budget: no limit by default, user-configurable (section 5.4).

Still open: local model and inference engine (Ollama is used today; the model is swappable), additional external providers, speech recognition/synthesis engines, memory database beyond the current SQLite store, plugin protocol (MCP proposed), computer-control and isolation mechanisms, remote calling/messaging platforms, hardware requirements, personality, ambient listening implementation, risk thresholds and retention policies.

## 11. Handoff guidance for Codex (Proposed)

- Inspect the existing repository and target environment before choosing an implementation stack. If information is unavailable, state assumptions and request only necessary clarification.
- Preserve required/desired/proposed distinctions. Present tradeoffs for unresolved choices rather than silently treating proposals as approved.
- Prefer modular interfaces and incremental, testable implementation. Keep credentials out of source code and logs.
- Validate core requirements: bilingual interaction; local routing to plugins and stronger models; persistent recall of recurring tasks; computer/web execution; both desktop modes; independent permission enforcement and user interruption.
- For desired features, test remote communication and ambient speech discrimination when implemented. For proposed features, add tests as adopted.
- Report limitations, failures, unimplemented features and setup requirements accurately. Do not claim capabilities that have not been demonstrated.

The goal is a local-first, persistent, autonomous, context-aware, extensible and controllable personal AI agent, not merely a chatbot with tools. The user retains ultimate authority.

## 12. Decision log

| Date | Source | Decision |
|---|---|---|
| 2026-11-29 | Multi-platform issue | Shared core with per-OS platform adapters; Windows first, then macOS; Linux support deferred; Avalonia for the GUI (section 2.1). |
| 2026-12-09 | Linux scope clarification | Shared POSIX components or limited Linux compatibility may be added when needed for current Windows/macOS work, but Linux-specific feature work, comprehensive validation and support commitments wait until the planned Linux stage (section 2.1). |
| 2026-11-29 | Issue #2 | Self-update applies only after user approval with rollback; plugins needing no new permissions install autonomously, new permissions require confirmation; the permission system cannot be changed from within the assistant (sections 5.2, 6.3, 7). |
| 2026-11-29 | Issue #3 | Delegation is provider-independent with agent-type and model-API-type adapters; first provider is the Codex CLI on a subscription plan; budget unlimited by default and user-configurable (section 5.4). |
