#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
MODEL_NAME="${AXIS_MODEL_NAME:-qwen3.5:4b}"
MODEL_ENDPOINT="${AXIS_MODEL_ENDPOINT:-http://127.0.0.1:11434/v1/chat/completions}"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --model|-m)
      MODEL_NAME="${2:?Missing value for $1}"
      shift 2
      ;;
    --endpoint|-e)
      MODEL_ENDPOINT="${2:?Missing value for $1}"
      shift 2
      ;;
    -h|--help)
      echo "Usage: ./run-axis.sh [--model <name>] [--endpoint <loopback-url>]"
      exit 0
      ;;
    *)
      echo "Unknown argument: $1" >&2
      echo "Usage: ./run-axis.sh [--model <name>] [--endpoint <loopback-url>]" >&2
      exit 2
      ;;
  esac
done

# Enforce loopback-only model endpoint (http/https on localhost, 127.0.0.1, or [::1]).
if [[ ! "$MODEL_ENDPOINT" =~ ^https?://(localhost|127\.0\.0\.1|\[::1\])(:[0-9]+)?(/.*)?$ ]]; then
  echo "The model endpoint must be an HTTP(S) loopback URL (localhost, 127.0.0.1, or [::1])." >&2
  exit 2
fi

export AXIS_MODEL_ENDPOINT="$MODEL_ENDPOINT"
export AXIS_MODEL_NAME="$MODEL_NAME"
export AXIS_SEARXNG_ENDPOINT="http://127.0.0.1:8888/"
case "${AXIS_MODEL_THINKING:-false}" in
  true|TRUE|True) THINKING_ENABLED=true ;;
  *) THINKING_ENABLED=false ;;
esac
if [[ -z "${AXIS_MODEL_REASONING_EFFORT:-}" && "$THINKING_ENABLED" == "false" ]]; then
  export AXIS_MODEL_REASONING_EFFORT="none"
fi

AUTHORITY="$(printf '%s' "$MODEL_ENDPOINT" | sed -E 's#^(https?://[^/]+).*#\1#')"
TAGS_URI="${AUTHORITY}/api/tags"

if ! TAGS_JSON="$(curl -fsS --max-time 3 "$TAGS_URI")"; then
  echo "Ollama is not responding at $TAGS_URI. Start the Ollama app (or run 'ollama serve') and retry." >&2
  exit 1
fi

if ! printf '%s' "$TAGS_JSON" | grep -Fq "\"name\":\"${MODEL_NAME}\""; then
  echo "Model '$MODEL_NAME' is not installed in Ollama. Install it with 'ollama pull $MODEL_NAME'." >&2
  exit 1
fi

"$REPO_ROOT/searxng/start.sh"

if command -v dotnet >/dev/null 2>&1; then
  DOTNET_BIN="$(command -v dotnet)"
elif [[ -x "$REPO_ROOT/.tools/dotnet/dotnet" ]]; then
  DOTNET_BIN="$REPO_ROOT/.tools/dotnet/dotnet"
else
  echo "The .NET 10 SDK was not found. Install it or restore the workspace-local SDK under .tools/dotnet." >&2
  exit 1
fi

cd "$REPO_ROOT"
echo "Building Axis..."
"$DOTNET_BIN" build "$REPO_ROOT/Axis.sln" --verbosity minimal

echo "Starting Axis with local model '$MODEL_NAME' and local SearXNG at $AXIS_SEARXNG_ENDPOINT."
exec "$DOTNET_BIN" run --project "$REPO_ROOT/src/Axis.Cli/Axis.Cli.csproj" --no-build
