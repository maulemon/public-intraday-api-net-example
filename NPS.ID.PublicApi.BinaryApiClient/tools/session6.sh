#!/usr/bin/env bash
# session6.sh: unattended session 6 runner (R-57, PLAN-session-6.md). Runs in WSL2/Linux next to bapi.sh.
#
#   session6.sh run [--from <ID>] [--skip <ID,...>] [--new] [--fake] [--time-scale <x>] [--no-build]
#   session6.sh status        state file, the client process, logins, blackhole.sh status
#   session6.sh stop          touches control/STOP (the order guard trips and cleans up), then runs S6END
#
# Steps (PLAN-session-6.md §3): S6PRE S6SETUP LOC3 G1a-1 G1a-2 G1a-3 G1e-1 G1e-2 G1e-3 G1g G1f G1f2 G1h-T G1h-P S6END.
# Only a failed S6PRE stops the run; S6END always runs. Past 4 h the runner skips G1f2, G1e-3 and G1a-3 (whichever
# is still ahead), and records it.
# Between G1 steps it waits until PMD and TRD are connected with unchanged sessions for 2 min.
# Every step that cuts or blackholes the network runs 'blackhole.sh clear' afterwards (and the runner on EXIT);
# no outage is longer than 60 s (D-S6-2); abortExisting is used only in G1h, always after a cut (D-S6-3).
# Probing: 'probe_schedule' + s5lib.py probe-watch (R-55), login budget 8 per 20 s / 600 per 20 min (D-S6-4).
#
# Environment:
#   S6_DIR             working folder: control/, state, logs, client copy (default $HOME/bapi-session6;
#                      with --fake $HOME/bapi-session6-fake). status/stop of a fake run: S6_DIR=~/bapi-session6-fake
#   S6_SETTINGS        settings file read last by the client (default $S6_DIR/appsettings.session6.json)
#   S6_COPY_DIR        copies of summary, ghost-table.csv, log and state (default /mnt/d/TestFolder/binary-api-session6
#                      when /mnt/d/TestFolder exists; never with --fake)
#   S6_OUTAGE_S        G1f outage length in seconds (default 20, at most 60)
#   S6_BUDGET_20S / S6_BUDGET_20M   login budget (8 / 600)
#   S6_HOURS           skip G1f2, G1e-3, G1a-3 once the session has run this long (default 4)
#   S6_QTY             LOC3 order quantity (default: half of Guard:MaxQuantity)
#   S6_REF_CLIENT      the STOMP reference client project, built in S6PRE P4 (default: <repo>/NPS.ID.PublicApi.Client)
#
# Nohup:  nohup tools/session6.sh run > ~/bapi-session6/session6.out 2>&1 &
set -u

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJ="$(cd "$HERE/.." && pwd)"
REPO="$(cd "$PROJ/.." && pwd)"
case " $* " in *" --fake "*) S6_DIR="${S6_DIR:-$HOME/bapi-session6-fake}" ;; *) S6_DIR="${S6_DIR:-$HOME/bapi-session6}" ;; esac
STATE="$S6_DIR/session6.state.json"
CONTROL="$S6_DIR/control"
STEPS=(S6PRE S6SETUP LOC3 G1a-1 G1a-2 G1a-3 G1e-1 G1e-2 G1e-3 G1g G1f G1f2 G1h-T G1h-P S6END)

MODE=real; SCALE=1; FROM=""; SKIP=","; NEW=0; BUILD=1
HOLD_AT=600; RESUME_AT=600   # watch_login is not used by session 6 (probe-watch has its own budget)
B20S=${S6_BUDGET_20S:-8}; B20M=${S6_BUDGET_20M:-600}
OUTAGE_S=${S6_OUTAGE_S:-20}

RUN_DIR="$S6_DIR"; RUN_NAME=session6; PRE_STEP=S6PRE; END_STEP=S6END; SCN_DIR="$HERE/session6"
ORDER_TEXT=S6; ORDER_QTY="${S6_QTY:-}"
# shellcheck source=session-lib.sh
. "$HERE/session-lib.sh"

usage() { sed -n '2,28p' "$0" | sed 's/^# \{0,1\}//'; exit 1; }

# ----------------------------------------------------------------------------- client and fakes

