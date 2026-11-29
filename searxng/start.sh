#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ENV_FILE="$SCRIPT_DIR/.env"

if ! command -v docker >/dev/null 2>&1; then
  echo "Docker CLI was not found. Install Docker Desktop to run local SearXNG." >&2
  exit 1
fi

if ! docker info >/dev/null 2>&1; then
  echo "Docker is installed, but its daemon is not running. Start Docker Desktop and retry." >&2
  exit 1
fi

if [[ ! -f "$ENV_FILE" ]]; then
  if command -v openssl >/dev/null 2>&1; then
    SECRET="$(openssl rand -hex 32)"
  else
    SECRET="$(LC_ALL=C head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n')"
  fi
  (
    umask 077
    printf 'SEARXNG_SECRET=%s\nSEARXNG_VERSION=latest\n' "$SECRET" > "$ENV_FILE"
  )
fi

echo "Starting local SearXNG and Valkey containers..."
(cd "$SCRIPT_DIR" && docker compose up -d)

SEARX_READY=0
for _ in $(seq 1 30); do
  if curl -fsS --max-time 3 "http://127.0.0.1:8888/" >/dev/null 2>&1; then
    SEARX_READY=1
    break
  fi
  sleep 2
done

if [[ "$SEARX_READY" -ne 1 ]]; then
  echo "Local SearXNG did not become ready. Container logs follow:" >&2
  (cd "$SCRIPT_DIR" && docker compose logs --tail 40 searxng) >&2 || true
  exit 1
fi

echo "Local SearXNG is ready at http://127.0.0.1:8888/"
