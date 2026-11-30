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
if ! command -v dotnet >/dev/null 2>&1; then echo "Install .NET 10 SDK and run ./install-macos.sh." >&2; exit 1; fi
if ! command -v ollama >/dev/null 2>&1; then echo "Install Ollama and run ./install-macos.sh." >&2; exit 1; fi
AUTHORITY="$(printf '%s' "$MODEL_ENDPOINT" | sed -E 's#^(https?://[^/]+).*#\1#')"
if ! curl -fsS --max-time 2 "${AUTHORITY}/api/tags" >/dev/null 2>&1; then
  if [[ -d /Applications/Ollama.app ]]; then open -a Ollama; else ollama serve >/dev/null 2>&1 & fi
fi
for _ in $(seq 1 20); do curl -fsS --max-time 2 "${AUTHORITY}/api/tags" >/dev/null 2>&1 && break; sleep 1; done
TAGS_JSON="$(curl -fsS --max-time 3 "${AUTHORITY}/api/tags")" || { echo "Ollama is not responding at ${AUTHORITY}." >&2; exit 1; }
if ! MODEL_JSON="$TAGS_JSON" MODEL_NAME="$MODEL_NAME" python3 -c 'import json,os,sys; sys.exit(0 if any(m.get("name")==os.environ["MODEL_NAME"] for m in json.loads(os.environ["MODEL_JSON"]).get("models", [])) else 1)'; then echo "Model '$MODEL_NAME' is not installed. Run ./install-macos.sh." >&2; exit 1; fi
if [[ "$WITH_SEARCH" == true ]]; then
  read -r -p "Enable optional search? This starts Docker SearXNG, which may forward queries to configured upstream engines. Type YES to continue: " ANSWER
  if [[ "$ANSWER" == YES ]]; then
    SEARCH_DOCKER_READY=true
    if ! command -v docker >/dev/null 2>&1; then read -r -p "Install Docker Desktop with Homebrew? Type YES to continue: " ANSWER; if [[ "$ANSWER" == YES ]]; then brew install --cask docker; else echo "Continuing without search."; SEARCH_DOCKER_READY=false; fi; fi
    if ! command -v docker >/dev/null 2>&1; then echo "Docker Desktop installation did not complete; continuing without search." >&2; elif ! docker info >/dev/null 2>&1; then read -r -p "Start Docker Desktop to enable search? Type YES to continue: " ANSWER; if [[ "$ANSWER" == YES ]]; then open -a Docker; fi; fi
    if [[ "$SEARCH_DOCKER_READY" == true ]] && command -v docker >/dev/null 2>&1 && docker info >/dev/null 2>&1 && "$REPO_ROOT/searxng/start.sh"; then export AXIS_SEARCH_ENABLED=true AXIS_SEARXNG_ENDPOINT=http://127.0.0.1:8888/; else echo "Optional search could not start; continuing without search." >&2; fi
  else echo "Continuing without web search."; fi
fi
if [[ -z "${AXIS_MODEL_REASONING_EFFORT:-}" && "${AXIS_MODEL_THINKING:-false}" != true ]]; then export AXIS_MODEL_REASONING_EFFORT=none; fi
cd "$REPO_ROOT"
dotnet build "$REPO_ROOT/Axis.sln" --verbosity minimal
exec dotnet run --project "$REPO_ROOT/src/Axis.Cli/Axis.Cli.csproj" --no-build
