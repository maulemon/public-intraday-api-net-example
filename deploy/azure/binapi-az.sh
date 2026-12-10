#!/bin/bash
# Operate the Binary API client hosted in Azure Container Apps (PDDEV-11114). Run from Git Bash; needs az, python, git.
#   binapi-az.sh deploy [--infra-only] [--what-if-only]   Bicep what-if, then deploy (keeps each app's current image)
#   binapi-az.sh build                                    az acr build + point both apps at the new image
#   binapi-az.sh start <mt|prod> [days=N|minutes=N]       stopAt tag, then the start API (default days=7)
#   binapi-az.sh stop <mt|prod>                           stop API, wait until Stopped, remove stopAt
#   binapi-az.sh status <mt|prod>                         runningStatus, replicas, image, stopAt, then the client's own status
#   binapi-az.sh id <mt|prod>                             the app's resource id only (read-only)
#   binapi-az.sh logs <mt|prod> [--follow]
#   binapi-az.sh bapi <mt|prod> <bapi.sh arguments...>    same arguments, output and exit codes as bapi.sh
#   binapi-az.sh pull <mt|prod> [session|latest] [file-pattern]
# deploy, build and start change Azure: only with Mau's go (NPS.ID.PublicApi.BinaryApiClient/docs/azure.md). Never trades (A33).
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
exists() { local n; n=$(az_ containerapp list -g "$RG" --query "[?name=='$(app "$1")'] | length(@)" -o tsv) || die "az containerapp list failed"; [ "$n" = 1 ]; }
# "app does not exist" = ResourceNotFound / ResourceGroupNotFound that names ca-binapi-<env>; nothing else counts. $1 env, $2 text.
not_found() { grep -qE "ResourceNotFound|ResourceGroupNotFound" <<<"$2" && grep -q "$(app "$1")" <<<"$2"; }
need_app() { exists "$1" || die "$(app "$1") is not deployed yet (run: binapi-az.sh deploy)"; }
# $1 env, $2 JMESPath on the app; prints tsv
show() { az_ containerapp show -n "$(app "$1")" -g "$RG" --query "$2" -o tsv; }
# Like show, but a missing app or a failed read dies with a clear message (one az call, no separate existence check).
read_app() {
  local out
  out=$(show "$1" "$2" 2>&1) || {
    if not_found "$1" "$out"; then die "$(app "$1") is not deployed yet (run: binapi-az.sh deploy)"; fi
    die "cannot read $(app "$1"): $out"
  }
  tr -d '' <<<"$out"
}

# Stopped = runningStatus Stopped (stop API; scale is a constant 1/1, Q-S7-3); proof = empty replica list.
rstatus() { show "$1" properties.runningStatus; }
nrep() { az_ containerapp replica list -n "$(app "$1")" -g "$RG" --query 'length(@)' -o tsv; }
# $1 env, $2 start|stop, $3 app id (optional). Prints a short result; returns az's status.
app_post() {
  local id=${3:-} r rc=0
  [ -n "$id" ] || id=$(show "$1" id) || { echo "[$2] cannot read the id of $(app "$1")" >&2; return 1; }
  r=$(az_ rest --method post --url "https://management.azure.com$id/$2?api-version=2024-03-01" -o json 2>&1) || rc=$?
  echo "[$2] POST $2 $(app "$1"): $([ $rc = 0 ] && echo ok || echo "failed: ${r:0:200}")"; return $rc
}
# Needs two readings of Stopped + 0 replicas, BINAPI_CONFIRM s (10) apart; BINAPI_POLL s (5) between others.
# $2 = 1: re-send the stop POST on every poll that does not read Stopped. $3 = polls (default 40, about 3 min).
wait_stopped() {
  local i good=0 rs n last=none
  for i in $(seq "${3:-40}"); do
    rs=$(rstatus "$1") || rs=error; n=$(nrep "$1") || n=error; last="$rs/$n"
    if [[ "$last" == Stopped/0 ]]; then
      good=$((good+1)); [ "$good" -ge 2 ] && return 0; sleep "${BINAPI_CONFIRM:-10}"
    else
      good=0; [ "${2:-0}" != 1 ] || app_post "$1" stop >&2 || true
      sleep "${BINAPI_POLL:-5}"
    fi
  done
  echo "binapi-az: $(app "$1") did not reach Stopped with 0 replicas in time (last reading $last)" >&2; return 1
}
# POST stop first (a read may be stale), then verify; the POST is repeated while the app does not read Stopped.
post_stop_wait() { app_post "$1" stop "${2:-}" >&2 || true; wait_stopped "$1" 1 "${3:-40}"; }
# Always POST. An app that does not exist is fine; any other error is loud (return 1). The id read is tried 3 times.
force_stop() {
  local id i
  for i in 1 2 3; do
    if id=$(show "$1" id 2>&1); then post_stop_wait "$1" "$id" 120; return; fi
    if not_found "$1" "$id"; then return 0; fi
    [ "$i" = 3 ] || sleep "${BINAPI_RETRY:-5}"
  done
  echo "binapi-az: cannot read $(app "$1"): $id" >&2; return 1
}
stop_all() { local e rc=0; for e in mt prod; do force_stop "$e" || rc=1; done; return $rc; }

