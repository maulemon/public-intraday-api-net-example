#!/bin/bash
# Regression test for the stop guards of binapi-az.sh (guard_stop, guard_exit, op_busy, force_stop, post_stop_wait, stop_all).
# A fake `az` first on PATH logs every call; nothing leaves the temp dir and no Azure call is made.
# Usage: bash deploy/azure/tests/guard.stub-test.sh   (BINAPI_SCRIPT=<path> tests another copy of the script)
set -uo pipefail
DIR="$(cd "$(dirname "$0")" && pwd)"
SCRIPT="${BINAPI_SCRIPT:-$DIR/../binapi-az.sh}"
T=$(mktemp -d); trap 'rm -rf "$T"' EXIT
mkdir "$T/bin"
cat >"$T/bin/az" <<'EOF'
#!/bin/bash
echo "az $*" >>"$STUB_DIR/log"
rs=$(cat "$STUB_DIR/state"); app=$(grep -o "ca-binapi-[a-z]*" <<<"$*" | head -1)
case "$*" in
  "containerapp list"*) echo 1;;
  "containerapp replica"*) [ "$rs" = Stopped ] && echo 0 || echo 1;;
  "containerapp show"*provisioningState*) echo Succeeded;;
  "containerapp show"*"[properties.runningStatus"*) printf '%s\nimg:1\nNone\n' "$rs";;
  "containerapp show"*image*) echo img:1;;
  "containerapp show"*runningStatus*) echo "$rs";;
  "containerapp show"*tags.stopAt*) echo None;;
  "containerapp show"*) echo "/subscriptions/x/$app";;
  "deployment group show"*) echo Succeeded;;
  "deployment group create"*)
    echo Running >"$STUB_DIR/state"; sleep "${STUB_SLEEP:-0}"                 # a create may start the apps
    if [ -n "${STUB_FAIL_CREATE:-}" ]; then echo "ERROR: create failed" >&2; exit 3; fi;;
  "rest"*"/stop?"*)
    if [ -s "$STUB_DIR/postfail" ]; then sed -i 1d "$STUB_DIR/postfail"; echo "ERROR: 409 Conflict" >&2; exit 1; fi
    echo Stopped >"$STUB_DIR/state";;
esac
exit 0
EOF
chmod +x "$T/bin/az"
export STUB_DIR="$T" PATH="$T/bin:$PATH" BINAPI_POLL=0 BINAPI_CONFIRM=0 BINAPI_RETRY=0   # fast waits (existing knobs)
fails=0
reset() { : >"$T/log"; : >"$T/postfail"; echo Stopped >"$T/state"; unset STUB_FAIL_CREATE STUB_SLEEP; }
posts() { grep -c "rest --method post --url .*$1/stop?" "$T/log"; }
check() {  # $1 name, $2 rc, $3 "nonzero"|"zero", $4 min stop POSTs per app
  local ok=1 why=""
  [ "$3" = nonzero ] && [ "$2" = 0 ] && { ok=0; why="rc=0, expected non-zero"; }
  [ "$3" = zero ] && [ "$2" != 0 ] && { ok=0; why="rc=$2, expected 0"; }
  [ "$(posts ca-binapi-mt)" -ge "$4" ] || { ok=0; why="$why mt stop POSTs=$(posts ca-binapi-mt)"; }
  [ "$(posts ca-binapi-prod)" -ge "$4" ] || { ok=0; why="$why prod stop POSTs=$(posts ca-binapi-prod)"; }
  [ "$(cat "$T/state")" = Stopped ] || { ok=0; why="$why final state $(cat "$T/state")"; }
  if [ $ok = 1 ]; then echo "PASS $1 (rc=$2)"; else echo "FAIL $1:$why"; fails=$((fails+1)); fi
}
reset; STUB_FAIL_CREATE=1 bash "$SCRIPT" deploy >"$T/out" 2>&1; check "a: deploy, create fails" $? nonzero 1
reset
STUB_SLEEP=5 bash "$SCRIPT" deploy >"$T/out" 2>&1 & p=$!
for _ in $(seq 60); do grep -q "deployment group create" "$T/log" && break; sleep 0.5; done
kill -TERM $p; wait $p; check "b: deploy, TERM while create runs" $? nonzero 1
reset; echo x >"$T/postfail"; bash "$SCRIPT" deploy >"$T/out" 2>&1; check "c: first stop POST 409, then re-POST" $? zero 1
[ "$(grep -c "rest --method post" "$T/log")" -ge 3 ] || { echo "FAIL c: no re-POST after the 409"; fails=$((fails+1)); }
[ $fails = 0 ] && echo "ALL PASS" || echo "$fails FAILED"
exit $((fails > 0))