prepare() {
  mkdir -p "$S6_DIR"
  if client_alive; then BUILD=0; fi
  if [ "$MODE" = fake ]; then
    CLIENT_DIR="$S6_DIR/fake-client"
    SETTINGS="$CLIENT_DIR/appsettings.json"
    if client_alive; then state set mode "\"$MODE\""; return 0; fi
    if [ "$BUILD" = 1 ]; then
      log "building client and fake servers (Release)"
      dotnet build -c Release -v q -o "$S6_DIR/fake-build/client" "$PROJ" > "$S6_DIR/build.log" 2>&1 || { log "build failed, see $S6_DIR/build.log"; exit 1; }
      dotnet build -c Release -v q -o "$S6_DIR/fake-build/pmd" "$REPO/tools/FakePmdServer" >> "$S6_DIR/build.log" 2>&1 || exit 1
      dotnet build -c Release -v q -o "$S6_DIR/fake-build/stomp" "$REPO/tools/FakeStompServer" >> "$S6_DIR/build.log" 2>&1 || exit 1
    fi
    rm -rf "$CLIENT_DIR"; cp -r "$S6_DIR/fake-build/client" "$CLIENT_DIR"
    rm -f "$CLIENT_DIR/appsettings.local.json"     # never the developer's credentials against the fake
    lib fake-settings "$CLIENT_DIR/appsettings.json" "$S6_DIR" "$HERE/blackhole.sh" "$SCALE" 8
  else
    CLIENT_DIR="$S6_DIR/client"
    SETTINGS="${S6_SETTINGS:-$S6_DIR/appsettings.session6.json}"
    [ -f "$SETTINGS" ] || { log "settings file $SETTINGS not found (copy appsettings.session6.example.json)"; exit 1; }
    if [ "$BUILD" = 1 ]; then
      log "building client (Release) into $CLIENT_DIR"
      dotnet build -c Release -v q -o "$CLIENT_DIR" "$PROJ" > "$S6_DIR/build.log" 2>&1 || { log "build failed, see $S6_DIR/build.log"; exit 1; }
    fi
  fi
  state set mode "\"$MODE\""; state set timeScale "$SCALE"; state set settings "\"$SETTINGS\""
}

start_fakes() {
  [ "$MODE" = fake ] || return 0
  curl -s "http://127.0.0.1:5099/ctl/stats" >/dev/null 2>&1 && { log "fake PMD server already running"; return 0; }
  # PMD without abortExisting support, to show the "ignored" path in G1h-P (R-57).
  log "starting FakePmdServer (--ghost-seconds 60 --abort-existing trd) and FakeStompServer"
  (cd "$S6_DIR/fake-build/pmd" || exit 1; nohup dotnet FakePmdServer.dll --heartbeat-ms 5000 --ghost-seconds 60 --other-user-oer \
     --abort-existing trd < /dev/null > "$S6_DIR/fake-pmd.log" 2>&1 & echo $! > "$S6_DIR/fake-pmd.pid")
  (cd "$S6_DIR/fake-build/stomp" || exit 1; nohup dotnet FakeStompServer.dll --port 5098 \
     < /dev/null > "$S6_DIR/fake-stomp.log" 2>&1 & echo $! > "$S6_DIR/fake-stomp.pid")
  local i; for i in $(seq 1 30); do curl -s "http://127.0.0.1:5099/ctl/stats" >/dev/null 2>&1 && return 0; sleep 1; done
  log "fake server did not start"; exit 1
}

stop_fakes() {
  [ "$MODE" = fake ] || return 0
  local f; for f in fake-pmd fake-stomp; do
    [ -f "$S6_DIR/$f.pid" ] && kill "$(cat "$S6_DIR/$f.pid")" 2>/dev/null; rm -f "$S6_DIR/$f.pid"
  done
}

# ----------------------------------------------------------------------------- probes (R-55)

MIN_MS=1000   # with --fake: 5000

# probe_schedule <conn> "<ms>[,<ms>…][;repeat]": before a trigger; records probe.schedule and sets the first delay.
probe_schedule() { lib probe-arm "$CONTROL/bapi.sh" "$S6_DIR" "$1" "$2" "$SCALE" "$MIN_MS"; }
probe_restore() { lib probe-restore "$CONTROL/bapi.sh" "$S6_DIR" "$1"; }

