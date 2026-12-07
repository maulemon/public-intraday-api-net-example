#!/usr/bin/env bash
# session5.sh: unattended session 5 runner (R-45). Runs in WSL2/Linux next to bapi.sh and survives a client kill.
#
#   session5.sh run [--from <ID>] [--skip <ID,...>] [--new] [--fake] [--time-scale <x>] [--no-build]
#   session5.sh status        state file, the client process, the guard
#   session5.sh stop          touches control/STOP (the order guard trips and cleans up), then runs S5END
#
# Steps: S5PRE S5SETUP LOC2 XMOD2 O8 A7d G1c G1b G1a G1d G1e S5END (PLAN-client-R41-R45.md, R-45).
# A failed step is recorded and the run moves on; only a failed precondition (S5PRE) stops it. S5END always runs.
# The state file ($S5_DIR/session5.state.json) lets a new 'run' resume at the next step; '--new' starts over.
#
# Environment:
#   S5_DIR             working folder: control/, state, logs, client copy (default $HOME/bapi-session5;
#                      with --fake $HOME/bapi-session5-fake). status/stop of a fake run: S5_DIR=~/bapi-session5-fake
#   S5_SETTINGS        settings file read last by the client (default $S5_DIR/appsettings.session5.json);
#                      passed as BINARY_API_SETTINGS. Not used with --fake.
#   S5_LOGIN_HOLD/RESUME  login budget: hold probing at logins.last20m >= HOLD, resume below RESUME (16/12)
#   S5_PROBE_MS[_<ID>] G1 probe interval after "can login only once", per step or for all (default 15000; R-52)
#   S5_QTY             order quantity for LOC2/XMOD2 (default: half of Guard:MaxQuantity)
#   S5_REF_CLIENT      the STOMP reference client project for O8 (default: <repo>/NPS.ID.PublicApi.Client)
#
# Nohup:  nohup tools/session5.sh run > ~/bapi-session5/runner.out 2>&1 &
set -u

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJ="$(cd "$HERE/.." && pwd)"
REPO="$(cd "$PROJ/.." && pwd)"
# --fake gets its own folder by default, so a dry run never leaves state for the real run to resume.
case " $* " in *" --fake "*) S5_DIR="${S5_DIR:-$HOME/bapi-session5-fake}" ;; *) S5_DIR="${S5_DIR:-$HOME/bapi-session5}" ;; esac
PY="$(command -v python3 || command -v python)"
STATE="$S5_DIR/session5.state.json"
CONTROL="$S5_DIR/control"
STEPS=(S5PRE S5SETUP LOC2 XMOD2 O8 A7d G1c G1b G1a G1d G1e S5END)
DLL=NPS.ID.PublicApi.BinaryApiClient.dll

MODE=real; SCALE=1; FROM=""; SKIP=","; NEW=0; BUILD=1
HOLD_AT=${S5_LOGIN_HOLD:-16}; RESUME_AT=${S5_LOGIN_RESUME:-12}

# ----------------------------------------------------------------------------- helpers

lib() { "$PY" "$HERE/session5/s5lib.py" "$@"; }
log() { local m; m="$(date -u +%Y-%m-%dT%H:%M:%SZ) $*"; echo "$m" >&2; echo "$m" >> "$S5_DIR/session5.log"; }
B() { bash "$CONTROL/bapi.sh" "$@" 2>/dev/null; }
J() { lib json "$1"; }                       # python expression on d (stdin JSON)
st() { B status | J "$1"; }
T() { lib scale "$1" "$SCALE" "${2:-1}"; }  # scaled seconds
now() { date -u +%Y-%m-%dT%H:%M:%S.%3NZ; }
state() { lib state "$STATE" "$@"; }
kv() { STEP_KV+=("$1=$2"); }                 # key number for the current step
fakectl() { [ "$MODE" = fake ] && { curl -s -X POST "http://127.0.0.1:5099/ctl/$1" >/dev/null; log "fake ctl $1"; }; return 0; }

# exec a console command; prints the cursor, returns 1 (and logs the error) when ok is false
x() {
  local r; r="$(B exec "$@")"
  if [ -z "$r" ] || [ "$(echo "$r" | J "d['ok']")" != "true" ]; then
    log "  exec FAILED: $* -> $(echo "$r" | J "d.get('error') or (d.get('output') or [''])[-1]" 2>/dev/null)"
    return 1
  fi
  echo "$r" | J "d['cursor']"
}
mark() { B exec mark "$@" >/dev/null; }
stopped() { [ -f "$CONTROL/STOP" ]; }
# zz <seconds>: sleep, but return early (status 1) once control/STOP exists
zz() { local end=$(( $(date +%s) + $1 )); while [ "$(date +%s)" -lt "$end" ]; do stopped && return 1; sleep 1; done; }

client_pid() { [ -f "$S5_DIR/client.pid" ] && cat "$S5_DIR/client.pid"; }
client_alive() { local p; p="$(client_pid)"; [ -n "$p" ] && kill -0 "$p" 2>/dev/null; }

