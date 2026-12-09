#!/bin/bash
# Operate the Binary API client hosted in Azure Container Apps (PDDEV-11114). Run from Git Bash; needs az, python, git.
#   binapi-az.sh deploy [--infra-only] [--what-if-only]   Bicep what-if, then deploy (keeps each app's current image)
#   binapi-az.sh build                                    az acr build + point both apps at the new image
#   binapi-az.sh start <mt|prod> [days=N|minutes=N]       stopAt tag, then min = max = 1 (default days=7)
#   binapi-az.sh stop <mt|prod>                           min = max = 0, remove stopAt
#   binapi-az.sh status <mt|prod>                         replicas, image, stopAt, then the client's own status
#   binapi-az.sh logs <mt|prod> [--follow]
#   binapi-az.sh bapi <mt|prod> <bapi.sh arguments...>    same arguments, output and exit codes as bapi.sh
#   binapi-az.sh pull <mt|prod> [session|latest] [file-pattern]
# deploy, build and start change Azure: only with Mau's go (AGENTS.md section 15). Never trades (A33).
set -euo pipefail

SUB=39c00be2-0553-4124-b50b-9f29eb647dd8        # subscription of the RG
RG=rsg-euwe-np-binary-poc
ACR=acrnoeucommonpdsk
ACR_SUB=c0d662ae-e579-4a01-bb6a-7a796594cdef    # the CLI default subscription is this one: always pin
ST=stnpbinarypoc
CACHE="${BINAPI_CACHE:-D:/TestFolder/binary-api-azure}"
PLACEHOLDER_HOST=TODO-D-PRODURL
HERE="$(cd "$(dirname "$0")" && pwd)"
REPO="$(cd "$HERE/../.." && pwd)"
BAPI="$REPO/NPS.ID.PublicApi.BinaryApiClient/tools/bapi.sh"
export AZURE_EXTENSION_USE_DYNAMIC_INSTALL=yes_without_prompt

die() { echo "binapi-az: $*" >&2; exit 1; }
az_() { az "$@" --subscription "$SUB" --only-show-errors; }
app() { echo "ca-binapi-$1"; }
env_ok() { [[ "${1:-}" == mt || "${1:-}" == prod ]] || die "environment must be mt or prod"; }
exists() { [ "$(az_ containerapp list -g "$RG" --query "[?name=='$(app "$1")'] | length(@)" -o tsv)" = 1 ]; }
need_app() { exists "$1" || die "$(app "$1") is not deployed yet (run: binapi-az.sh deploy)"; }
# $1 env, $2 JMESPath on the app; prints tsv
show() { az_ containerapp show -n "$(app "$1")" -g "$RG" --query "$2" -o tsv; }

# Q7: a re-deploy or image change must never meet a running app.
refuse_if_running() {
  local e mn mx n
  for e in mt prod; do
    exists "$e" || continue
    mn=$(show "$e" properties.template.scale.minReplicas); mx=$(show "$e" properties.template.scale.maxReplicas)
    n=$(az_ containerapp replica list -n "$(app "$e")" -g "$RG" --query 'length(@)' -o tsv)
    [[ "$mn" == 0 && "$mx" == 0 && "$n" == 0 ]] || die "$(app "$e") is running or scalable (min=$mn max=$mx replicas=$n); run: binapi-az.sh stop $e"
  done
}

cmd_deploy() {
  local infra=0 only=0 a e img="" i
  for a in "$@"; do case "$a" in --infra-only) infra=1;; --what-if-only) only=1;; *) die "unknown option $a";; esac; done
  refuse_if_running
  for e in mt prod; do  # keep the deployed image; the Bicep has one image parameter for both apps
    exists "$e" || continue
    i=$(show "$e" 'properties.template.containers[0].image')
    [[ -z "$img" || "$img" == "$i" ]] || die "apps run different images ($img vs $i); the Bicep has one image parameter"
    img=$i
  done
  local p=(-g "$RG" -f main.bicep -p @main.parameters.json)
  [ -z "$img" ] || p+=(-p "image=$img")
  [ "$infra" = 0 ] || p+=(-p deployApps=false)
  cd "$HERE"
  echo "[deploy] what-if (image=${img:-<param file placeholder>}, infraOnly=$infra)"
  az_ deployment group what-if "${p[@]}"
  [ "$only" = 1 ] && return 0
  az_ deployment group create "${p[@]}" -n "binapi-$(date -u +%Y%m%d-%H%M%S)" -o none
  echo "[deploy] done"
}

