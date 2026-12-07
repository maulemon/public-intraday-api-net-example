#!/bin/bash
# blackhole.sh — silent network cuts for ghost-session tests (NPQ33): one TCP flow (R-44), several flows at once or a
# whole-network outage with an automatic restore (R-53). Linux, run as root via sudo.
#
#   blackhole.sh [--dry-run] on  <localIp:localPort> <remoteIp:remotePort>   DROP that flow in both directions
#   blackhole.sh [--dry-run] off <localIp:localPort> <remoteIp:remotePort>   remove those rules
#   blackhole.sh [--dry-run] on-many <lIp:lPort>=<rIp:rPort> [...]          DROP several flows in ONE iptables-restore call
#   blackhole.sh [--dry-run] off-many <lIp:lPort>=<rIp:rPort> [...]         remove those rules
#   blackhole.sh [--dry-run] outage on --auto-off <seconds>                 DROP all non-loopback traffic (DNS too), 1-120 s
#   blackhole.sh [--dry-run] outage off                                     end the outage (also stops its timer)
#   blackhole.sh [--dry-run] clear                                          remove every rule of the chain, end an outage
#   blackhole.sh [--dry-run] status                                         the chain with counters, outage state
#
# Rules live in the own chain BAPI_BLACKHOLE (created if missing). The only rules outside it are the two jumps
# "INPUT -j BAPI_BLACKHOLE" and "OUTPUT -j BAPI_BLACKHOLE", added once; nothing else is touched. A flow cut leaves new
# connections (other local ports) unaffected. The outage is one rule "! -i lo ! -o lo -j DROP" in the same chain: from
# INPUT it drops everything not received on lo, from OUTPUT everything not sent to lo.
# 'outage on' first starts a detached timer (setsid nohup) that runs 'outage off' after <seconds>, even when the caller,
# the runner or the client dies; its pid and end time are in /run/bapi-blackhole-outage.pid.
# --dry-run prints the iptables commands instead of running them (no root needed); its timer is real and runs
# '--dry-run outage off', with the pid file in /tmp. Arguments are validated strictly: IPv4 and port only.
# Every action is logged to stdout.
set -u
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
CHAIN=BAPI_BLACKHOLE
OUTAGE_RULE=(! -i lo ! -o lo -j DROP)
MAX_OUTAGE=120
SELF="$(readlink -f "$0")"
DRY=0
if [ "${1:-}" = "--dry-run" ]; then DRY=1; shift; fi
if [ "$DRY" = 1 ]; then PIDFILE=/tmp/bapi-blackhole-outage.dry-run.pid
elif [ -w /run ]; then PIDFILE=/run/bapi-blackhole-outage.pid
else PIDFILE=/tmp/bapi-blackhole-outage.pid    # root in a user namespace (unshare -rn) cannot write /run
fi

log() { echo "$(date -u +%Y-%m-%dT%H:%M:%SZ) blackhole: $*"; }
die() { log "ERROR: $*"; exit 2; }
usage() { sed -n '5,12p' "$0" | sed 's/^# \{0,1\}//'; exit 2; }

# Runs an iptables command (or prints it with --dry-run). Returns the command's exit code.
ipt() {
  if [ "$DRY" = 1 ]; then echo "DRY-RUN: iptables $*"; return 0; fi
  log "iptables $*"
  iptables -w "$@"
}

# True when the rule exists (with --dry-run: always false, so the add commands are printed).
exists() {
  [ "$DRY" = 1 ] && return 1
  iptables -w "$@" 2>/dev/null
}

valid_ip() {
  local ip=$1 o
  [[ $ip =~ ^([0-9]{1,3})\.([0-9]{1,3})\.([0-9]{1,3})\.([0-9]{1,3})$ ]] || return 1
  for o in "${BASH_REMATCH[@]:1}"; do [ "$((10#$o))" -le 255 ] || return 1; done
}

valid_port() { [[ $1 =~ ^[0-9]{1,5}$ ]] && [ "$((10#$1))" -ge 1 ] && [ "$((10#$1))" -le 65535 ]; }