usage() { sed -n '2,20p' "$0" | sed 's/^# \{0,1\}//'; exit 1; }

# ----------------------------------------------------------------------------- client and fakes

prepare() {
  mkdir -p "$S5_DIR"
  if client_alive; then BUILD=0; fi             # resuming next to a running client: don't touch its files
  if [ "$MODE" = fake ]; then
    CLIENT_DIR="$S5_DIR/fake-client"
    SETTINGS="$CLIENT_DIR/appsettings.json"
    if client_alive; then state set mode "\"$MODE\""; return 0; fi
    if [ "$BUILD" = 1 ]; then
      log "building client and fake servers (Release)"
      dotnet build -c Release -v q -o "$S5_DIR/fake-build/client" "$PROJ" >/dev/null || { log "build failed"; exit 1; }
      dotnet build -c Release -v q -o "$S5_DIR/fake-build/pmd" "$REPO/tools/FakePmdServer" >/dev/null || exit 1
      dotnet build -c Release -v q -o "$S5_DIR/fake-build/stomp" "$REPO/tools/FakeStompServer" >/dev/null || exit 1
    fi
    rm -rf "$CLIENT_DIR"; cp -r "$S5_DIR/fake-build/client" "$CLIENT_DIR"
    rm -f "$CLIENT_DIR/appsettings.local.json"     # never the developer's credentials against the fake
    lib fake-settings "$CLIENT_DIR/appsettings.json" "$S5_DIR" "$HERE/blackhole.sh" "$SCALE"
  else
    CLIENT_DIR="$S5_DIR/client"
    SETTINGS="${S5_SETTINGS:-$S5_DIR/appsettings.session5.json}"
    [ -f "$SETTINGS" ] || { log "settings file $SETTINGS not found (copy appsettings.session5.example.json)"; exit 1; }
    if [ "$BUILD" = 1 ]; then
      log "building client (Release) into $CLIENT_DIR"
      dotnet build -c Release -v q -o "$CLIENT_DIR" "$PROJ" >/dev/null || { log "build failed"; exit 1; }
    fi
  fi
  state set mode "\"$MODE\""; state set timeScale "$SCALE"; state set settings "\"$SETTINGS\""
}

start_fakes() {
  [ "$MODE" = fake ] || return 0
  curl -s "http://127.0.0.1:5099/ctl/stats" >/dev/null 2>&1 && { log "fake PMD server already running"; return 0; }
  log "starting FakePmdServer (--ghost-seconds 60) and FakeStompServer"
  (cd "$S5_DIR/fake-build/pmd" || exit 1; nohup dotnet FakePmdServer.dll --heartbeat-ms 5000 --ghost-seconds 60 --other-user-oer \
     < /dev/null > "$S5_DIR/fake-pmd.log" 2>&1 & echo $! > "$S5_DIR/fake-pmd.pid")
  (cd "$S5_DIR/fake-build/stomp" || exit 1; nohup dotnet FakeStompServer.dll --port 5098 \
     < /dev/null > "$S5_DIR/fake-stomp.log" 2>&1 & echo $! > "$S5_DIR/fake-stomp.pid")
  local i; for i in $(seq 1 30); do curl -s "http://127.0.0.1:5099/ctl/stats" >/dev/null 2>&1 && return 0; sleep 1; done
  log "fake server did not start"; exit 1
}

stop_fakes() {
  [ "$MODE" = fake ] || return 0
  local f; for f in fake-pmd fake-stomp; do
    [ -f "$S5_DIR/$f.pid" ] && kill "$(cat "$S5_DIR/$f.pid")" 2>/dev/null; rm -f "$S5_DIR/$f.pid"
  done
}

# Starts the client detached and waits until the control folder answers. Records the session directory.
start_client() {
  log "starting client from $CLIENT_DIR"
  mkdir -p "$CONTROL"; rm -f "$CONTROL/STOP"
  if [ "$MODE" = fake ]; then
    (cd "$CLIENT_DIR" || exit 1; BINARY_API_CONTROL_DIR="$CONTROL" nohup dotnet "$DLL" \
       < /dev/null >> "$S5_DIR/client-session5.out" 2>&1 & echo $! > "$S5_DIR/client.pid")
  else
    (cd "$CLIENT_DIR" || exit 1; BINARY_API_CONTROL_DIR="$CONTROL" BINARY_API_SETTINGS="$SETTINGS" nohup dotnet "$DLL" \
       < /dev/null >> "$S5_DIR/client-session5.out" 2>&1 & echo $! > "$S5_DIR/client.pid")
  fi
  local i; for i in $(seq 1 60); do
    sleep 1
    if [ -f "$CONTROL/bapi.sh" ] && B status >/dev/null; then
      SESSION_DIR="$(st "d['sessionDirectory']")"
      state append sessionDirs "\"$SESSION_DIR\""
      log "client up (pid $(client_pid)), recording to $SESSION_DIR"
      return 0
    fi
    client_alive || { log "client exited at start; see $S5_DIR/client-session5.out"; return 1; }
  done
  log "client did not answer on $CONTROL"; return 1
}

