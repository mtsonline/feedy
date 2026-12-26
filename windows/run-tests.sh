#!/bin/sh
# Startet zwei Redis-Testserver (ohne und mit Passwort), baut und führt alle Tests aus.
cd "$(dirname "$0")"
redis-server --port 16399 --save "" --appendonly no --daemonize yes --logfile /tmp/feedy-redis-a.log --pidfile /tmp/feedy-redis-a.pid >/dev/null
redis-server --port 16400 --save "" --appendonly no --daemonize yes --requirepass geheim --logfile /tmp/feedy-redis-b.log --pidfile /tmp/feedy-redis-b.pid >/dev/null
sleep 0.5
./build.sh || exit 2
(xvfb-run -a mono --debug FeedyTests.exe "$@" 2>&1; echo $? > /tmp/feedy-rc) | grep -v "Gtk not found"
RC=$(cat /tmp/feedy-rc 2>/dev/null || echo 1)
redis-cli -p 16399 shutdown nosave >/dev/null 2>&1
redis-cli -p 16400 -a geheim --no-auth-warning shutdown nosave >/dev/null 2>&1
exit $RC
