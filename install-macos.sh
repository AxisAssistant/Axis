#!/usr/bin/env bash
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
MODEL_NAME="${AXIS_MODEL_NAME:-qwen3.5:4b}"
MODEL_ENDPOINT="${AXIS_MODEL_ENDPOINT:-http://127.0.0.1:11434/v1/chat/completions}"
WITH_SEARCH=false
while [[ $# -gt 0 ]]; do
  case "$1" in
    --model|-m) MODEL_NAME="${2:?Missing value for $1}"; shift 2 ;;
    --endpoint|-e) MODEL_ENDPOINT="${2:?Missing value for $1}"; shift 2 ;;
    --with-search) WITH_SEARCH=true; shift ;;
    -h|--help) echo "Usage: ./install-macos.sh [--model <name>] [--endpoint <loopback-url>] [--with-search]"; exit 0 ;;
    *) echo "Unknown argument: $1" >&2; exit 2 ;;
  esac
done
if [[ ! "$MODEL_ENDPOINT" =~ ^https?://(localhost|127\.0\.0\.1|\[::1\])(:[0-9]+)?(/.*)?$ ]]; then echo "Model endpoint must be HTTP(S) loopback." >&2; exit 2; fi
read -r -p "Continue with installation for '$MODEL_NAME'? Each software install and model download will be confirmed separately. Type YES to continue: " ANSWER
[[ "$ANSWER" == YES ]] || { echo "Installation cancelled."; exit 1; }
HAS_DOTNET10=false
if [[ -x "$HOME/.dotnet/dotnet" ]] && "$HOME/.dotnet/dotnet" --list-sdks | grep -Eq '(^|[[:space:]])10\.[0-9]+\.[0-9]+'; then HAS_DOTNET10=true
elif command -v dotnet >/dev/null 2>&1 && dotnet --list-sdks | grep -Eq '(^|[[:space:]])10\.[0-9]+\.[0-9]+'; then HAS_DOTNET10=true; fi
if [[ "$HAS_DOTNET10" != true ]]; then
  read -r -p "Install .NET 10 SDK from Microsoft's 10.0 channel? Type YES to continue: " ANSWER
  [[ "$ANSWER" == YES ]] || exit 1
  INSTALL_SCRIPT="$(mktemp)"
  trap 'rm -f "$INSTALL_SCRIPT"' EXIT
  curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$INSTALL_SCRIPT"
  bash "$INSTALL_SCRIPT" --channel 10.0 --install-dir "$HOME/.dotnet"
  export PATH="$HOME/.dotnet:$PATH"
fi
if ! command -v ollama >/dev/null 2>&1 && [[ ! -d /Applications/Ollama.app ]]; then
  read -r -p "Install Ollama with Homebrew? Type YES to continue: " ANSWER
  [[ "$ANSWER" == YES ]] || exit 1
  if ! command -v brew >/dev/null 2>&1; then echo "Homebrew is required to install Ollama; install it from https://brew.sh and retry." >&2; exit 1; fi
  brew install --cask ollama
fi
AUTHORITY="$(printf '%s' "$MODEL_ENDPOINT" | sed -E 's#^(https?://[^/]+).*#\1#')"
TAGS=""
if ! curl -fsS --max-time 2 "${AUTHORITY}/api/tags" >/dev/null 2>&1; then
  if [[ -d /Applications/Ollama.app ]]; then open -a Ollama
  elif command -v ollama >/dev/null 2>&1; then ollama serve >/dev/null 2>&1 &
  else echo "Ollama app or CLI is unavailable." >&2; exit 1; fi
fi
for _ in $(seq 1 30); do
  if TAGS="$(curl -fsS --max-time 2 "${AUTHORITY}/api/tags" 2>/dev/null)"; then break; fi
  sleep 2
done
if [[ -z "$TAGS" ]]; then echo "Ollama is not responding at ${AUTHORITY}." >&2; exit 1; fi
if ! MODEL_JSON="$TAGS" MODEL_NAME="$MODEL_NAME" python3 -c 'import json,os,sys; sys.exit(0 if any(m.get("name")==os.environ["MODEL_NAME"] for m in json.loads(os.environ["MODEL_JSON"]).get("models", [])) else 1)'; then
  if ! command -v ollama >/dev/null 2>&1; then echo "Ollama CLI is required to download a model." >&2; exit 1; fi
  read -r -p "Download model '$MODEL_NAME' with Ollama? This can be several gigabytes. Type YES to continue: " ANSWER
  [[ "$ANSWER" == YES ]] || exit 1
  ollama pull "$MODEL_NAME"
fi
ARGS=(--model "$MODEL_NAME" --endpoint "$MODEL_ENDPOINT")
if [[ "$WITH_SEARCH" == true ]]; then ARGS+=(--with-search); fi
exec "$SCRIPT_DIR/run-axis.sh" "${ARGS[@]}"
