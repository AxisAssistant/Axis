# Axis — Local-first Personal AI Assistant

[![License](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)

This repository is starting from the requirements in [AI_ASSISTANT_SPEC.md](AI_ASSISTANT_SPEC.md). The specification remains authoritative. Requirements marked **Required** and the approved autonomy policy are binding; items marked **Desired** describe goals; **Proposed** items and all stack decisions below remain recommendations until accepted.

## Current status

- Specification reviewed in full.
- Environment inspected: Windows host, Node.js 24, system .NET SDK 9.0.321. Python launcher is inaccessible; WMI/CIM hardware queries are denied. No local model runtime was found on PATH.
- Architecture and staged plan: [docs/IMPLEMENTATION_PLAN.md](docs/IMPLEMENTATION_PLAN.md); core invariants and limits: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).
- Core contracts, orchestrator shell, deterministic execution gateway, OpenAI-compatible local HTTP adapter and text CLI are implemented. Explicitly saved memories persist in SQLite; the model can also call a read-only text-file tool and a locally hosted SearXNG search service. The automated checks cover these components.
- Ollama and `qwen3.5:4b` have been confirmed by the user as working with Axis. Voice, desktop UI and computer control are not implemented yet. An MCP plugin host is available as a Windows preview (see below). Plugins run only on Windows, inside AppContainer; on macOS and Linux, starting a plugin fails closed. Starting an `npx`-based MCP server inside AppContainer has not been verified yet.

## Architecture direction

Use a shared C#/.NET 10 LTS core (`Axis.Core`) across all operating systems, isolating OS-touching functionality into per-OS platform adapters (**Windows first**, then **macOS**). Full Linux support is deferred until its planned stage, though shared POSIX components or limited Linux compatibility may be added when needed for current work; this is not a commitment to Linux support. Linux-specific features, comprehensive validation and Linux CI/release support wait until that stage, and any Linux behavior enabled earlier must remain safe and correct. Desktop UI uses **Avalonia** (`Axis.Desktop`) so the tray experience and dedicated-mode dashboard share one codebase. Keep interaction, orchestration and execution modular, with independently replaceable model, plugin (out-of-process), memory, speech and platform adapters, and an independent permission gate (`ExecutionGateway`) that no tool, plugin, platform adapter, or delegated worker can bypass.

The system SDK is .NET 9, which reached end of support on 2026-11-10. A .NET 10.0.404 SDK was installed under the ignored workspace `.tools/dotnet` directory for this project; system-wide SDK state was not changed. See Microsoft's [official .NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy).

## Run Axis

First install and launch on Windows (the script asks before installing or downloading anything):

```powershell
.\install-windows.ps1
```

On macOS, run `./install-macos.sh`. Both scripts target Windows/macOS only, use Ollama with `qwen3.5:4b` by default, and prompt before installing prerequisites or downloading the model. Search is optional: add `-WithSearch` on Windows or `--with-search` on macOS to be asked separately about Docker/SearXNG. Axis continues without search if it is declined or fails.

To run Axis after prerequisites are installed, use PowerShell on Windows:

```powershell
.\run-axis.ps1
```

From a shell on macOS:

```bash
./run-axis.sh
```

The launcher verifies Ollama and the selected model, builds Axis, then starts the CLI. Search is disabled by default. Add `-WithSearch` (Windows) or `--with-search` (macOS) to be asked separately about Docker/SearXNG; if declined or unavailable, Axis runs without search. It defaults to `qwen3.5:4b`; override with `.\run-axis.ps1 -ModelName <installed-model>` (Windows) or `./run-axis.sh --model <installed-model>` (macOS). When enabled, SearXNG binds to `127.0.0.1:8888` and Docker creates a private secret in ignored `searxng/.env`. Stop optional containers with `./searxng/stop.ps1` (Windows) or `./searxng/stop.sh` (macOS); persistent volumes are preserved.

The manual configuration below is also available if you prefer to launch Axis directly.
### MCP plugins (Windows preview)

The CLI supports `/plugin install <manifest.json>`, `/plugin list`, `/plugin start <id>`, `/plugin stop <id>` and `/plugin remove <id>`. Installation and removal go through the permission gateway. Every start requires a fresh confirmation. Plugin definitions and user-selected tool risk policies are stored in `plugins.db` under the private Axis data directory. Tool definitions and JSON Schemas are discovered from the running MCP server and are not copied into the manifest. `toolPolicies` keys must use the tool names returned by that server to select their user-defined risk policies. A tool without a matching policy defaults to `Unknown` and requires confirmation on every call.

The install file is a user-authored JSON document. Example:

