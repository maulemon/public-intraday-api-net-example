#!/bin/bash
# Client for the Binary API client's file-based control API (copied into the control folder on startup).
# Usage: bapi.sh exec <console command line ...>        e.g. bapi.sh exec lvsub 10 11
#        bapi.sh <command> [key=value ...]               e.g. bapi.sh events after=120 type=local_view wait=10
#        bapi.sh run <file.scn> [name=value ...]         run a scenario script (waits up to timeout=, default 3600 s)
#        bapi.sh evidence <ID> [out=<dir>] [delta-cap=N] export evidence for the scenario marked <ID> start/end
#        commands: help status exec events localview rates checks contracts orders configuration run bronze export-replay
# Prints responses/<id>.out to stdout and STATUS:<code> to stderr. Exit 0 on 2xx, 1 on other codes, 2 on timeout.
# Folder: $BINARY_API_CONTROL_DIR or the directory of this script.
D="${BINARY_API_CONTROL_DIR:-$(cd "$(dirname "$0")" && pwd)}"; id="r$(date +%s%N)"
PY=""; for p in python3 python; do "$p" -c '' 2>/dev/null && { PY="$p"; break; }; done
[ -n "$PY" ] || { echo "python3/python not found" >&2; exit 1; }
[ $# -ge 1 ] || { sed -n '2,9p' "$0" >&2; exit 1; }

# evidence <ID>: find the session folder via 'status', then run extract_evidence.py on the recording (read-only).
if [ "$1" = "evidence" ]; then
  [ $# -ge 2 ] || { echo "usage: bapi.sh evidence <ID> [out=<dir>] [delta-cap=N]" >&2; exit 1; }
  sid="$2"; shift 2; out="$D/evidence"; cap=30
  for kv in "$@"; do case "$kv" in out=*) out="${kv#out=}";; delta-cap=*) cap="${kv#delta-cap=}";; esac; done
  session=$("$0" status 2>/dev/null | "$PY" -c 'import json,sys; print(json.load(sys.stdin)["sessionDirectory"] or "")') \
    || { echo "status failed: client not running?" >&2; exit 2; }
  [ -n "$session" ] || { echo "recording disabled" >&2; exit 1; }
  "$PY" -I "$D/extract_evidence.py" "$session" "$out" "$sid" --mark --delta-cap "$cap"
  exit $?
fi

j=$("$PY" - "$@" <<'EOF'
import json, os, sys
args = sys.argv[1:]
cmd, rest = args[0], args[1:]
req = {"command": cmd}
if cmd == "exec":
    req["line"] = " ".join(rest)
else:
    if cmd == "run" and rest and "=" not in rest[0]:
        req["file"] = os.path.abspath(rest[0]); rest = rest[1:]
    for kv in rest:
        k, sep, v = kv.partition("=")
        if not sep:
            sys.exit(f"expected key=value, got '{kv}'")
        req[k] = v
print(json.dumps(req))
EOF
) || exit 1

# Wait budget: 30 s plus any server-side 'wait=' the request asks for; 'run' waits up to timeout= (default 3600 s).
wait=$(printf '%s\n' "$@" | sed -n 's/^wait=\([0-9]*\).*/\1/p' | head -1)
if [ "$1" = "run" ]; then
  wait=$(printf '%s\n' "$@" | sed -n 's/^timeout=\([0-9]*\).*/\1/p' | head -1); wait=${wait:-3600}
fi
deadline=$(( $(date +%s) + 30 + ${wait:-0} ))
# BAPI_PRINT_REQUEST=1: print the request JSON and the wait budget (s), send nothing (deploy/azure/binapi-az.sh).
[ -z "${BAPI_PRINT_REQUEST:-}" ] || { echo "$j"; echo $(( 30 + ${wait:-0} )); exit 0; }

mkdir -p "$D/requests" "$D/responses"
echo "$j" > "$D/requests/$id.tmp" && mv "$D/requests/$id.tmp" "$D/requests/$id.json"
while [ "$(date +%s)" -le "$deadline" ]; do
  if [ -f "$D/responses/$id.status" ]; then
    s=$(cat "$D/responses/$id.status")
    cat "$D/responses/$id.out"; echo
    echo "STATUS:$s" >&2
    case "$s" in 2*) exit 0;; *) exit 1;; esac
  fi
  sleep 0.2
done
echo "TIMEOUT: Binary API client not running, or not watching $D?" >&2; exit 2