# ----------------------------------------------------------------------------- login probes

# watch_login <pmd|trd> <cursor> <timeoutSec> [<triggerIso>]
# Follows the client's own reconnect attempts (they are the probes) until a login is accepted or the time is up.
# Applies the login budget: holds the connection at logins.last20m >= HOLD_AT, resumes below RESUME_AT.
# Sets W_REFUSALS W_FIRST W_LAST W_ACCEPT W_ACCEPT_SEQ W_BUDGET_HOLDS W_OTHER.
watch_login() {
  local c="$1" cur="$2" deadline=$(( $(date +%s) + $3 )) trig="${4:-}" held=0 CONN
  CONN="$(echo "$c" | tr a-z A-Z)"
  W_REFUSALS=0; W_FIRST=""; W_LAST=""; W_ACCEPT=""; W_ACCEPT_SEQ=""; W_BUDGET_HOLDS=0; W_OTHER=""
  while [ "$(date +%s)" -lt "$deadline" ]; do
    stopped && { log "  control/STOP: probing stopped"; break; }
    local n; n="$(st "(d.get('logins') or {}).get('last20m', 0)")"; n="${n:-0}"
    if [ "$held" = 0 ] && [ "$n" -ge "$HOLD_AT" ]; then
      log "  login budget: last20m=$n >= $HOLD_AT, holding $c"; x conn "$c" hold >/dev/null; held=1
      W_BUDGET_HOLDS=$((W_BUDGET_HOLDS + 1))
    elif [ "$held" = 1 ]; then
      if [ "$n" -lt "$RESUME_AT" ]; then log "  login budget: last20m=$n, resuming $c"; x conn "$c" resume >/dev/null; held=0
      else zz 20; deadline=$((deadline + 20)); continue; fi
    fi
    local left=$(( deadline - $(date +%s) )); [ "$left" -gt 20 ] && left=20; [ "$left" -lt 1 ] && left=1
    local r; r="$(B events after="$cur" conn="$CONN" type=connected,error dir=in limit=1000 wait="$left" | lib probe-batch)"
    [ -n "$r" ] || { sleep 2; continue; }
    cur="$(echo "$r" | J "d['cursor']")"
    local k; k="$(echo "$r" | J "d['refusals']")"
    if [ "$k" -gt 0 ]; then
      W_REFUSALS=$((W_REFUSALS + k)); W_LAST="$(echo "$r" | J "d['last']")"
      [ -n "$W_FIRST" ] || W_FIRST="$(echo "$r" | J "d['first']")"
    fi
    W_OTHER="$W_OTHER$(echo "$r" | J "'; '.join(d['otherErrors'])")"
    W_ACCEPT="$(echo "$r" | J "d['accept'] or ''")"
    if [ -n "$W_ACCEPT" ]; then W_ACCEPT_SEQ="$(echo "$r" | J "d['acceptSeq']")"; break; fi
  done
  [ "$held" = 1 ] && x conn "$c" resume >/dev/null
  kv refusals "$W_REFUSALS"; kv firstRefusal "\"$W_FIRST\""; kv lastRefusal "\"$W_LAST\""
  kv accepted "\"${W_ACCEPT:-none}\""; kv acceptSeq "${W_ACCEPT_SEQ:-null}"; kv budgetHolds "$W_BUDGET_HOLDS"
  if [ -n "$trig" ]; then
    [ -n "$W_LAST" ] && kv releasedAfterSecLower "$(lib since "$trig" "$W_LAST")"
    [ -n "$W_ACCEPT" ] && kv releasedAfterSecUpper "$(lib since "$trig" "$W_ACCEPT")"
  fi
  [ -n "$W_OTHER" ] && kv otherErrors "\"$(echo "$W_OTHER" | tr -d '"' | cut -c1-200)\""
  log "  $c: refusals=$W_REFUSALS first=${W_FIRST:--} last=${W_LAST:--} accepted=${W_ACCEPT:-none}"
  [ -n "$W_ACCEPT" ]
}

# Back-off for the probes after "can login only once", no jitter (scaled in --fake, at least 5 s). R-52: the interval is
# S5_PROBE_MS_<step> (e.g. S5_PROBE_MS_G1a), else S5_PROBE_MS, else 15000 (session 5 ran with 90000).
probe_backoff() {
  local var="S5_PROBE_MS_${CUR_STEP:-none}" ms
  ms="${!var:-${S5_PROBE_MS:-15000}}"
  ms=$(( $(T "$(( ms / 1000 ))" 5) * 1000 ))
  x conn "$1" backoff loginonce="$ms" max="$ms" jitter=0 >/dev/null
}

# ----------------------------------------------------------------------------- steps

