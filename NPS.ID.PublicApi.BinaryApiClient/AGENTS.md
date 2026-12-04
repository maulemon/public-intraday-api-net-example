# Binary API client: agent guide

You are operating a running client connected to the **Nord Pool Intraday Binary API**. It holds two WebSockets:
- **PMD**: public market data (contracts, local view order books, ticker, and so on).
- **TRD**: trading (orders, execution reports, configuration).

You control it by **dropping request files into a folder** through the `bapi.sh` script. You cannot restart it and you do not need to. Every frame and event is **recorded to disk** for later analysis.

> This file is installed as `README.md` in the control folder, next to `bapi.sh` and `session_report.py`. In the git repo it is `NPS.ID.PublicApi.BinaryApiClient/AGENTS.md`.

---

## 1. Quick start (copy and run)

```bash
B=D:/TestFolder/binary-api/bapi.sh     # the control folder's bapi.sh (any path to it works)

$B status                              # 1. is it alive? both connected?
$B exec mark DEMO start: first look    # 2. label what you are about to do
$B exec csub                           # 3. subscribe to contracts -> note "cursor" in the reply
$B events after=<cursor> type=contract limit=1 wait=15   # 4. wait for the server's answer
$B checks                              # 5. any protocol anomalies?
$B exec mark DEMO end                  # 6. close the label
```

Expected for step 1, abridged:

```json
{"controlDirectory":"D:\\TestFolder\\binary-api","sessionDirectory":"D:\\TestFolder\\binary-api\\sessions\\20261204-062815Z",
 "lastSeq":14,"pmd":{"connected":true,"wsSession":"b908eed2…","printFrames":true,"contracts":0},
 "trading":{"connected":true,"wsSession":"29cd4227…","orders":0,"configurationLoaded":false}}
```

---

## 2. Rules