```json
{
  "manifest": {
    "id": "local.example",
    "name": "Example plugin",
    "version": "1.0.0",
    "description": "Example MCP server",
    "launch": {
      "command": "C:\\Tools\\example-mcp.exe",
      "arguments": [],
      "transport": "stdio",
      "workingDirectory": "C:\\Tools"
    },
    "toolPolicies": {
      "lookup": { "risk": "readOnly" }
    }
  },
  "resourceGrants": [
    { "kind": "directoryRead", "target": "C:\\Tools" }
  ]
}
```

Use absolute executable and resource paths. Supported grants are `directoryRead`, `directoryWrite` and `internetClient`; internet access is a process-wide AppContainer capability, not a host allowlist. A `npx.cmd` launch may need read access to the Node installation, write access to its npm cache, and the internet grant. Treat the command and grants as security-sensitive and inspect the confirmation prompt. The Windows broker uses AppContainer and kills the plugin process tree when stopped. macOS and Linux plugin startup currently fails closed; no fallback sandbox is enabled. The MCP stdio/AppContainer integration test requires Windows to permit creation of temporary AppContainer profiles.

The CLI needs `AXIS_MODEL_ENDPOINT` and `AXIS_MODEL_NAME`; it accepts only loopback HTTP endpoints and therefore cannot send conversation text to a remote host. `AXIS_MODEL_REASONING_EFFORT` sends `none`, `low`, `medium`, or `high` (case-insensitive; a blank value counts as unset) to the server; it defaults to `none`, so thinking stays off whether or not you use the launch scripts. Set it to `omit` to send no `reasoning_effort` field at all. If a server rejects the field (HTTP 400 or 422 with an error that names `reasoning_effort` or says thinking is unsupported), Axis prints a notice, retries without it, and stops sending it for the rest of the session; other errors are reported as-is. `AXIS_MODEL_THINKING=true` remains a compatibility alias for `AXIS_MODEL_REASONING_EFFORT=high`. `AXIS_MODEL_MAX_OUTPUT_TOKENS` sets the response cap (default 4096, range 128–32768). These are adjustable runtime trade-offs, not a fixed model capability restriction. The user confirmed the Ollama + Qwen3.5 4B setup works. File reading defaults to the process working directory; set `AXIS_FILE_ROOTS` to a semicolon-separated list of allowed directories. It reads UTF-8 files up to 256 KB and rejects paths outside those roots and paths through symlinks/junctions. It reads regular files only; devices, named pipes and sockets are refused. On macOS and Linux a file is also refused (`directory_writable_by_others`) when the folder that directly contains it could be changed by another user: the folder must be owned by you or by root and must not be writable by its group or by others, and on macOS its ACL must not let anyone else add files to it or change its permissions or owner. Files in shared locations therefore may not be readable, for example under `/tmp`, in `/Users/Shared`, in a group-writable team folder, on an exFAT/FAT volume mounted writable for everyone, or, on a system whose default umask is 002, in folders you created without tightening them. Use `chmod go-w <folder>` on a folder you own to make its files readable to Axis. This restriction exists because Axis cannot check a file's type and open it in one step on these systems, so it only opens files that no other user can swap for something else in between. When explicitly enabled, search uses local SearXNG at `http://127.0.0.1:8888`; its container port is loopback-only, and Axis rejects non-loopback search endpoints. Search is not registered by default. Current-news questions use a dedicated search restricted to the news category; it covers the last 24 hours unless the model passes `within_hours` (1–8760) for a range the user asked for. When the user asks to read or summarize a returned article, `read_news_article` fetches that exact URL directly from the news site (so the site sees the request), follows at most three same-site redirects, refuses hosts that resolve to local or reserved addresses, reads at most 1 MB, and gives the model at most 4,000 characters of the page text, which is treated as untrusted data; current-weather questions use Open-Meteo geocoding and forecast APIs, which receive the requested location. Axis prints each tool name and its arguments before running it, then displays weather data directly. SearXNG sends queries to its configured upstream engines, so search terms still leave the machine for those engines. Sensitive-looking queries require confirmation. Memories are stored under `Environment.SpecialFolder.LocalApplicationData` (`%LOCALAPPDATA%\Axis\data\memory.db` on Windows, `~/Library/Application Support/Axis/data/memory.db` on macOS), background/recurring tasks are stored alongside them in `tasks.db`, and the budget settings and external AI usage records in `budget.db`; set `AXIS_DATA_DIR` to choose a different folder. All three SQLite databases use WAL mode (`PRAGMA journal_mode = WAL`, `PRAGMA busy_timeout = 5000`, default `synchronous = FULL`), which creates adjacent `-wal` and `-shm` files in the same owner-only directory. **Do not set `AXIS_DATA_DIR` to a network share or a cloud-synced folder (such as iCloud Drive or OneDrive)**: SQLite WAL does not work reliably on network filesystems, and syncing `.db` and `-wal` files separately can corrupt the database. Memory commands are `/remember [category] <text>`, `/memories [search]`, `/edit <id> <text>` and `/forget <id>`. Only explicit notes are persisted in `memory.db`; interactive conversation transcripts are not persisted. Background task commands are `/tasks`, `/task <id>`, `/task run <prompt>` (or `/bg <prompt>`), `/task pause <id>`, `/task resume <id>`, `/task cancel <id>`, `/task delete <id>`, `/task approve <id>`, `/task deny <id>`, `/task schedules`, and `/task schedule <every 30m|daily 09:00> <prompt>`. While a background task is `Paused` or `Failed`, `tasks.db` retains its intermediate checkpoint (the task's request, the model's tool calls and the tool results) so `/task resume <id>` can continue without duplicating completed tools. The system prompt, the current date and recalled notes are not stored in the checkpoint; they are rebuilt each time a task starts or resumes, so a resumed task sees the current date and your current notes; checkpoints are cleared automatically when a task completes or is cancelled, and finished task records can be removed with `/task delete <id>`. Interactive chat turns always take priority over background tasks when calling the local model. Axis holds a per-data-directory lock (a named mutex visible only to your user account, released by the OS when Axis exits, even after a crash) so two instances cannot corrupt the same task store or duplicate recurring schedules; the same folder reached through a symbolic link, a relative path or different letter case counts as the same folder. Use a separate `AXIS_DATA_DIR` to run another instance concurrently. Tasks interrupted by a restart are marked `Paused` and must be resumed manually; recurring tasks run while Axis is open and fire missed runs at most once on startup. A scheduled run that you pause yourself is kept, and its schedule starts no new runs until you resume or cancel that run. A scheduled run that was only interrupted by a shutdown or restart is replaced, with a notice, by the schedule's next run. `/tasks` and `/task <id>` show a task's prompt, progress, result and error on one line or as quoted lines (`  | ...`) with control characters escaped, because that text can come from the model or from fetched content. Model-initiated `start_background_task` calls require explicit user confirmation through `ExecutionGateway`, and all background and recurring task tool calls still go through `ExecutionGateway` and pause in `WaitingApproval` with an Axis-formatted prompt whenever user confirmation is required.

