# Operating the Binary API client as an agent

This client keeps one WebSocket connection to the Nord Pool Intraday **PMD v2** (public market data) API and one to the **Trading v2** API. A human starts it once. After that you drive it through a local HTTP API at `http://localhost:5180/`. Never restart the process to change what it does: send commands instead.

## Ground rules

- **Check it is running first:** `curl -s http://localhost:5180/status`. If the connection is refused, the client is not running. Ask the user to start it rather than starting it yourself, unless they told you to (see [Starting it headless](#starting-it-headless)).
- **Trading commands place real orders** on whatever environment `appsettings` points to. Only run `order`, `modify` and `deac` when the user asked for them. Prefer the defaults (a SELL far from the market) unless told otherwise.
- **Do not send `quit`** unless the user asks. It stops the client for everyone.
- Commands run one at a time. The same commands typed in the console behave identically.

## The loop: command, then events

1. `POST /command` with the console command line. The response comes back right away, after the frame is *sent*.
2. The server answers asynchronously. Read the answers from `GET /events`, either by the `requestId` in `sent` (Trading only) or from the returned `cursor`.

```bash
B=http://localhost:5180

# Send a command
curl -s -X POST $B/command -H 'Content-Type: application/json' -d '{"command":"oersub"}'
# -> {"ok":true,"cursor":1234,"sent":[{"seq":1235,"conn":"TRD","type":"subscribe","requestId":"9f..."}],"output":["[TRD] [OER-SUB    ] request_id=9f... full snapshot"],...}

# Wait up to 10 s for the server's response to that request
curl -s "$B/events?requestId=9f...&wait=10"

# Or: everything that arrived after the command, filtered
curl -s "$B/events?after=1234&conn=TRD&type=order_execution_report,trading_ack&wait=10"
```

`Content-Type: application/json` is mandatory on `POST /command`. Requests that carry an `Origin` header are rejected.

## Endpoints

| Endpoint | Purpose |
|---|---|
| `GET /help` | Plain-text reference, including the full command list |
| `GET /status` | Connection state, cache sizes, session directory, `lastSeq` |
| `POST /command` | `{"command":"<line>"}` → `{ok, error, cursor, sent[], output[], quit}`; HTTP 400 when `ok` is false |
| `GET /events` | Recorded frames: `after`, `conn` (`PMD`,`TRD`; markers always match), `type` (comma list), `dir` (`in`/`out`), `requestId`, `limit` (≤1000, default 100), `wait` (seconds, ≤60, long-poll) |
| `GET /orders` | Latest execution report per order (requires `oersub`) |
| `GET /contracts` | Cached contracts (requires `csub`); `?tradable=true` |
| `GET /configuration` | User profile and portfolios (requires `cfgsub`) |
| `GET /localview` | Rebuilt local view: frames per area and a per-book summary (revision, depth, best bid/ask, adds/updates/deletes); `?area=` filters |
| `GET /localview?area=<id>&contract=<id>` | Full rebuilt book: bids high→low, asks low→high |
| `GET /checks` | Consistency-check counters for the current WebSocket session and in total |

**Paging `/events`:** pass the returned `cursor` back as `after` to get only newer frames. When the filter matches nothing, `cursor` still advances past what was scanned. `/events` excludes heartbeats unless you ask for `type=heartbeat`. Memory holds only the most recent frames (`oldestSeqInMemory`). Older ones are on disk.

**Event shape.** Every line has `seq` (global order across both connections), `ts` (UTC, 100 ns resolution), `conn` (`PMD`/`TRD`), `dir`, `type`, `requestId` and `wsSession` (the WebSocket session id; it changes on every reconnect, so use it to split a recording into connection lifetimes).

- **Frames** (`dir` = `in` / `out`):
  - `frame` is the protobuf JSON mapping of the whole `ServerFrame` / `ClientFrame`. Field names are lowerCamelCase, enums are names, and int64 values are strings.
  - Default values are written out. Proto3 `optional` fields are omitted when unset, so absent and default stay distinguishable.
  - `bytes` is the wire size. `raw` holds the exact bytes in base64, with tokens redacted.
  - `fragments` appears only when a frame arrived in more than one WebSocket fragment.
  - `unknownFields: true` means the server sent fields that are not in our `.proto`, i.e. the implementation is ahead of the published schema.
  - Unknown enum values show up as numbers.
- **Lifecycle** (`dir` = `ctl`): the details are in `data`.

| `type` | Meaning |
|---|---|
| `sso.request` / `sso.token` / `sso.error` | Token fetch (`reason` connect/refresh); `sso.token` has decoded JWT header + claims, `expiresIn`, `scope`, timing. The token itself is never recorded |
| `ws.connecting` | URL (incl. `autoHibe` / `abortExisting` query), request headers, deflate offer, attempt number |
| `ws.open` / `ws.handshake-failed` | HTTP status, response headers (incl. negotiated `Sec-WebSocket-Extensions`), duration; failure includes the exception |
| `ws.close-sent` / `ws.close` | Close frames; `ws.close.initiator` is `client` or `server`, with status code and description |
| `ws.ended` | Why a connection lifetime ended (`endedBy`, final state, close status, `connectedForMs`) |
| `ws.error`, `reconnect.wait`, `connection.stopped` | Failure that triggers a reconnect, then the back-off delay |
| `ws.text-frame`, `frame.parse-error` | Payloads the spec does not allow (non-binary or unparseable), stored verbatim |
| `scenario.mark` | Marker written by `mark <text>`; `conn` is `ALL` and the line is in both files |
| `client.action`, `connection.held`, `connection.resumed` | Flow actions from `conn …` |
| `contract.added` | Contract first seen in a delta, i.e. created while subscribed |
| `contract.state-change` | Per-area state transition, or area added/removed. `viaSnapshot: true` means it was detected from a re-snapshot after reconnect, not as it happened |
| `check.localview`, `check.contract` | Consistency finding, with `data.kind` and `data.details`. Only the first 50 per kind per WebSocket session are recorded; `/checks` has the full counts |

The schemas are in [Proto/](Proto/).

## Commands (summary; `GET /help` is authoritative)

| PMD | Trading |
|---|---|
| `lvsub <areas>` / `lvunsub [areas]` local view order books (no areas = all) | `oersub [n]` / `oerunsub` order execution reports |
| `dasub/daunsub` delivery areas | `ptsub [n]` / `ptunsub` private trades |
| `csub/cunsub` contracts | `tlsub/tlunsub` throttling limits |
| `tsub/tunsub` ticker | `cfgsub/cfgunsub` configuration / portfolios |
| `pssub/psunsub <areas>` public statistics | `order [side= qty= price= contract= portfolio= area= market= tif= expire= state= text=]` |
| `h2hsub/h2hunsub`, `atcsub/atcunsub <area[:conn,...]>` | `modify <id\|last> [qty= price= tif= expire= text=]`, `deac <id\|last>` |

`hb [pmd|trd]` sends a heartbeat.

**Connection flows and recording:**

| Command | Effect |
|---|---|
| `conn <pmd\|trd> close` | Graceful close (1000). The client reconnects immediately with a new `wsSession` |
| `conn <pmd\|trd> abort` | Drops the socket without a close handshake, like a network failure. Reconnects after back-off |
| `conn <pmd\|trd> hold` / `resume` | Closes and stays offline until `resume` |
| `conn <pmd\|trd> refresh` | Fetches a new token and sends a token refresh frame now |
| `mark <text>` | Writes a scenario marker into the recording |
| `print [on\|off]` | Turns console printing of market data on or off. Recording is unaffected; turn it off for large subscriptions |

The client does **not** resubscribe after a reconnect. Whether the server keeps subscriptions across sessions is one of the things to observe. Re-issue the subscriptions yourself when a scenario needs them.

**Before trading:** run `csub`, `cfgsub` and `oersub`, then wait for their snapshots (`/status` shows the cache counts). `order` needs a tradable contract and a portfolio. `modify` and `deac` need the order in the OER cache.

**Reading results:** a `trading_ack` tells you whether a request was accepted or rejected (`frame.tradingAck.acks[].state`, `requestErrors`). The `order_execution_report` frames that follow carry the order's state.

## Persisted recordings

Each run writes to `sessions/<yyyyMMdd-HHmmss>Z/` under the working directory. `GET /status` returns the exact path in `sessionDirectory`.

- `pmd.ndjson`, `trd.ndjson`: every frame in both directions, one JSON object per line, in the same shape as `/events`. Tokens are redacted.
- `console.log`: everything printed to the console.
- `session.json`: start time, tool and runtime versions, and the settings used, with secrets redacted.
- `schema/`: the `.proto` sources compiled into this build plus `schema.pb`, a FileDescriptorSet. To decode any `raw` value: `base64 -d | protoc --decode=nps.intraday.trading.v2.ServerFrame --descriptor_set_in=schema/schema.pb` (PMD frames use package `nps.intraday.pmd.v2`; outgoing frames are `ClientFrame`).

Use these files for anything older than the in-memory window, or for offline analysis (`grep`, `jq`).

## Scenario catalogue: contracts, local view, connection flows

Wrap every scenario in markers: `mark <ID> start: <description>` before it and `mark <ID> end` after it. Wait long enough for the effect: use `/events?...&wait=` or watch `/localview`. Afterwards run the report (next section).

**Contracts**
- **C1 Contract snapshot:** `csub`. Record the snapshot size and frame count, the time to the first frame, and when deltas start.
- **C2 Lifecycle:** stay subscribed across a delivery-period boundary. Collect `contract.state-change` (ACTI→HIBE→IACT…), `contract.added`, and `updatedAt` behaviour.
- **C3 Resubscribe:** `cunsub`, then `csub`. Is a full snapshot sent again? Is it identical?
- **C4 Duplicate:** `csub` twice without `cunsub`. Error, a second snapshot, or nothing?

**Local view**
- **L1 Single area:** `lvsub <area>`. Snapshot burst (frames, bytes, span), then delta cadence, then revision behaviour (`/checks`: `revision-gap` or `revision-not-increasing`).
- **L2 Multiple areas:** `lvsub 10 11 12`. One snapshot per area or interleaved? Ordering?
- **L3 Add an area:** with L1 active, `lvsub <other>`. Is the existing area re-snapshotted?
- **L4 Partial and full unsubscribe:** `lvunsub <one>`, then `lvunsub`. Do frames stop? Is there any confirmation?
- **L5 Invalid area:** `lvsub 99999`. Error frame, close, or silence?
- **L6 Book integrity over time:** keep L1 running and periodically compare `/localview?area=&contract=` with the business expectation. Watch `crossed-book`, `delete-unknown-order` and `order-on-both-sides`. Count how often an order is updated in place (`updates`) versus deleted and re-added.

**Connection flows (PMD)**
- **F1 Graceful close:** `conn pmd close`. Server close frame, reconnect, new `wsSession`. Are subscriptions gone? Check for frames before you resubscribe.
- **F2 Network drop:** `conn pmd abort`, then the same questions as F1. Compare the `ws.ended` and `ws.error` details.
- **F3 Outage:** `conn pmd hold`, wait N minutes, `conn pmd resume`, resubscribe. How do snapshots differ from before (`contract.state-change` with `viaSnapshot`)?
- **F4 Token refresh:** `conn pmd refresh`. Any server response or ack? Is the stream uninterrupted?
- **F5 Idle client:** subscribe and never send heartbeats. Does the server ever close? Compare the advertised `heartbeatIntervalMs` with the actual cadence.
- **F6 Natural token expiry:** leave it running past the token lifetime (`sso.token.validTo`). The automatic refresh happens 5 min before expiry.

## Session report

`python tools/session_report.py <session-dir> [--conn PMD] > report.md` produces a markdown summary:
- connection and flow timeline (lifecycle, markers, subscribe, connected, error);
- frame statistics (snapshot/delta, bytes, fragments, unknown fields);
- per-subscription response latency and snapshot burst;
- heartbeat cadence;
- local view per area;
- contract transitions;
- consistency-check findings.

It needs only the Python standard library.

## Starting it headless

Only start it if the user asked you to. Credentials must already be in `appsettings.local.json`.

```bash
dotnet run --project NPS.ID.PublicApi.BinaryApiClient < /dev/null > client.out 2>&1 &
```

With stdin closed, the client keeps running and takes commands only through the control API. Stop it with `{"command":"quit"}`.