step_S5PRE() {
  local others
  others="$(pgrep -af "$DLL|BinaryApiClient --project|run --project.*BinaryApiClient" 2>/dev/null | grep -v -e session5.sh -e pgrep || true)"
  if [ -n "$others" ]; then STEP_REASON="another client process is running: $others"; return 1; fi
  start_client || { STEP_REASON="client did not start"; return 1; }
  # D-S5-4: the very first PMD login must be accepted.
  local r; r="$(B events after=0 conn=PMD type=connected,error dir=in limit=50 wait=30 | lib probe-batch)"
  if [ "$(echo "$r" | J "d['refusals']")" != 0 ] || [ -z "$(echo "$r" | J "d['accept'] or ''")" ]; then
    STEP_REASON="first PMD login not accepted (another client uses the user?): $r"; return 1
  fi
  kv firstLogin "\"$(echo "$r" | J "d['accept']")\""
  mark "S5PRE start: preconditions"
  local g; g="$(st "(d.get('guard') or {}).get('enabled')")"
  PORTFOLIOS="$(lib setting "$SETTINGS" BinaryApi.Trading.Guard.Portfolios)"
  if [ "$g" != "True" ] && [ "$g" != "true" ]; then STEP_REASON="order guard is not enabled"; mark "S5PRE end (failed)"; return 1; fi
  if [ -z "$PORTFOLIOS" ] || [ "$PORTFOLIOS" = "[]" ]; then
    STEP_REASON="Trading:Guard:Portfolios is empty in $SETTINGS"; mark "S5PRE end (failed)"; return 1
  fi
  state set portfolios "$PORTFOLIOS"
  # Blackhole: script set and 'sudo -n <script> status' works, else G1a/G1d are skipped.
  local bh sudo dry; bh="$(lib setting "$SETTINGS" BinaryApi.Blackhole.Script)"
  sudo="$(lib setting "$SETTINGS" BinaryApi.Blackhole.Sudo)"; dry="$(lib setting "$SETTINGS" BinaryApi.Blackhole.DryRun)"
  local cmd=("$bh"); [ "$dry" = true ] && cmd+=(--dry-run); cmd+=(status); [ "$sudo" != false ] && cmd=(sudo -n "${cmd[@]}")
  if [ -z "$bh" ]; then BLACKHOLE=0; kv blackhole "\"Blackhole:Script not set: G1a/G1d skipped\""
  elif "${cmd[@]}" >/dev/null 2>&1; then BLACKHOLE=1; kv blackhole "\"ok: ${cmd[*]}\""
  else BLACKHOLE=0; kv blackhole "\"'${cmd[*]}' failed: G1a/G1d skipped\""; fi
  state set blackhole "$BLACKHOLE"
  # Free disk >= 10 GB where the recording goes (warning only with --fake).
  local free; free="$(df -Pk "$SESSION_DIR" | awk 'NR==2 {print int($4/1048576)}')"; kv freeDiskGb "$free"
  if [ "$free" -lt 10 ]; then
    if [ "$MODE" = fake ]; then log "  free disk ${free} GB < 10 (ignored with --fake)"
    else STEP_REASON="free disk ${free} GB < 10 GB"; mark "S5PRE end (failed)"; return 1; fi
  fi
  mark "S5PRE end"
}

step_S5SETUP() { run_scn S5SETUP settle="$(T 30)"; }

# run_scn <ID> [name=value ...]: runs tools/session5/<ID>.scn (it writes its own marks), keepGoing.
run_scn() {
  local id="$1"; shift
  local r; r="$(B run "$HERE/session5/$id.scn" keepGoing=true timeout=3600 "$@")"
  [ -n "$r" ] || { STEP_REASON="no reply from run"; return 1; }
  kv steps "\"$(echo "$r" | J "'/'.join(('ok' if s['ok'] else 'FAIL') for s in d.get('steps', []))")\""
  local failed; failed="$(echo "$r" | J "'; '.join(s['step'][:60] for s in d.get('steps', []) if not s['ok'])")"
  [ -z "$failed" ] || { STEP_REASON="failed steps: $failed"; return 1; }
}