# An Azure operation outlives a Ctrl-C of the local az client and may still start an app: 0 while one is running.
# GUARD_DEPLOY = deployment name (deploy), GUARD_APPS = envs whose provisioningState is checked (build).
op_busy() {
  local st="" e
  if [ -n "${GUARD_DEPLOY:-}" ]; then
    # a failed read counts as busy; only an explicit DeploymentNotFound means there is nothing to wait for
    if st=$(az_ deployment group show -g "$RG" -n "$GUARD_DEPLOY" --query properties.provisioningState -o tsv 2>&1); then
      [[ "$st" == Running || "$st" == Accepted ]] && return 0
    else [[ "$st" == *DeploymentNotFound* ]] || return 0; fi
  fi
  for e in ${GUARD_APPS:-}; do
    if st=$(show "$e" properties.provisioningState 2>&1); then [[ "$st" == InProgress ]] && return 0
    else not_found "$e" "$st" || return 0; fi
  done
  return 1
}
await_ops() {   # capped by GUARD_CAP seconds; a second Ctrl-C (WAIT_ABORT) skips the wait
  op_busy || return 0
  echo "waiting for the Azure operation to finish before stopping the apps (Ctrl-C again to abort the wait; then run binapi-az.sh status <env> and stop <env>)" >&2
  local until=$(( $(date +%s) + ${GUARD_CAP:-600} ))
  while [ "$WAIT_ABORT" = 0 ] && [ "$(date +%s)" -lt "$until" ] && op_busy; do sleep "${BINAPI_POLL:-5}" & wait $!; done
  if [ "$WAIT_ABORT" = 1 ] || op_busy; then
    echo "binapi-az: did not wait for the operation to finish; run binapi-az.sh status <env> and stop <env> afterwards" >&2
  fi
}
guard_exit() {
  local rc=$?
  trap - EXIT; trap 'WAIT_ABORT=1' INT TERM HUP; set +e
  await_ops
  trap '' INT TERM HUP
  [ -z "$GUARD_DIR" ] || rm -rf "$GUARD_DIR"
  stop_all || { [ "$rc" != 0 ] || rc=1; }
  exit $rc
}
# Arm after the first mutating call: on every exit (success, failure, Ctrl-C, TERM) wait for the in-flight operation,
# remove $1 (temp dir, optional) and stop both apps; the original exit code is kept.
WAIT_ABORT=0
guard_stop() {
  GUARD_DIR=${1:-}
  trap guard_exit EXIT; trap 'exit 130' INT; trap 'exit 143' TERM; trap 'exit 129' HUP
}

