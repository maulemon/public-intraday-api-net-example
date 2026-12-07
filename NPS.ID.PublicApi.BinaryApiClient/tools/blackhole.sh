#!/bin/bash
# blackhole.sh — silent network cut of ONE TCP flow (R-44), for ghost-session tests (NPQ33). Linux, run as root via sudo.
#
#   blackhole.sh [--dry-run] on  <localIp:localPort> <remoteIp:remotePort>   DROP that flow in both directions
#   blackhole.sh [--dry-run] off <localIp:localPort> <remoteIp:remotePort>   remove those rules
#   blackhole.sh [--dry-run] clear                                          remove every rule of the chain
#   blackhole.sh [--dry-run] status                                         list the chain with counters
#
# Rules live in the own chain BAPI_BLACKHOLE (created if missing). The only rules outside it are the two jumps
# "INPUT -j BAPI_BLACKHOLE" and "OUTPUT -j BAPI_BLACKHOLE", added once; nothing else is touched. New connections
# (other local ports) are unaffected. --dry-run prints the iptables commands instead of running them (no root needed).
# Arguments are validated strictly: IPv4 and port only. Every action is logged to stdout.
set -u
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
CHAIN=BAPI_BLACKHOLE
DRY=0
if [ "${1:-}" = "--dry-run" ]; then DRY=1; shift; fi

log() { echo "$(date -u +%Y-%m-%dT%H:%M:%SZ) blackhole: $*"; }
die() { log "ERROR: $*"; exit 2; }
usage() { sed -n '4,7p' "$0" | sed 's/^# \{0,1\}//'; exit 2; }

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

ensure_chain() {
  exists -nL "$CHAIN" >/dev/null || ipt -N "$CHAIN" || die "cannot create chain $CHAIN"
  exists -C INPUT -j "$CHAIN" || ipt -I INPUT 1 -j "$CHAIN" || die "cannot add the INPUT jump"
  exists -C OUTPUT -j "$CHAIN" || ipt -I OUTPUT 1 -j "$CHAIN" || die "cannot add the OUTPUT jump"
}

cmd=${1:-}
[ -n "$cmd" ] || usage
if [ "$DRY" = 0 ] && [ "$(id -u)" != 0 ]; then die "must run as root (sudo -n $0 …), or use --dry-run"; fi
if [ "$DRY" = 0 ] && ! command -v iptables >/dev/null; then die "iptables not found"; fi

case "$cmd" in
  on|off)
    [ $# -eq 3 ] || usage
    endpoint "$2"; LIP=$IP; LPORT=$PORT
    endpoint "$3"; RIP=$IP; RPORT=$PORT
    OUT=(-p tcp -s "$LIP" --sport "$LPORT" -d "$RIP" --dport "$RPORT" -j DROP)
    IN=(-p tcp -s "$RIP" --sport "$RPORT" -d "$LIP" --dport "$LPORT" -j DROP)
    if [ "$cmd" = on ]; then
      ensure_chain
      exists -C "$CHAIN" "${OUT[@]}" || ipt -A "$CHAIN" "${OUT[@]}" || die "cannot add the outgoing rule"
      exists -C "$CHAIN" "${IN[@]}" || ipt -A "$CHAIN" "${IN[@]}" || die "cannot add the incoming rule"
      log "on: flow $LIP:$LPORT <-> $RIP:$RPORT is dropped in both directions"
    else
      if [ "$DRY" = 1 ]; then
        ipt -D "$CHAIN" "${OUT[@]}"; ipt -D "$CHAIN" "${IN[@]}"
      else
        n=0
        while exists -C "$CHAIN" "${OUT[@]}"; do ipt -D "$CHAIN" "${OUT[@]}" || break; n=$((n + 1)); done
        while exists -C "$CHAIN" "${IN[@]}"; do ipt -D "$CHAIN" "${IN[@]}" || break; n=$((n + 1)); done
        log "off: flow $LIP:$LPORT <-> $RIP:$RPORT, $n rule(s) removed"
      fi
    fi
    ;;
  clear)
    [ $# -eq 1 ] || usage
    if [ "$DRY" = 1 ] || exists -nL "$CHAIN" >/dev/null; then ipt -F "$CHAIN" || die "cannot flush $CHAIN"; fi
    log "clear: chain $CHAIN emptied"
    ;;
  status)
    [ $# -eq 1 ] || usage
    if [ "$DRY" = 1 ]; then ipt -nvL "$CHAIN"; exit 0; fi
    if exists -nL "$CHAIN" >/dev/null; then iptables -w -nvL "$CHAIN"; else log "status: chain $CHAIN does not exist (no cuts)"; fi
    ;;
  *)
    usage
    ;;
esac
exit 0
