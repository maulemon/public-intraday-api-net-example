#!/bin/bash
# Client for the Binary API client's file-based control API (copied into the control folder on startup).
# Usage: bapi.sh exec <console command line ...>        e.g. bapi.sh exec lvsub 10 11
#        bapi.sh <command> [key=value ...]               e.g. bapi.sh events after=120 type=local_view wait=10
#        commands: help | status | exec | events | localview | checks | contracts | orders | configuration
# Prints responses/<id>.out to stdout and STATUS:<code> to stderr. Exit 0 on 2xx, 1 on other codes, 2 on timeout.
# Folder: $BINARY_API_CONTROL_DIR or the directory of this script.
D="${BINARY_API_CONTROL_DIR:-$(cd "$(dirname "$0")" && pwd)}"; id="r$(date +%s%N)"
PY=""; for p in python3 python; do "$p" -c '' 2>/dev/null && { PY="$p"; break; }; done
[ -n "$PY" ] || { echo "python3/python not found" >&2; exit 1; }
[ $# -ge 1 ] || { sed -n '2,7p' "$0" >&2; exit 1; }

j=$("$PY" - "$@" <<'EOF'
import json, sys
args = sys.argv[1:]
cmd, rest = args[0], args[1:]
req = {"command": cmd}
if cmd == "exec":
    req["line"] = " ".join(rest)
else:
    for kv in rest:
        k, sep, v = kv.partition("=")
        if not sep:
            sys.exit(f"expected key=value, got '{kv}'")
        req[k] = v
print(json.dumps(req))
EOF
) || exit 1

# Wait budget: 30 s plus any server-side 'wait=' the request asks for.
wait=$(printf '%s\n' "$@" | sed -n 's/^wait=\([0-9]*\).*/\1/p' | head -1)
deadline=$(( $(date +%s) + 30 + ${wait:-0} ))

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