**Budget for external AI use.** External AI adapters are not implemented yet; the budget tracking they will have to go through is. Use is unlimited until you set a limit. `/budget` shows the limits and the usage Axis recorded. `/budget set calls <day|week|month|task> <count>` limits the number of calls and `/budget set yen <day|week|month|task> <amount>` limits the cost; `/budget clear calls|yen <period>` removes a limit. Day, week (from Monday) and month are calendar periods in your local time zone; `task` counts each background task separately and does not apply to calls made from the conversation. Cost is computed from token counts and the prices you enter with `/budget price <provider> <model> <input yen per 1M tokens> <output yen per 1M tokens>`; Axis does not fetch prices or exchange rates. For a subscription plan, `/budget plan <provider> <day|week|month> <calls>` says how many calls in that period count as 100%, and `/budget set percent <provider> <0-100>` limits the share used. That percentage is an **estimate from Axis's own call counts**, not the provider's real remaining quota, and the period is a calendar period, which may not match when your plan actually resets. A call that would go over a limit asks you first. Approving allows that one call only: the saved limit does not change and the next call over it asks again. While a yen limit is set, a call whose cost cannot be estimated beforehand (no price for the model, or the token count is not known in advance) also asks first. A call recorded with unknown cost is not counted as 0 yen: until its cost is known, every later call in the same yen-limit period asks first. Entering the price with `/budget price` fills in the cost of earlier calls whose token counts are known (costs already recorded are not changed). A call that was allowed stays counted even if it then fails before reaching the provider (it then counts as one call and 0 yen). If `budget.db` cannot be opened, Axis still starts and says that budget tracking is unavailable. In a background task the question appears as a pending approval (`/task approve <id>` / `/task deny <id>`). Limits, plans and prices can be changed only by typing these commands; the model has no tool for it.

```powershell
$env:DOTNET_CLI_HOME = Join-Path (Get-Location) '.tools/dotnet-home'
$env:NUGET_PACKAGES = Join-Path (Get-Location) '.tools/nuget'
$env:AXIS_MODEL_ENDPOINT = 'http://127.0.0.1:11434/v1/chat/completions'
$env:AXIS_MODEL_NAME = '<installed-model-name>'
.\.tools\dotnet\dotnet.exe run --project src/Axis.Cli
```

## License

Axis is licensed under the Apache License, Version 2.0.

See [LICENSE](LICENSE) for the full license text and [NOTICE](NOTICE) for copyright and attribution information.

Axis uses third-party libraries under their own licenses. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for the list.

## Contributing

Contributions are welcome!

Please read [CONTRIBUTING.md](CONTRIBUTING.md) before submitting a contribution.
