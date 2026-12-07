#!/usr/bin/env bash
# Runs the Autobahn TestSuite against our server (fuzzingclient) and our client (fuzzingserver).
# Needs Docker and the .NET SDK. Reports go to ./reports/server and ./reports/client (open index.html).
set -euo pipefail
# Git Bash on Windows would rewrite the /config and /reports paths inside the container commands.
export MSYS_NO_PATHCONV=1
cd "$(dirname "$0")"
mkdir -p reports
CONFIG="$(pwd)/config"
REPORTS="$(pwd)/reports"
IMAGE=crossbario/autobahn-testsuite
APP="dotnet run --project . --configuration Release --"

dotnet build --configuration Release

echo "== Our server against the TestSuite (fuzzingclient) =="
$APP server 9002 &
SERVER_PID=$!
sleep 3
docker run --rm --add-host=host.docker.internal:host-gateway \
  -v "$CONFIG:/config" -v "$REPORTS:/reports" $IMAGE \
  wstest -m fuzzingclient -s /config/fuzzingclient.json
kill $SERVER_PID 2>/dev/null || true

echo "== Our client against the TestSuite (fuzzingserver) =="
docker rm -f autobahn-fuzzingserver >/dev/null 2>&1 || true
docker run -d --name autobahn-fuzzingserver -p 9001:9001 \
  -v "$CONFIG:/config" -v "$REPORTS:/reports" $IMAGE \
  wstest -m fuzzingserver -s /config/fuzzingserver.json
sleep 5
$APP client localhost:9001
docker rm -f autobahn-fuzzingserver >/dev/null

echo "Reports: $REPORTS/server/index.html and $REPORTS/client/index.html"
