#!/bin/sh
# Starts Feedy for the browser tests: an empty test Redis, a small site with feeds and articles, the server.
# FEEDY_TEST_REDIS (host:port) must be a Redis that may be emptied.
set -eu
REDIS="${FEEDY_TEST_REDIS:-127.0.0.1:16399}"
DATA=$(mktemp -d)
go build -o /tmp/feedy-e2e ./cmd/feedy
go build -o /tmp/feedy-e2e-site ./tests/e2e/site
/tmp/feedy-e2e-site "$REDIS" &
export FEEDY_DATA="$DATA" FEEDY_LISTEN="localhost:8093" FEEDY_SETUP_CODE="e2e-code" FEEDY_ALLOW_PRIVATE=1
exec /tmp/feedy-e2e serve
