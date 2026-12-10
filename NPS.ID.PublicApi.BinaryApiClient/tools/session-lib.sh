# session-lib.sh: functions shared by the unattended runners session5.sh and session6.sh (R-57). Source it, don't run it.
#
# The runner sets before sourcing:
#   HERE PROJ REPO       tools/, the client project, the repository root
#   RUN_DIR RUN_NAME     working folder (control/, state, logs, client copy) and the log/output prefix (session5|session6)
#   STATE CONTROL        state file, control folder
#   PRE_STEP END_STEP    the precondition step (its failure stops the run) and the final step (always runs)
#   SCN_DIR              folder of the runner's .scn scripts
#   ORDER_TEXT ORDER_QTY order text prefix (e.g. S5) and quantity (empty: half of Guard:MaxQuantity)
#   HOLD_AT RESUME_AT    login budget of watch_login (logins.last20m)
#   MODE SCALE SETTINGS  real|fake, time scale, settings file (set by the runner's 'prepare')
# Steps are functions "step_<ID>" with '-' in the ID written as '_' (G1a-1 -> step_G1a_1).

PY="$(command -v python3 || command -v python)"
DLL=NPS.ID.PublicApi.BinaryApiClient.dll

# ----------------------------------------------------------------------------- helpers

lib() { "$PY" "$HERE/session5/s5lib.py" "$@"; }
log() { local m; m="$(date -u +%Y-%m-%dT%H:%M:%SZ) $*"; echo "$m" >&2; echo "$m" >> "$RUN_DIR/$RUN_NAME.log"; }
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

client_pid() { [ -f "$RUN_DIR/client.pid" ] && cat "$RUN_DIR/client.pid"; }
client_alive() { local p; p="$(client_pid)"; [ -n "$p" ] && kill -0 "$p" 2>/dev/null; }

# blackhole.sh as the client runs it (Blackhole:Script, Sudo, DryRun from $SETTINGS): bh <args…>
bh() {
  local script sudo dry
  script="$(lib setting "$SETTINGS" BinaryApi.Blackhole.Script)"
  [ -n "$script" ] || { echo "Blackhole:Script not set"; return 3; }
  sudo="$(lib setting "$SETTINGS" BinaryApi.Blackhole.Sudo)"; dry="$(lib setting "$SETTINGS" BinaryApi.Blackhole.DryRun)"
  local cmd=("$script"); [ "$dry" = true ] && cmd+=(--dry-run); cmd+=("$@"); [ "$sudo" != false ] && cmd=(sudo -n "${cmd[@]}")
  "${cmd[@]}"
}

# ----------------------------------------------------------------------------- client

# Starts the client detached and waits until the control folder answers. Records the session directory.
start_client() {
  log "starting client from $CLIENT_DIR"
  mkdir -p "$CONTROL"; rm -f "$CONTROL/STOP"
  if [ "$MODE" = fake ]; then
    (cd "$CLIENT_DIR" || exit 1; BINARY_API_CONTROL_DIR="$CONTROL" BINARY_API_RECORDING_DIR="$RUN_DIR/sessions" nohup dotnet "$DLL" \
       < /dev/null >> "$RUN_DIR/client-$RUN_NAME.out" 2>&1 & echo $! > "$RUN_DIR/client.pid")
  else
    (cd "$CLIENT_DIR" || exit 1; BINARY_API_CONTROL_DIR="$CONTROL" BINARY_API_RECORDING_DIR="$RUN_DIR/sessions" BINARY_API_SETTINGS="$SETTINGS" nohup dotnet "$DLL" \
       < /dev/null >> "$RUN_DIR/client-$RUN_NAME.out" 2>&1 & echo $! > "$RUN_DIR/client.pid")
  fi
  local i; for i in $(seq 1 60); do
    sleep 1
    if [ -f "$CONTROL/bapi.sh" ] && B status >/dev/null; then
      SESSION_DIR="$(st "d['sessionDirectory']")"
      state append sessionDirs "\"$SESSION_DIR\""
      log "client up (pid $(client_pid)), recording to $SESSION_DIR"
      return 0
    fi
    client_alive || { log "client exited at start; see $RUN_DIR/client-$RUN_NAME.out"; return 1; }
  done
  log "client did not answer on $CONTROL"; return 1
}

# ----------------------------------------------------------------------------- login probes (session 5 style)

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

