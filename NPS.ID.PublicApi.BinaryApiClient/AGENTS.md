> **Moved:** this client now lives in BradyPLC/PowerDesk-POC-NP-Test-Tool as PD.NpTestTool.

# Binary API client: agent guide

You are operating a running client connected to the **Nord Pool Intraday Binary API**. It holds two WebSockets:
- **PMD**: public market data (contracts, local view order books, ticker, and so on).
- **TRD**: trading (orders, execution reports, configuration).

Two more connections can be opened at runtime:
- **PMD2**: a second PMD session with the same user (`conn pmd2 open`).
- **STOMP**: the legacy STOMP market-data API, recorded side by side with BPMD (`conn stomp open`).

You control it by **dropping request files into a folder** through the `bapi.sh` script. You cannot restart it and you do not need to. Every frame and event is **recorded to disk** for later analysis.

> This file is installed as `README.md` in the control folder, next to `bapi.sh`, `session_report.py`, `extract_evidence.py` and the topic files in `docs/`. In the git repo it is `NPS.ID.PublicApi.BinaryApiClient/AGENTS.md` and `NPS.ID.PublicApi.BinaryApiClient/docs/`.

## Quick start (copy and run)

```bash
B=D:/TestFolder/binary-api/bapi.sh     # the control folder's bapi.sh (any path to it works)

$B status                              # 1. is it alive? both connected?
$B exec mark DEMO start: first look    # 2. label what you are about to do
$B exec csub                           # 3. subscribe to contracts -> note "cursor" in the reply
$B events after=<cursor> type=contract limit=1 wait=15   # 4. wait for the server's answer
$B checks                              # 5. any protocol anomalies?
$B exec mark DEMO end                  # 6. close the label
$B evidence DEMO                       # 7. export request/response/lifecycle files for DEMO
```

Expected for step 1, abridged:

```json
{"controlDirectory":"D:\\TestFolder\\binary-api","sessionDirectory":"D:\\TestFolder\\binary-api\\sessions\\20261204-062815Z",
 "lastSeq":14,"recording":{"redact":true,"includeRaw":true,"files":["pmd","trd"]},
 "pmd":{"connected":true,"wsSession":"b908eed2…","printFrames":true,"contracts":0,"framesPerSec1m":0,"hooks":{…}},
 "pmd2":{"running":false,…},"stomp":{"running":false,…},
 "trading":{"connected":true,"wsSession":"29cd4227…","orders":0,"configurationLoaded":false}}
```

