# Axis — Local-first Personal AI Assistant

This repository is starting from the requirements in [AI_ASSISTANT_SPEC.md](AI_ASSISTANT_SPEC.md). The specification remains authoritative. Requirements marked **Required** and the approved autonomy policy are binding; items marked **Desired** describe goals; **Proposed** items and all stack decisions below remain recommendations until accepted.

## Current status

- Specification reviewed in full.
- Environment inspected: Windows host, Node.js 24, system .NET SDK 9.0.321. Python launcher is inaccessible; WMI/CIM hardware queries are denied. No local model runtime was found on PATH.
- Architecture and staged plan: [docs/IMPLEMENTATION_PLAN.md](docs/IMPLEMENTATION_PLAN.md); core invariants and limits: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).
- Core contracts, orchestrator shell, deterministic execution gateway, OpenAI-compatible local HTTP adapter and text CLI are implemented. Explicitly saved memories persist in SQLite; the model can also call a read-only text-file tool and a locally hosted SearXNG search service. The automated checks cover these components.
- Ollama and `qwen3.5:4b` have been confirmed by the user as working with Axis. The CLI supports local MCP plugin registration and management; OS-level plugin sandboxing, voice, desktop UI and computer control are not implemented yet.

## Architecture direction

Use a shared C#/.NET 10 LTS core (`Axis.Core`) across all operating systems, isolating OS-touching functionality into per-OS platform adapters (**Windows first**, then **macOS**; **Linux deferred** without requiring core changes). Desktop UI uses **Avalonia** (`Axis.Desktop`) so the tray experience and dedicated-mode dashboard share one codebase. Keep interaction, orchestration and execution modular, with independently replaceable model, plugin (out-of-process), memory, speech and platform adapters, and an independent permission gate (`ExecutionGateway`) that no tool, plugin, platform adapter, or delegated worker can bypass.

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

### MCP plugin management

The CLI stores plugin manifests and per-plugin permission grants in `plugins.db` under the Axis data directory (`%LOCALAPPDATA%\Axis\data` on Windows or `~/Library/Application Support/Axis/data` on macOS). Use `/plugin install <manifest.json>` to register an MCP stdio plugin whose executable is already installed, `/plugins` to list plugins, `/plugin start <id>` and `/plugin stop <id>` to control the current session, and `/plugin remove <id>` to remove a plugin and its saved grants. Axis asks before starting each installed plugin at launch; it asks again for manual starts. Installing with new permissions requires confirmation; installing with only previously granted permissions does not. The manifest is hashed between review and install to detect changes. Once started, plugin tools are offered to the local model and calls pass through `ExecutionGateway`.

**Plugins are not sandboxed by the operating system yet.** Until that work is complete, only install plugins you trust: a plugin process may be able to access resources as the current user outside Axis's tool gateway. The in-app permission checks restrict calls made through Axis; they do not confine arbitrary code in the plugin process.

Example manifest (enum names are strings):

```json
{
  "Id": "example.echo",
  "Name": "Echo plugin",
  "Version": "1.0.0",
  "Description": "Returns a message.",
  "Launch": { "Command": "example-plugin", "Arguments": [], "Transport": "Stdio" },
  "RequiredPermissions": [{ "Scope": "echo", "Risk": "ReadOnly" }],
  "Tools": [{
    "Name": "echo",
    "Description": "Return the supplied text.",
    "InputSchema": { "Properties": { "text": "String" }, "Required": ["text"] },
    "Risk": "ReadOnly"
  }],
  "Protocol": "mcp"
}
```

The CLI needs `AXIS_MODEL_ENDPOINT` and `AXIS_MODEL_NAME`; it accepts only loopback HTTP endpoints and therefore cannot send conversation text to a remote host. `AXIS_MODEL_REASONING_EFFORT` sends `none`, `low`, `medium`, or `high` (case-insensitive; a blank value counts as unset) to the server; it defaults to `none`, so thinking stays off whether or not you use the launch scripts. Set it to `omit` to send no `reasoning_effort` field at all. If a server rejects the field (HTTP 400 or 422 with an error that names `reasoning_effort` or says thinking is unsupported), Axis prints a notice, retries without it, and stops sending it for the rest of the session; other errors are reported as-is. `AXIS_MODEL_THINKING=true` remains a compatibility alias for `AXIS_MODEL_REASONING_EFFORT=high`. `AXIS_MODEL_MAX_OUTPUT_TOKENS` sets the response cap (default 4096, range 128–32768). These are adjustable runtime trade-offs, not a fixed model capability restriction. The user confirmed the Ollama + Qwen3.5 4B setup works. File reading defaults to the process working directory; set `AXIS_FILE_ROOTS` to a semicolon-separated list of allowed directories. It reads UTF-8 files up to 256 KB and rejects paths outside those roots and paths through symlinks/junctions. When explicitly enabled, search uses local SearXNG at `http://127.0.0.1:8888`; its container port is loopback-only, and Axis rejects non-loopback search endpoints. Search is not registered by default. Current-news questions use a dedicated search restricted to the news category and the last 24 hours; current-weather questions use Open-Meteo geocoding and forecast APIs, which receive the requested location. Axis prints each tool name and its arguments before running it, then displays weather data directly. SearXNG sends queries to its configured upstream engines, so search terms still leave the machine for those engines. Sensitive-looking queries require confirmation. Memories and plugin catalogs are stored under `Environment.SpecialFolder.LocalApplicationData` (`%LOCALAPPDATA%\Axis\data` on Windows, `~/Library/Application Support/Axis/data` on macOS); set `AXIS_DATA_DIR` to choose a different folder. Memory commands are `/remember [category] <text>`, `/memories [search]`, `/edit <id> <text>` and `/forget <id>`. Only explicit notes are persisted; full conversation turns are not.

```powershell
$env:DOTNET_CLI_HOME = Join-Path (Get-Location) '.tools/dotnet-home'
$env:NUGET_PACKAGES = Join-Path (Get-Location) '.tools/nuget'
$env:AXIS_MODEL_ENDPOINT = 'http://127.0.0.1:11434/v1/chat/completions'
$env:AXIS_MODEL_NAME = '<installed-model-name>'
.\.tools\dotnet\dotnet.exe run --project src/Axis.Cli
```
