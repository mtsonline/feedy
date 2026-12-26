#!/bin/sh
# Startet zwei Redis-Testserver (ohne und mit Passwort), baut und führt alle Tests aus.
# Ist Go vorhanden, läuft zusätzlich der Feedy-Server, und der API-Betrieb wird gegen ihn geprüft.
cd "$(dirname "$0")"
redis-server --port 16399 --save "" --appendonly no --daemonize yes --logfile /tmp/feedy-redis-a.log --pidfile /tmp/feedy-redis-a.pid >/dev/null
redis-server --port 16400 --save "" --appendonly no --daemonize yes --requirepass geheim --logfile /tmp/feedy-redis-b.log --pidfile /tmp/feedy-redis-b.pid >/dev/null
sleep 0.5
./build.sh || exit 2
SERVER_PID=""
if command -v go >/dev/null 2>&1 && [ -f ../go.mod ]; then
  DATA=$(mktemp -d)
  (cd .. && go build -o /tmp/feedy-wintest-server ./cmd/feedy) || exit 2
  FEEDY_DATA="$DATA" FEEDY_LISTEN=127.0.0.1:18095 FEEDY_SETUP_CODE=test-code FEEDY_ALLOW_PRIVATE=1 \
    FEEDY_REDIS_HOST=127.0.0.1 FEEDY_REDIS_PORT=16399 /tmp/feedy-wintest-server serve >/tmp/feedy-wintest-server.log 2>&1 &
  SERVER_PID=$!
  sleep 1
  # Schlüssel per Befehl anlegen, während der Server läuft (so wie auf einem echten Server)
  FEEDY_TEST_API_KEY=$(FEEDY_DATA="$DATA" /tmp/feedy-wintest-server key "Tests" 2>&1 | tail -1)
  export FEEDY_TEST_API_KEY FEEDY_TEST_API=http://127.0.0.1:18095
fi
(xvfb-run -a mono --debug FeedyTests.exe "$@" 2>&1; echo $? > /tmp/feedy-rc) | grep -v "Gtk not found"
RC=$(cat /tmp/feedy-rc 2>/dev/null || echo 1)
[ -n "$SERVER_PID" ] && kill "$SERVER_PID" 2>/dev/null
redis-cli -p 16399 shutdown nosave >/dev/null 2>&1
redis-cli -p 16400 -a geheim --no-auth-warning shutdown nosave >/dev/null 2>&1
exit $RC