# order_cycle <ID> <market> <area> <leadHours> <ops...>: one BUY far from the market via the guard, then the ops
# (price | qtyup | qtydown | deac), pausing <gap> s between them. Sets ORDER_OK.
order_cycle() {
  local id="$1" market="$2" area="$3" lead="$4"; shift 4
  local contract pf price qty gap; gap="$(T 30)"
  contract="$(B contracts tradable=true | lib pick-contract "$market" "$area" "$lead")"
  [ -n "$contract" ] || { STEP_REASON="no ACTI $market contract in area $area with delivery >= $lead h ahead"; return 1; }
  pf="$(B configuration | lib pick-portfolio "$area" "$(state get portfolios)")"
  local pct abs emax mq
  pct="$(lib setting "$SETTINGS" BinaryApi.Trading.Guard.MinDistancePercent)"; abs="$(lib setting "$SETTINGS" BinaryApi.Trading.Guard.MinDistanceAbs)"
  emax="$(lib setting "$SETTINGS" BinaryApi.Trading.Guard.EmptyBookMaxBuy)"; mq="$(lib setting "$SETTINGS" BinaryApi.Trading.Guard.MaxQuantity)"
  price="$(B localview area="$area" | lib buy-price "$contract" "${pct:-20}" "${abs:-50}" "${emax:-10}")"
  qty="${S5_QTY:-$(( ${mq:-1000} / 2 ))}"
  kv contract "$contract"; kv area "$area"; kv portfolio "\"$pf\""; kv price "$price"; kv qty "$qty"
  local cur; cur="$(x order side=buy qty="$qty" price="$price" contract="$contract" area="$area" market="$(echo "$market" | tr A-Z a-z)" \
      portfolio="$pf" tif=gtd expire=60 text="S5-$id")" || { STEP_REASON="order refused or failed (see guard.order-refused)"; return 1; }
  B events after="$cur" conn=TRD type=order_execution_report wait=15 limit=5 >/dev/null
  zz "$gap"
  local op oid fails=""
  for op in "$@"; do
    # On control/STOP only the deactivation still runs (the guard's cleanup would do it as well).
    stopped && [ "$op" != deac ] && { fails="$fails $op:stopped"; continue; }
    oid="$(B orders | lib our-order "$contract")"
    [ -n "$oid" ] || { fails="$fails $op:no-active-order"; continue; }
    case "$op" in
      price)   x modify "$oid" price=$((price - 1)) >/dev/null && price=$((price - 1)) || fails="$fails $op" ;;
      qtyup)   x modify "$oid" qty=$((qty * 2)) >/dev/null || fails="$fails $op" ;;
      qtydown) x modify "$oid" qty="$qty" >/dev/null || fails="$fails $op" ;;
      deac)    x deac "$oid" >/dev/null || fails="$fails $op" ;;
    esac
    kv "${op}OrderId" "$oid"
    zz "$gap"
  done
  [ -z "$fails" ] || { STEP_REASON="failed:$fails"; return 1; }
}

step_LOC2() {
  mark "LOC2 start: STOMP view of own GB LOCAL orders (NPQ1)"
  local stomp=0 cur r
  if cur="$(x conn stomp open)"; then
    r="$(B events after="$cur" conn=STOMP type=connected,error dir=in wait=60 limit=10 | J "[e['type'] for e in d['events']]")"
    if echo "$r" | grep -q connected; then
      x stomp sub streaming/contracts streaming/localview/33 >/dev/null && stomp=1
    else
      kv stomp "\"skip: refused or no answer ($r)\""; x conn stomp stop >/dev/null
    fi
  fi
  order_cycle LOC2 LOCAL 33 12 price qtyup qtydown deac; local rc=$?
  if [ "$stomp" = 1 ]; then
    cur="$(x conn stomp stop)"
    r="$(B events after="${cur:-0}" conn=STOMP type=receipt wait=15 limit=1 | J "len(d['events'])")"
    kv r29 "\"$([ "${r:-0}" -gt 0 ] && echo 'DISCONNECT -> receipt' || echo 'no receipt')\""
  fi
  mark "LOC2 end"; return $rc
}

step_XMOD2() {
  mark "XMOD2 start: XBID quantity up/down on own FI (area 3) order (NPQ34, NPQ42)"
  order_cycle XMOD2 XBID 3 3 qtyup qtydown price deac; local rc=$?
  mark "XMOD2 end"; return $rc
}

step_O8() {
  if [ "$MODE" = fake ]; then STEP_REASON="fake mode"; return 2; fi
  local ref="${S5_REF_CLIENT:-$REPO/NPS.ID.PublicApi.Client}" out="$S5_DIR/o8-client.out" dll pid dir
  mark "O8 start: STOMP reference client, throttlingLimits only, 3 min"
  ref_client_build "$ref" "$S5_DIR/o8-build.log" || { STEP_REASON="$REF_REASON"; mark "O8 end (failed)"; return 1; }
  dll="$(ls "$ref"/bin/Release/net*/NPS.ID.PublicApi.Client.dll 2>/dev/null | head -1)"
  # R-50: the recording folder on the command line (the reference client lets the command line win over its local file).
  (cd "$ref" || exit 1; nohup dotnet "$dll" Demo:TradingSubscriptions:0=throttlingLimits Demo:SendOrders=false \
     Recording:Directory="$S5_DIR/o8-recordings" < /dev/null > "$out" 2>&1 & echo $! > "$S5_DIR/o8.pid")
  pid="$(cat "$S5_DIR/o8.pid")"
  local i; for i in $(seq 1 30); do sleep 1; dir="$(grep -o 'Recording to .*' "$out" | head -1 | sed 's/^Recording to //')"; [ -n "$dir" ] && break; done
  # Its appsettings.local.json wins over the command line: check what it actually runs with.
  local bad=""
  if [ -n "$dir" ] && [ -f "$dir/session.json" ]; then
    bad="$(lib json "'' if (not d.get('demoSendOrders') and d.get('tradingSubscriptions') == ['throttlingLimits']) else 'demoSendOrders=%s tradingSubscriptions=%s' % (d.get('demoSendOrders'), d.get('tradingSubscriptions'))" < "$dir/session.json")"
  else bad="no session.json found"; fi
  if [ -n "$bad" ]; then
    kill -TERM "$pid" 2>/dev/null; sleep 10; kill -9 "$pid" 2>/dev/null
    STEP_REASON="reference client stopped at once: $bad"; mark "O8 end (failed)"; return 1
  fi
  state set o8Recording "\"$dir\""; kv recording "\"$dir\""
  zz 180
  # R-47: SIGTERM (a background job of a non-interactive bash ignores SIGINT); its ProcessExit handler sends the
  # STOMP DISCONNECT with receipt and records client.stopped with the receipts.
  kill -TERM "$pid" 2>/dev/null
  for i in $(seq 1 30); do kill -0 "$pid" 2>/dev/null || break; sleep 1; done
  kill -0 "$pid" 2>/dev/null && { kill -9 "$pid"; kv stop "\"killed after 30 s\""; } || kv stop "\"SIGTERM, exited\""
  local receipts; receipts="$(lib ref-receipts "$dir")"
  kv disconnectReceipt "${receipts:-\"no client.stopped in the recording\"}"
  mark "O8 end"
}

