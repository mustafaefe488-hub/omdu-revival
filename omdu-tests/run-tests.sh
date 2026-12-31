#!/usr/bin/env bash
# Builds the OMDU server and the menu-client simulation, starts the server from a scratch directory
# (fresh accounts/, fresh server_key.xml), runs the simulation against it and stops the server.
#
#   ./run-tests.sh                 # build + run everything
#   OMDU_TEST_VERBOSE=1 ./run-tests.sh   # also print every client log line / UI callback
#   KEEP=1 ./run-tests.sh          # keep the scratch dir (server.log, accounts/*.json)
#   MOD=1 ./run-tests.sh           # the same run against a server in mod mode (omdu-server/docs/progress-mod.md)
#
# The simulation (OmduTests.csproj) compiles the decompiled client's OWN code: RDBSocket (framing, AES,
# RSA, SharpCompress deflate), RDBDataConnectionMgr (adapted: no MonoBehaviour), every RService* and the
# RDB* data classes, so server messages go through the same handlers the menu runs.
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
SERVER_SRC="${SERVER_SRC:-$HERE/../omdu-server}"
WORK="$(mktemp -d /tmp/omdu-test.XXXXXX)"
SERVER_OUT="$WORK/server"
SERVER_PID=""

cleanup() {
  if [ -n "$SERVER_PID" ] && kill -0 "$SERVER_PID" 2>/dev/null; then kill "$SERVER_PID" 2>/dev/null || true; wait "$SERVER_PID" 2>/dev/null || true; fi
  if [ "${KEEP:-0}" = "1" ]; then echo "scratch dir kept: $WORK"; else rm -rf "$WORK"; fi
}
trap cleanup EXIT

# Private ports so a server someone else is running (defaults 2302/8080/8081) does not interfere.
free_port() { local p; while :; do p=$(( 20000 + RANDOM % 20000 )); (exec 3<>/dev/tcp/127.0.0.1/$p) 2>/dev/null || { echo $p; return; }; done; }
GAME_PORT=$(free_port); HTTP_PORT=$(free_port); RESULTS_PORT=$(free_port)

echo "== building server ($SERVER_SRC)"
# Build from a snapshot so concurrent edits / builds in the source tree do not interfere.
mkdir -p "$WORK/src"
(cd "$SERVER_SRC" && tar --exclude=./bin --exclude=./obj --exclude=./.git -cf - .) | tar -xf - -C "$WORK/src"
dotnet build "$WORK/src/OmduServer.csproj" -c Debug -o "$SERVER_OUT" -nologo -v q 2>&1 | grep -E "error|Warn|Elapsed" | grep -v "warning" || true
[ -f "$SERVER_OUT/OmduServer.dll" ] || { echo "server build failed" >&2; exit 2; }

echo "== building tests"
dotnet build "$HERE/OmduTests.csproj" -c Debug -o "$WORK/tests" -nologo -v q 2>&1 | grep -E " error |Elapsed" || true
[ -f "$WORK/tests/OmduTests.dll" ] || { echo "test build failed" >&2; exit 2; }

# A community event running now (CommunityEvents.cs / CommunityEventProgress.cs): one easy goal (win a game) with a
# chest and an individual threshold, one unreachable goal, an XP boost.
EV_START=$(date -u -d '-1 day' +%Y-%m-%dT%H:%M:%SZ); EV_END=$(date -u -d '+7 day' +%Y-%m-%dT%H:%M:%SZ); EV_POST=$(date -u -d '+8 day' +%Y-%m-%dT%H:%M:%SZ)
cat > "$SERVER_OUT/community_events.json" <<JSON
[ { "EventID": 901, "EventName": "Test Invasion", "EventDescription": "test", "IsPrimary": true,
    "PreStartOn": "$EV_START", "StartOn": "$EV_START", "EndOn": "$EV_END", "PostEndOn": "$EV_POST", "PercentCompletionForPartialReward": 50,
    "FullEventRewards": { "Awards": [ { "Type": "Chest", "Guid": 4, "Quantity": 1 } ] },
    "PartialEventRewards": { "Awards": [ { "Type": "Skulls", "Quantity": 300 } ] },
    "EventGoals": [
      { "GoalID": 9011, "GoalType": "GameWon", "GameType": "None", "CountToReach": 1, "GoalName": "Win", "GoalDescription": "Win a game",
        "GoalEventRewards": { "Awards": [ { "Type": "Chest", "Guid": 1, "Quantity": 1 } ] },
        "IndividualContributions": [ { "ContributionID": 1, "CountToReach": 1, "IndividualContributionRewards": { "Awards": [ { "Type": "Skulls", "Quantity": 100 } ] } } ] },
      { "GoalID": 9012, "GoalType": "Score", "GameType": "None", "CountToReach": 999999999, "GoalName": "Score", "GoalDescription": "Score a lot",
        "GoalEventRewards": { "Awards": [ { "Type": "Gold", "Quantity": 50 } ] } } ],
    "EventBoosts": [ { "BoostID": 9019, "Title": "Double XP", "Description": "x2", "BoostType": "ExperienceBoost", "Multiplier": 2.0 } ] } ]