Steps 2–6 can also be written once as a scenario script and run with `bapi.sh run` ([scenarios](docs/scenarios.md#scenario-scripts)).

## Rules

**MUST**
- **Run `status` first** in every session. If `pmd.connected` or `trading.connected` is `false`, wait 5 s and retry before doing anything else.
- **Bracket every scenario** with `exec mark <ID> start: <what>` and `exec mark <ID> end` (`run` does this for you). Analysis depends on these markers.
- **Check `sent` in every `exec` reply.** `"ok":true` with `"sent":[]` means **nothing went over the wire** (for example "Not connected — frame dropped" in `output`). See [gotchas](#gotchas).
- **Use `wait=` on `events`** instead of sleeping and polling.
- **Report facts with evidence:** the `seq` numbers, `wsSession` and timestamps behind each claim.

**MUST NOT**
- **No trading commands** (`order`, `batch`, `cross`, `modify`, `deac`, `badorder`, `badmodify`, `trading cleanup|trip`) unless the user explicitly asked. They place **real orders** on the configured environment. The PowerDesk feature-testing rules are in [pdtest](docs/pdtest.md).
- **No disruptive commands** unless the scenario the user asked for needs them: `conn … slow`, `conn … pause`, `conn … abort`, `conn … refresh bad|skip`, `conn … cut`, `conn … drop`, `conn … session keep`, `conn … abortexisting on|once`, `net cut`, `net outage`, `send`, `conn pmd2 open`. They can make the server close the session, and a second session with the same user may affect the first.
- **No `binapi-az.sh start`, `deploy` or `build`** without Mau's explicit go, and **never trade from Azure** ([azure](docs/azure.md)). `stop`, `status`, `logs`, `pull` and non-trading `bapi` are always allowed.
- **No `exec quit`** unless the user asked. It stops the client for everyone, and you cannot start it again.
- **Never edit or delete** files in `sessions/`. They are the evidence.
- **Never assume an interpretation is a rule.** The `check.*` findings are deviations from *assumptions* (see [events](docs/events.md#consistency-checks)). Report them as observations.
- **Never write the username or company users' names into documents.** The client redacts them (`<username>`, `companyUsers` as a count, other company users' `userId` as `<company-user>` and their order `text` as `<redacted>`); keep it that way when you copy text from older recordings.

## The core loop

```text
exec <command>  ──►  reply: ok, cursor, sent[]     (the frame was SENT; the server has not answered yet)
      │
      └──►  events after=<cursor> type=<expected> wait=<s>   ──►  the server's answer(s)
            (TRD: events requestId=<sent[0].requestId> wait=<s>)
```

- **PMD frames have no request id.** Correlate by `cursor` plus `type`, then the order of `seq`.
- **TRD frames echo `requestId`.** Use `events requestId=… wait=10`.
- A **subscription answer** usually starts with snapshot frames (`isSnapshot: true`) followed by deltas (`isSnapshot: false`).

Example, recorded on member test on 2026-12-04:

```json
$ bapi.sh exec csub
{"ok":true,"line":"csub","error":null,"cursor":26,
 "sent":[{"seq":27,"conn":"PMD","type":"subscribe","requestId":null}],
 "output":["[PMD] [C-SUB      ] subscribed"],"quit":false}
```

The first `contract` event after cursor 26 was seq 28: **one snapshot frame of 1,120,515 bytes in 18 WebSocket fragments, holding 2,112 contracts** (399 tradable).

## Gotchas

More in [events](docs/events.md#gotchas).

| Situation | What it means / what to do |
|---|---|
| `"ok":true` but `"sent":[]` | Nothing was sent. `output` says why, usually "Not connected — frame dropped". Check `status`, wait, retry |
| **After any reconnect, nothing arrives** | The client does **not** resubscribe automatically, by design (PMD, PMD2 and STOMP), **unless `AutoResubscribe` is on (R-31)** for that connection (`status` `hooks.autoResubscribe`). Then look for `resubscribe.auto` (what was sent) or `resubscribe.skipped` (what was not). Otherwise re-issue the subscriptions. Whether the server kept them is itself a finding. **Startup commands** ([commands](docs/commands.md)) are the exception for the first logins: they run on the first `connected` of PMD / STOMP, also after refused logins, and repeat until one run is fully ok (`startup.commands` `done`) |
| `bapi.sh` exits 2 (TIMEOUT) | The client is not running or watches another folder. Tell the user; do not try to start it |
| `events` returns `count:0` after `wait` | Nothing matching arrived in time. Widen `type`, drop filters, or check `status` |
| Numbers in frames are strings, e.g. `"contractId":"5"` | Protobuf JSON writes int64 values as strings. Convert before comparing |

## Where to read more

The details are in topic files next to this one. Read the one you need before you act.

| File | Read it when |
|---|---|
| [docs/bapi.md](docs/bapi.md) | you call `bapi.sh`: command reference, `events` filters, paging, large payloads |
| [docs/commands.md](docs/commands.md) | you build an `exec` line: PMD, STOMP, `conn`, `net`, `send`, trading and the order guard |
| [docs/events.md](docs/events.md) | you read an event or a `check.*` finding, or hit a gotcha not listed above |
| [docs/scenarios.md](docs/scenarios.md) | you run or script a scenario (`.scn`, catalogue) or write the report |
| [docs/recordings.md](docs/recordings.md) | you analyse a recording: files, evidence export, reports, replay, decoding `raw` |
| [docs/operations.md](docs/operations.md) | you start or configure the client (a human task): settings, back-off, guards |
| [docs/unattended.md](docs/unattended.md) | you run or read session 5 / session 6 (WSL2 runners) |
| [docs/azure.md](docs/azure.md) | the client runs in Azure, or you use `binapi-az.sh` |
| [docs/pdtest.md](docs/pdtest.md) | the user asked for trading or PowerDesk feature testing: the only trading entry point |