**MUST**
- **Run `status` first** in every session. If `pmd.connected` or `trading.connected` is `false`, wait 5 s and retry before doing anything else.
- **Bracket every scenario** with `exec mark <ID> start: <what>` and `exec mark <ID> end`. Analysis depends on these markers.
- **Check `sent` in every `exec` reply.** `"ok":true` with `"sent":[]` means **nothing went over the wire** (for example "Not connected — frame dropped" in `output`). See [§6](#6-gotchas).
- **Use `wait=` on `events`** instead of sleeping and polling.
- **Report facts with evidence:** the `seq` numbers, `wsSession` and timestamps behind each claim.

**MUST NOT**
- **No trading commands** (`order`, `modify`, `deac`, `badorder`, `badmodify`) unless the user explicitly asked. They place **real orders** on the configured environment.
- **No `exec quit`** unless the user asked. It stops the client for everyone, and you cannot start it again.
- **Never edit or delete** files in `sessions/`. They are the evidence.
- **Never assume an interpretation is a rule.** The `check.*` findings are deviations from *assumptions* (see [§8](#8-consistency-checks)). Report them as observations.

---

## 3. bapi.sh reference

```text
bapi.sh exec <console command line…>      run a console command (table in §5)
bapi.sh <command> [key=value …]           everything else
```

- stdout: the response body, JSON or text. stderr: `STATUS:<code>`.
- **Exit codes:** `0` = 2xx, `1` = 400/404/500, `2` = timeout (client not running, or watching another folder).
- Needs `python3` or `python`.

| Command | Parameters | Returns |
|---|---|---|
| `status` | none | connections, `wsSession`s, cache sizes, `lastSeq`, directories |
| `exec` | the command line | `{ok, line, error, cursor, sent[], output[], quit}`; status 400 when `ok` is false |
| `events` | `after` `conn` `type` `dir` `requestId` `limit` `wait` | `{cursor, oldestSeqInMemory, count, events[]}` |
| `localview` | `area` (filter) | per-area frame counts plus a per-book summary |
| `localview` | `area` + `contract` | the full rebuilt book (bids high→low, asks low→high); 404 if unknown |
| `checks` | none | consistency-finding counters (`session` = current WebSocket, `total`) |
| `contracts` | `tradable=true` | cached contracts (protobuf JSON array) |
| `orders` | none | latest execution report per order (TRD, needs `oersub`) |
| `configuration` | none | user profile and portfolios (TRD, needs `cfgsub`) |
| `help` | none | full text reference, including every console command |

### `events` parameters

| Key | Meaning | Default |
|---|---|---|
| `after` | Return only events with `seq` greater than this. Use the `cursor` you got back | `0` |
| `conn` | `PMD`, `TRD`, or both comma-separated. Markers (`conn` `ALL`) always match | all |
| `type` | Comma list of event types (§7), e.g. `local_view,contract` | all **except heartbeat** |
| `dir` | `in` (server→client), `out` (client→server), `ctl` (lifecycle and analysis) | all |
| `requestId` | Only events carrying this request id (TRD only) | none |
| `limit` | 1–1000 | 100 |
| `wait` | Seconds (≤60) to wait **until at least one match** arrives | 0 |

**Paging:** call `events after=<cursor>` repeatedly, passing back the returned `cursor`. When nothing matches, `cursor` still advances past what was scanned. Memory holds about the last 5,000 events (`oldestSeqInMemory`). Anything older is in `sessions/…/*.ndjson`.

**Large payloads:** a contract snapshot frame is over 1 MB. Use `limit=1` and extract fields with Python instead of reading the whole JSON:

```bash
$B events after=26 type=contract limit=1 wait=15 | python3 -c "
import json,sys; e=json.load(sys.stdin)['events'][0]; c=e['frame']['contract']
print(e['seq'], e['bytes'], e.get('fragments'), c['isSnapshot'], len(c['contracts']))"
```

---

## 4. The core loop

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

---

## 5. Console commands (for `exec`)

**PMD (public market data)**

| Command | Effect |
|---|---|
| `csub` / `cunsub` | Contracts |
| `lvsub <area …>` / `lvunsub [area …]` | Local view order books per delivery area (`lvunsub` with no areas = all) |
| `dasub` / `daunsub` | Delivery areas (use this to discover area ids) |
| `tsub` / `tunsub` | Ticker (public trades) |
| `pssub <area …>` / `psunsub [area …]` | Public statistics |
| `h2hsub` / `h2hunsub <area[:conn,…] …>` | Hub-to-hub capacities |
| `atcsub` / `atcunsub <area[:conn,…] …>` | ATC capacities |

**Connection flows and recording**

| Command | Effect |
|---|---|
| `conn pmd\|trd close` | Graceful close (code 1000). Auto-reconnects **immediately** with a **new `wsSession`** |
| `conn pmd\|trd abort` | Kills the socket without a close handshake (simulated network failure). Reconnects after back-off (1 s, doubling to 30 s) |
| `conn pmd\|trd hold` | Closes and **stays disconnected**… |
| `conn pmd\|trd resume` | …until resumed |
| `conn pmd\|trd refresh` | Fetches a new token and sends a token-refresh frame now |
| `mark <text>` | Scenario marker in the recording (`type` `scenario.mark`) |
| `print on\|off` | Console printing of market data. Recording is unaffected. Use `off` for large subscriptions |
| `hb [pmd\|trd]` | Sends a heartbeat frame |

**Trading. Only when the user asks.**

| Command | Effect |
|---|---|
| `oersub [n]` / `oerunsub` | Order execution reports |
| `ptsub [n]` / `ptunsub` | Private trades |
| `cfgsub` / `cfgunsub` | Configuration and portfolios |
| `tlsub` / `tlunsub` | Throttling limits |
| `order [k=v …]` | Enters an order. Keys: `side qty price contract portfolio area market tif expire state text`. Defaults: SELL LIMIT GFS qty=3000 price=2500 on a random tradable contract. Needs `csub`, `cfgsub` and `oersub` first |
| `modify <id\|last> [k=v …]` / `deac <id\|last>` | Modifies or deactivates a cached order |
| `badorder` / `badmodify` | Deliberately invalid requests (error-path demos) |

---

## 6. Gotchas

| Situation | What it means / what to do |
|---|---|
| `"ok":true` but `"sent":[]` | Nothing was sent. `output` says why, usually "Not connected — frame dropped". Check `status`, wait, retry |
| `ok:false`, `error:"Unknown command…"` | Typo. Run `bapi.sh help` |
| **After any reconnect, nothing arrives** | The client does **not** resubscribe automatically, by design. Re-issue the subscriptions. Whether the server kept them is itself a finding |
| `wsSession` changed between two `status` calls | A reconnect happened. Look for `ws.ended`, `ws.close` and `ws.error` events to see why |
| `bapi.sh` exits 2 (TIMEOUT) | The client is not running or watches another folder. Tell the user; do not try to start it |
| `events` returns `count:0` after `wait` | Nothing matching arrived in time. Widen `type`, drop filters, or check `status` |
| Event data looks truncated in the console | The console is not the source of truth. Use `events` or the `.ndjson` files |
| `localview area=X contract=Y` gives 404 | Not subscribed to that area, no snapshot yet, or the wrong contract id. Use `localview area=X` to list books |
| Numbers in frames are strings, e.g. `"contractId":"5"` | Protobuf JSON writes int64 values as strings. Convert before comparing |
| `type` filter returns nothing | Types use snake_case (`local_view`, not `localView`); the frame's own fields use camelCase |

---

## 7. Event model

Every event (in `events` replies and in the `.ndjson` files) has these fields:

| Field | Meaning |
|---|---|
| `seq` | Global order across both connections. Use it for ordering and as `after` |
| `ts` | UTC ISO-8601, 100 ns resolution |
| `conn` | `PMD`, `TRD`, or `ALL` (markers and control requests) |
| `dir` | `in` = server→client frame, `out` = client→server frame, `ctl` = lifecycle or analysis event |
| `type` | Payload or event type (lists below) |
| `requestId` | TRD request id, or `null` |
| `wsSession` | WebSocket session id. **It changes on every reconnect**, so use it to split connection lifetimes |

**Frames** (`dir` `in` or `out`) also carry:
- **`frame`:** the full protobuf message as JSON. Fields are camelCase, enums are names (unknown enum values appear as numbers), int64 values are strings, and defaults are written out. Proto3 `optional` fields are omitted when unset, so "absent" and "zero" stay distinguishable.
- **`bytes`:** payload size, after decompression.
- **`raw`:** the exact bytes in base64, for replay. Tokens are redacted.
- **`fragments`:** only present when the frame arrived in more than one WebSocket fragment.
- **`unknownFields: true`:** the server sent fields that are **not in our .proto**. Always report this.

**Lifecycle and analysis events** (`dir` `ctl`) carry `data`.

**Frame types**
- **PMD in:** `connected` `error` `heartbeat` `local_view` `delivery_area` `contract` `ticker` `h2h_capacity` `public_statistic` `atc_capacity`
- **TRD in:** `connected` `error` `trading_ack` `heartbeat` `order_execution_report` `private_trade` `statistic` `throttling_limit` `configuration`
- **Out:** `subscribe` `unsubscribe` `heartbeat` `token_refresh` `trading_request` (TRD)

**ctl types**

| `type` | `data` highlights |
|---|---|
| `scenario.mark` | `text`. Written by `exec mark` |
| `control.request` | `id`, `request`. Every bapi request you make (provenance) |
| `control.started` | the control folder path |
| `sso.request` / `sso.token` / `sso.error` | `reason` (connect, refresh, manual-refresh), `durationMs`, `expiresIn`, `validTo`, JWT `claims`. The token itself is never stored |
| `ws.connecting` | `attempt`, `isReconnect`, `url`, request headers, deflate offer |
| `ws.open` / `ws.handshake-failed` | `httpStatus`, `responseHeaders`, `durationMs`; on failure an `error` |
| `ws.close-sent` / `ws.close` | `initiator` (client or server), `status`, `statusName`, `description` |
| `ws.ended` | `endedBy`, `state`, `closeStatus`, `connectedForMs` |
| `ws.error` / `reconnect.wait` / `connection.stopped` | the exception, the back-off `delayMs`, the final attempt count |
| `ws.text-frame` / `frame.parse-error` | non-spec payloads, stored verbatim |
| `client.action` / `connection.held` / `connection.resumed` | `conn …` actions |
| `contract.added` | a contract created while subscribed (first seen in a delta) |
| `contract.state-change` | `contractId`, `area`, `from` → `to`, `openAt`, `closedAt`, `viaSnapshot` (true = detected after a reconnect, not live) |
| `check.localview` / `check.contract` | `kind`, `occurrence`, `details`. See §8 |

---

## 8. Consistency checks

The client rebuilds local view books and tracks contracts live. It flags anything that contradicts these **assumptions**. The assumptions are unverified; finding out whether they hold is the point.

| Check | Assumption it tests |
|---|---|
| `localview.delta-before-snapshot` | Deltas for an area come only after its snapshot |
| `localview.revision-gap` / `revision-not-increasing` | Per book, `revisionNo` increases by exactly 1 per delta |
| `localview.snapshot-revision-regressed` | A new snapshot never goes back in revision |
| `localview.snapshot-split-across-frames` | One contract's snapshot fits in one frame (reported when it does not) |
| `localview.delete-unknown-order` | `quantity = 0` only deletes orders we know about |
| `localview.deleted-order-in-snapshot` | Snapshots never contain deleted orders |
| `localview.order-on-both-sides` | An order id is either buy or sell, never both |
| `localview.crossed-book` | Best bid < best ask |
| `localview.unknown-contract` | Every local view contract exists on the contract stream (only checked after `csub`) |
| `contract.delta-before-snapshot` | Contract deltas come only after the contract snapshot |
| `contract.updated-at-regressed` | `updatedAt` never goes backwards |
| `contract.redundant-update` | A delta always changes something |

- **Recording cap:** only the first 50 findings per kind per `wsSession` are recorded as events. `bapi.sh checks` shows the full counts.
- **Observed, not checked:** order updates in place (`updates`) versus delete and re-add (`deletes` + `adds`). `localview` reports them per book.

---

## 9. Scenario procedure

Run every scenario like this:

1. `status` → note `lastSeq` and both `wsSession` values.
2. `exec mark <ID> start: <one-line goal>`
3. Run the actions. After each `exec`, check `sent`, then `events after=<cursor> type=… wait=…`.
4. Watch long enough to see the effect. Use `checks` and `localview` for state.
5. `exec mark <ID> end`
6. Write the findings using the template in §11.

### Catalogue: contracts, local view, connection flows

| ID | Do | Answer these questions |
|---|---|---|
| **C1** | `csub` | Snapshot frames/bytes/fragments, latency to the first frame, when do deltas start? |
| **C2** | Stay subscribed across a delivery-period boundary | `contract.state-change` sequence (ACTI→HIBE→IACT…), `contract.added`, `updatedAt` behaviour |
| **C3** | `cunsub`, then `csub` | Is the full snapshot sent again? Is it identical? |
| **C4** | `csub` twice, without `cunsub` | Error, a second snapshot, or nothing? |
| **L1** | `print off`, `lvsub <area>` | Snapshot burst size and span, delta cadence, revision behaviour (`checks`) |
| **L2** | `lvsub <a> <b> <c>` | One snapshot per area, or interleaved? Ordering? |
| **L3** | L1 active, then `lvsub <other>` | Is the existing area re-snapshotted? |
| **L4** | `lvunsub <one>`, then `lvunsub` | Do frames stop? Any confirmation frame? |
| **L5** | `lvsub 99999` | Error frame, close, or silence? |
| **L6** | Keep L1 running, sample `localview area= contract=` | `crossed-book`, `delete-unknown-order`, `order-on-both-sides`; updates in place vs delete+add |
| **F1** | `conn pmd close` | Server close frame? New `wsSession`? Subscriptions gone (no frames until resubscribe)? |
| **F2** | `conn pmd abort` | Same as F1; compare `ws.ended` and `ws.error` |
| **F3** | `conn pmd hold`, wait N min, `conn pmd resume`, resubscribe | Re-snapshot differences (`contract.state-change` with `viaSnapshot`) |
| **F4** | `conn pmd refresh` | Any server response? Is the stream uninterrupted? |
| **F5** | Subscribe and never send `hb` | Does the server ever close? Advertised vs actual heartbeat (30 s observed) |
| **F6** | Run past the token lifetime | Automatic refresh 5 min before `validTo`. Any disruption? |

Find area ids with `exec dasub`, then `events type=delivery_area limit=1 wait=10`.

---

## 10. Recordings and analysis

`status.sessionDirectory`, e.g. `D:\TestFolder\binary-api\sessions\20261204-062815Z\`, contains:

| File | Content |
|---|---|
| `pmd.ndjson`, `trd.ndjson` | Every event, one JSON per line, the same shape as `events`. Markers and control requests appear in both |
| `console.log` | Console output with timestamps |
| `session.json` | Start time, versions, settings (secrets redacted) |
| `schema/` | The exact `.proto` files plus `schema.pb` (FileDescriptorSet) |

**Summary report.** Standard-library Python, safe to run at any time, including while the client is running:

```bash
python3 D:/TestFolder/binary-api/session_report.py <sessionDirectory> > report.md
python3 D:/TestFolder/binary-api/session_report.py <sessionDirectory> --conn PMD --timeline-limit 200
```

The report contains:
- the timeline (lifecycle, markers, subscribe, connected, error);
- frame statistics (snapshot/delta, bytes, fragments, unknown fields);
- per-subscription latency and snapshot burst;
- heartbeat cadence;
- local view per area;
- contract transitions;
- check findings.

**Ad-hoc queries:**

```bash
grep '"type":"scenario.mark"' pmd.ndjson                         # find scenario boundaries (seq)
python3 -c "import json;[print(e['seq'],e['type']) for e in map(json.loads,open('pmd.ndjson')) if 120<e['seq']<300]"
```

**Decoding `raw` bytes:**

```bash
echo <raw> | base64 -d | protoc --decode=nps.intraday.pmd.v2.ServerFrame --descriptor_set_in=schema/schema.pb
```

TRD frames use `nps.intraday.trading.v2`. Outgoing frames are `ClientFrame`.

---

## 11. Reporting template

```markdown
### <ID> <title>  (wsSession <8 chars>, seq <from>–<to>)
**Did:** exec csub at seq 27 (ts …)
**Observed:**
- <fact> — evidence: seq 28, bytes 1,120,515, fragments 18, 2,112 contracts
- checks: <none | kind × count, first seq>
**Answer to the scenario questions:** …
**Deviation from documentation / assumptions:** <none | what, evidence>
**Open questions / follow-ups:** …
```

Keep observations (what the data shows) separate from interpretation (what it probably means).

---

## 12. Operator notes (humans)

- **Start:** `dotnet run --project NPS.ID.PublicApi.BinaryApiClient`, interactive. Headless: `… < /dev/null > client.out 2>&1 &`. In headless mode it keeps running and takes commands from the control folder only.
- **Configuration** (`BinaryApi` section, usually in the git-ignored `appsettings.local.json`):
  - `Username` and `Password`.
  - `Control:Directory`: the control folder. The `BINARY_API_CONTROL_DIR` environment variable overrides it.
  - `Recording:Directory`: where sessions are written.
  - `Pmd:PrintFrames`.
  - `Trading:AutoHibe` and `Trading:AbortExisting`.
- **Installed on startup** into the control folder: `bapi.sh`, `README.md` (this guide) and `session_report.py`. All three are overwritten on every start.
- **Protocol** (for writing your own client):
  1. Write `requests/<id>.tmp`, then rename it to `requests/<id>.json`. The body is `{"command":"…", …}`.
  2. The client claims it as `.work`, writes `responses/<id>.out`, then `responses/<id>.status` last, and renames the request to `.done`.