JSON

echo "== starting server (game $GAME_PORT, http $HTTP_PORT, results $RESULTS_PORT)"
# DataMap.xml comes from the (staged) game install, as on a player's PC. GameRoot is a scratch "game install" with
# only SpitfireGame/Config, so the loadout ini files the server writes for the host's game can be checked.
CLIENT_DATA="${OMDU_CLIENT_DATA:-/mnt/user-data/uploads/SteamLibrary--steamapps--common--OrcsMustDieUnchained/Dashboard/Bin/SpitfireDashboard_Data}"
GAME_ROOT="$WORK/game"
mkdir -p "$GAME_ROOT/SpitfireGame/Config"
# UE3 ships this file as UTF-16LE with a BOM; the writer must keep that.
{ printf '\xff\xfe'; printf '[Unrelated.Section]\r\nKeepMe=1\r\n\r\n' | iconv -f UTF-8 -t UTF-16LE; } > "$GAME_ROOT/SpitfireGame/Config/DefaultCharacterData.ini"
printf '[SpitfireGame.RGameReplicationInfo]\r\nDefaultOfflineDifficulty=1\r\n' > "$GAME_ROOT/SpitfireGame/Config/DefaultGame.ini"
# The menu's English text table, taken from your own install (it is the game's file, so it is not in this repo): the
# text stage checks that every quest / achievement GUID the server sends has its name and description in it.
LOC_DIR="$GAME_ROOT/Dashboard/Bin/SpitfireDashboard_Data/StreamingAssets/Localization/en"
mkdir -p "$LOC_DIR"
cp "$CLIENT_DATA/StreamingAssets/Localization/en/Dashboard_en.txt" "$LOC_DIR/Dashboard_en.txt" 2>/dev/null \
  || echo "note: $CLIENT_DATA/StreamingAssets/Localization/en/Dashboard_en.txt not found; text checks will be skipped"
cat > "$SERVER_OUT/match-config.json" <<JSON
{ "ResultsPort": $RESULTS_PORT, "MatchmakingFakeSearchSeconds": 1, "ClientLaunchDelaySeconds": 3, "ClientLaunchAfterListenSeconds": 1,
  "DataMapFile": "$CLIENT_DATA/Resources/DataMap.xml", "GameRoot": "$GAME_ROOT",
  "SabotageOpponent": "Manual" }
JSON
ACCOUNTS=accounts
if [ "${MOD:-0}" = "1" ]; then ACCOUNTS=accounts-mod; echo '{ "Enabled": true }' > "$SERVER_OUT/progress-mod.json"; fi
export OMDU_MOD="${MOD:-0}"
# Bound to all interfaces like "friends may connect": the co-op stage's guest connects through a non-loopback address.
start_server() {
  (cd "$SERVER_OUT" && exec dotnet OmduServer.dll --bind 0.0.0.0 --game-port "$GAME_PORT" --http-port "$HTTP_PORT" >> "$WORK/server.stdout" 2>&1) &
  SERVER_PID=$!
  for i in $(seq 1 150); do
    if [ -f "$SERVER_OUT/server_key.xml" ] && (exec 3<>/dev/tcp/127.0.0.1/$GAME_PORT) 2>/dev/null; then break; fi
    sleep 0.1
  done
  kill -0 "$SERVER_PID" 2>/dev/null
}
start_server || { echo "server died:"; cat "$WORK/server.stdout"; exit 2; }