# R-46: the reference client targets .NET 8 and needs NP's NuGet package (AGENTS.md §13). Builds it, keeps the output
# in <log>; on failure sets REF_REASON and logs the last lines.
ref_client_build() {
  local ref="$1" out="$2"
  if ! dotnet --list-runtimes 2>/dev/null | grep -q '^Microsoft.NETCore.App 8\.'; then
    REF_REASON=".NET 8 runtime missing (dotnet --list-runtimes; install dotnet-runtime-8.0)"; log "  $REF_REASON"; return 1
  fi
  dotnet build -c Release -v q "$ref" > "$out" 2>&1 && return 0
  REF_REASON="reference client build failed, see $out: $(grep -m3 -E 'error|NU1' "$out" | tr -s ' \n' ' ' | cut -c1-300)"
  log "  reference client build failed; last lines of $out:"
  tail -n 15 "$out" | while IFS= read -r l; do log "    $l"; done
  return 1
}

step_A7d() {
  local pause after; pause="$(T 1500 10)"; after="$(T 120 5)"
  local from; from="$(st "d['lastSeq']")"
  run_scn A7d pause="$pause" pauseAndAfter="$((pause + after))"; local rc=$?
  local r; r="$(B events after="$from" conn=PMD type=ws.ended,ws.close,receive.paused,receive.resumed limit=50 \
      | J "[(e['seq'], e['ts'][11:19], e['type'], (e.get('data') or {}).get('closeStatus') or (e.get('data') or {}).get('status') or '') for e in d['events']]")"
  kv events "$(echo "$r" | tr -d ' ')"
  x conn trd resume >/dev/null 2>&1
  return $rc
}

step_G1c() {
  fakectl ghost/0
  mark "G1c start: conn pmd abort, probe until accepted"
  probe_backoff pmd
  local t cur; t="$(now)"; cur="$(x conn pmd abort)" || { mark "G1c end (failed)"; return 1; }
  watch_login pmd "$cur" "$(T 1800 60)" "$t"; local rc=$?
  G1_REFUSED_ANY=$(( ${G1_REFUSED_ANY:-0} + W_REFUSALS ))
  mark "G1c end"; return $rc
}

step_G1b() {
  fakectl ghost/0
  mark "G1b start: kill -9 the client, restart after 5 s"
  local pid t; pid="$(client_pid)"; t="$(now)"
  kill -9 "$pid" 2>/dev/null; log "  killed client pid $pid at $t"
  sleep 5
  if kill -0 "$pid" 2>/dev/null || pgrep -f "dotnet $DLL" >/dev/null; then
    STEP_REASON="the client is still running after kill -9 (pid $pid): not restarting"; mark "G1b end (failed)"; return 1
  fi
  start_client || { STEP_REASON="restart failed"; return 1; }
  mark "G1b start: restarted after the kill"
  mark "G1b kill -9 at $t"
  probe_backoff pmd; probe_backoff trd
  watch_login pmd 0 "$(T 1800 60)" "$t"; local rc=$?
  kv sessionDir "\"$SESSION_DIR\""
  run_scn S5SETUP settle="$(T 10)" || log "  resubscribe after restart: $STEP_REASON"
  mark "G1b end"; return $rc
}

# g1_cut <ID> <pmd|trd> [keep]: cut the flow, wait 60 s, (session keep,) drop, probe, wait 5 min, cut off.
g1_cut() {
  local id="$1" c="$2" keep="${3:-}" cur t rc
  probe_backoff "$c"
  x conn "$c" cut on >/dev/null || { STEP_REASON="cut on failed"; return 1; }
  zz "$(T 60 3)"
  [ -n "$keep" ] && { x conn "$c" session keep >/dev/null || { STEP_REASON="session keep failed"; x conn "$c" cut off >/dev/null; return 1; }; }
  t="$(now)"; cur="$(x conn "$c" drop)" || { STEP_REASON="drop failed"; x conn "$c" cut off >/dev/null; return 1; }
  watch_login "$c" "$cur" "$(T 2100 90)" "$t"; rc=$?
  zz "$(T 300 5)"
  x conn "$c" cut off >/dev/null || log "  $id: cut off failed (blackhole.sh clear runs in S5END)"
  return $rc
}