# Splits "a.b.c.d:port" into IP and PORT after validation.
endpoint() {
  local ep=$1
  [[ $ep =~ ^([0-9.]+):([0-9]+)$ ]] || die "not an IPv4 ip:port: '$ep'"
  IP=${BASH_REMATCH[1]}; local raw=${BASH_REMATCH[2]}
  valid_ip "$IP" || die "invalid IPv4 address: '$IP'"
  valid_port "$raw" || die "invalid port: '$raw'"
  PORT=$((10#$raw))
}

# Sets OUT and IN (rule specs without the chain) for local and remote endpoints.
flow_rules() {
  endpoint "$1"; LIP=$IP; LPORT=$PORT
  endpoint "$2"; RIP=$IP; RPORT=$PORT
  OUT=(-p tcp -s "$LIP" --sport "$LPORT" -d "$RIP" --dport "$RPORT" -j DROP)
  IN=(-p tcp -s "$RIP" --sport "$RPORT" -d "$LIP" --dport "$LPORT" -j DROP)
}

# Splits "<l>=<r>" into the two endpoint strings L and R.
flow_pair() {
  [[ $1 =~ ^([^=]+)=([^=]+)$ ]] || die "not a flow <localIp:port>=<remoteIp:port>: '$1'"
  L=${BASH_REMATCH[1]}; R=${BASH_REMATCH[2]}
}

ensure_chain() {
  exists -nL "$CHAIN" >/dev/null || ipt -N "$CHAIN" || die "cannot create chain $CHAIN"
  exists -C INPUT -j "$CHAIN" || ipt -I INPUT 1 -j "$CHAIN" || die "cannot add the INPUT jump"
  exists -C OUTPUT -j "$CHAIN" || ipt -I OUTPUT 1 -j "$CHAIN" || die "cannot add the OUTPUT jump"
}

# Removes every copy of one rule (spec without the chain); prints how many.
delete_rule() {
  local n=0
  if [ "$DRY" = 1 ]; then ipt -D "$CHAIN" "$@" >&2; echo 0; return; fi
  while exists -C "$CHAIN" "$@"; do ipt -D "$CHAIN" "$@" >&2 || break; n=$((n + 1)); done
  echo "$n"
}

# --------------------------------------------------------------------------- outage timer

# "<pid> <endEpoch>" of the running timer, or nothing.
timer_info() { [ -f "$PIDFILE" ] && cat "$PIDFILE" 2>/dev/null; }

# Stops the timer (unless the caller is the timer itself) and removes the pid file.
stop_timer() {
  local info pid
  info="$(timer_info)"; pid="${info%% *}"
  if [[ $pid =~ ^[0-9]+$ ]] && [ "$pid" != "$$" ] && [ "$pid" != "$PPID" ] && kill -0 "$pid" 2>/dev/null; then
    kill -- "-$pid" 2>/dev/null || kill "$pid" 2>/dev/null   # its own process group (setsid): the shell and its sleep
    log "outage timer (pid $pid) stopped"
  fi
  rm -f "$PIDFILE"
}

outage_active() {
  if [ "$DRY" = 1 ]; then [ -n "$(timer_info)" ]; return; fi
  exists -C "$CHAIN" "${OUTAGE_RULE[@]}"
}

outage_off() {
  stop_timer
  if [ "$DRY" = 1 ]; then ipt -D "$CHAIN" "${OUTAGE_RULE[@]}"; log "outage off"; return 0; fi
  local n=0
  if exists -nL "$CHAIN" >/dev/null; then n="$(delete_rule "${OUTAGE_RULE[@]}")"; fi
  log "outage off: $n rule(s) removed"
}

outage_on() {
  local secs=$1
  [[ $secs =~ ^[0-9]{1,3}$ ]] && [ "$((10#$secs))" -ge 1 ] && [ "$((10#$secs))" -le "$MAX_OUTAGE" ] \
    || die "--auto-off must be 1-$MAX_OUTAGE seconds, not '$secs'"
  secs=$((10#$secs))
  if outage_active; then die "an outage is already on ($(timer_info)); 'outage off' first"; fi
  command -v setsid >/dev/null || die "setsid not found"
  # The timer first: if anything below fails, the restore is already armed. The timer shell is a session and process
  # group leader (setsid) and writes its own pid, so 'outage off' / 'clear' can stop it together with its sleep.
  local dry=""; [ "$DRY" = 1 ] && dry="--dry-run"
  local end=$(( $(date +%s) + secs )) i
  rm -f "$PIDFILE"
  setsid nohup sh -c "echo \"\$\$ $end\" > '$PIDFILE'; sleep $secs; exec '$SELF' $dry outage off" \
    </dev/null >>"${PIDFILE%.pid}.log" 2>&1 &
  for i in $(seq 1 40); do [ -s "$PIDFILE" ] && break; sleep 0.05; done
  [ -s "$PIDFILE" ] || die "the outage timer did not start (no $PIDFILE); nothing changed"
  local pid; pid="$(timer_info)"; pid="${pid%% *}"
  ensure_chain
  ipt -I "$CHAIN" 1 "${OUTAGE_RULE[@]}" || { outage_off; die "cannot add the outage rule"; }
  log "outage on: all non-loopback traffic dropped for $secs s, until $(date -u -d "@$end" +%Y-%m-%dT%H:%M:%SZ) (timer pid $pid)"
}

outage_status() {
  local info pid end
  info="$(timer_info)"; pid="${info%% *}"; end="${info##* }"
  if outage_active; then
    if [[ $end =~ ^[0-9]+$ ]]; then
      log "outage: on until $(date -u -d "@$end" +%Y-%m-%dT%H:%M:%SZ) ($(( end - $(date +%s) )) s left, timer pid $pid$(kill -0 "$pid" 2>/dev/null || echo ', NOT RUNNING'))"
    else
      log "outage: on, NO TIMER (run 'outage off' or 'clear')"
    fi
  else
    log "outage: off"
  fi
}

# --------------------------------------------------------------------------- main

cmd=${1:-}
[ -n "$cmd" ] || usage
if [ "$DRY" = 0 ] && [ "$(id -u)" != 0 ]; then die "must run as root (sudo -n $0 …), or use --dry-run"; fi
if [ "$DRY" = 0 ] && ! command -v iptables >/dev/null; then die "iptables not found"; fi

case "$cmd" in
  on|off)
    [ $# -eq 3 ] || usage
    flow_rules "$2" "$3"
    if [ "$cmd" = on ]; then
      ensure_chain
      exists -C "$CHAIN" "${OUT[@]}" || ipt -A "$CHAIN" "${OUT[@]}" || die "cannot add the outgoing rule"
      exists -C "$CHAIN" "${IN[@]}" || ipt -A "$CHAIN" "${IN[@]}" || die "cannot add the incoming rule"
      log "on: flow $LIP:$LPORT <-> $RIP:$RPORT is dropped in both directions"
    else
      n=$(( $(delete_rule "${OUT[@]}") + $(delete_rule "${IN[@]}") ))
      log "off: flow $LIP:$LPORT <-> $RIP:$RPORT, $n rule(s) removed"
    fi
    ;;
  on-many|off-many)
    [ $# -ge 2 ] || usage
    shift
    for f in "$@"; do flow_pair "$f"; flow_rules "$L" "$R"; done   # validate everything before touching anything
    if [ "$cmd" = on-many ]; then
      ensure_chain
      # One transaction: the flows go silent together. No chain declaration in the input (with --noflush that would
      # flush an existing user chain); rules that already exist are left out.
      input="*filter"$'\n'
      for f in "$@"; do
        flow_pair "$f"; flow_rules "$L" "$R"
        exists -C "$CHAIN" "${OUT[@]}" || input+="-A $CHAIN ${OUT[*]}"$'\n'
        exists -C "$CHAIN" "${IN[@]}" || input+="-A $CHAIN ${IN[*]}"$'\n'
      done
      input+="COMMIT"
      if [ "$DRY" = 1 ]; then
        echo "DRY-RUN: iptables-restore --noflush <<EOF"; echo "$input"; echo "EOF"
      else
        log "iptables-restore --noflush: $(( $(grep -c '^-A' <<<"$input") )) rule(s)"
        iptables-restore -w --noflush <<<"$input" || die "iptables-restore failed (nothing applied)"
      fi
      log "on-many: $# flow(s) dropped in both directions: $*"
    else
      n=0
      for f in "$@"; do
        flow_pair "$f"; flow_rules "$L" "$R"
        n=$(( n + $(delete_rule "${OUT[@]}") + $(delete_rule "${IN[@]}") ))
      done
      log "off-many: $# flow(s), $n rule(s) removed: $*"
    fi
    ;;
  outage)
    case "${2:-}" in
      on)
        [ $# -eq 4 ] && [ "$3" = "--auto-off" ] || die "usage: outage on --auto-off <seconds> (mandatory, 1-$MAX_OUTAGE)"
        outage_on "$4"
        ;;
      off)
        [ $# -eq 2 ] || usage
        outage_off
        ;;
      *) usage ;;
    esac
    ;;
  clear)
    [ $# -eq 1 ] || usage
    stop_timer
    if [ "$DRY" = 1 ] || exists -nL "$CHAIN" >/dev/null; then ipt -F "$CHAIN" || die "cannot flush $CHAIN"; fi
    log "clear: chain $CHAIN emptied, no outage"
    ;;
  status)
    [ $# -eq 1 ] || usage
    if [ "$DRY" = 1 ]; then ipt -nvL "$CHAIN"
    elif exists -nL "$CHAIN" >/dev/null; then
      iptables -w -nvL "$CHAIN"
      log "status: $(( $(iptables -w -S "$CHAIN" | grep -c '^-A') )) rule(s) in $CHAIN"
    else log "status: chain $CHAIN does not exist (no cuts)"; fi
    outage_status
    ;;
  *)
    usage
    ;;
esac
exit 0