# Q7: a re-deploy or image change must never meet a running app (a create or update may start it, so they end with stop).
refuse_if_running() {
  local e rs n
  for e in mt prod; do
    exists "$e" || continue
    rs=$(rstatus "$e"); n=$(nrep "$e")
    [[ "$rs" == Stopped && "$n" == 0 ]] || die "$(app "$e") is running (runningStatus=$rs replicas=$n); run: binapi-az.sh stop $e"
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
  GUARD_DEPLOY="binapi-$(date -u +%Y%m%d-%H%M%S)" GUARD_CAP=900
  guard_stop   # a create or PUT may start an app: whatever happens next, both apps end up stopped
  az_ deployment group create "${p[@]}" -n "$GUARD_DEPLOY" -o none
  echo "[deploy] create done; stopping the apps"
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
  GUARD_APPS="mt prod" GUARD_CAP=600
  guard_stop "$x"   # merges the temp-dir cleanup; an update makes a new revision, which may start the app
  local e out
  for e in mt prod; do
    if ! out=$(az_ containerapp update -n "$(app "$e")" -g "$RG" --image "$ACR.azurecr.io/binapi-client:$tag" -o none 2>&1); then
      if not_found "$e" "$out"; then echo "[build] $(app "$e") not deployed, skipped"; continue; fi
      echo "$out" >&2; exit 1
    fi
    echo "[build] $(app "$e") -> binapi-client:$tag"
  done
  echo "[build] done; stopping the apps"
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
  MSYS_NO_PATHCONV=1 az_ tag update --resource-id "$id" --operation Merge --tags "stopAt=$stop" -o none   # Merge keeps the other tags
  local i rs=""
  [[ "$(rstatus "$e")" == Running ]] || app_post "$e" start "$id"
  for i in $(seq 36); do
    rs=$(rstatus "$e") || rs=error
    [ "$rs" != Running ] || { echo "[start] $(app "$e") Running, stopAt=$stop"; return 0; }
    sleep "${BINAPI_POLL:-5}"
  done
  die "$(app "$e") is $rs, not Running after ~3 min; the stopAt tag ($stop) stays set, so the job still stops it"
}

cmd_stop() {
  local e=${1:-} id; env_ok "$e"
  if ! id=$(show "$e" id 2>&1); then
    if not_found "$e" "$id"; then echo "[stop] $(app "$e") is not deployed: nothing to stop"; return 0; fi
    die "cannot read $(app "$e"): $id"
  fi
  if [[ "$(rstatus "$e")" == Stopped ]]; then wait_stopped "$e" || exit 1; else post_stop_wait "$e" "$id" || exit 1; fi
  local t; t=$(show "$e" tags.stopAt)
  [[ -z "$t" || "$t" == None ]] || MSYS_NO_PATHCONV=1 az_ tag update --resource-id "$id" --operation Delete --tags stopAt -o none     || die "$(app "$e") is Stopped but removing the stopAt tag failed; remove it by hand"
  echo "[stop] $(app "$e") Stopped, 0 replicas"
}

cmd_status() {
  local e=${1:-}; env_ok "$e"
  local out v n
  out=$(read_app "$e" '[properties.runningStatus, properties.template.containers[0].image, tags.stopAt]')   # dies on a missing app
  mapfile -t v <<<"$out"
  n=$(nrep "$e")
  echo "app=$(app "$e") runningStatus=${v[0]} replicas=$n"
  echo "image=${v[1]}"
  echo "stopAt=${v[2]/None/}"
  if [[ "${v[0]}" != Stopped && "$n" != 0 ]]; then cmd_bapi "$e" status; fi
}

cmd_id() { local e=${1:-}; env_ok "$e"; read_app "$e" id; }

cmd_logs() {
  local e=${1:-} f=(); env_ok "$e"; need_app "$e"
  [ "${2:-}" != --follow ] || f=(--follow)
  az_ containerapp logs show -n "$(app "$e")" -g "$RG" --type console --tail 100 "${f[@]}"
}

