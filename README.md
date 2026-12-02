# Axis — Local-first Personal AI Assistant

This repository is starting from the requirements in [AI_ASSISTANT_SPEC.md](AI_ASSISTANT_SPEC.md). The specification remains authoritative. Requirements marked **Required** and the approved autonomy policy are binding; items marked **Desired** describe goals; **Proposed** items and all stack decisions below remain recommendations until accepted.

## Current status

- Specification reviewed in full.
- Environment inspected: Windows host, Node.js 24, system .NET SDK 9.0.321. Python launcher is inaccessible; WMI/CIM hardware queries are denied. No local model runtime was found on PATH.
- Architecture and staged plan: [docs/IMPLEMENTATION_PLAN.md](docs/IMPLEMENTATION_PLAN.md); core invariants and limits: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).
- Core contracts, orchestrator shell, deterministic execution gateway, OpenAI-compatible local HTTP adapter and text CLI are implemented. Explicitly saved memories persist in SQLite; the model can also call a read-only text-file tool and a locally hosted SearXNG search service. The automated checks cover these components.
- Ollama and `qwen3.5:4b` have been confirmed by the user as working with Axis. The CLI supports MCP plugin registration and management. On Windows, existing file, search and weather tools are served by an isolated MCP helper and brokered back through Axis. macOS has a signed App Sandbox bundle launcher for MCP plugins and the built-in helper; macOS CI verifies file/network denial and gateway brokering, with a physical Mac run still needed before release. Voice, desktop UI and computer control are not implemented yet.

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

On macOS, `run-axis.sh` publishes the built-in MCP helper as a self-contained apphost and packages it with an ad-hoc App Sandbox signature for development. Production builds can set `AXIS_MACOS_SIGNING_IDENTITY`. For notarization, configure an Xcode `notarytool` Keychain profile and run `scripts/notarize-macos-app.sh <app-bundle>` with `AXIS_MACOS_NOTARY_PROFILE`; never commit signing or notarization credentials. See [macOS plugin isolation](docs/MACOS_PLUGIN_SANDBOX_DESIGN.md).

### MCP plugin management

The CLI stores plugin manifests and per-plugin permission grants in `plugins.db` under the Axis data directory (`%LOCALAPPDATA%\Axis\data` on Windows or `~/Library/Application Support/Axis/data` on macOS). Use `/plugin install <manifest.json>` to register an MCP stdio plugin whose executable is already installed, `/plugins` to list plugins, `/plugin start <id>` and `/plugin stop <id>` to control the current session, and `/plugin remove <id>` to remove a plugin and its saved grants. Removal asks for confirmation because it also deletes the Windows AppContainer profile and its plugin data. MCP tools and JSON schemas are discovered from `tools/list`; manifest entries carry Axis-managed tool classifications and permission scopes, not a duplicate schema list. Unclassified tools and tools without a matching declared permission require confirmation on every call. MCP annotations can only raise a tool to confirmation-required. All plugin tool calls still pass through `ExecutionGateway`.

Plugin starts require confirmation. On Windows, the built-in MCP helper also requires confirmation at each Axis startup. Existing file, search and weather tools are exposed by this helper; it has no network or user-file capabilities, and each call is brokered to the original Axis tool only while the matching call is active through `ExecutionGateway`. External Windows plugins run in distinct AppContainers with no network or user-file capabilities by default. Axis verifies the suspended process token and its per-plugin AppContainer SID before resuming it, and only explicit standard and broker handles are inherited for the built-in helper. Windows currently does not translate individual manifest scopes into extra OS filesystem or network access; those resources stay unavailable inside the sandbox. Manifest `WorkingDirectory` is rejected until scoped filesystem access is designed. On macOS, plugins must be signed `.app` bundles, with the manifest command set to the absolute executable path under `Contents/MacOS`. Axis verifies the expected bundle identifier and allows only App Sandbox plus the .NET JIT entitlement. The process has a private container and no direct network or user-file entitlement. MCP remains on stdio; Axis-owned helpers use an authenticated Unix-domain socket to broker tool calls. See [macOS plugin isolation](docs/MACOS_PLUGIN_SANDBOX_DESIGN.md) for packaging details and limitations. This bundle approach is not XPC transport.