# g1_cut <ID> <pmd|trd> [keep]: cut the flow, wait 60 s, (session keep,) drop, probe, wait 5 min, cut off (session 5).
# Uses the runner's probe_backoff.
g1_cut() {
  local id="$1" c="$2" keep="${3:-}" cur t rc
  probe_backoff "$c"
  x conn "$c" cut on >/dev/null || { STEP_REASON="cut on failed"; return 1; }
  zz "$(T 60 3)"
  [ -n "$keep" ] && { x conn "$c" session keep >/dev/null || { STEP_REASON="session keep failed"; x conn "$c" cut off >/dev/null; return 1; }; }
  t="$(now)"; cur="$(x conn "$c" drop)" || { STEP_REASON="drop failed"; x conn "$c" cut off >/dev/null; return 1; }
  watch_login "$c" "$cur" "$(T 2100 90)" "$t"; rc=$?
  zz "$(T 300 5)"
  x conn "$c" cut off >/dev/null || log "  $id: cut off failed (blackhole.sh clear runs in $END_STEP)"
  return $rc
}

# R-46: the reference client targets .NET 8 and needs NP's NuGet package (docs/unattended.md, session 5 setup). ref_client_build <proj> <log>
# builds it, keeps the output in <log>; on failure sets REF_REASON and logs the last lines.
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

# ----------------------------------------------------------------------------- scenario scripts and orders

# run_scn <ID> [name=value ...]: runs $SCN_DIR/<ID>.scn (it writes its own marks), keepGoing. RUN_TIMEOUT (s, 3600).
run_scn() {
  local id="$1"; shift
  local r; r="$(B run "$SCN_DIR/$id.scn" keepGoing=true timeout="${RUN_TIMEOUT:-3600}" "$@")"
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
  qty="${ORDER_QTY:-$(( ${mq:-1000} / 2 ))}"
  kv contract "$contract"; kv area "$area"; kv portfolio "\"$pf\""; kv price "$price"; kv qty "$qty"
  local cur; cur="$(x order side=buy qty="$qty" price="$price" contract="$contract" area="$area" market="$(echo "$market" | tr A-Z a-z)" \
      portfolio="$pf" tif=gtd expire=60 text="$ORDER_TEXT-$id")" || { STEP_REASON="order refused or failed (see guard.order-refused)"; return 1; }
  B events after="$cur" conn=TRD type=order_execution_report wait=15 limit=5 >/dev/null
  zz "$gap"
  local op oid fails=""
  ORDER_IDS=()
  for op in "$@"; do
    # On control/STOP only the deactivation still runs (the guard's cleanup would do it as well).
    stopped && [ "$op" != deac ] && { fails="$fails $op:stopped"; continue; }
    oid="$(B orders | lib our-order "$contract")"
    [ -n "$oid" ] || { fails="$fails $op:no-active-order"; continue; }
    ORDER_IDS+=("$oid")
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

# ----------------------------------------------------------------------------- step loop

run_step() {
  local id="$1" rc
  STEP_KV=(); STEP_REASON=""
  if [[ "$SKIP" == *",$id,"* ]]; then state step "$id" skipped reason="\"--skip\""; log "$id skipped (--skip)"; return 0; fi
  if [ "$id" != "$PRE_STEP" ] && [ "$id" != "$END_STEP" ] && [ -f "$CONTROL/STOP" ]; then
    state step "$id" skipped reason="\"control/STOP\""; log "$id skipped (control/STOP)"; return 0
  fi
  if [ "$id" != "$PRE_STEP" ] && [ "$id" != "$END_STEP" ] && ! client_alive; then
    log "$id: client not running, restarting it"; start_client || { state step "$id" failed reason="\"client down\""; return 0; }
  fi
  local from=""; client_alive && from="$(st "d['lastSeq']" 2>/dev/null)"
  CUR_STEP="$id"
  state step "$id" running startSeq="${from:-null}"
  log "$id start"
  "step_${id//-/_}"; rc=$?
  local to=""; client_alive && to="$(st "d['lastSeq']" 2>/dev/null)"
  local status=ran; [ $rc = 1 ] && status=failed; [ $rc = 2 ] && status=skipped
  [ -n "$STEP_REASON" ] && STEP_KV+=("reason=\"$(echo "$STEP_REASON" | tr -d '"' | cut -c1-300)\"")
  state step "$id" "$status" endSeq="${to:-null}" sessionDir="\"${SESSION_DIR:-}\"" "${STEP_KV[@]}"
  log "$id $status${STEP_REASON:+: $STEP_REASON}"
  return $rc
}

# The step to resume at: the first step that has not finished (or is still 'running'); END_STEP when all finished.
resume_step() {
  local steps; steps="$(printf "'%s'," "${STEPS[@]}")"
  lib json "next((s for s in [$steps] if s not in d['steps'] or d['steps'][s].get('status') == 'running'), '$END_STEP')" < "$STATE"
}
