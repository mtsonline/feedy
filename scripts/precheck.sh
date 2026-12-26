#!/bin/sh
# Alles prüfen, bevor etwas nach main geht: Format, vet, Go-Tests mit echtem Redis, Browser-Tests mit axe.
# Braucht redis-server, Go, Node und Chrome/Chromium (PW_CHROMIUM_PATH, wenn Playwright keinen eigenen hat).
set -eu
cd "$(dirname "$0")/.."
PORT="${FEEDY_TEST_REDIS_PORT:-16399}"
redis-cli -p "$PORT" ping >/dev/null 2>&1 || redis-server --port "$PORT" --save "" --appendonly no --daemonize yes >/dev/null
export FEEDY_TEST_REDIS="127.0.0.1:$PORT"
test -z "$(gofmt -l .)" || { echo "gofmt:"; gofmt -l .; exit 1; }
go vet ./...
go test ./...
node tools/checki18n.mjs
npx playwright test
echo "precheck: alles grün"