step_G1a() {
  [ "$(state get blackhole)" = 1 ] || { STEP_REASON="no blackhole (S5PRE)"; return 2; }
  fakectl ghost/60
  mark "G1a start: silent cut of the PMD flow, drop, probe every 90 s"
  g1_cut G1a pmd; local rc=$?
  state set g1aRefusals "$W_REFUSALS"
  mark "G1a end"; return $rc
}

step_G1d() {
  [ "$(state get blackhole)" = 1 ] || { STEP_REASON="no blackhole (S5PRE)"; return 2; }
  if [ "$(state get g1aRefusals)" = 0 ] || [ -z "$(state get g1aRefusals)" ]; then STEP_REASON="G1a showed no refusals"; return 2; fi
  fakectl ghost/60
  local rc=0
  if [ "$MODE" = fake ]; then
    # The fake can do both: release by the same sessionId, and not.
    fakectl ghost-same-session/on
    mark "G1d start: cut, session keep, drop (fake: same sessionId releases)"
    g1_cut G1d pmd keep || rc=1
    STEP_KV+=("releasing=$(printf '%s' "{\"refusals\":$W_REFUSALS,\"accepted\":\"${W_ACCEPT:-none}\"}")")
    mark "G1d end"
    fakectl ghost-same-session/off
    sleep "$(T 60 5)"
    mark "G1d start: cut, session keep, drop (fake: same sessionId does not release)"
    g1_cut G1d pmd keep || rc=1
    mark "G1d end"
  else
    mark "G1d start: cut, session keep, drop: does the same sessionId release the ghost?"
    g1_cut G1d pmd keep || rc=1
    mark "G1d end"
  fi
  return $rc
}

step_G1e() {
  [ "$(state get blackhole)" = 1 ] || { STEP_REASON="no blackhole (S5PRE)"; return 2; }
  local started; started="$(state get created)"
  local hours; hours="$(lib since "$started" "$(now)" | awk '{print $1 / 3600}')"
  if awk "BEGIN {exit !($hours > 4 * $SCALE)}"; then STEP_REASON="session has run ${hours} h (> 4 h)"; return 2; fi
  fakectl ghost/60
  mark "G1e start: silent cut of the TRD flow, drop, probe"
  g1_cut G1e trd; local rc=$?
  mark "G1e end"; return $rc
}

step_S5END() {
  if client_alive && B status >/dev/null; then
    mark "S5END start: cleanup, quit"
    local r; r="$(B exec trading cleanup | J "(d.get('output') or [''])[-1]")"; kv cleanup "\"$r\""
    mark "S5END end"
    B exec quit >/dev/null
    local i; for i in $(seq 1 30); do client_alive || break; sleep 1; done
    client_alive && { log "  client still running after quit, killing"; kill -9 "$(client_pid)"; }
  else
    kv cleanup "\"client not running\""
  fi
  # Remove any rule that might be left (real mode with sudo; dry run in --fake).
  local bh sudo dry; bh="$(lib setting "$SETTINGS" BinaryApi.Blackhole.Script)"
  if [ -n "$bh" ]; then
    sudo="$(lib setting "$SETTINGS" BinaryApi.Blackhole.Sudo)"; dry="$(lib setting "$SETTINGS" BinaryApi.Blackhole.DryRun)"
    local cmd=("$bh"); [ "$dry" = true ] && cmd+=(--dry-run); cmd+=(clear); [ "$sudo" != false ] && cmd=(sudo -n "${cmd[@]}")
    "${cmd[@]}" >/dev/null 2>&1 && kv blackholeClear "\"ok\"" || kv blackholeClear "\"failed: ${cmd[*]}\""
  fi
  stop_fakes
}

# R-51: the summary is written after S5END has finished, so it shows S5END's outcome.
write_summary() {
  local dir; dir="$(state get sessionDirs | J "d[-1] if d else ''")"
  [ -n "$dir" ] || return 0
  if lib summary "$STATE" "$HERE/session_report.py" "$dir/session5-summary.md" >/dev/null; then
    state set summary "\"$dir/session5-summary.md\""
  fi
}

# ----------------------------------------------------------------------------- step loop

run_step() {
  local id="$1" rc
  STEP_KV=(); STEP_REASON=""
  if [[ "$SKIP" == *",$id,"* ]]; then state step "$id" skipped reason="\"--skip\""; log "$id skipped (--skip)"; return 0; fi
  if [ "$id" != S5PRE ] && [ "$id" != S5END ] && [ -f "$CONTROL/STOP" ]; then
    state step "$id" skipped reason="\"control/STOP\""; log "$id skipped (control/STOP)"; return 0
  fi
  if [ "$id" != S5PRE ] && [ "$id" != S5END ] && ! client_alive; then
    log "$id: client not running, restarting it"; start_client || { state step "$id" failed reason="\"client down\""; return 0; }
  fi
  local from=""; client_alive && from="$(st "d['lastSeq']" 2>/dev/null)"
  CUR_STEP="$id"
  state step "$id" running startSeq="${from:-null}"
  log "$id start"
  "step_$id"; rc=$?
  local to=""; client_alive && to="$(st "d['lastSeq']" 2>/dev/null)"
  local status=ran; [ $rc = 1 ] && status=failed; [ $rc = 2 ] && status=skipped
  [ -n "$STEP_REASON" ] && STEP_KV+=("reason=\"$(echo "$STEP_REASON" | tr -d '"' | cut -c1-300)\"")
  state step "$id" "$status" endSeq="${to:-null}" sessionDir="\"${SESSION_DIR:-}\"" "${STEP_KV[@]}"
  log "$id $status${STEP_REASON:+: $STEP_REASON}"
  return $rc
}

cmd_run() {
  while [ $# -gt 0 ]; do
    case "$1" in
      --from) FROM="$2"; shift ;;
      --skip) SKIP=",$2,"; shift ;;
      --fake) MODE=fake ;;
      --time-scale) SCALE="$2"; shift ;;
      --new) NEW=1 ;;
      --no-build) BUILD=0 ;;
      *) usage ;;
    esac; shift
  done
  mkdir -p "$S5_DIR"
  # The fake has no login limit, and the scaled run probes every 5 s: keep the budget out of the way there.
  [ "$MODE" = fake ] && { HOLD_AT=${S5_LOGIN_HOLD:-60}; RESUME_AT=${S5_LOGIN_RESUME:-50}; }
  if [ "$NEW" = 1 ] && [ -f "$STATE" ]; then mv "$STATE" "$STATE.$(date -u +%Y%m%d-%H%M%S)"; fi
  # Resume: without --from, continue after the last step that finished.
  if [ -z "$FROM" ] && [ -f "$STATE" ]; then
    local steps; steps="$(printf "'%s'," "${STEPS[@]}")"
    FROM="$(lib json "next((s for s in [$steps] if s not in d['steps'] or d['steps'][s].get('status') == 'running'), 'S5END')" < "$STATE")"
    log "resuming at $FROM (state $STATE)"
  fi
  if [ -f "$S5_DIR/runner.pid" ] && kill -0 "$(cat "$S5_DIR/runner.pid")" 2>/dev/null; then
    log "another session5.sh run is active (pid $(cat "$S5_DIR/runner.pid"))"; exit 1
  fi
  echo $$ > "$S5_DIR/runner.pid"
  state init
  [ "$MODE" = fake ] && [ "$SCALE" = 1 ] && log "note: --fake without --time-scale runs at full length"
  prepare
  start_fakes
  local started=0 id
  [ -z "$FROM" ] && started=1
  if [ "$started" = 0 ] && [ "$FROM" != S5PRE ]; then
    # Resuming after S5PRE: the client may still be running from the previous run.
    client_alive && B status >/dev/null && SESSION_DIR="$(st "d['sessionDirectory']")"
    if ! client_alive; then start_client || { log "client did not start"; exit 1; }; fi
    probe_backoff pmd >/dev/null 2>&1 || true
  fi
  trap 'log "interrupted"; run_step S5END; write_summary; exit 130' INT TERM
  for id in "${STEPS[@]}"; do
    [ "$id" = "$FROM" ] && started=1
    [ "$started" = 1 ] || continue
    [ "$id" = S5END ] && break
    if ! run_step "$id" && [ "$id" = S5PRE ]; then
      log "precondition failed: stopping"; break
    fi
  done
  trap - INT TERM
  run_step S5END
  write_summary
  rm -f "$S5_DIR/runner.pid"
  log "done; summary: $(state get summary)"
}

