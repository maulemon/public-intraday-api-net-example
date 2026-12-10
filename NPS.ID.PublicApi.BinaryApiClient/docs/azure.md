# Binary API client: running in Azure

The headless client in Azure Container Apps and the `binapi-az.sh` commands.

## Running in Azure

The same client runs headless in Azure Container Apps (`ca-binapi-mt`, `ca-binapi-prod`, stopped unless started: `runningStatus` Stopped via the stop API, scale fixed at 1/1; proof: `replica list` empty),
with BPMD + STOMP market data only: `Trading:Enabled=false`. **Never trade there.** Everything goes through
`deploy/azure/binapi-az.sh` (Git Bash; code and Bicep in `deploy/azure/`, see its README).

| Command | Effect |
|---|---|
| `binapi-az.sh status <mt\|prod>` | `runningStatus`, replicas, image, `stopAt`; then the client's `status` when it runs |
| `binapi-az.sh bapi <env> <bapi.sh args…>` | same arguments, output (stdout body, `STATUS:<code>` on stderr) and exit codes (0/1/2) as `bapi.sh`, over the share `control-<env>`. `run <file>` sends the content. `evidence` is refused: pull, then `extract_evidence.py`. Trading lines in `exec` or a script are refused |
| `binapi-az.sh id <env>` | the app's resource id only (read-only; the PowerShell status script uses it) |
| `binapi-az.sh logs <env> [--follow]` | console output of the replica |
| `binapi-az.sh pull <env> [session\|latest] [pattern]` | downloads the recording from Blob (default `latest`, all files) |
| `binapi-az.sh start <env> [days=N\|minutes=N]` | **needs Mau's go.** `stopAt` tag (UTC, default 7 days), then the start API. A job stops the app after `stopAt` (checked hourly at :07). `prod` refuses while its hosts are `TODO-D-PRODURL` |
| `binapi-az.sh stop <env>` | stop API, waits for Stopped and an empty `replica list`, removes `stopAt`; always allowed |
| `binapi-az.sh deploy [--infra-only] [--what-if-only]`, `build` | **need Mau's go.** Both refuse while an app runs (`runningStatus` not Stopped, or a replica) and always end with the apps stopped (a create or update may start them); `build` also with uncommitted changes (image tag = commit) |

On Windows, `deploy/azure/Start-BinApi.ps1`, `Stop-BinApi.ps1` and `Get-BinApiStatus.ps1` wrap `start`, `stop` and `status` (same rules).

**`bapi` notes**
- A call takes about 20-35 s per call (measured 19-36 s; each az CLI start costs 2-4 s on Windows; the limit is 60 s): batch steps with `run`. `BINAPI_TIMING=1` prints the total.
- `exec mark` replies `sent: []`: marks are recorded, not sent.
- `file=` is refused: send the content with `run <file>`.

**Approval (A24):** `deploy`, `build` and `start` change Azure and cost money: only with Mau's explicit go. `stop`,
`status`, `logs`, `pull` and non-trading `bapi` are always allowed.

**Two users per environment** (BPMD and STOMP). In `mt` they are the same two users as the local client's: **no local
client with those users while `ca-binapi-mt` runs** (one session per user per endpoint, shared login budget).

**Configuration layers (A34):** the image holds `appsettings.unattended.example.json` ([operations](operations.md): back-off, silence,
`AutoResubscribe`, `Pmd:StartupCommands` `csub` + `lvsub 8 9 10 11`, `Stomp:StartupCommands`); the Bicep sets only the
Azure deltas as `BinaryApi__…` env vars (folders, rotation, upload, credentials from Key Vault, prod hosts). Nobody
types subscriptions: the startup commands run on the first `connected` ([commands](commands.md)). Check `startup.commands` `done`.

**Limits and behaviour**
- `build` uploads a `git archive HEAD` export: committed code only.
- The auto-stop job acts at the first hourly :07 run after `stopAt`, so up to about 1 h late (S9: `stopAt` 12:03:45, the job ran 12:07-12:08, Stopped at 12:09).
- `startup.commands` may already be gone from memory and from the local disk (uploaded, then deleted): use `pull` and grep, or `logs`.
- `events` with `source=disk` reads the container's local disk, which holds only the segments not yet uploaded
  (`DeleteLocalAfterUpload`): older ranges are missing. For history, `pull`.
- A STOMP login that keeps failing gives up after 10 attempts (`connection.given-up`), by design; restart with
  `binapi-az.sh bapi <env> exec conn stomp resume`.
- Upload state: `status` `upload` (`lagSeconds`, `errors`). A new process is a new session; the last ≤ 10 s of a killed one are lost.

**`pull` pattern:** a glob on the path inside the session folder (default `*` = everything; e.g. `pmd-*.gz`, `schema/*`); `*.gz` files come in one fast batch, other files one by one; an existing file is overwritten; a failed listing or no match is an error.

**Cache layout:** `pull` writes to `${BINAPI_CACHE:-D:/TestFolder/binary-api-azure}/env=<env>/host=azure/session=<s>/`
(`pmd-*.ndjson.gz`, `stomp-*.ndjson.gz`, `console.log`, `session.json`, `schema/`). The bundled tools read it:
`python3 extract_evidence.py <that folder> <out> <ID> --mark`, `session_report.py <that folder> --npq`, and the DuckDB
query `deploy/azure/queries/npq8_revision_gaps.sql` (revision gaps per area).

**Laptop opt-in upload (A21):** the local client can upload to the same storage with `Recording:Upload` (`Enabled`,
`AccountUrl`, `Prefix` = `env=test/host=maulaptop`; `CompressClosedSegments` must be off; `az login` supplies the
credential). Off unless configured.