# probe_watch <conns> <cursor> <triggerIso> <schedule> [key=value …]: sets PW (JSON) and one kv per connection.
probe_watch() {
  local conns="$1" cur="$2" trig="$3" sched="$4" c; shift 4
  PW="$(lib probe-watch "$CONTROL/bapi.sh" "$CONTROL/STOP" conns="$conns" after="$cur" trigger="$trig" schedule="$sched" \
        scale="$SCALE" minMs="$MIN_MS" budget20s="$B20S" budget20m="$B20M" "$@")"
  [ -n "$PW" ] || { log "  probe-watch gave no result"; PW='{"conns":{}}'; return 1; }
  for c in ${conns//,/ }; do
    c="$(echo "$c" | tr a-z A-Z)"
    kv "$c" "$(echo "$PW" | J "(lambda x: {k: (x[k][:12] if isinstance(x.get(k), list) else x.get(k)) for k in ('refusals', 'attempts', 'probeGapsSec', 'firstRefusal', 'lastRefusal', 'accepted', 'releasedAfterSecLower', 'releasedAfterSecUpper', 'gapBeforeAcceptSec', 'held', 'finalProbe', 'budgetWaits', 'survived', 'scheduleEnded', 'refusalTexts', 'otherErrors') if k in x})(d['conns'].get('$c', {}))")"
    log "  $c: $(echo "$PW" | J "(lambda x: 'refusals=%s attempts=%s accepted=%s upper=%s held=%s final=%s survived=%s' % (x.get('refusals'), x.get('attempts'), x.get('accepted'), x.get('releasedAfterSecUpper'), x.get('held'), (x.get('finalProbe') or {}).get('outcome'), x.get('survived')))(d['conns'].get('$c', {}))")"
  done
}

# Longest release of the last probe_watch in seconds: an accept's upper bound, 0 when the socket survived, 1e9 = never.
pw_longest() { echo "$PW" | J "max([(x['releasedAfterSecUpper'] if x.get('accepted') else (0 if x.get('survived') else 1e9)) for x in d['conns'].values()] or [0])"; }

# After a probe step: put the back-off back, resume what is still held.
probe_cleanup() {
  local c; for c in "$@"; do probe_restore "$c"; x conn "$c" resume >/dev/null 2>&1; done
}

# Both PMD and TRD connected, with sessions unchanged for 2 min (scaled), before each G1 step. Resumes held connections.
wait_stable() {
  local need deadline since=0 prev="" cur
  need="$(T 120 5)"; deadline=$(( $(date +%s) + $(T 1800 120) ))
  x conn pmd resume >/dev/null 2>&1; x conn trd resume >/dev/null 2>&1
  while [ "$(date +%s)" -lt "$deadline" ]; do
    stopped && { STEP_REASON="control/STOP"; return 1; }
    cur="$(st "'%s %s %s %s' % (d['pmd']['connected'], d['trading']['connected'], d['pmd']['wsSession'], d['trading']['wsSession'])")"
    if [[ "$cur" == "True True "* ]] && [ "$cur" = "$prev" ]; then
      [ $(( $(date +%s) - since )) -ge "$need" ] && return 0
    else
      prev="$cur"; since="$(date +%s)"
    fi
    sleep "$(( need < 10 ? 1 : 5 ))"
  done
  STEP_REASON="PMD/TRD not connected and stable within $(T 1800 120) s ($cur)"; return 1
}

# True (and STEP_REASON set) once the session has run S6_HOURS (4) hours. Not scaled with --fake: the fake's 60 s
# ghosts are not scaled either.
over_hours() {
  local h limit="${S6_HOURS:-4}"; h="$(lib since "$(state get created)" "$(now)" | awk '{print $1 / 3600}')"
  awk "BEGIN {exit !($h > $limit)}" && { STEP_REASON="session has run ${h} h (> $limit h): skipped"; return 0; }
  return 1
}

bh_clear() { bh clear >/dev/null 2>&1 || log "  blackhole.sh clear failed"; }

# ----------------------------------------------------------------------------- steps

step_S6PRE() {
  local others
  others="$(pgrep -af "$DLL|BinaryApiClient --project|run --project.*BinaryApiClient" 2>/dev/null | grep -v -e session6.sh -e pgrep || true)"
  if [ -n "$others" ]; then STEP_REASON="P1: another client process is running: $others"; return 1; fi
  start_client || { STEP_REASON="client did not start"; return 1; }
  # P1: the very first PMD login must be accepted (no 24 h run or other client with this user).
  local r; r="$(B events after=0 conn=PMD type=connected,error dir=in limit=50 wait=30 | lib probe-batch)"
  if [ "$(echo "$r" | J "d['refusals']")" != 0 ] || [ -z "$(echo "$r" | J "d['accept'] or ''")" ]; then
    STEP_REASON="P1: first PMD login not accepted (another client uses the user?): $r"; return 1
  fi
  kv firstLogin "\"$(echo "$r" | J "d['accept']")\""
  mark "S6PRE start: preconditions P1-P6"
  # P2: blackhole.sh via sudo -n works and has no leftover rules or outage.
  local out; out="$(bh status 2>&1)"; local rc=$?
  if [ $rc != 0 ]; then STEP_REASON="P2: blackhole.sh status failed (exit $rc): $(echo "$out" | tail -2 | tr '\n' ' ')"; mark "S6PRE end (failed)"; return 1; fi
  if ! echo "$out" | grep -q "outage: off" || ! echo "$out" | grep -q -e "status: 0 rule(s)" -e "does not exist" -e "DRY-RUN"; then
    STEP_REASON="P2: leftover blackhole rules or outage: $(echo "$out" | tail -3 | tr '\n' ' ')"; mark "S6PRE end (failed)"; return 1
  fi
  state set blackhole 1; kv blackhole "\"ok, empty\""
  # P3: settings.
  local g pf pab tab allowed
  g="$(st "(d.get('guard') or {}).get('enabled')")"
  pf="$(lib setting "$SETTINGS" BinaryApi.Trading.Guard.Portfolios)"
  pab="$(lib setting "$SETTINGS" BinaryApi.Pmd.AbortExisting)"; tab="$(lib setting "$SETTINGS" BinaryApi.Trading.AbortExisting)"
  allowed="$(lib setting "$SETTINGS" BinaryApi.Trading.Guard.Allowed)"
  local bad=""
  [ "$g" = True ] || [ "$g" = true ] || bad="$bad guard not enabled;"
  { [ -z "$pf" ] || [ "$pf" = "[]" ]; } && bad="$bad Trading:Guard:Portfolios empty;"
  [ "$pab" = true ] && bad="$bad Pmd:AbortExisting must be false;"
  [ "$tab" = true ] && bad="$bad Trading:AbortExisting must be false;"
  echo "$allowed" | lib json "any(str(a.get('Market', a.get('market', ''))).upper() == 'XBID' and int(a.get('Area', a.get('area', 0))) != 8 for a in d)" \
    | grep -q True && bad="$bad XBID area must be 8 (NO1; 3 is FI, R-49);"
  if [ -n "$bad" ]; then STEP_REASON="P3:$bad (fix $SETTINGS, then start)"; mark "S6PRE end (failed)"; return 1; fi
  state set portfolios "$pf"
  # P4: the reference client builds (R-46); a failure only affects R-29 via the reference client.
  if [ "$MODE" = fake ]; then kv refClient "\"skipped (fake)\""
  elif ref_client_build "${S6_REF_CLIENT:-$REPO/NPS.ID.PublicApi.Client}" "$S6_DIR/s6pre-refclient-build.log"; then kv refClient "\"builds\""
  else kv refClient "\"$(echo "$REF_REASON" | tr -d '"' | cut -c1-200)\""; fi
  # P5: free disk >= 20 GB where the recording goes.
  local free; free="$(df -Pk "$SESSION_DIR" | awk 'NR==2 {print int($4/1048576)}')"; kv freeDiskGb "$free"
  if [ "$free" -lt 20 ]; then
    if [ "$MODE" = fake ]; then log "  free disk ${free} GB < 20 (ignored with --fake)"
    else STEP_REASON="P5: free disk ${free} GB < 20 GB"; mark "S6PRE end (failed)"; return 1; fi
  fi
  # P6: one STOMP PMD login attempt (NPQ44). Accepted: it stays open for LOC3. Refused: the text is recorded.
  local cur; state set stompAccepted 0
  if cur="$(x conn stomp open)"; then
    r="$(B events after="$cur" conn=STOMP type=connected,error dir=in wait=60 limit=10 \
        | J "[(e['type'], ((e.get('frame') or {}).get('headers') or {}).get('message') or str((e.get('frame') or {}).get('body') or '')[:160]) for e in d['events']]")"
    if echo "$r" | grep -Eq "[\"']connected[\"']"; then
      state set stompAccepted 1; kv stomp "\"accepted: LOC3 runs\""
    else
      kv stomp "\"refused or no answer: $(echo "$r" | tr -d '"' | cut -c1-250)\""; x conn stomp stop >/dev/null
    fi
  else
    kv stomp "\"conn stomp open failed\""
  fi
  mark "S6PRE end"
}

step_S6SETUP() { RUN_TIMEOUT=120 run_scn S6SETUP settle="$(T 30)"; }

step_LOC3() {
  [ "$(state get stompAccepted)" = 1 ] || { STEP_REASON="STOMP PMD login refused at S6PRE (P6, NPQ44)"; return 2; }
  mark "LOC3 start: STOMP PMD view of own GB LOCAL orders (NPQ1), DISCONNECT receipt (R-29)"
  local from cur r rc
  from="$(st "d['lastSeq']")"
  x stomp sub streaming/contracts streaming/localview/33 >/dev/null || log "  stomp sub failed"
  order_cycle LOC3 LOCAL 33 12 price qtyup qtydown deac; rc=$?
  # Our order ids as they show up in the STOMP local view (the analysis compares 'I<n>' with BPMD's <n>).
  local ids; ids="$(printf "'%s'," "${ORDER_IDS[@]:-}")"
  r="$(lib events-all "$CONTROL/bapi.sh" after="$from" conn=STOMP type=localview \
      | J "{'messages': len(d['events']), 'hits': {i: sum(1 for e in d['events'] if ('I' + i) in str(e.get('frame'))) for i in sorted(set([$ids])) if i}}")"
  kv stompLocalview "$r"
  cur="$(x conn stomp stop)"
  r="$(B events after="${cur:-0}" conn=STOMP type=receipt wait=15 limit=1 | J "len(d['events'])")"
  kv r29 "\"$([ "${r:-0}" -gt 0 ] && echo 'DISCONNECT -> receipt' || echo 'no receipt')\""
  mark "LOC3 end"; return $rc
}

# g1_single <ID> <pmd|trd>: G1a / G1e. Cut the flow, 60 s, drop; probe every 15 s; cap 10 min, hold, final probe at
# +20 min (all scaled; with --fake the caps are at least 90 / 120 s, above the fake's 60 s ghost).
g1_single() {
  local id="$1" c="$2" sched="15000;repeat" cur t C
  C="$(echo "$c" | tr a-z A-Z)"
  wait_stable || return 1
  fakectl ghost/60
  mark "$id start: silent cut of the $C flow, 60 s, drop; probe $sched; cap 10 min, then hold and a final probe at +20 min"
  probe_schedule "$c" "$sched"
  x conn "$c" cut on >/dev/null || { STEP_REASON="cut on failed"; probe_cleanup "$c"; mark "$id end (failed)"; return 1; }
  zz "$(T 60 3)"
  t="$(now)"; cur="$(x conn "$c" drop)" || { STEP_REASON="drop failed"; bh_clear; probe_cleanup "$c"; mark "$id end (failed)"; return 1; }
  probe_watch "$c" "$cur" "$t" "$sched" maxProbeSec="$(T 600 90)" finalProbeSec="$(T 1200 120)"
  x conn "$c" cut off >/dev/null || log "  $id: cut off failed"
  bh_clear
  probe_cleanup "$c"
  mark "$id end"
}

step_G1a_1() { g1_single G1a-1 pmd; }
step_G1a_2() { g1_single G1a-2 pmd; }
step_G1a_3() { over_hours && return 2; g1_single G1a-3 pmd; }
step_G1e_1() { g1_single G1e-1 trd; }
step_G1e_2() { g1_single G1e-2 trd; }
step_G1e_3() { over_hours && return 2; g1_single G1e-3 trd; }

# g1_both <ID> <schedule> <capSec> <what>: both flows cut at the same instant, 60 s, both dropped (G1g; G1f with --fake).
g1_both() {
  local id="$1" sched="$2" cap="$3" what="$4" cur t
  wait_stable || return 1
  fakectl ghost/60
  mark "$id start: $what; probe $sched; cap $(( cap / 60 )) min"
  probe_schedule pmd "$sched"; probe_schedule trd "$sched"
  x net cut pmd,trd on >/dev/null || { STEP_REASON="net cut on failed"; probe_cleanup pmd trd; mark "$id end (failed)"; return 1; }
  zz "$(T "${5:-60}" 3)"
  t="$(now)"; cur="$(x conn pmd drop)" || { STEP_REASON="pmd drop failed"; bh_clear; probe_cleanup pmd trd; mark "$id end (failed)"; return 1; }
  x conn trd drop >/dev/null || log "  trd drop failed"
  probe_watch pmd,trd "$cur" "$t" "$sched" maxProbeSec="$(T "$cap" 150)"
  x net cut pmd,trd off >/dev/null || log "  $id: net cut off failed"
  bh_clear
  probe_cleanup pmd trd
  mark "$id end"
}

# g1_outage <ID> <schedule> <capSec>: whole-network outage (real mode only); the client keeps its sockets.
g1_outage() {
  local id="$1" sched="$2" cap="$3" secs="$OUTAGE_S" cur t restore out
  [ "$secs" -ge 1 ] && [ "$secs" -le 60 ] || { STEP_REASON="S6_OUTAGE_S=$secs: the runner allows 1-60 s (D-S6-2)"; return 1; }
  wait_stable || return 1
  mark "$id start: net outage $secs s (whole WSL network incl. DNS, automatic restore); probe $sched from the restore; cap $(( cap / 60 )) min"
  probe_schedule pmd "$sched"; probe_schedule trd "$sched"
  t="$(now)"; cur="$(x net outage "$secs")" || { STEP_REASON="net outage failed"; bh_clear; probe_cleanup pmd trd; mark "$id end (failed)"; return 1; }
  sleep $(( secs + 1 ))
  restore="$(now)"
  out="$(bh status 2>&1)"
  if echo "$out" | grep -q "outage: off"; then kv outageOff "\"restored by the timer\""
  else kv outageOff "\"still on after $((secs + 1)) s: cleared by the runner\""; bh_clear; fi
  mark "net.outage {\"state\":\"off\",\"seconds\":$secs,\"at\":\"$restore\"}"
  probe_watch pmd,trd "$cur" "$t" "$sched" maxProbeSec="$(T "$cap" 150)" surviveSec="$(T 180 15)" survivedFrom="$restore"
  bh_clear
  probe_cleanup pmd trd
  mark "$id end"
}

step_G1g() {
  g1_both G1g "60000;repeat" 1500 "net cut pmd,trd on (both at once), 60 s, conn pmd drop + conn trd drop"; local rc=$?
  state set g1gLongestSec "$(pw_longest)"; return $rc
}

step_G1f() {
  local rc
  if [ "$MODE" = fake ]; then
    # Loopback cannot be outaged: simulated by cutting both flows for the outage length, then dropping both (R-57).
    g1_both G1f "60000;repeat" 1500 "fake: net outage simulated by net cut pmd,trd for $OUTAGE_S s, then both dropped" "$OUTAGE_S"; rc=$?
  else
    g1_outage G1f "60000;repeat" 1500; rc=$?
  fi
  state set g1fLongestSec "$(pw_longest)"; return $rc
}

step_G1f2() {
  over_hours && return 2
  local g f limit
  g="$(state get g1gLongestSec)"; f="$(state get g1fLongestSec)"; limit="$(T 480 20)"
  kv g1gLongestSec "${g:-null}"; kv g1fLongestSec "${f:-null}"
  if ! awk "BEGIN {exit !(${g:-0} > $limit || ${f:-0} > $limit)}"; then
    STEP_REASON="G1g and G1f released within 8 min: G1f2 not needed"; return 2
  fi
  local sched="180000,300000;repeat"
  if awk "BEGIN {exit !(${f:-0} >= ${g:-0})}"; then
    kv repeats "\"G1f\""
    if [ "$MODE" = fake ]; then
      g1_both G1f2 "$sched" 1800 "fake: G1f repeated with sparse probing (cut both for $OUTAGE_S s, drop both)" "$OUTAGE_S"
    else
      g1_outage G1f2 "$sched" 1800
    fi
  else
    kv repeats "\"G1g\""
    g1_both G1f2 "$sched" 1800 "G1g repeated with sparse probing: net cut pmd,trd on, 60 s, drop both"
  fi
}

# g1_abort <ID> <pmd|trd>: G1h. Cut, 60 s, 'abortexisting once', drop: the first reconnect carries abortExisting=true
# (always after the cut, never against a live session); then probe every 15 s; cap 10 min.
g1_abort() {
  local id="$1" c="$2" sched="15000;repeat" cur t C r
  C="$(echo "$c" | tr a-z A-Z)"
  wait_stable || return 1
  fakectl ghost/60
  mark "$id start: $C cut on, 60 s, abortexisting once, drop: the first reconnect carries abortExisting=true; probe $sched; cap 10 min"
  probe_schedule "$c" "$sched"
  x conn "$c" cut on >/dev/null || { STEP_REASON="cut on failed"; probe_cleanup "$c"; mark "$id end (failed)"; return 1; }
  zz "$(T 60 3)"
  x conn "$c" abortexisting once >/dev/null || { STEP_REASON="abortexisting once failed"; bh_clear; probe_cleanup "$c"; mark "$id end (failed)"; return 1; }
  t="$(now)"; cur="$(x conn "$c" drop)" || { STEP_REASON="drop failed"; x conn "$c" abortexisting off >/dev/null; bh_clear; probe_cleanup "$c"; mark "$id end (failed)"; return 1; }
  probe_watch "$c" "$cur" "$t" "$sched" maxProbeSec="$(T 600 90)"
  r="$(B events after="$cur" conn="$C" type=session.abort-existing,connected limit=50 \
      | J "(lambda ev: {'abortExistingSent': [e['ts'] for e in ev if e['type'] == 'session.abort-existing'][:1], 'firstConnected': next(({'ts': e['ts'], 'abortExisting': ((e.get('frame') or {}).get('connected') or {}).get('abortExisting')} for e in ev if e['type'] == 'connected'), None)})(d['events'])")"
  kv abortExisting "$r"
  x conn "$c" abortexisting off >/dev/null   # in case 'once' was never used
  x conn "$c" cut off >/dev/null || log "  $id: cut off failed"
  bh_clear
  probe_cleanup "$c"
  mark "$id end"
}

step_G1h_T() { g1_abort G1h-T trd; }
step_G1h_P() { g1_abort G1h-P pmd; }

step_S6END() {
  if client_alive && B status >/dev/null; then
    mark "S6END start: cleanup, blackhole clear, quit"
    local r; r="$(B exec trading cleanup | J "(d.get('output') or [''])[-1]")"; kv cleanup "\"$r\""
    B exec conn stomp stop >/dev/null
  fi
  local out
  if bh clear >/dev/null 2>&1; then
    out="$(bh status 2>&1)"
    if echo "$out" | grep -q "outage: off" && echo "$out" | grep -q -e "status: 0 rule(s)" -e "does not exist" -e "DRY-RUN"; then
      kv blackhole "\"cleared, status empty\""
    else
      kv blackhole "\"NOT EMPTY after clear: $(echo "$out" | tail -3 | tr -d '"' | tr '\n' ' ')\""; STEP_REASON="blackhole.sh status not empty"
    fi
  else
    kv blackhole "\"clear failed\""; STEP_REASON="blackhole.sh clear failed"
  fi
  if client_alive && B status >/dev/null; then
    mark "S6END end"
    B exec quit >/dev/null
    local i; for i in $(seq 1 30); do client_alive || break; sleep 1; done
    client_alive && { log "  client still running after quit, killing"; kill -9 "$(client_pid)"; }
  else
    kv client "\"not running\""
  fi
  stop_fakes
  [ -z "$STEP_REASON" ]
}

# Summary, ghost table and copies, after S6END has finished (R-51).
write_summary() {
  local dir; dir="$(state get sessionDirs | J "d[-1] if d else ''")"
  [ -n "$dir" ] && [ -d "$dir" ] || return 0
  if lib summary "$STATE" "$HERE/session_report.py" "$dir/session6-summary.md" "Session 6 summary" "$dir/ghost-table.csv" >/dev/null; then
    state set summary "\"$dir/session6-summary.md\""
  fi
  cp -f "$S6_DIR/session6.log" "$STATE" "$dir/" 2>/dev/null
  local copy="${S6_COPY_DIR:-}"
  [ -z "$copy" ] && [ "$MODE" != fake ] && [ -d /mnt/d/TestFolder ] && copy=/mnt/d/TestFolder/binary-api-session6
  if [ -n "$copy" ]; then
    mkdir -p "$copy" && cp -f "$dir/session6-summary.md" "$dir/ghost-table.csv" "$S6_DIR/session6.log" "$STATE" "$copy/" 2>/dev/null \
      && log "copies in $copy"
  fi
}

# ----------------------------------------------------------------------------- commands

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
  mkdir -p "$S6_DIR"
  [ "$MODE" = fake ] && MIN_MS=5000
  if [ "$NEW" = 1 ] && [ -f "$STATE" ]; then mv "$STATE" "$STATE.$(date -u +%Y%m%d-%H%M%S)"; fi
  if [ -z "$FROM" ] && [ -f "$STATE" ]; then FROM="$(resume_step)"; log "resuming at $FROM (state $STATE)"; fi
  if [ -f "$S6_DIR/runner.pid" ] && kill -0 "$(cat "$S6_DIR/runner.pid")" 2>/dev/null; then
    log "another session6.sh run is active (pid $(cat "$S6_DIR/runner.pid"))"; exit 1
  fi
  echo $$ > "$S6_DIR/runner.pid"
  state init
  [ "$MODE" = fake ] && [ "$SCALE" = 1 ] && log "note: --fake without --time-scale runs at full length"
  prepare
  start_fakes
  trap 'bh clear >/dev/null 2>&1' EXIT   # no rule or outage survives the runner (R-57)
  local started=0 id
  [ -z "$FROM" ] && started=1
  if [ "$started" = 0 ] && [ "$FROM" != S6PRE ]; then
    client_alive && B status >/dev/null && SESSION_DIR="$(st "d['sessionDirectory']")"
    if ! client_alive; then start_client || { log "client did not start"; exit 1; }; fi
  fi
  trap 'log "interrupted"; run_step S6END; write_summary; exit 130' INT TERM
  for id in "${STEPS[@]}"; do
    [ "$id" = "$FROM" ] && started=1
    [ "$started" = 1 ] || continue
    [ "$id" = S6END ] && break
    if ! run_step "$id" && [ "$id" = S6PRE ]; then
      log "precondition failed: stopping"; break
    fi
  done
  trap - INT TERM
  run_step S6END
  write_summary
  rm -f "$S6_DIR/runner.pid"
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
  SETTINGS="$(state get settings)"
  [ -n "$SETTINGS" ] && [ -f "$SETTINGS" ] && { echo "blackhole.sh status:"; bh status 2>&1 | tail -4; }
}

cmd_stop() {
  mkdir -p "$CONTROL"; touch "$CONTROL/STOP"; log "control/STOP touched"
  local rp; rp="$(cat "$S6_DIR/runner.pid" 2>/dev/null)"
  if [ -n "$rp" ] && kill -0 "$rp" 2>/dev/null; then
    log "runner (pid $rp) skips the remaining steps and runs S6END; follow $S6_DIR/session6.log"; return 0
  fi
  MODE="$(state get mode)"; MODE="${MODE:-real}"; SCALE="$(state get timeScale)"; SCALE="${SCALE:-1}"
  SETTINGS="$(state get settings)"
  sleep 5
  run_step S6END
  write_summary
}

case "${1:-}" in
  run) shift; cmd_run "$@" ;;
  status) cmd_status ;;
  stop) cmd_stop ;;
  *) usage ;;
esac
