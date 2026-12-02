#!/usr/bin/env bash
set -euo pipefail
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
MODEL_NAME="${AXIS_MODEL_NAME:-qwen3.5:4b}"
MODEL_ENDPOINT="${AXIS_MODEL_ENDPOINT:-http://127.0.0.1:11434/v1/chat/completions}"
WITH_SEARCH=false
while [[ $# -gt 0 ]]; do
  case "$1" in
    --model|-m) MODEL_NAME="${2:?Missing value for $1}"; shift 2 ;;
    --endpoint|-e) MODEL_ENDPOINT="${2:?Missing value for $1}"; shift 2 ;;
    --with-search) WITH_SEARCH=true; shift ;;
    -h|--help) echo "Usage: ./run-axis.sh [--model <name>] [--endpoint <loopback-url>] [--with-search]"; exit 0 ;;
    *) echo "Unknown argument: $1" >&2; exit 2 ;;
  esac
done
if [[ ! "$MODEL_ENDPOINT" =~ ^https?://(localhost|127\.0\.0\.1|\[::1\])(:[0-9]+)?(/.*)?$ ]]; then echo "The model endpoint must be an HTTP(S) loopback URL." >&2; exit 2; fi
export AXIS_MODEL_ENDPOINT="$MODEL_ENDPOINT" AXIS_MODEL_NAME="$MODEL_NAME" AXIS_SEARCH_ENABLED=false
unset AXIS_SEARXNG_ENDPOINT || true

DOTNET_BIN=""
if [[ -x "$REPO_ROOT/.tools/dotnet/dotnet" ]]; then DOTNET_BIN="$REPO_ROOT/.tools/dotnet/dotnet"
elif [[ -x "$HOME/.dotnet/dotnet" ]] && "$HOME/.dotnet/dotnet" --list-sdks | grep -Eq '(^|[[:space:]])10\.[0-9]+\.[0-9]+'; then DOTNET_BIN="$HOME/.dotnet/dotnet"
elif command -v dotnet >/dev/null 2>&1 && dotnet --list-sdks | grep -Eq '(^|[[:space:]])10\.[0-9]+\.[0-9]+'; then DOTNET_BIN="$(command -v dotnet)"
fi
if [[ -z "$DOTNET_BIN" ]]; then echo "A .NET 10 SDK is required. Run ./install-macos.sh." >&2; exit 1; fi
export DOTNET_ROOT="$(python3 -c 'import pathlib,sys; print(pathlib.Path(sys.argv[1]).resolve().parent)' "$DOTNET_BIN")"

AUTHORITY="$(printf '%s' "$MODEL_ENDPOINT" | sed -E 's#^(https?://[^/]+).*#\1#')"
OLLAMA_TAGS=""
if ! curl -fsS --max-time 2 "${AUTHORITY}/api/tags" >/dev/null 2>&1; then
  if [[ -d /Applications/Ollama.app ]]; then open -a Ollama
  elif command -v ollama >/dev/null 2>&1; then ollama serve >/dev/null 2>&1 &
  else echo "Ollama is not responding, and its app/CLI is unavailable. Run ./install-macos.sh." >&2; exit 1; fi
fi
for _ in $(seq 1 30); do
  if OLLAMA_TAGS="$(curl -fsS --max-time 2 "${AUTHORITY}/api/tags" 2>/dev/null)"; then break; fi
  sleep 2
done
if [[ -z "$OLLAMA_TAGS" ]]; then echo "Ollama is not responding at ${AUTHORITY}." >&2; exit 1; fi
if ! MODEL_JSON="$OLLAMA_TAGS" MODEL_NAME="$MODEL_NAME" python3 -c 'import json,os,sys; sys.exit(0 if any(m.get("name")==os.environ["MODEL_NAME"] for m in json.loads(os.environ["MODEL_JSON"]).get("models", [])) else 1)'; then echo "Model '$MODEL_NAME' is not installed. Run ./install-macos.sh." >&2; exit 1; fi

if [[ "$WITH_SEARCH" == true ]]; then
  read -r -p "Enable optional search? SearXNG may forward queries to upstream engines. Type YES to continue: " ANSWER
  if [[ "$ANSWER" == YES ]]; then
    SEARCH_DOCKER_READY=true
    if ! command -v docker >/dev/null 2>&1; then
      read -r -p "Install Docker Desktop with Homebrew? Type YES to continue: " ANSWER
      if [[ "$ANSWER" == YES ]]; then
        if ! command -v brew >/dev/null 2>&1; then echo "Homebrew is required to install Docker Desktop; install it from https://brew.sh." >&2; SEARCH_DOCKER_READY=false
        else brew install --cask docker; fi
      else SEARCH_DOCKER_READY=false; fi
    fi
    DOCKER_READY=false
    if [[ "$SEARCH_DOCKER_READY" == true ]]; then
      if ! docker info >/dev/null 2>&1; then
        read -r -p "Start Docker Desktop to enable search? Type YES to continue: " ANSWER
        if [[ "$ANSWER" == YES ]]; then open -a Docker
        else SEARCH_DOCKER_READY=false; fi
      fi
    fi
    if [[ "$SEARCH_DOCKER_READY" == true ]]; then
      for _ in $(seq 1 60); do
        if docker info >/dev/null 2>&1; then DOCKER_READY=true; break; fi
        sleep 2
      done
    fi
    if [[ "$DOCKER_READY" == true ]] && "$REPO_ROOT/searxng/start.sh"; then export AXIS_SEARCH_ENABLED=true AXIS_SEARXNG_ENDPOINT=http://127.0.0.1:8888/; else echo "Optional search could not start; continuing without search." >&2; fi
  else echo "Continuing without web search."; fi
fi

THINKING_ENABLED=false
case "${AXIS_MODEL_THINKING:-false}" in true|TRUE|True) THINKING_ENABLED=true ;; esac
# Whitespace-only counts as unset, matching run-axis.ps1 and the CLI.
REASONING_EFFORT="${AXIS_MODEL_REASONING_EFFORT:-}"
if [[ -z "${REASONING_EFFORT//[[:space:]]/}" && "$THINKING_ENABLED" == false ]]; then export AXIS_MODEL_REASONING_EFFORT=none; fi
cd "$REPO_ROOT"
"$DOTNET_BIN" build "$REPO_ROOT/Axis.sln" --verbosity minimal
case "$(uname -m)" in
  arm64) MACOS_RID=osx-arm64 ;;
  x86_64) MACOS_RID=osx-x64 ;;
  *) echo "Unsupported macOS architecture: $(uname -m)" >&2; exit 1 ;;
esac
"$DOTNET_BIN" publish "$REPO_ROOT/src/Axis.BuiltinMcpServer/Axis.BuiltinMcpServer.csproj" \
  --configuration Debug --runtime "$MACOS_RID" --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  --output "$REPO_ROOT/src/Axis.BuiltinMcpServer/bin/Debug/net10.0/sandboxed-publish"
"$REPO_ROOT/scripts/package-macos-sandboxed-app.sh" \
  "$REPO_ROOT/src/Axis.BuiltinMcpServer/bin/Debug/net10.0/sandboxed-publish" \
  "Axis.BuiltinMcpServer" "axis.builtin.tools" \
  "$REPO_ROOT/src/Axis.Cli/bin/Debug/net10.0"
exec "$DOTNET_BIN" run --project "$REPO_ROOT/src/Axis.Cli/Axis.Cli.csproj" --no-build