cmd_build() {
  refuse_if_running
  cd "$REPO"
  [ -z "$(git status --porcelain)" ] || die "uncommitted changes; commit first (the image tag is the commit)"
  local tag; tag=$(git rev-parse --short HEAD)
  # Build from a clean export, never the working folder: the git-ignored appsettings.local.json (real credentials) stays out.
  local x; x=$(mktemp -d); trap "rm -rf '$x'" EXIT   # expanded now: $x is local and gone when the trap fires
  git archive HEAD | tar -x -C "$x"
  [ -z "$(find "$x" -name appsettings.local.json)" ] || die "appsettings.local.json is in the export; refusing to upload"
  az acr build -r "$ACR" --subscription "$ACR_SUB" --only-show-errors -t "binapi-client:$tag" \
    -f NPS.ID.PublicApi.BinaryApiClient/Dockerfile "$x"
  local e
  for e in mt prod; do
    exists "$e" || { echo "[build] $(app "$e") not deployed, skipped"; continue; }
    az_ containerapp update -n "$(app "$e")" -g "$RG" --image "$ACR.azurecr.io/binapi-client:$tag" -o none
    echo "[build] $(app "$e") -> binapi-client:$tag"
  done
}

cmd_start() {
  local e=${1:-} span=${2:-days=7} n stop id
  env_ok "$e"; need_app "$e"
  [[ "$span" =~ ^(days|minutes)=([0-9]+)$ ]] || die "expected days=N or minutes=N, got '$span'"
  n=${BASH_REMATCH[2]}
  stop=$(date -u -d "+$n ${BASH_REMATCH[1]}" +%Y-%m-%dT%H:%M:%SZ)
  if [ "$e" = prod ] && [[ "$(show prod "properties.template.containers[0].env[?name=='BinaryApi__Pmd__Host'].value | [0]")" == *"$PLACEHOLDER_HOST"* ]]; then
    die "prod hosts are still $PLACEHOLDER_HOST (D-PRODURL); refusing to start"
  fi
  id=$(show "$e" id)
  az_ tag update --resource-id "$id" --operation Merge --tags "stopAt=$stop" -o none   # Merge keeps the other tags
  az_ containerapp update -n "$(app "$e")" -g "$RG" --min-replicas 1 --max-replicas 1 -o none
  echo "[start] $(app "$e") running, stopAt=$stop"
}

cmd_stop() {
  local e=${1:-}; env_ok "$e"; need_app "$e"
  az_ containerapp update -n "$(app "$e")" -g "$RG" --min-replicas 0 --max-replicas 0 -o none
  local t; t=$(show "$e" tags.stopAt)
  [[ -z "$t" || "$t" == None ]] || az_ tag update --resource-id "$(show "$e" id)" --operation Delete --tags stopAt -o none
  echo "[stop] $(app "$e") at 0/0"
}

cmd_status() {
  local e=${1:-}; env_ok "$e"; need_app "$e"
  local mn mx n
  mn=$(show "$e" properties.template.scale.minReplicas); mx=$(show "$e" properties.template.scale.maxReplicas)
  n=$(az_ containerapp replica list -n "$(app "$e")" -g "$RG" --query 'length(@)' -o tsv)
  echo "app=$(app "$e") min=$mn max=$mx replicas=$n"
  echo "image=$(show "$e" 'properties.template.containers[0].image')"
  local t; t=$(show "$e" tags.stopAt); echo "stopAt=${t/None/}"
  if [ "$n" != 0 ]; then cmd_bapi "$e" status; fi
}

cmd_logs() {
  local e=${1:-} f=(); env_ok "$e"; need_app "$e"
  [ "${2:-}" != --follow ] || f=(--follow)
  az_ containerapp logs show -n "$(app "$e")" -g "$RG" --type console --tail 100 "${f[@]}"
}