cmd_status() {
  [ -f "$STATE" ] && state show || echo "no state file at $STATE"
  if client_alive; then
    echo "client: pid $(client_pid)"
    B status | J "{'pmd': d['pmd']['connected'], 'trd': d['trading']['connected'], 'logins': d.get('logins'), 'guard': d.get('guard'), 'session': d['sessionDirectory'], 'lastSeq': d['lastSeq']}"
  else
    echo "client: not running"
  fi
}

cmd_stop() {
  mkdir -p "$CONTROL"; touch "$CONTROL/STOP"; log "control/STOP touched"
  local rp; rp="$(cat "$S5_DIR/runner.pid" 2>/dev/null)"
  if [ -n "$rp" ] && kill -0 "$rp" 2>/dev/null; then
    log "runner (pid $rp) skips the remaining steps and runs S5END; follow $S5_DIR/session5.log"; return 0
  fi
  MODE="$(state get mode)"; MODE="${MODE:-real}"; SCALE="$(state get timeScale)"; SCALE="${SCALE:-1}"
  SETTINGS="$(state get settings)"
  sleep 5
  run_step S5END
  write_summary
}

case "${1:-}" in
  run) shift; cmd_run "$@" ;;
  status) cmd_status ;;
  stop) cmd_stop ;;
  *) usage ;;
esac
