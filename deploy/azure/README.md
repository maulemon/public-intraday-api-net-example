# Binary API client in Azure (PDDEV-11114)

`binapi-az.sh` operates the two Container Apps `ca-binapi-mt` and `ca-binapi-prod` (resource group
`rsg-euwe-np-binary-poc`). Run it from Git Bash; it needs `az` (logged in), `python`, `git`. Usage: see the header of
the script, and the agent guide `NPS.ID.PublicApi.BinaryApiClient/AGENTS.md` section 15 (rules, approvals, cache layout).

- Infra: `main.bicep`, `modules/`, `main.parameters.json`. First deploy in two steps: `deploy --infra-only`, set the
  Key Vault secrets, then `deploy`. `deploy` keeps each app's current image (it reads it and passes `-p image=`); it
  refuses while an app runs and ends by stopping the apps. Stopped = `runningStatus` Stopped through the stop/start API
  (scale is a fixed 1/1); proof: `replica list` empty.
- `bapi <env> ...` reuses the repo's `bapi.sh` request building (`BAPI_PRINT_REQUEST=1`), so the arguments are the same.
  It writes `requests/<id>.tmp` on the share `control-<env>`, copies it server-side to `<id>.json`, deletes the `.tmp`.
  **Q3 is unproven:** whether that copy is atomic for the client's poll is first tested in S7.

`pull <env> [session|latest] [pattern]`: the pattern is a glob on the path inside the session folder (default `*`; e.g. `pmd-*.gz`, `schema/*`). `*.gz` files are fetched in one batch, the rest blob by blob (directory blobs skipped); files are overwritten; a failed list or no match fails.

## PowerShell wrappers (Windows)

Thin wrappers that call `binapi-az.sh` through Git Bash (all guards stay in the script; they pass its exit code on):
`Start-BinApi.ps1 -Env mt|prod [-Days N | -Minutes N]` (default 1 day; then `status`; supports `-WhatIf`; needs Mau's go),
`Stop-BinApi.ps1 -Env mt|prod|all` (`-WhatIf` too), `Get-BinApiStatus.ps1 [-Env mt|prod|all]` (status plus CPU, memory and
restarts of the last 30 minutes next to the configured limits; read-only). Shared helper: `BinApi-Common.ps1`.

## Queries (`queries/`)

`npq8_revision_gaps.sql`: revision +1 / gap / not increasing per area, straight from the pulled `pmd-*.ndjson(.gz)`.
Needs DuckDB (`pip install duckdb`, or the CLI). The session folder is the variable `session`:

```bash
duckdb -c "SET VARIABLE session='D:/TestFolder/binary-api-azure/env=mt/host=azure/session=<s>'" -f deploy/azure/queries/npq8_revision_gaps.sql
```

The numbers equal the NPQ8 row of `session_report.py --npq` (same keys and rules). Compact recordings are not covered.