# A33: never trade from Azure (AGENTS.md section 5 trading list). $1 = text; $2 = "script": scenario text, where
# ${name} is replaced from the name=value arguments (rest of "$@") the way ScenarioRunner does, one pass.
refuse_trading() {
  local line re='^[[:space:]]*(exec[[:space:]]+)?(order|modify|deac|badorder|badmodify|trading|oersub|oerunsub|ptsub|ptunsub|cfgsub|cfgunsub|tlsub|tlunsub|(conn|send|hb)[[:space:]]+trd|net[[:space:]]+cut[[:space:]].*trd)([[:space:]]|$)'
  local text=$1 mode=${2:-}; shift 2 || shift $#
  declare -A V=(); local kv
  for kv in "$@"; do [[ "$kv" == *=* && "${kv%%=*}" != @(command|file|script|keepGoing|timeout) ]] && V[${kv%%=*}]=${kv#*=}; done
  shopt -s nocasematch
  while IFS= read -r line; do
    line=${line%$'\r'}
    if [ "$mode" = script ]; then line=$(subst_vars "$line"); fi
    [[ "$line" =~ $re ]] && die "refused: '$line' is a trading command; the Azure client never trades (A33)"
    [[ "$mode" == script && "$line" =~ ^[[:space:]]*exec[[:space:]] && "$line" == *'${'* ]] && die "refused: '$line' has an unresolved \${name}"
  done <<<"$text"
  shopt -u nocasematch
  return 0
}
# one-pass ${name} replacement from V (unknown names stay as they are)
subst_vars() {
  local t=$1 out= m
  while [[ "$t" =~ \$\{([A-Za-z0-9_]+)\} ]]; do
    m=${BASH_REMATCH[0]}; out+=${t%%"$m"*}
    if [[ -v V[${BASH_REMATCH[1]}] ]]; then out+=${V[${BASH_REMATCH[1]}]}; else out+=$m; fi
    t=${t#*"$m"}
  done
  printf '%s' "$out$t"
}

# One bapi.sh-compatible request over the Azure Files share control-<env>. Few az calls: each costs 2-4 s (AC5).
# Q3 (unproven): <id>.tmp is uploaded, copied server-side to <id>.json (the client only claims *.json), then deleted.
# BINAPI_TIMING=1 prints the total ms on stderr.
cmd_bapi() {
  local e=${1:-}; env_ok "$e"; shift; [ $# -ge 1 ] || die "usage: bapi <mt|prod> <bapi.sh arguments>"
  [ "$1" != evidence ] || die "evidence runs on the recording: pull, then extract_evidence.py (AGENTS.md section 15)"
  if [ "$1" = exec ]; then refuse_trading "${*:2}" line; fi
  if [ "$1" = run ]; then   # send the script content, not a path the Azure client cannot read
    local a; for a in "$@"; do [[ "$a" != file=* ]] || die "use 'run <file>' (the content is checked and sent); file= is refused"; done
    if [ $# -ge 2 ] && [[ "$2" != *=* ]]; then
      [ -f "$2" ] || die "no such file: $2"
      local f=$2; shift 2; set -- run "script=$(cat "$f")" "$@"
    fi
    for a in "$@"; do [[ "$a" == script=* ]] && refuse_trading "${a#script=}" script "$@"; done
  fi
  local out j budget id tmp t0; t0=$(date +%s%N)
  out=$(BAPI_PRINT_REQUEST=1 bash "$BAPI" "$@") || exit 1
  j=$(sed -n 1p <<<"$out"); budget=$(sed -n 2p <<<"$out")
  id="r$(date +%s%N)"; tmp=$(mktemp -d); trap "rm -rf '$tmp'" EXIT; cd "$tmp"
  printf '%s\n' "$j" >"$id.tmp"
  local s=(--account-name "$ST" --share-name "control-$e" --auth-mode login --enable-file-backup-request-intent)
  # best effort: never leave an unclaimed request that a later start would run unattended
  drop() { az_ storage file delete "${s[@]}" --path "requests/$id.json" -o none 2>/dev/null || true
           az_ storage file delete "${s[@]}" --path "requests/$id.tmp" -o none 2>/dev/null || true
           echo "binapi-az: removed the unclaimed request" >&2; }
  trap 'drop; exit 130' INT; trap 'drop; exit 143' TERM   # Ctrl-C / SIGTERM must not leave a request behind
  az_ storage file upload "${s[@]}" --path "requests/$id.tmp" --source "$id.tmp" -o none || { drop; exit 1; }
  local cp cst
  cp=$(az_ storage file copy start --account-name "$ST" --auth-mode login --enable-file-backup-request-intent \
         --destination-share "control-$e" --destination-path "requests/$id.json" \
         --source-share "control-$e" --source-path "requests/$id.tmp" -o json) \
    || { drop; die "copy start refused (ledger Q3: atomic placement unproven); no request was sent"; }
  cst=$(tr -d '\n' <<<"$cp" | sed -n 's/.*"copy_status": *"\([A-Za-z]*\)".*/\1/p')
  local n=0
  while [ "$cst" != success ]; do
    [[ "$cst" == failed || "$cst" == aborted || $n -ge 8 ]] && { drop; die "copy to requests/$id.json did not succeed (status '${cst:-unknown}', ledger Q3); no request was sent"; }
    sleep 0.5; n=$((n+1))
    cst=$(az_ storage file show "${s[@]}" --path "requests/$id.json" --query properties.copy.status -o tsv 2>/dev/null || true)
  done
  local deadline=$(( $(date +%s) + budget )) code
  while [ "$(date +%s)" -le "$deadline" ]; do
    rm -f "$id.status"   # not found = still pending
    if az_ storage file download "${s[@]}" --path "responses/$id.status" --dest "$id.status" --no-progress -o none 2>/dev/null && [ -s "$id.status" ]; then
      az_ storage file download "${s[@]}" --path "responses/$id.out" --dest "$id.out" --no-progress -o none         || { echo "binapi-az: response $id.status exists but $id.out could not be downloaded" >&2; exit 1; }
      code=$(tr -d '\r\n ' <"$id.status")
      cat "$id.out"; echo
      echo "STATUS:$code" >&2
      [ -z "${BINAPI_TIMING:-}" ] || echo "timing: $(( ($(date +%s%N) - t0) / 1000000 )) ms" >&2
      az_ storage file delete "${s[@]}" --path "requests/$id.tmp" -o none >/dev/null 2>&1 || true
      case "$code" in 2*) exit 0;; *) exit 1;; esac
    fi
    sleep 0.5
  done
  drop
  [ -z "${BINAPI_TIMING:-}" ] || echo "timing: $(( ($(date +%s%N) - t0) / 1000000 )) ms" >&2
  echo "TIMEOUT: Binary API client not running, or not watching control-$e?" >&2; exit 2
}

cmd_pull() {
  local e=${1:-} s=${2:-latest} pat=${3:-*}; env_ok "$e"
  local b=(--account-name "$ST" --auth-mode login)
  if [ "$s" = latest ]; then
    s=$(az_ storage blob list "${b[@]}" -c recordings --prefix "env=$e/host=azure/session=" --delimiter / --query '[].name' -o tsv \
        | tr -d '\r' | sed 's|/$||; s|.*session=||' | sort | tail -1)
    [ -n "$s" ] || die "no sessions under env=$e/host=azure"
  fi
  mkdir -p "$CACHE"
  echo "[pull] session=$s pattern=$pat -> $CACHE/env=$e/host=azure/session=$s/"
  az_ storage blob download-batch "${b[@]}" -s recordings -d "$CACHE" --pattern "env=$e/host=azure/session=$s/$pat" --no-progress -o none
}

c=${1:-}; [ $# -ge 1 ] || { sed -n '2,10p' "$0" >&2; exit 1; }; shift
case "$c" in
  deploy|build|start|stop|status|logs|bapi|pull) "cmd_$c" "$@";;
  *) sed -n '2,10p' "$0" >&2; exit 1;;
esac