# A33: never trade from Azure (docs/commands.md, the trading list). $1 = text; $2 = "script": scenario text, where
# ${name} is replaced from the name=value arguments (rest of "$@") the way ScenarioRunner does, one pass.
refuse_trading() {
  local line re='^[[:space:]]*(exec[[:space:]]+)?(order|batch|cross|modify|deac|badorder|badmodify|trading|oersub|oerunsub|ptsub|ptunsub|cfgsub|cfgunsub|tlsub|tlunsub|(conn|send|hb)[[:space:]]+trd|net[[:space:]]+cut[[:space:]].*trd)([[:space:]]|$)'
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
# Q3 (S7): <id>.tmp is uploaded, copied server-side to <id>.json (the client only claims *.json), then deleted. The copy is
# synchronous ("status":"success") and the client claims the .json within about 1 s.
# BINAPI_TIMING=1 prints the total ms on stderr.
cmd_bapi() {
  local e=${1:-}; env_ok "$e"; shift; [ $# -ge 1 ] || die "usage: bapi <mt|prod> <bapi.sh arguments>"
  [ "$1" != evidence ] || die "evidence runs on the recording: pull, then extract_evidence.py (NPS.ID.PublicApi.BinaryApiClient/docs/azure.md)"
  if [ "$1" = exec ]; then refuse_trading "${*:2}" line; fi
  if [ "$1" = run ]; then   # send the script content, not a path the Azure client cannot read
    local a; for a in "$@"; do [[ "$a" != file=* ]] || die "use 'run <file>' (the content is checked and sent); file= is refused"; done
    if [ $# -ge 2 ] && [[ "$2" != *=* ]]; then
      [ -f "$2" ] || die "no such file: $2"
      local f=$2; shift 2; set -- run "script=$(cat "$f")" "$@"
    fi
    for a in "$@"; do [[ "$a" == script=* ]] && refuse_trading "${a#script=}" script "$@"; done
  fi
  local out j budget id t0; t0=$(date +%s%N)
  out=$(BAPI_PRINT_REQUEST=1 bash "$BAPI" "$@") || exit 1
  j=$(sed -n 1p <<<"$out"); budget=$(sed -n 2p <<<"$out")
  id="r$(date +%s%N)"; TMPD=$(mktemp -d); trap 'rc=$?; cd /; rm -rf "$TMPD" 2>/dev/null || true; exit $rc' EXIT; cd "$TMPD"
  printf '%s\n' "$j" >"$id.tmp"
  local s=(--account-name "$ST" --share-name "control-$e" --auth-mode login --enable-file-backup-request-intent)
  # best effort: never leave an unclaimed request that a later start would run unattended
  drop() { az_ storage file delete "${s[@]}" --path "requests/$id.json" -o none 2>/dev/null || true
           az_ storage file delete "${s[@]}" --path "requests/$id.tmp" -o none 2>/dev/null || true
           echo "binapi-az: removed the unclaimed request" >&2; }
  trap 'drop; exit 130' INT; trap 'drop; exit 143' TERM; trap 'drop; exit 129' HUP   # Ctrl-C / SIGTERM must not leave a request behind
  az_ storage file upload "${s[@]}" --path "requests/$id.tmp" --source "$id.tmp" -o none || { drop; exit 1; }
  local cp cst
  cp=$(az_ storage file copy start --account-name "$ST" --auth-mode login --enable-file-backup-request-intent \
         --destination-share "control-$e" --destination-path "requests/$id.json" \
         --source-share "control-$e" --source-path "requests/$id.tmp" -o json) \
    || { drop; die "copy start refused (ledger Q3: atomic placement unproven); no request was sent"; }
  [ -z "${BINAPI_TIMING:-}" ] || echo "copy-start response: $(tr -s ' \n' ' ' <<<"$cp")" >&2
  cst=$(sed -n 's/.*"status": *"\([A-Za-z]*\)".*/\1/p' <<<"$cp")   # Q3: copy start answers {"status":"success",...}
  local n=0
  while [ "$cst" != success ]; do
    # the client may already have claimed the .json (.work/.done), so a missing .json is not a failure
    if [ -n "$(az_ storage file list "${s[@]}" --path requests --prefix "$id.json" --query '[].name' -o tsv 2>/dev/null)" ]; then break; fi
    [[ "$cst" == failed || "$cst" == aborted || $n -ge 8 ]] && { drop; die "copy to requests/$id.json did not succeed (status '${cst:-unknown}', ledger Q3); the request was not placed"; }
    sleep 0.5; n=$((n+1))
    cst=$(az_ storage file show "${s[@]}" --path "requests/$id.json" --query properties.copy.status -o tsv 2>/dev/null || true)
  done
  local deadline=$(( $(date +%s) + budget )) code
  while [ "$(date +%s)" -le "$deadline" ]; do
    rm -f "$id.status"   # not found = still pending
    if az_ storage file download "${s[@]}" --path "responses/$id.status" --dest . --no-progress -o none 2>/dev/null && [ -s "$id.status" ]; then
      az_ storage file download "${s[@]}" --path "responses/$id.out" --dest . --no-progress -o none         || { echo "binapi-az: response $id.status exists but $id.out could not be downloaded" >&2; exit 1; }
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
    s=$(MSYS_NO_PATHCONV=1 az_ storage blob list "${b[@]}" -c recordings --prefix "env=$e/host=azure/session=" --delimiter / --query '[].name' -o tsv \
        | tr -d '\r' | sed 's|/$||; s|.*session=||' | sort | tail -1)
    [ -n "$s" ] || die "no sessions under env=$e/host=azure"
  fi
  mkdir -p "$CACHE"
  local pre="env=$e/host=azure/session=$s/" names name rel bp="" n=0 sel=()
  echo "[pull] session=$s pattern=$pat -> $CACHE/$pre"
  # --include m: the HNS account also lists directory blobs (hdi_isfolder, size 0); they cannot be downloaded as files
  names=$(az_ storage blob list "${b[@]}" -c recordings --prefix "$pre" --include m --query "[?metadata.hdi_isfolder!='true'].name" -o tsv) \
    || die "listing $pre failed (login, network or role?)"
  while IFS= read -r name; do
    name=${name%$'\r'}; [ -n "$name" ] || continue
    rel=${name#"$pre"}; [[ "$rel" == $pat ]] && sel+=("$name")
  done <<<"$names"
  [ "${#sel[@]}" -gt 0 ] || die "no files match '$pat' under $pre"
  # *.gz files in one download-batch call (fast); everything else blob by blob (about 7 s each)
  if [[ "$pat" == '*' ]]; then bp='*.gz'; elif [[ "$pat" == *.gz ]]; then bp=$pat; fi
  if [ -n "$bp" ]; then
    az_ storage blob download-batch "${b[@]}" -s recordings -d "$CACHE" --pattern "$pre$bp" --overwrite --no-progress -o none
  fi
  for name in "${sel[@]}"; do
    [[ -n "$bp" && "$name" == *.gz ]] && { n=$((n+1)); continue; }
    mkdir -p "$(dirname "$CACHE/$name")"
    az_ storage blob download "${b[@]}" -c recordings -n "$name" -f "$CACHE/$name" --no-progress -o none
    n=$((n+1))
  done
  echo "[pull] $n files"
}

c=${1:-}; [ $# -ge 1 ] || { sed -n '2,10p' "$0" >&2; exit 1; }; shift
case "$c" in
  deploy|build|start|stop|status|id|logs|bapi|pull) "cmd_$c" "$@";;
  *) sed -n '2,10p' "$0" >&2; exit 1;;
esac