echo "== running menu simulation"
set +e
OMDU_SERVER_KEY="$SERVER_OUT/server_key.xml" OMDU_HTTP="http://127.0.0.1:$HTTP_PORT" OMDU_RESULTS="http://127.0.0.1:$RESULTS_PORT" OMDU_SERVER_DIR="$SERVER_OUT" OMDU_GAME_ROOT="$GAME_ROOT" dotnet "$WORK/tests/OmduTests.dll" "$@"
RC=$?
set -e

echo "== server warnings"
grep -E "\[WARN\]" "$SERVER_OUT/server.log" | grep -v "disconnected" | sed 's/^/   /' | head -60 || true

# Process-level save safety: clean stop through the launcher's endpoint, backup at start, a second copy on the same
# folder, kill -9 and restart. Every account file must still parse afterwards.
echo "== server lifecycle: clean stop, restart + backup, second copy, kill -9"
set +e
LC_FAIL=0
lc_fail() { echo "   FAIL: $*"; LC_FAIL=1; }
accounts_ok() {
  python3 - "$SERVER_OUT/$ACCOUNTS" <<'PY'
import json, os, sys
d = sys.argv[1]; bad = []
for f in os.listdir(d):
    if f.endswith('.json'):
        try: json.load(open(os.path.join(d, f), encoding='utf-8'))
        except Exception as e: bad.append(f"{f}: {e}")
print("\n".join(bad)); sys.exit(1 if bad else 0)
PY
}
code=$(curl --noproxy '*' -s -o /dev/null -w '%{http_code}' -X POST -H 'X-OMDU-Shutdown: 1' "http://127.0.0.1:$HTTP_PORT/omdu/shutdown" || true)
[ "$code" = "200" ] || lc_fail "POST /omdu/shutdown answered $code"
for i in $(seq 1 100); do kill -0 "$SERVER_PID" 2>/dev/null || break; sleep 0.1; done
if kill -0 "$SERVER_PID" 2>/dev/null; then lc_fail "server still running 10 s after the stop request"; kill "$SERVER_PID"; fi
wait "$SERVER_PID"; ec=$?
[ "$ec" = "0" ] || lc_fail "clean stop exit code $ec"
grep -q "saving everything (stop request)" "$SERVER_OUT/server.log" || lc_fail "no save on the stop request"
accounts_ok || lc_fail "account files damaged after the clean stop"

if start_server; then
  ls -d "$SERVER_OUT/account-backups/$(date +%Y-%m-%d)_"*/$ACCOUNTS >/dev/null 2>&1 || lc_fail "no account backup made at server start"
  # Same folder, other ports: must refuse to run (it would write the same account files).
  (cd "$SERVER_OUT" && timeout 30 dotnet OmduServer.dll --game-port "$(free_port)" --http-port "$(free_port)" > "$WORK/second.stdout" 2>&1)
  ec=$?
  [ "$ec" = "3" ] || lc_fail "second server on the same folder exited with $ec (expected 3: already running)"
  kill -0 "$SERVER_PID" 2>/dev/null || lc_fail "first server died when a second copy started"
  kill -9 "$SERVER_PID"; wait "$SERVER_PID" 2>/dev/null || true
  accounts_ok || lc_fail "account files damaged after kill -9"
  if start_server; then
    kill "$SERVER_PID"; wait "$SERVER_PID" 2>/dev/null || true
    grep -q "saving everything (exit)" "$SERVER_OUT/server.log" || lc_fail "no save on SIGTERM"
  else lc_fail "server does not start again after kill -9"; fi
  SERVER_PID=""
else
  lc_fail "server does not start again after the clean stop"
fi
grep -E "FATAL" "$SERVER_OUT/server.log" | sed 's/^/   /' && lc_fail "server logged a FATAL error"
[ "$LC_FAIL" = "0" ] && echo "   ok" || RC=1
exit $RC
