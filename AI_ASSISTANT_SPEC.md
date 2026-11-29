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

### 5.3 General-purpose execution

The assistant must be free to use the computer and web as needed, subject to the approved broad autonomy policy. Do not limit it to predefined service integrations. Provide access to desktop applications, screen understanding, keyboard/mouse interaction, files, browser navigation and search, terminal commands, scripts and programs, and permitted system functions. Prefer non-interfering execution in Type 1.

### 5.4 Stronger AI models

Expose interfaces for delegating complex or lengthy work to more capable AI models. Provider independence and support for multiple providers are proposed. Apply the same permissions, privacy rules and configured budgets to delegated actions. Providers and models are undecided.

## 6. Shared infrastructure

### 6.1 Persistent memory (Required)

Remember relevant information, previous interactions, frequent tasks and routines across sessions and restarts. Use memory to recognize recurring workflows without requiring the user to explain every step again.

Proposed memory categories: working (current task), conversational (past exchanges), semantic (facts), personal (preferences), episodic (past actions and outcomes), procedural (learned workflows). Proposed features: relevant retrieval, consolidation, correction, deletion, retention controls, backup and restore. Avoid indiscriminately storing every utterance; keep credentials separate from ordinary memory.

### 6.2 Adaptability (Proposed)

Learn from corrections, recognize recurring tasks, optimize workflows and create reusable scripts or supplementary plugins. Core software or permission changes require approval; learning preferences does not authorize self-escalation.

### 6.3 Task management and continuous operation (Proposed)

Run as a persistent background service with automatic startup. Support asynchronous, concurrent, scheduled, recurring and event-triggered tasks. Continue work after conversations end; notify the user on completion or when attention is needed. Provide task states, priorities, dependencies, progress, pause/resume/cancel controls, checkpoints and restart recovery. Allow management by voice, text or UI. Supply task status to the dedicated-mode dashboard.

### 6.4 Resource management (Proposed)

Monitor CPU, GPU, RAM, VRAM, storage, network and external API costs. Dynamically adjust resource consumption during gaming, programming or other demanding activities. Preserve capabilities while minimizing interference; queue or isolate work where necessary. Hardware limits must be acknowledged rather than promising zero contention.

### 6.5 Reliability and recovery (Proposed)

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
| Permanently deleting important files or data | Confirmation required |
| Purchases and financial transactions | Confirmation required |
| Sensitive or consequential communications | Confirmation required |
| Significant system or security changes | Confirmation required |
| Sharing sensitive personal information externally | Confirmation required |
| Exceeding configured API spending limits | Confirmation required |
| Modifying core software or permission system | Confirmation required |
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

No stack has been selected. Determine target OS and hardware before choosing technologies. Open decisions include project name, programming language, local model and inference engine, external providers, speech recognition/synthesis engines, memory database, plugin protocol, GUI framework, computer-control and isolation mechanisms, remote calling/messaging platforms, hardware requirements, API budget, personality, ambient listening implementation, risk thresholds and retention policies.

## 11. Handoff guidance for Codex (Proposed)

- Inspect the existing repository and target environment before choosing an implementation stack. If information is unavailable, state assumptions and request only necessary clarification.
- Preserve required/desired/proposed distinctions. Present tradeoffs for unresolved choices rather than silently treating proposals as approved.
- Prefer modular interfaces and incremental, testable implementation. Keep credentials out of source code and logs.
- Validate core requirements: bilingual interaction; local routing to plugins and stronger models; persistent recall of recurring tasks; computer/web execution; both desktop modes; independent permission enforcement and user interruption.
- For desired features, test remote communication and ambient speech discrimination when implemented. For proposed features, add tests as adopted.
- Report limitations, failures, unimplemented features and setup requirements accurately. Do not claim capabilities that have not been demonstrated.

The goal is a local-first, persistent, autonomous, context-aware, extensible and controllable personal AI agent, not merely a chatbot with tools. The user retains ultimate authority.