Example manifest (enum names are strings):

```json
{
  "Id": "example.echo",
  "Name": "Echo plugin",
  "Version": "1.0.0",
  "Description": "Returns a message.",
  "Launch": { "Command": "example-plugin", "Arguments": [], "Transport": "Stdio" },
  "RequiredPermissions": [{ "Scope": "echo", "Risk": "ReadOnly" }],
  "ToolClassifications": [{
    "Name": "echo",
    "Risk": "ReadOnly",
    "ExternalDataArguments": ["query"]
  }],
  "Protocol": "mcp"
}
```

The CLI needs `AXIS_MODEL_ENDPOINT` and `AXIS_MODEL_NAME`; it accepts only loopback HTTP endpoints and therefore cannot send conversation text to a remote host. `AXIS_MODEL_REASONING_EFFORT` sends `none`, `low`, `medium`, or `high` (case-insensitive; a blank value counts as unset) to the server; it defaults to `none`, so thinking stays off whether or not you use the launch scripts. Set it to `omit` to send no `reasoning_effort` field at all. If a server rejects the field (HTTP 400 or 422 with an error that names `reasoning_effort` or says thinking is unsupported), Axis prints a notice, retries without it, and stops sending it for the rest of the session; other errors are reported as-is. `AXIS_MODEL_THINKING=true` remains a compatibility alias for `AXIS_MODEL_REASONING_EFFORT=high`. `AXIS_MODEL_MAX_OUTPUT_TOKENS` sets the response cap (default 4096, range 128–32768). These are adjustable runtime trade-offs, not a fixed model capability restriction. The user confirmed the Ollama + Qwen3.5 4B setup works. File reading defaults to the process working directory; set `AXIS_FILE_ROOTS` to a semicolon-separated list of allowed directories. It reads UTF-8 files up to 256 KB and rejects paths outside those roots and paths through symlinks/junctions. When explicitly enabled, search uses local SearXNG at `http://127.0.0.1:8888`; its container port is loopback-only, and Axis rejects non-loopback search endpoints. Search is not registered by default. Current-news questions use a dedicated search restricted to the news category; it covers the last 24 hours unless the model passes `within_hours` (1–8760) for a range the user asked for. When the user asks to read or summarize a returned article, `read_news_article` fetches that exact URL directly from the news site (so the site sees the request), follows at most three same-site redirects, refuses hosts that resolve to local or reserved addresses, reads at most 1 MB, and gives the model at most 4,000 characters of the page text, which is treated as untrusted data; current-weather questions use Open-Meteo geocoding and forecast APIs, which receive the requested location. Axis prints each tool name and its arguments before running it, then displays weather data directly. SearXNG sends queries to its configured upstream engines, so search terms still leave the machine for those engines. Sensitive-looking queries require confirmation. Memories are stored under `Environment.SpecialFolder.LocalApplicationData` (`%LOCALAPPDATA%\Axis\data\memory.db` on Windows, `~/Library/Application Support/Axis/data/memory.db` on macOS); set `AXIS_DATA_DIR` to choose a different folder. Memory commands are `/remember [category] <text>`, `/memories [search]`, `/edit <id> <text>` and `/forget <id>`. Only explicit notes are persisted; full conversation turns are not.

```powershell
$env:DOTNET_CLI_HOME = Join-Path (Get-Location) '.tools/dotnet-home'
$env:NUGET_PACKAGES = Join-Path (Get-Location) '.tools/nuget'
$env:AXIS_MODEL_ENDPOINT = 'http://127.0.0.1:11434/v1/chat/completions'
$env:AXIS_MODEL_NAME = '<installed-model-name>'
.\.tools\dotnet\dotnet.exe run --project src/Axis.Cli
```
