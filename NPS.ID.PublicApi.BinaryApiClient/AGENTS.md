# Binary API client: agent guide

You are operating a running client connected to the **Nord Pool Intraday Binary API**. It holds two WebSockets:
- **PMD**: public market data (contracts, local view order books, ticker, and so on).
- **TRD**: trading (orders, execution reports, configuration).

Two more connections can be opened at runtime:
- **PMD2**: a second PMD session with the same user (`conn pmd2 open`).
- **STOMP**: the legacy STOMP market-data API, recorded side by side with BPMD (`conn stomp open`).

You control it by **dropping request files into a folder** through the `bapi.sh` script. You cannot restart it and you do not need to. Every frame and event is **recorded to disk** for later analysis.

> This file is installed as `README.md` in the control folder, next to `bapi.sh`, `session_report.py` and `extract_evidence.py`. In the git repo it is `NPS.ID.PublicApi.BinaryApiClient/AGENTS.md`.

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

Steps 2–6 can also be written once as a scenario script and run with `bapi.sh run` ([§9.1](#91-scenario-scripts)).

---

## 2. Rules

**MUST**
- **Run `status` first** in every session. If `pmd.connected` or `trading.connected` is `false`, wait 5 s and retry before doing anything else.
- **Bracket every scenario** with `exec mark <ID> start: <what>` and `exec mark <ID> end` (`run` does this for you). Analysis depends on these markers.
- **Check `sent` in every `exec` reply.** `"ok":true` with `"sent":[]` means **nothing went over the wire** (for example "Not connected — frame dropped" in `output`). See [§6](#6-gotchas).
- **Use `wait=` on `events`** instead of sleeping and polling.
- **Report facts with evidence:** the `seq` numbers, `wsSession` and timestamps behind each claim.

**MUST NOT**
- **No trading commands** (`order`, `batch`, `cross`, `modify`, `deac`, `badorder`, `badmodify`, `trading cleanup|trip`) unless the user explicitly asked. They place **real orders** on the configured environment. The PowerDesk feature-testing rules are in [§16](#16-powerdesk-feature-testing).
- **No disruptive commands** unless the scenario the user asked for needs them: `conn … slow`, `conn … pause`, `conn … abort`, `conn … refresh bad|skip`, `conn … cut`, `conn … drop`, `conn … session keep`, `conn … abortexisting on|once`, `net cut`, `net outage`, `send`, `conn pmd2 open`. They can make the server close the session, and a second session with the same user may affect the first.
- **No `exec quit`** unless the user asked. It stops the client for everyone, and you cannot start it again.
- **Never edit or delete** files in `sessions/`. They are the evidence.
- **Never assume an interpretation is a rule.** The `check.*` findings are deviations from *assumptions* (see [§8](#8-consistency-checks)). Report them as observations.
- **Never write the username or company users' names into documents.** The client redacts them (`<username>`, `companyUsers` as a count, other company users' `userId` as `<company-user>` and their order `text` as `<redacted>`); keep it that way when you copy text from older recordings.

---

## 3. bapi.sh reference

```text
bapi.sh exec <console command line…>      run a console command (table in §5)
bapi.sh run <file.scn> [name=value …]     run a scenario script (§9.1)
bapi.sh evidence <ID> [out=<dir>]         export evidence for the scenario marked <ID> (§10)
bapi.sh <command> [key=value …]           everything else
```

- stdout: the response body, JSON or text. stderr: `STATUS:<code>`.
- **Exit codes:** `0` = 2xx, `1` = 400/404/500, `2` = timeout (client not running, or watching another folder).
- Needs `python3` or `python`.

| Command | Parameters | Returns |
|---|---|---|
| `status` | none | connections (incl. `pmd2`, `stomp`), `wsSession`s, cache sizes, frames/s, test-hook state (`hooks`: back-off, silence, auto-resubscribe and the desired subscriptions), the login counter (`logins`), `warnings` (§6), `lastSeq`, directories |
| `exec` | the command line | `{ok, line, error, cursor, sent[], output[], quit}`; status 400 when `ok` is false. Each `sent[]` entry is `{seq, conn, type, requestId}` plus `sentAt` (UTC ISO-8601, the recorded event's `ts`; absent only for `ws.injected`) and, for TRD requests that carry them, `clientOrderIds` (one per order, repeats and `""` kept) and `orderIds` (one per modify / deac ref; `cross` adds its target) |
| `events` | `after` `conn` `type` `dir` `requestId` `limit` `wait` `source` | `{cursor, oldestSeqInMemory, source, count, events[]}` |
| `localview` | `area` (filter), `conn=pmd2` | per-area frame counts, cross-area duplication (`sameAs`), rates, plus a per-book summary |
| `localview` | `area` + `contract` | the full rebuilt book (bids high→low, asks low→high); 404 if unknown |
| `rates` | `area`, `conn=pmd2` | frames, bytes and books per second per frame type and area, over 1 and 5 minutes |
| `checks` | none | consistency-finding counters (`session` = current WebSocket, `total`), for PMD and PMD2 |
| `contracts` | `tradable=true` | cached contracts (protobuf JSON array) |
| `orders` | none | latest execution report per order (TRD, needs `oersub`) |
| `configuration` | none | user profile and portfolios (TRD, needs `cfgsub`); `companyUsers` redacted |
| `run` | `file` or `script`, `keepGoing=true`, `timeout` (s, default 3600), variables | per-step results; status 400 when a step failed |
| `bronze` | `seq=<n>`, or `contract=<id>` [`area=<id>`]; `pdAreas` (default `8,9,10,11`) | the bronze rows the PowerDesk connector would write, with filter verdicts |
| `export-replay` | `from`, `to`, `dir=in\|out`, `conn`, `gzip=true` | writes `<session>/exports/replay-<from>-<to>.ndjson[.gz]` |
| `help` | none | full text reference, including every console command |

### `events` parameters

| Key | Meaning | Default |
|---|---|---|
| `after` | Return only events with `seq` greater than this. Use the `cursor` you got back | `0` |
| `conn` | `PMD`, `TRD`, `PMD2`, `STOMP`, comma-separated. Markers (`conn` `ALL`) always match | all |
| `type` | Comma list of event types (§7), e.g. `local_view,contract` | all **except heartbeat** |
| `dir` | `in` (server→client), `out` (client→server), `ctl` (lifecycle and analysis) | all |
| `requestId` | Only events carrying this request id (TRD only) | none |
| `clientOrderId` | TRD frames that carry this client order id, exact string; an empty value matches only `""` (`bapi.sh events 'clientOrderId='`). Matches per frame: out entries, modify / deac refs, acks, reports, private-trade legs. Without `conn=` a disk read scans TRD only | none |
| `orderId` | TRD frames that carry this numeric order id (also `previousOrderId`, `originalOrderId`, `refOrderId`). A `cross` request carries no id of its target: it is only in `sent[].orderIds` | none |
| `limit` | 1–1000 | 100 |
| `wait` | Seconds (≤60) to wait **until at least one match** arrives (memory only) | 0 |
| `source` | `auto`: memory, and the recording for what memory no longer holds. `memory`. `disk`: the recording only | `auto` |

**Paging:** call `events after=<cursor>` repeatedly, passing back the returned `cursor`. When nothing matches, `cursor` still advances past what was scanned. Memory holds the last 20,000 events (`oldestSeqInMemory`). With `source=auto`, an `after` older than that is served from the recording (`"source":"disk"` in the reply) and paging continues seamlessly into memory.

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
| `lvsub <area …>` / `lvunsub [area …]` | Local view order books per delivery area (`lvunsub` with no areas = all). `lvunsub` also forgets those books, so a later `lvsub` starts from its snapshot. Deltas arriving within 2 s after `lvunsub` are only counted (`delta-after-unsubscribe` in `checks`) |
| `dasub` / `daunsub` | Delivery areas (use this to discover area ids) |
| `tsub` / `tunsub` | Ticker (public trades) |
| `pssub <area …>` / `psunsub [area …]` | Public statistics |
| `h2hsub` / `h2hunsub <area[:conn,…] …>` | Hub-to-hub capacities |
| `atcsub` / `atcunsub <area[:conn,…] …>` | ATC capacities |
| `pmd2 <any PMD command>` | The same on the second PMD connection, e.g. `pmd2 csub`, `pmd2 lvsub 8` |

**STOMP market data** (legacy API; never trades)

| Command | Effect |
|---|---|
| `stomp sub <topic …>` | Subscribes to `/user/<username>/v1/<topic>`, e.g. `streaming/localview/8`, `conflated/contracts`, `streaming/deliveryAreas`. A topic starting with `/` is used as the full destination. `<username>` is the STOMP user (`Stomp:Username`, else the main one). A topic that is already active on the **current** STOMP socket sends nothing and replies `ok:true`, `sent:[]`, `output` "already subscribed (sub-N)": not a drop |
| `stomp unsub <id\|topic>` / `stomp subs` | Unsubscribe / list (ids are `sub-N`) |

**Startup commands** (`Pmd:StartupCommands`, `Stomp:StartupCommands` in the settings, §12). Subscribe lines run by the client itself, so an unattended process needs nobody to type them:

- PMD lines start with `csub`, `dasub`, `lvsub`, `tsub`, `pssub`, `h2hsub` or `atcsub`; STOMP lines with `stomp sub`. Anything else (trading, disruptive, `unsub`) is a startup error naming the line. Only PMD and STOMP have them (not PMD2, not TRD).
- They run in order, as if typed for `exec`, on the **first** `connected` of that connection in this process, even when earlier logins were refused. A line fails when it is not ok or (PMD) sends nothing; then all lines run again on the next `connected`. After the first run where every line is ok they never run again: `AutoResubscribe` covers later reconnects.
- Each run is recorded as a `startup.commands` ctl event (§7).

**Connection flows** (`<c>` = `pmd`, `trd`, `pmd2` or `stomp`)

| Command | Effect |
|---|---|
| `conn <c> close` | Graceful close (code 1000). Auto-reconnects **immediately** with a **new `wsSession`** |
| `conn <c> abort` | Kills the socket without a close handshake (simulated network failure). Reconnects after the back-off (default 1 s, doubling to 30 s; configurable, see `conn <c> backoff` and `Reconnect` in §12) |
| *(server close)* | Any close the **server** starts (invalid token, 1009, "can login only once", …) also reconnects after the back-off. By default the back-off resets to 1 s once a connection has stayed open 60 s (`ResetAfterMs`). It can be capped differently, given an attempt limit (`connection.given-up`) and longer delays after "Login Throttling limit reached" / "can login only once" (R-32) |
| `conn <c> hold` | Closes and **stays disconnected**… |
| `conn <c> resume` | …until resumed |
| `conn <c> backoff [max=<ms> attempts=<n> initial=<ms> reset=<ms> jitter=<pct> throttled=<ms> loginonce=<ms>]` | No arguments: prints the effective back-off values, the current attempt count, the next delay and `givenUp`. With `key=value` pairs (any subset): changes them for that connection **from the next wait on**; recorded as `client.action`. `attempts=0` = never give up. `conn <c> resume` restarts a connection that gave up and resets the counter |
| `conn <c> resub on\|off` | Switches automatic resubscribe for this connection (pmd, pmd2, stomp; default from `AutoResubscribe`), effective at the next `connected` of a reconnect (R-31) |
| `conn <c> resub now` | Sends the desired subscription set now (`trigger: "manual"`), whether the switch is on or off. **On a live session the server answers "already exists" for subscriptions that are still active; that is expected** |
| `conn <c> resub show` | Prints the switch and the desired set (what `resub now` or an automatic resubscribe would send) |
| `conn <c> silence on\|off` | Record-only switch of the silence check (R-33) |
| `conn <c> silence reconnect on\|off` | When on, a detected silence aborts the socket and reconnects through the back-off (`reason: "silence"`) |
| `conn <c> refresh` | Fetches a new token and sends a token-refresh frame now |
| `conn <c> refresh bad` | Sends a token-refresh frame with an **invalid token** (`token.bad-refresh`) |
| `conn <c> refresh skip` | Skips the next automatic refresh. `token.refresh-skipped` is recorded, then `token.expired` at `validTo` if the socket is still open. No further automatic refresh on that socket until `conn <c> refresh` |
| `conn <c> refresh same` | Sends a token-refresh frame with the **current** token. No SSO request. Records `token.same-refresh` (R-34) |
| `conn <c> refresh burst <n> <intervalMs> [same]` | `n` refreshes (1–50), `intervalMs` apart (0–60000), run **inside the client**; the command returns at once ("burst started"). Without `same` each step is a normal `refresh` (new SSO token + frame); with `same` each step is `refresh same`. One burst per connection at a time; it ends early when the socket closes. Events `token.burst-start` / `token.burst-end` (R-34) |
| `conn <c> slow <ms>` | Reads at most one frame every `<ms>` (0 = off), so the server's send queue fills (slow consumer) |
| `conn <c> pause <s>` | Stops reading for `<s>` seconds once (`receive.paused` / `receive.resumed`) |
| `conn <c> rcvbuf <bytes>` | Fixed TCP receive buffer (`SO_RCVBUF`) **from the next connection** (0 = OS default with auto-tuning). Follow with `conn <c> close` to apply now. Without it, the OS buffer absorbs megabytes and `slow` never fills the server's queue (A7). `status` `hooks.receiveBufferBytes` / `hooks.deflate` show the values for the *next* connection; the size the OS applied is on `ws.open` |
| `conn <c> deflate on\|off` | Offer permessage-deflate **from the next connection**. `off` stops compression from hiding the backlog |
| `conn <c> session keep\|new\|show` | (pmd, pmd2, trd) `keep`: the **next** connect reuses the current session id (the `wsSession` in the URL) once, recorded as `session.reuse`; `new`: cancel that; `show`: the id, the next-connect mode and the socket endpoints (R-41) |
| `conn <c> cut on\|off` | **Disruptive, Linux only.** Silently drops this connection's TCP flow (its own `local`/`remote` endpoints) with `tools/blackhole.sh` through `sudo -n`: neither side sees anything more of that flow. Needs `Blackhole:Script`; records `net.cut`. `off` removes the cut of the flow `on` was applied to, even after a reconnect (R-44) |
| `conn <c> drop` | **Disruptive.** Abandons the socket without a close handshake, like `abort`, and records `ws.drop`. After `cut on` the server sees nothing of it (a possible ghost session, NPQ33). Reconnects on a new flow through the back-off (R-44) |
| `conn <c> abortexisting on\|off\|once\|show` | **Disruptive** (`on`, `once`). (pmd, pmd2, trd) `abortExisting=true` in the connect URL: `on` / `off` override `Pmd:AbortExisting` / `Trading:AbortExisting` for **reconnects**; `once` adds it to the **next connect only**, reconnect or not, then reverts. Every connect that carries it records `session.abort-existing`. Documented by NP for TRD (recovery after an unclean disconnect: it ends the old session), **not** for BPMD. Never use it against a live session of a colleague (R-54) |
| `conn pmd2\|stomp open` / `stop` | Starts / stops the optional connections. `stomp stop` sends a STOMP `DISCONNECT` with receipt first |

**Network** (`tools/blackhole.sh` through `sudo -n`, Linux, `Blackhole:Script`; R-53)

| Command | Effect |
|---|---|
| `net cut <c,c,…> on\|off` | **Disruptive, Linux only.** Cuts the TCP flows of several connections at the same instant (one `blackhole.sh on-many` call = one `iptables-restore`), e.g. `net cut pmd,trd on`. Records `net.cut` with `conns` and `flows`. `off` removes the flows `on` cut (each connection remembers its flow, so `conn <c> drop` shows `cut: true` and `conn <c> cut off` also works) |
| `net outage <seconds>` | **Disruptive, Linux only.** Drops **all** non-loopback traffic, DNS included, for 1–120 s (`blackhole.sh outage on --auto-off <s>`; a root-side timer restores it even if the client or the runner dies). Records `net.outage` `state:"on"`. The client does **not** abort its sockets: they end only by its silence check or a failed send, as in a real outage. The end of the outage is not visible to the client; `blackhole.sh status` shows it |

**Injection and recording**

| Command | Effect |
|---|---|
| `send <c> json <ClientFrame JSON>` | Sends a hand-built frame, e.g. `send pmd json {"subscribe":{"localView":{"deliveryAreas":[8,8]}}}`. Protobuf JSON names (camelCase) |
| `send <c> b64 <base64>` | Sends raw bytes as a binary frame. No argument (or `""`) sends an **empty** binary frame |
| `send <c> text <text>` | Sends a text frame |
| `send <c> size <bytes>` | Sends a heartbeat padded with an unknown field to exactly `<bytes>` bytes (oversized frame) |
| `mark <text>` | Scenario marker in the recording (`type` `scenario.mark`) |
| `print on\|off` | Console printing of market data. Recording is unaffected. Switched off automatically above 50 frames/s (`guard.print-off`) |
| `hb [pmd\|trd\|pmd2]` | Sends a heartbeat frame |

Injected frames that parse as a `ClientFrame` are recorded as normal `out` frames with `"injected": true`; anything else is recorded as a `ws.injected` ctl event with the bytes.

Out frames are recorded **after** the send completes. For a frame of 64 KiB or more a `send.start` ctl event is recorded first, because the server can react (e.g. close) before the send finishes, giving its reaction a lower `seq` than the out frame. Order by `send.start` in that case.

**Quoting.** The console, `exec` and `.scn` `exec` lines split on whitespace (spaces and tabs). A `"` starts a quoted part that ends at the next unescaped `"`; inside quotes `\"` is a quote and `\\` a backslash, any other `\` is literal (`abc\1` stays `abc\1`). Quotes may sit inside a token: `clientOrderId="  "` gives `clientOrderId=` plus two spaces. An unterminated quote fails the command. `send` and `mark` keep the plain split: their text is raw (JSON quotes are kept, a `mark` text is not unquoted). An empty value (`key=`) is allowed only for `clientOrderId` and `text`. **`bapi.sh` joins its arguments with spaces and the shell removes double quotes first**, so from Git Bash put single quotes around a token that holds them: `bapi.sh exec order 'clientOrderId=""' force` (an empty id needs `force` under the guard, §16). In a `.scn` file write the quotes as they are (§16). `clientOrderId` and `text` are sent verbatim (never trimmed or padded).

**Trading. Only when the user asks.** With `Trading:Enabled=false` (§12) there is no TRD connection: every command below, `trading …`, `hb trd`, `conn trd …`, `send trd …`, `net cut …trd…` and the `.scn` step `assert connected trd` fail with `ok:false`, "Trading is disabled", and `orders` / `configuration` answer 404 with the same text. `status.trading` is `{"enabled":false}`.

| Command | Effect |
|---|---|
| `oersub [n]` / `oerunsub` | Order execution reports |
| `ptsub [n]` / `ptunsub` | Private trades |
| `cfgsub` / `cfgunsub` | Configuration and portfolios |
| `tlsub` / `tlunsub` | Throttling limits |
| `order [k=v …] [force]` | Enters an order. Keys: `side qty price contract portfolio area market tif expire expireAt state text clientOrderId`. Defaults: SELL LIMIT GFS qty=3000 price=2500 on a random tradable contract. Needs `csub`, `cfgsub` and `oersub` first. `clientOrderId` is sent verbatim (`""`, spaces, `abc/1#x`); without the key it is a GUID. Nord Pool rejects an order entry whose client order id is already in use (scope not documented here), and the order guard refuses an empty id unless `force` (§16). `expireAt=<ISO-8601 UTC \| unix ms>` is sent unrounded (past values allowed), implies GTD unless `tif=` is given, and wins over `expire=`. `expire=<min>` is rounded down to 5 minutes; `expire<=0` needs `force` (and is still rounded). **Unknown keys are refused** (a typo such as `qtty=50` would send the default), naming the key and listing the allowed ones; the same for `batch`, `modify` and `cross`. **Label:** without `text=` the order's `text` is `[bapi <first 8 of the request id>.<index in the entry>]`; with `text=` (also empty) it is sent verbatim, no marker. `force`: see the guard paragraph |
| `batch …` | One order entry with several orders. **Explicit:** `batch [rejectPartially=true\|false] [force] [common k=v …] ; <k=v …> ; <k=v …>` (tokens before the first `;` are common; `;` alone or as the suffix of a token; a value cannot end in `;`, there is no escape). **Generator:** `batch n=<1..500> [invalid=<pct>%\|<count>] [invalid.<key>=<value> …] [clientOrderId=<prefix>] [rejectPartially=…] [force] [k=v …]`: the invalid orders are spread evenly, they get the `invalid.` overrides (default `qty=0`); ids are `<prefix>-000`, `-001`, … (0-based), GUIDs without a prefix. `rejectPartially` is sent only when typed. A common `clientOrderId=` in the explicit form gives every order the same id. The reply lists every order once (`[BATCH] #i …`); the console and `console.log` show at most 20 and then `... N more`. The contract is resolved per distinct (portfolio, area, market) when `contract=` is not given. Keys per order are those of `order`; the generator also takes `n`, `invalid`, `invalid.<order key>`, `rejectPartially`; in the explicit form `rejectPartially` is allowed in the common group only. Each order without `text=` gets its own `[bapi <request id>.<index>]` label |
| `cross <orderId> [qty=] [tif=] [portfolio=] [area=] [force]` | Enters the opposite order at the target's price (default `tif` IOC, default `qty` = the target's remaining quantity). The target comes from the order cache, else from the local view of any subscribed area; `[CROSS]` in `output` names the source (`order cache` / `local view area N`). Portfolio: `portfolio=` or the first of `Guard:Portfolios` with WRITE on the area. Other keys are refused. A remaining quantity above `MaxQuantity` is refused as `quantity`: give `qty=` or `force`. With the guard on, a target that is not ours and whose portfolio is unknown (found only in the local view, which carries no portfolio) is refused as `portfolio`; `force` does not bypass that, as it does not bypass `tripped` or `test-host`. A foreign `cross` therefore needs `oersub` (the target must appear in `orders`) and its portfolio in `Guard:Portfolios`; our own orders as targets are unaffected. With the guard off there is no portfolio check (the test host still applies). `cross` is an ordinary IOC order at the target's price: the exchange matches it by price-time priority against **any** resting order at that price or better, not necessarily the named target, so it can trade with another company. Check the `[CROSS]` output (contract, side, price) against the book (`localview area=<a> contract=<c>`) first. A cached target must be active: a cached target whose last report state is not ACTI fails the command (`cross target <id> is not active (state IACT)`, before the guard, so also with the guard off, and `force` does not bypass it); local-view targets are resting by definition. With the guard off `cross` needs no `AllowForeign`. Use `cross` only on Brady TEST orders |
| `modify <id\|last> [k=v …] [force]` | Modifies a cached order. Keys: `qty price tif expire expireAt text`. `force` must come **after** the id (`modify <id> force`; `modify force <id>` fails the lookup). `foreign=yes`: any company order (§16). An order that is not cached needs `foreign=yes` and `contract= qty= price= tif= portfolio= market= area= side=` (plus `expire=` / `expireAt=` for GTD); `area` and `side` are for the guard only and are not sent |
| `deac <id\|last> [foreign=yes]` | Deactivates a cached order. Further tokens must be `key=value`. Uncached (`foreign=yes`): `deac <orderId> portfolio=<id> market=<local\|xbid> foreign=yes`, or `deac clientOrderId=<id> portfolio=<id> market=<local\|xbid> foreign=yes` (revision unset). The first token counts as keyed only when it starts with `clientOrderId=`, `portfolio=`, `market=` or `foreign=`, so a cached client order id that starts with one of those cannot be addressed positionally |
| `badorder` / `badmodify` | Deliberately invalid requests (error-path demos). Refused while the order guard is on |
| `trading cleanup` | Order guard on: deactivates every active order **this process** entered, waits up to 10 s for the reports, records `guard.cleanup` (R-42) |
| `trading trip` | Order guard on: trips the guard (`guard.tripped`), runs the cleanup, then refuses every order until restart (R-42) |

**Order guard (R-42, `Trading:Guard:Enabled`, off by default).** Every `order` and `modify` is checked **before** it is sent: test host, allowed (market, area) pairs, portfolio list, contract ACTI and far enough ahead, quantity, TIF and `expire`, the live local view of the area (subscribed, book known), the distance from the best opposite price (or the empty-book bounds), not crossing our own opposite order, and the per-process limits. A refusal fails the command like any failed `exec` (a `.scn` step fails) and records `guard.order-refused` with the `rule`; an accepted check records `guard.order-allowed`. `deac` of our own orders is not checked. "Ours" = orders whose request id this process sent (registered **before** the send, per order of a batch; matched to order ids by the acks) and their successors; other company users' orders are never counted or touched, and `deac` / `modify` of one is refused `not-ours` unless `foreign=yes` is allowed (below). Every order of a `batch` is checked as an `order`; one refusal refuses the whole batch (unless `force`), the limits count every order, and `self-cross` does not see other orders of the same batch.

**Guard flags (PDDEV-11355, all off unless set).**

| Flag | Needs | Effect |
|---|---|---|
| `force` (bare token on `order`, `batch`, `cross`, `modify`) | `Guard:AllowForce` | Bypasses every rule except `tripped` and `test-host` (the test host is checked even when `RequireTestHost` is false). Records `guard.order-forced` with `bypassed`. Without `AllowForce`: refused `force-not-allowed`. Guard off: recorded with `guard:"off"`, nothing else changes |
| `foreign=yes` (`deac`, `modify`) | `Guard:AllowForeign` | Waives `not-ours`. The test host is always checked, and the order's portfolio must be in `Guard:Portfolios` (`portfolio`). Records `guard.foreign-action`. Without `AllowForeign`: `foreign-not-allowed`. Guard off: recorded only |
| `cross` | | `tripped` and the test host always, **also with the guard off**. A target that is not ours needs `AllowForeign` and its portfolio in `Guard:Portfolios`; an unknown portfolio (local view only) is refused as `portfolio`, and `force` does not bypass that. `tif`, `expire`, `distance` and `self-cross` are not applied; the other rules are. Records `guard.foreign-action` (`cmd: "cross"`) |

**Ownership on NP (PENDING ack without an order id).** The order id first appears in the order execution report, so an unacked entry slot of ours is matched to a report by (a) its unique non-empty client order id, (b) the `[bapi …]` label in the report's `text`, (c) all sent fields (market, portfolio, client order id compared exactly, contract, area, side, price, quantity, time in force), the oldest slot first. Rule (c) applies only to a slot sent within the last 60 s, and only when the report's `text` is empty or equals the text we sent (marker, or the typed `text=`); a different non-empty text means a foreign order and the slot stays free for our own report. Rules (a) and (b) have no age limit. A stale slot is not dropped: cleanup still lists it under `noAck`. So an order with a typed `text=` and an empty client order id is recognised by its fields and text only within 60 s of sending; after that it is ours only if its order id was acked. One report takes one slot; a slot that already has an order id is never matched; a private-trade leg is ours by order id (or client order id) only, with no field matching. Once matched, the order is deactivated by order id in `trading cleanup`. **Remaining risk:** NP enforces unique client order ids, so a repeated id cannot give two live orders, and with the guard on our ids are never empty unless `force` is used (rule `client-order-id`); with a non-empty id rule (a) recognises our report exactly. The remaining case is a forced empty-id order of ours while a foreign order with an empty id and identical fields, without text, reports within 60 s; `trading cleanup` would then deactivate the foreign order and not recognise ours. A unique client order id is the protection.

**Fills.** A fill or private trade of an order entered by `cross` records `guard.cross-fill` and does **not** trip the guard (a modified resting cross order keeps this); a fill of any other order of ours trips it. A cross fill reported only by client order id after the ack trips (fails safe).

**Cleanup of unacked entries.** Acked orders are deactivated by order id. An entry with no ack yet is deactivated by client order id only when that id is non-empty and unique among our orders; otherwise it is listed in `stillActive` as `no-ack:<requestId>` (`<requestId>#<i>` for the orders after the first of a batch) and never guessed. Cleanup runs at the end of every `run` scenario that entered an order, on `quit`, Ctrl+C / SIGTERM and on a trip. The guard trips on a fill or private trade of one of our orders, on `trading trip`, and when the file `control/STOP` exists (checked every 5 s). `status` shows a `guard` block.

---

## 6. Gotchas

| Situation | What it means / what to do |
|---|---|
| `"ok":true` but `"sent":[]` | Nothing was sent. `output` says why, usually "Not connected — frame dropped". Check `status`, wait, retry |
| `ok:false`, `error:"Unknown command…"` | Typo. Run `bapi.sh help` |
| **After any reconnect, nothing arrives** | The client does **not** resubscribe automatically, by design (PMD, PMD2 and STOMP), **unless `AutoResubscribe` is on (R-31)** for that connection (`status` `hooks.autoResubscribe`). Then look for `resubscribe.auto` (what was sent) or `resubscribe.skipped` (what was not). Otherwise re-issue the subscriptions. Whether the server kept them is itself a finding. **Startup commands** (§5) are the exception for the first logins: they run on the first `connected` of PMD / STOMP, also after refused logins, and repeat until one run is fully ok (`startup.commands` `done`) |
| A PMD "already exists" error after a reconnect, with startup commands and `AutoResubscribe` on | Expected, not a finding about the server. If a socket was lost while a startup run was in progress, the next `connected` runs `AutoResubscribe` first and then repeats the startup lines, so a subscribe can be sent twice. STOMP answers the repeat with `sent:[]` ("already subscribed") instead |
| `status.trading` is `{"enabled":false}` and `order` says "Trading is disabled" | `Trading:Enabled=false`. Not a fault; the client cannot trade and you must not try to enable it |
| A connection stays disconnected and `status` shows `hooks.backoff.givenUp: true` | `MaxAttempts` was reached (`connection.given-up`). It is held like `conn <c> hold`; `conn <c> resume` retries and resets the counter |
| `conn pmd2 open` → "API User … can login only once. Disconnecting" | MT allows **one PMD session per user** (A5, 2026-12-04). The rejected connection keeps retrying with back-off; run `conn pmd2 stop`. Repeated logins trigger "Login Throttling limit reached" |
| `wsSession` changed between two `status` calls | A reconnect happened. Look for `ws.ended`, `ws.close` and `ws.error` events to see why |
| `bapi.sh` exits 2 (TIMEOUT) | The client is not running or watches another folder. Tell the user; do not try to start it |
| `events` returns `count:0` after `wait` | Nothing matching arrived in time. Widen `type`, drop filters, or check `status` |
| `events` reply has `"source":"disk"` | Memory no longer holds that range; the events were read from the recording. `wait` does not apply to disk reads |
| Event data looks truncated in the console | The console is not the source of truth. Use `events` or the `.ndjson` files |
| `localview area=X contract=Y` gives 404 | Not subscribed to that area, no snapshot yet, or the wrong contract id. Use `localview area=X` to list books |
| Numbers in frames are strings, e.g. `"contractId":"5"` | Protobuf JSON writes int64 values as strings. Convert before comparing |
| `type` filter returns nothing | Types use snake_case (`local_view`, not `localView`); the frame's own fields use camelCase. STOMP message types are the topic names (`localview`, `contracts`) |
| A frame has `"compact": true` and no `frame` | `Recording:CompactDeltas` is on: decode `raw` with `schema/schema.pb` (§10). Memory and `events` from memory still have the full frame. Only incoming PMD / PMD2 deltas are compacted; TRD frames never are. Older recordings may hold compact TRD lines that `clientOrderId=` / `orderId=` cannot match |
| `status.warnings` is not empty | Strings: `"<CONN> refused: can login only once at <ts> (same user active elsewhere?)"` (cleared by the next accepted `connected`; stays through `conn <c> stop` / `hold`), `"trading guard off"`, `"not a test host"` (the last two only with trading on). With the shipped settings: `["trading guard off"]` |
| A frame has `"rawRemoved": true` | Redacted (username or company users); the wire bytes were dropped on purpose |
| Files are `pmd-0001.ndjson`, `pmd-0002.ndjson.gz`, … | Hourly rotation (and optional gzip). The bundled tools read all segments |
| `localview.unknown-contract` appears 10 s late | A book for an unknown contract waits 10 s for its contract. If the contract arrives, `check.cross` `book-before-contract` is recorded instead |
| `crossed-book` is quiet but books are crossed | Crossed custom blocks are counted (`localview.crossed-book-custom-block` in `checks`), not recorded as events |

---

## 7. Event model

Every event (in `events` replies and in the `.ndjson` files) has these fields:

| Field | Meaning |
|---|---|
| `seq` | Global order across all connections. Use it for ordering and as `after` |
| `ts` | UTC ISO-8601, 100 ns resolution |
| `conn` | `PMD`, `TRD`, `PMD2`, `STOMP`, or `ALL` (markers, control requests, guards) |
| `dir` | `in` = server→client frame, `out` = client→server frame, `ctl` = lifecycle or analysis event |
| `type` | Payload or event type (lists below) |
| `requestId` | TRD request id, or `null` |
| `wsSession` | WebSocket session id. **It changes on every reconnect**, so use it to split connection lifetimes |

**Frames** (`dir` `in` or `out`) also carry:
- **`frame`:** the full protobuf message as JSON. Fields are camelCase, enums are names (unknown enum values appear as numbers), int64 values are strings, and defaults are written out. Proto3 `optional` fields are omitted when unset, so "absent" and "zero" stay distinguishable. STOMP frames: `{command, headers, body}` with JSON bodies parsed.
- **Order `text`:** an order entered without `text=` carries the label `[bapi <8 chars of the request id>.<index>]` in `frame` (`trading_request`) and in its execution reports; no user name or e-mail address is ever put in it.
- **`bytes`:** payload size, after decompression.
- **`raw`:** the exact bytes in base64, for replay. Tokens are redacted. Absent for STOMP.
- **`fragments`:** only present when the frame arrived in more than one WebSocket fragment.
- **`unknownFields: true`:** the server sent fields that are **not in our .proto**. Always report this.
- **`injected: true`:** sent with `send`. **`rawRemoved: true`:** redacted. **`compact: true`:** `frame` omitted on disk.

**Lifecycle and analysis events** (`dir` `ctl`) carry `data`.

**Frame types**
- **PMD / PMD2 in:** `connected` `error` `heartbeat` `local_view` `delivery_area` `contract` `ticker` `h2h_capacity` `public_statistic` `atc_capacity`
- **TRD in:** `connected` `error` `trading_ack` `heartbeat` `order_execution_report` `private_trade` `statistic` `throttling_limit` `configuration`
- **STOMP in:** `connected` `error` `heartbeat` (SockJS `h`) `receipt`, and per topic `localview` `contracts` `deliveryAreas` …
- **Out:** `subscribe` `unsubscribe` `heartbeat` `token_refresh` `trading_request` (TRD); STOMP `connect` `subscribe` `unsubscribe` `send`. Frames the client sent by itself for an automatic resubscribe carry `"auto": true` (like `"injected": true` for `send`)

**ctl types**

| `type` | `data` highlights |
|---|---|
| `scenario.mark` | `text`. Written by `exec mark` and `run`. The session 6 runner also writes `probe.schedule {conn, schedule, scaledMs, repeat}` and `probe.budget-wait {conn, last20s, last20m, budget20s, budget20m}` marks (R-55) |
| `control.request` | `id`, `request`. Every bapi request you make (provenance) |
| `control.started` | the control folder path |
| `sso.request` / `sso.token` / `sso.error` | `reason` (connect, refresh, manual-refresh), `durationMs`, `expiresIn`, `validTo`, JWT `claims`. The token itself is never stored |
| `token.bad-refresh` / `token.refresh-skipped` / `token.expired` | invalid token sent; automatic refresh skipped (`validTo`); expiry reached on an open socket (`connected`) |
| `ws.connecting` | `attempt`, `isReconnect`, `url`, request headers, deflate offer (`null` = off), requested `receiveBufferBytes` (`null` = OS default) |
| `ws.open` / `ws.handshake-failed` | `httpStatus`, `responseHeaders`, `durationMs`, effective `receiveBufferBytes` (as the OS reports it), the socket's `localEndPoint` / `remoteEndPoint` (`ip:port`, R-41; also `local` / `remote` per connection in `status`); on failure an `error` |
| `session.reuse` | `conn`, `wsSession`: this connect reuses the previous session id (`conn <c> session keep`, R-41) |
| `net.cut` | `conn <c> cut`: `conn`, `wsSession`, `local`, `remote`, `state` (`on` \| `off`), `exit`, `output` of `blackhole.sh` (R-44). `net cut` (conn `ALL`, R-53): `conns`, `flows` (`conn`, `wsSession`, `local`, `remote` each), `state`, `exit`, `output` |
| `net.outage` | conn `ALL`: `state` (`on`), `seconds`, `until`, `exit`, `output` (`net outage`, R-53). The session 6 runner writes the end as a scenario mark `net.outage {"state":"off",…}` |
| `session.abort-existing` | `conn`, `wsSession`, `mode` (`once` \| `on` \| `setting`): this connect's URL carries `abortExisting=true` (R-54). TRD's answer is in the `connected` frame: `frame.connected.abortExisting` |
| `ws.drop` | `conn`, `wsSession`, `local`, `remote`, `cut` (whether a cut was on): `conn <c> drop`. The back-off then shows `reason` `drop` (R-44) |
| `guard.order-allowed` / `guard.order-refused` | conn `ALL`. `cmd` (`order` \| `modify` \| `deac` \| `cross` \| `badorder` …), `market`, `area`, `contract`, `side`, `price`, `qty`, `expireMin`, `bestBid`, `bestAsk`, `rule` (`ok`, or the refusing rule: `tripped` `test-host` `not-ours` `market-area` `portfolio` `client-order-id` `contract-state` `lead-time` `quantity` `tif` `expire` `book-unknown` `distance` `self-cross` `limit-active` `limit-entries` `limit-modifies` `bad-request` `force-not-allowed` `foreign-not-allowed`), `detail`, `orderId` (modify) (R-42) |
| `guard.order-forced` | conn `ALL`. Recorded instead of `guard.order-allowed` for a command with `force`: the same fields plus `bypassed` (the rule that would have refused, or `none`). With the guard off: `{cmd, guard:"off"}` and nothing else changes (§16) |
| `guard.foreign-action` | conn `ALL`. `deac` / `modify` with `foreign=yes`, or `cross`: `cmd`, `orderId` / `clientOrderId`, `portfolio`, `market`, `cached`; `cross` adds `ours`. Guard off: the same with `guard:"off"`, recorded only (§16) |
| `guard.cross-fill` | conn `ALL`. A fill (`orderId`, `action`) or private trade (`tradeId`, `orderId`) of an order entered by `cross`. Does **not** trip the guard (§16) |
| `guard.cleanup` / `guard.tripped` | cleanup: `trigger` (`command`, `scenario <ID>`, `quit`, `ctrl-c`, `sigterm`, `trip`), `deactivated`, `stillActive` (order ids, or `no-ack:<requestId>` / `no-ack:<requestId>#<i>` for an entry never acked and not addressable by a unique client order id), `noAck`, `skipped` (`<orderId>:portfolio-not-in-guard-list`: ours but outside a non-empty `Guard:Portfolios`, never deactivated, still in `stillActive`); trip: `reason` (R-42) |
| `send.start` | `bytes`, `messageType`. Recorded before sending a frame of 64 KiB or more; the `out` frame follows when the send completes |
| `ws.close-sent` / `ws.close` | `initiator` (client or server), `status`, `statusName`, `description` |
| `ws.ended` | `endedBy`, `state`, `closeStatus`, `connectedForMs` |
| `ws.error` / `reconnect.wait` / `connection.stopped` | the exception; the back-off: `delayMs`, `nextAttempt`, and (R-32) `attempt` (consecutive failed attempts), `maxAttempts`, `reason` (`handshake-failed` \| `server-close` \| `abort` \| `error` \| `silence`), `capped` (delay hit `MaxDelayMs`), `textRule` (`throttled` \| `login-once` \| null: a configured minimum delay applied because of the server text; TRD also `disconnected-by-other-session` \| `disconnected-by-operator` from the error code, R-54: these reconnect at the normal delay); the final attempt count |
| `connection.given-up` | `attempts`, `maxAttempts`, `lastReason`, `lastCloseStatus`, `lastCloseDescription`, `lastError`, `sinceFirstFailureMs`. The connection is then held (`connection.held`) until `conn <c> resume` (R-32) |
| `logins.warning` | `last20s`, `last20m`, `byConn`. Recorded once each time the login counter crosses `LoginWarn20s` / `LoginWarn20m` (conn `ALL`). A login = an HTTP 101 upgrade on PMD, PMD2 or TRD, or one STOMP `CONNECT` sent. Record-only: logins are never blocked. The counts are in `status` `logins` (R-32) |
| `resubscribe.auto` | Just before the automatic (or manual) resubscribe frames are sent: `conn`, `wsSession`, `previousWsSession`, `items` (e.g. `["contracts","deliveryAreas","localView:[8,3,9]"]`), `trigger` (`reconnect` \| `resume` \| `manual`); STOMP adds `idMap` (old → new `sub-N`) (R-31) |
| `startup.commands` | One run of a connection's startup commands (§5): `conn` (`PMD` or `STOMP`), `wsSession`, `attempt` (1, 2, … until `done`), `lines` (per line `line`, `ok`, `error`), `done` (true = every line ok, never runs again in this process). Failure is recorded, never fatal |
| `resubscribe.skipped` | A reconnect happened, `AutoResubscribe` is off and the desired set is not empty: `conn`, `wsSession`, `items` = what was **not** sent (R-31) |
| `check.silence` / `check.silence-ended` / `reconnect.silence` | Silence check (R-33). `check.silence`: `conn`, `wsSession`, `silentForMs`, `thresholdMs`, `lastFrameSeq`, `lastFrameType`. `check.silence-ended`: `silentForMs` (total), `firstFrameSeq`. `reconnect.silence`: `silentForMs` (only when silence reconnect is on) |
| `token.same-refresh` | `conn refresh same` (or a `same` burst step): `conn`, `wsSession`, `validTo` of the current token (R-34) |
| `token.burst-start` / `token.burst-end` | `conn refresh burst`: `n`, `intervalMs`, `mode` (`new-token` \| `same`); end: `sent`, `ssoRequests`, `durationMs`, `errors` (e.g. SSO failures, "socket closed") (R-34) |
| `ws.text-frame` / `frame.parse-error` | non-spec payloads, stored verbatim |
| `ws.injected` | bytes sent with `send` that do not parse as a `ClientFrame` |
| `receive.paused` / `receive.resumed` | `conn … pause`: `until`, `pausedMs` |
| `sockjs.open` / `sockjs.close` | STOMP transport open / close frame |
| `client.action` / `connection.held` / `connection.resumed` | `conn …` actions with `args` |
| `contract.added` | a contract created while subscribed (first seen in a delta) |
| `contract.state-change` | `contractId`, `area`, `from` → `to`, `openAt`, `closedAt`, `viaSnapshot` (true = detected after a reconnect, not live) |
| `check.localview` / `check.contract` / `check.cross` | `kind`, `occurrence`, `details`. See §8 |
| `guard.print-off` / `guard.disk-low` / `guard.disk-critical` | long-run protections (§12) |
| `checks.snapshot` | every hour: all check counters and rates per connection |

**`status` fields for the unattended profile** (no names or secrets in them):

| Field | Meaning |
|---|---|
| `environment` | `MemberTest` or `Production` (`Production` refuses to start with trading on). Also in `session.json` |
| `trading.enabled` | `false` = `Trading:Enabled=false`: no TRD socket; the other `trading` fields are absent |
| `stomp.separateUser` | `true` = STOMP logs in with `Stomp:Username` (a different name from the main user); `false` = it uses the main user |

---

## 8. Consistency checks

The client rebuilds local view books and tracks contracts live. It flags anything that contradicts these **assumptions**. The assumptions are unverified; finding out whether they hold is the point.

| Check | Assumption it tests |
|---|---|
| `localview.delta-before-snapshot` | Deltas for an area come only after its snapshot (since the last subscribe) |
| `localview.revision-gap` / `revision-not-increasing` | Per book, `revisionNo` increases by exactly 1 per delta |
| `localview.snapshot-revision-regressed` | A new snapshot never goes back in revision |
| `localview.snapshot-split-across-frames` | One contract's snapshot fits in one frame. Reported only when the same book repeats with the same revision **within one snapshot burst** (consecutive snapshot frames of an area after a subscribe) |
| `localview.delete-unknown-order` | `quantity = 0` only deletes orders we know about |
| `localview.deleted-order-in-snapshot` | Snapshots never contain deleted orders |
| `localview.order-on-both-sides` | An order id is either buy or sell, never both |
| `localview.crossed-book` | Best bid < best ask for **predefined** products. Crossed custom blocks are only counted (`crossed-book-custom-block`) |
| `localview.unknown-contract` | Every local view contract exists on the contract stream (only checked after `csub`; reported after a 10 s grace) |
| `cross.book-before-contract` | A new book arrived before its contract on the contract stream. `gapMs`, `bookSeq`, `contractSeq` |
| `contract.delta-before-snapshot` | Contract deltas come only after the contract snapshot |
| `contract.updated-at-regressed` | `updatedAt` never goes backwards |
| `contract.redundant-update` | A delta always changes something |

- **Silence (R-33):** `check.silence` is not a `check.<area>` finding with a `kind`; it is its own ctl event. It tests the assumption that an open socket receives something (data, heartbeat, error, SockJS `h`) at least every `Multiplier` × the advertised heartbeat interval (STOMP: `StompSilenceMs`). The count of episodes per connection (`session`, `total`) is under `silence` in `bapi.sh checks` and in the hourly `checks.snapshot`. Operator-made gaps (`pause`, `slow`, hold, not connected) are not counted.
- **Recording cap:** only the first 50 findings per kind per `wsSession` are recorded as events. `bapi.sh checks` shows the full counts.
- **Observed, not checked:** order updates in place (`updates`) versus delete and re-add (`deletes` + `adds`), per book in `localview`; identical delta frames across areas (`sameAs`: the share of an area's delta frames that had an identical frame in another area within 5 s).

---

## 9. Scenario procedure

Run every scenario like this:

1. `status` → note `lastSeq` and both `wsSession` values.
2. `exec mark <ID> start: <one-line goal>`
3. Run the actions. After each `exec`, check `sent`, then `events after=<cursor> type=… wait=…`.
4. Watch long enough to see the effect. Use `checks`, `rates` and `localview` for state.
5. `exec mark <ID> end`
6. `bapi.sh evidence <ID>`, then write the findings using the template in §11.

### 9.1 Scenario scripts

`bapi.sh run <file.scn> [name=value …]` runs steps 2–5 from a file, one step per line. `${name}` is replaced by the parameter of that name. The reply lists every step with `ok`, duration and detail; status 400 when a step failed. The run stops at the first failure unless `keepGoing=true`, and always writes the end mark (`<ID> end (failed)` on failure).

```text
# L1 as a script
id: L1
title: local view burst for area ${area}
exec print off
exec lvsub ${area}
wait-for type=local_view conn=PMD count=1 timeout=15
sleep 60
assert check localview.revision-gap == 0
assert events type=local_view conn=PMD >= 1
assert connected pmd
```

| Step | Meaning |
|---|---|
| `exec <line>` | Runs a console command. Fails when it fails or a frame was dropped |
| `wait-for <filter> [count=N] timeout=S [optional=true]` | Waits for N events after the last `exec`. Filter keys as for `events`: `type`, `conn`, `dir`, `requestId`, `clientOrderId`, `orderId`. Values may be quoted (`clientOrderId=""` is the empty id) |
| `sleep S` / `mark <text>` | Wait / extra marker |
| `assert check <area.kind> <op> N` | Count in the current wsSession (PMD + PMD2) |
| `assert events <filter> <op> N` | Events since the scenario start (in memory) |
| `assert connected <c>` | The connection is open |

Operators: `==` `!=` `<` `<=` `>` `>=`. The same files are meant to become simulator test cases.

**Speed.** A step costs about 0 ms inside the client (measured against the offline fake: 10 × `exec print off` all took 0 ms); the whole script costs one `bapi.sh` round trip (about 4–6 s in that test). A separate `bapi.sh` call per step costs that round trip each time, so put bursts (for example NPQ26's more than 10 refreshes in 20 s) into a script, or use `conn <c> refresh burst`.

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
| **F7** | `conn pmd refresh bad` | Error frame, close (code, text), or silence? Does the stream continue? |
| **F8** | `conn pmd refresh skip`, wait past `validTo` | Does the server enforce `validTo` on an open socket (`token.expired`, then close?) |
| **A5** | `conn pmd2 open`, `pmd2 csub`, both running | Are both sessions kept? Is one closed (code, text)? (NPQ14) |
| **A6** | `conn stomp open`, `stomp sub conflated/contracts streaming/localview/<area>`, plus `csub` / `lvsub <area>` | Side-by-side STOMP vs BPMD ids, names, `updatedAt` (NPQ1, NPQ4, NPQ10, NPQ11) |
| **A7** | `conn pmd rcvbuf 65536`, `conn pmd deflate off`, `conn pmd close` (check `ws.open` `receiveBufferBytes`), resubscribe many areas, then `conn pmd slow <ms>` (or `pause <s>`) | When does the server give up? Close code and text (`SLOW_CONSUMER`?), frames lost? Without a fixed buffer the OS absorbed 7.6 MB for 10 min (2026-12-04) |
| **I1** | `send pmd json …`: unknown subscribe type, empty subscribe, duplicate area, `send pmd size 2000000`, `send pmd text hello` | The real server's reaction to malformed or unusual client frames (simulator M2) |

**F1–F3 (and any scenario that tests silence after a reconnect) need `AutoResubscribe` off** (R-31): with it on, the client resubscribes by itself and "nothing arrives until the operator resubscribes" cannot be observed. Check `status` `hooks.autoResubscribe`, or switch it with `conn <c> resub off` before the scenario.

Find area ids with `exec dasub`, then `events type=delivery_area limit=1 wait=10`.

---

## 10. Recordings and analysis

`status.sessionDirectory`, e.g. `D:\TestFolder\binary-api\sessions\20261204-062815Z\`, contains:

| File | Content |
|---|---|
| `pmd-0001.ndjson`, `trd-0001.ndjson`, `pmd2-…`, `stomp-…` | Every event, one JSON per line, the same shape as `events`. A new segment every hour (`Recording:RotateMinutes`; `pmd.ndjson` when 0); closed segments optionally `.gz`. Markers appear in every connection file |
| `console.log` | Console output with timestamps |
| `session.json` | Start time, versions, settings (secrets and the username redacted) |
| `schema/` | The exact `.proto` files plus `schema.pb` (FileDescriptorSet) |
| `exports/` | `export-replay` files |

**Evidence per scenario.** `bapi.sh evidence <ID>` finds the last `<ID> start` mark and the next `<ID> end` mark and writes `evidence/<ID>/` in the control folder (`out=` to change): `requests.ndjson`, `responses.ndjson` (snapshots and errors complete, deltas capped at 30 per connection/type/area), `lifecycle.ndjson`, `heartbeats.json`, `trading.json`, `manifest.json`. `trading.json` has one item per TRD request (`requestId`, `sentAt`, `request`, `ack`, `error`, `reports`) and `unmatched`; a report that names ids of several requests appears under each; it is never capped. Same as `python3 extract_evidence.py <sessionDirectory> <outDir> <ID> --mark`, which also takes explicit seq ranges.

**Summary report.** Standard-library Python, safe to run at any time, including while the client is running:

```bash
python3 D:/TestFolder/binary-api/session_report.py <sessionDirectory> > report.md
python3 D:/TestFolder/binary-api/session_report.py <sessionDirectory> --conn PMD --timeline-limit 200
python3 D:/TestFolder/binary-api/session_report.py <sessionDirectory> --npq    # + NPQ facts
python3 D:/TestFolder/binary-api/session_report.py <sessionDirectory> --ghost-only   # only the ghost table
```

The report contains:
- the timeline (lifecycle, markers, subscribe, connected, error);
- frame statistics (snapshot/delta, bytes, fragments, unknown fields);
- per-subscription latency and snapshot burst;
- heartbeat cadence;
- local view per area;
- contract transitions;
- check findings;
- with `--npq`: the facts behind each Nord Pool question (snapshot frames per subscribe, revision gaps, `created_at_ms = 0`, N_11 contracts, unknown fields, error texts, cross-area identity, STOMP id overlap, …), to set next to NP's e-mail replies;
- with `--ghost` (NPQ33): for every `ws.drop`, `abort` (`client.action`), `net.cut on` and scenario mark `… kill … at <ISO time>`, the refused logins ("can login only once"), the first accepted `connected` per connection, and `releasedAfterSec` with a lower bound (last refusal) and an upper bound (first accept).

**Bronze preview.** `bapi.sh bronze seq=<n>` translates one recorded `contract` or `local_view` frame into the `ContractRow` / `LocalViewRow` the PowerDesk connector would write (BPMD-impact-analysis Appendix A) and shows which B24 filter drops each row. `bapi.sh bronze contract=<id> area=<id>` does the same for the current state. S-C5 and S-L3 need the connector's stream state and are not evaluated.

**Replay export.** `bapi.sh export-replay from=<seq> to=<seq> [dir=in]` writes a header line and one line per frame: `{seq, t (ms since the first event), conn, dir, type, wsSession, raw}`, plus lifecycle lines (`ws.open`, `ws.close`, `scenario.mark`, …). This is the simulator's input.

**Ad-hoc queries:**

```bash
grep -h '"type":"scenario.mark"' pmd-*.ndjson                    # find scenario boundaries (seq)
zcat pmd-0001.ndjson.gz | grep … ; python3 -c "import gzip,json; …"   # compressed segments
```

**Decoding `raw` bytes:**

```bash
echo <raw> | base64 -d | protoc --decode=nps.intraday.pmd.v2.ServerFrame --descriptor_set_in=schema/schema.pb
```

TRD frames use `nps.intraday.trading.v2`. Outgoing frames are `ClientFrame`.

**WebSocket ping/pong.** .NET `ClientWebSocket` answers server pings and sends its own keep-alive pongs internally, so control frames never reach the recording. To see them, capture TCP traffic for a diagnostic session:
1. Set `SSLKEYLOGFILE=<path>` for the client process and start it. .NET can write TLS keys there only where it uses OpenSSL (Linux, WSL), and recent .NET versions need an extra opt-in switch; check the documentation for the installed version and confirm the file fills up. On Windows (SChannel) no key log is written, so run diagnostic sessions from WSL or Linux.
2. Capture with Wireshark or `tcpdump -i any -w bpmd.pcap host <pmd host>`.
3. In Wireshark, set *TLS → (Pre)-Master-Secret log filename* to the key log, then filter `websocket.opcode == 9 || websocket.opcode == 10` (ping, pong). Correlate by time with `ws.open` in the recording.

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
  - `Username` and `Password` (BPMD, and TRD when trading is on). `Environment` (`MemberTest` default, or `Production`): shown in `status` and `session.json`; `Production` with `Trading:Enabled=true` is a startup error ("Trading must be disabled in Production"); any other value is a startup error.
  - **`BinaryApi__…` environment variables** (e.g. `BinaryApi__Username`, `BinaryApi__Stomp__Username`, `BinaryApi__Pmd__StartupCommands__0`): they win over **every** file, `BINARY_API_SETTINGS` included. Use them for credentials on a host without `appsettings.local.json`.
  - `Control:Directory`: the control folder. The `BINARY_API_CONTROL_DIR` environment variable overrides it.
  - **`BINARY_API_SETTINGS`** (environment variable, R-45): path of one more settings file, read **after** `appsettings.local.json` (it wins). Unset = as before. `tools/session5.sh` uses it for `appsettings.session5.json`.
  - `Recording`: `Directory` (the `BINARY_API_RECORDING_DIR` environment variable overrides it; the session runners set it to `$S5_DIR/sessions` / `$S6_DIR/sessions`); `MemoryCapacity` (20,000 events); `IncludeRaw`; `Redact` (default on: `companyUsers` → count, username → `<username>`, in the recording and in control replies); `RotateMinutes` (60; 0 = one file per connection); `CompressClosedSegments` (gzip closed segments, default off); `CompactDeltas` (store deltas as `raw` only, default off; roughly halves the size); `IndexInterval`.
  - `Guards`: `AutoPrintOffFramesPerSecond` (50), `MinFreeDiskMb` (5,120: `guard.disk-low` hourly), `CriticalFreeDiskMb` (1,024: `raw` recording off), `ChecksSnapshotMinutes` (60).
  - `Pmd:PrintFrames`, `Pmd:SecondConnection` (open PMD2 at startup), `Pmd:ReceiveBufferBytes` (fixed `SO_RCVBUF` for PMD and PMD2, 0 = OS default), `Pmd:Deflate` (default true). The last two can be changed at runtime with `conn <c> rcvbuf` / `deflate`. `Pmd:AbortExisting` (default false, R-54): `abortExisting=true` on PMD/PMD2 reconnects (not documented for BPMD); runtime `conn <c> abortexisting`.
  - `Stomp`: `Enabled` (connect at startup), `Host` (SockJS base URL, `wss://` or `ws://`), `Version` (`v1`), `HeartbeatOutgoingMs`, `SsoUrl` (empty = the BPMD one), `Username` / `Password` (STOMP's own user for the login and the `/user/<user>/…` topics; empty = the main user; set both or neither, else a startup error; `status.stomp.separateUser` shows which case is active). Every configured name is redacted to `<username>`.
  - `Pmd:StartupCommands`, `Stomp:StartupCommands` (string arrays, default empty): subscribe lines run on the first `connected` of that connection, §5.
  - `Trading:Enabled` (default true). `false`: no TRD socket, no order guard, `Trading:Host` not required, trading commands refused with "Trading is disabled" (§5), `status.trading` = `{"enabled":false}`.
  - `Trading:AutoHibe` and `Trading:AbortExisting` (on reconnects; runtime `conn trd abortexisting on|off|once`, R-54).
  - `Trading:Guard` (R-42, `Enabled` false = no checks, behaviour unchanged): `RequireTestHost` (true: refuse unless the Trading host contains `.test.`), `AllowForce` (default false: allows the `force` flag, §5), `AllowForeign` (default false: allows `foreign=yes` and `cross` of other users' orders, §5), `Allowed` (`[{"Market":"LOCAL","Area":33}, …]`), `Portfolios` (empty = refuse all), `MinLeadHours` (per market, e.g. `{"LOCAL":12,"XBID":3}`), `MaxQuantity`, `MinDistancePercent` (20) / `MinDistanceAbs` (50) (buy ≤ best ask − max(%, abs), sell ≥ best bid + max(%, abs)), `EmptyBookMaxBuy` / `EmptyBookMinSell` (bounds when the opposite side is empty), `AllowedTif` (e.g. `["GTD"]`), `MaxExpireMinutes` (60; the `expire` rule applies to GTD and GFS, IOC and FOK never rest and skip the expiry check), `MaxActiveOrders`, `MaxEntriesPerRun`, `MaxModifiesPerRun`. Prices and quantities are in the API's units (prices in cents). Session 5 values: `appsettings.session5.example.json`. PowerDesk feature testing (§16): `appsettings.pdtest.example.json`, read through `BINARY_API_SETTINGS`: guard on, `RequireTestHost`, `AllowForce`, `AllowForeign`, `Allowed` XBID areas 8 and 9, `Portfolios` N03263-16 / -24 / -25, `MinLeadHours` XBID 1, `AllowedTif` GTD / IOC, `MaxExpireMinutes` 60, `MaxQuantity` 1000, `MaxActiveOrders` 100, `MaxEntriesPerRun` 300, `MaxModifiesPerRun` 100, PMD `AutoResubscribe` on, no STOMP, no PMD2. No credentials or hosts in it: they come from `appsettings.json` / `appsettings.local.json`.
  - `Blackhole` (R-44): `Script` (path of `blackhole.sh`, or the root-owned copy; empty = `conn <c> cut` disabled), `Sudo` (true: run it as `sudo -n <script>`), `DryRun` (false; true passes `--dry-run`, nothing changes).
  - `Reconnect` (R-32): reconnect back-off. Keys, all optional, defaults = the old behaviour: `InitialDelayMs` (1000), `MaxDelayMs` (30000), `ResetAfterMs` (60000: a connection open this long resets the delay and the attempt counter), `MaxAttempts` (0 = never give up; otherwise `connection.given-up` and the connection is held until `conn <c> resume`), `JitterPercent` (0; ± random share of each delay, 0–50), `ThrottledDelayMs` (0 = off; minimum next delay after a "Login Throttling limit reached" text), `LoginOnceDelayMs` (0 = off; same for "can login only once"), `LoginWarn20s` (8) and `LoginWarn20m` (18) (login counter warnings, global only, record-only). `Pmd:Reconnect` (PMD and PMD2), `Trading:Reconnect` and `Stomp:Reconnect` override the global values key by key. Runtime: `conn <c> backoff`.
  - `Pmd:AutoResubscribe`, `Stomp:AutoResubscribe` (R-31, default false): after a reconnect (not the first connect of the process), re-send the subscriptions the operator had made with the subscribe commands (`csub`, `dasub`, `lvsub`, `tsub`, `pssub`, `h2hsub`, `atcsub`; STOMP `stomp sub`), in the order contracts, delivery areas, local view (one frame with all areas), the rest in the order made. `send …` injections and server errors never change the set; `lvunsub` / `cunsub` / … remove from it. PMD and PMD2 each keep their own set; TRD has none. Runtime: `conn <c> resub on|off|now|show`.
  - `Silence` (R-33): `Enabled` (true; record-only `check.silence` events), `Multiplier` (2.0 × the advertised heartbeat interval; 30000 ms if it is 0 or missing), `StompSilenceMs` (60000), `Reconnect` (false; abort and reconnect on silence). Runtime: `conn <c> silence on|off`, `conn <c> silence reconnect on|off`.
  - **Unattended runs (24 h, nobody to type commands).** The values live in **`appsettings.unattended.example.json`** (next to `appsettings.json`; none of them is a default). It is BPMD + STOMP market data for NO1–NO4 (areas 8–11): `Trading:Enabled` false, `Environment` `MemberTest`, both `AutoResubscribe` on, `Pmd:StartupCommands` / `Stomp:StartupCommands` for the four areas, `PrintFrames` off, no `AbortExisting`, the back-off and silence values below, hourly rotation. It holds no credentials and no hosts: point `BINARY_API_SETTINGS` at it and set the credentials as `BinaryApi__Username`, `BinaryApi__Password`, `BinaryApi__Stomp__Username`, `BinaryApi__Stomp__Password`. A unit test loads it and validates it.

    `MaxDelayMs` 300000 matches PowerDesk's own connector (10 s → 5 min). `ThrottledDelayMs` 20 min waits out Nord Pool's 20 logins per 20 minutes per user. STOMP gives up after 10 attempts so that a refused STOMP login cannot eat into the shared login budget; `conn stomp resume` restarts it. Silence reconnect stays off for a passive long run, so a quiet socket is recorded as a finding instead of being hidden; turn it on only for PowerDesk-like recovery. Keep an eye on `status` `logins` and on `logins.warning`. The login counter is global: with a separate STOMP user the warnings sum **two users'** logins (each user has its own login-once and throttling budget); `byConn` splits them.
  - **Offline testing.** `tools/FakePmdServer` (repository root, see its README) fakes SSO, PMD and a minimal TRD so these features can be tried without Nord Pool: point a scratch copy of the client at it, never at `appsettings.local.json`. It also fakes ghost sessions (`--ghost-seconds`, NPQ33) and a minimal order flow for the guard. The guard rules have unit tests: `dotnet test NPS.ID.PublicApi.BinaryApiClient.Tests` (repository root; it links the sources only, so no local settings are copied).
- **Long runs (24 h):** keep rotation on, consider `CompressClosedSegments` and `CompactDeltas`. With 10 areas the recording grows about 0.9 GB/h uncompressed.
- **Installed on startup** into the control folder: `bapi.sh`, `README.md` (this guide), `session_report.py` and `extract_evidence.py`. All are overwritten on every start.
- **Protocol** (for writing your own client):
  1. Write `requests/<id>.tmp`, then rename it to `requests/<id>.json`. The body is `{"command":"…", …}`.
  2. The client claims it as `.work`, writes `responses/<id>.out`, then `responses/<id>.status` last, and renames the request to `.done`.

---

## 13. Unattended session 5 (humans)

`tools/session5.sh` runs session 5 (PLAN-client-R41-R45, R-45) without anyone at the keyboard: it builds and starts the client detached, runs the steps, and survives a client kill. It runs in **WSL2 / Linux** (the silent cut needs `iptables`).

**One-time setup (WSL2 Ubuntu):**

1. Install the tools: `sudo apt-get install -y iptables python3 curl dotnet-sdk-10.0` (or the .NET SDK from the Microsoft feed if the package isn't there).
2. Use a clone **inside WSL** (e.g. `~/src/public-intraday-api-net-example`), not `/mnt/d`: the build's `obj/` folders must not be shared with Windows builds.
3. Install a **root-owned copy** of the cut script; never point sudo at a file your user can write (that would be a privilege escalation):
   ```bash
   sudo install -o root -g root -m 0755 NPS.ID.PublicApi.BinaryApiClient/tools/blackhole.sh /usr/local/sbin/bapi-blackhole.sh
   echo "$USER ALL=(root) NOPASSWD: /usr/local/sbin/bapi-blackhole.sh" | sudo tee /etc/sudoers.d/bapi-blackhole
   sudo chmod 0440 /etc/sudoers.d/bapi-blackhole
   sudo -n /usr/local/sbin/bapi-blackhole.sh status      # must work without a password prompt
   ```
4. Settings: copy `appsettings.session5.example.json` to `~/bapi-session5/appsettings.session5.json` and put the **portfolio ids** (GB LOCAL area 33, FI XBID area 3) into `Trading:Guard:Portfolios`. Area 3 is **FI**, NO1 is area 8 (R-49); session 5's XMOD2 ran in FI. Credentials: in the client's `appsettings.local.json` (copied into the build) or in this file. `Blackhole:Script` = `/usr/local/sbin/bapi-blackhole.sh`. The runner passes the file as `BINARY_API_SETTINGS`, so it wins over `appsettings.local.json`.
5. O8 runs the STOMP reference client (`NPS.ID.PublicApi.Client`) read-only with its own `appsettings.local.json`. Its command line wins over that file (since R-50), so the runner's `Demo:SendOrders=false`, `Demo:TradingSubscriptions:0=throttlingLimits` and `Recording:Directory=$S5_DIR/o8-recordings` apply; the runner still checks the client's `session.json` and stops it at once if it runs with anything else than `throttlingLimits` and no demo orders. It stops the client with SIGTERM and reads the DISCONNECT receipts from its `client.stopped` event (R-47). **The reference client needs (R-46):**
   - the **.NET 8 runtime** (`net8.0`): `sudo apt-get install -y dotnet-runtime-8.0`; check with `dotnet --list-runtimes` (`Microsoft.NETCore.App 8.…`);
   - NP's NuGet package **`NPS.ID.PublicApi.Models`** from the GitHub feed `https://nuget.pkg.github.com/NordPool/index.json` (the repo's `nuget.Config` holds placeholder credentials, and Linux does not find it under that case). Either add the feed with a GitHub token (`dotnet nuget add source https://nuget.pkg.github.com/NordPool/index.json -n NordPool -u <github-user> -p <token> --store-password-in-clear-text`), or copy the `.nupkg` from the Windows NuGet cache (`%USERPROFILE%\.nuget\packages\nps.id.publicapi.models\<version>\`) into a folder and add it as a local source (`dotnet nuget add source ~/nuget-local -n local`).
   - The runner keeps the build output (`o8-build.log`, session 6: `s6pre-refclient-build.log`) and logs its last lines on failure.
6. Try it offline first: `tools/session5.sh run --fake --time-scale 0.05` (builds the fake servers, uses a copy of the client **without** `appsettings.local.json`, about 10 minutes). It works in `~/bapi-session5-fake`, so its state never mixes with the real run's.

**Run and stop:**

```bash
cd ~/src/public-intraday-api-net-example/NPS.ID.PublicApi.BinaryApiClient
nohup tools/session5.sh run > ~/bapi-session5/runner.out 2>&1 &     # walk away
tools/session5.sh status                                            # steps so far, client, logins, guard
tools/session5.sh stop                                              # control/STOP: guard trips, cleanup, S5END
```

- `run [--from <ID>] [--skip <ID,…>] [--new] [--no-build]`. A new `run` resumes after the last finished step (`session5.state.json`); `--new` starts over. `S5_DIR` (default `~/bapi-session5`) holds `control/`, the state, `session5.log`, `client-session5.out` and the client build.
- Steps: `S5PRE` (preconditions; the only step whose failure stops the run: no other client process, first PMD login accepted, guard enabled with portfolios, free disk ≥ 10 GB; without a working `sudo -n … status` only G1a/G1d are skipped), `S5SETUP` and `A7d` (`tools/session5/*.scn`), `LOC2`, `XMOD2`, `O8`, `G1c`, `G1b`, `G1a`, `G1d`, `G1e` (runner logic: they pick contracts and portfolios, resolve order ids, follow the reconnect probes), `S5END` (always: `trading cleanup`, `quit`, `blackhole.sh clear`), then `session5-summary.md` in the last session directory (written after S5END, R-51).
- G1 probe interval after "can login only once": `S5_PROBE_MS` (all steps) or `S5_PROBE_MS_<ID>` (one step), default 15000 (R-52; session 5 ran with 90000).
- A failed step is recorded and the run moves on. Probing respects the login budget: at `logins.last20m` ≥ 16 the connection is held until the count is below 12 (`S5_LOGIN_HOLD` / `S5_LOGIN_RESUME`).
- **Kill switch:** creating `control/STOP` (what `stop` does) trips the order guard within 5 s: our orders are deactivated and every further order is refused. The runner then skips the remaining steps and runs `S5END`.
- G1b kills the client with `kill -9` and restarts it: the steps after it record into a **new** session directory; the summary lists both.

---

## 14. Unattended session 6 (humans)

`tools/session6.sh` runs session 6 (PLAN-session-6, R-57) like `session5.sh`: it builds and starts the client detached in **WSL2 / Linux**, runs the steps, keeps a state file and resumes. Both runners share `tools/session-lib.sh` (log, state, `x`, `mark`, `zz`, `start_client`, `watch_login`, `run_scn`, `order_cycle`, `g1_cut`, `run_step`) and `tools/session5/s5lib.py`.

**Setup delta since session 5** (otherwise as §13):

1. **Re-copy the root-owned `blackhole.sh`** (R-53 added `on-many`, `off-many`, `outage`): the same `sudo install …` line as in §13 step 3. The sudoers entry stays. Check: `sudo -n /usr/local/sbin/bapi-blackhole.sh status` ends with `outage: off`.
2. The reference client (S6PRE P4 builds it only to check it; a failure does not stop the run): .NET 8 runtime and the NuGet package, see §13 step 5.
3. Settings: copy `appsettings.session6.example.json` to `~/bapi-session6/appsettings.session6.json` and fill in the portfolio ids (GB LOCAL area 33; NO1 XBID area **8**). S6PRE refuses an XBID area other than 8 and `AbortExisting: true` anywhere.

**Run and stop:**

```bash
cd ~/src/public-intraday-api-net-example/NPS.ID.PublicApi.BinaryApiClient
tools/session6.sh run --fake --time-scale 0.05                       # optional dry run first (~20 min, ~/bapi-session6-fake)
nohup tools/session6.sh run > ~/bapi-session6/session6.out 2>&1 &    # walk away
tools/session6.sh status                                             # steps so far, client, logins, blackhole.sh status
tools/session6.sh stop                                               # control/STOP: guard trips, cleanup, S6END
```

- `run [--from <ID>] [--skip <ID,…>] [--new] [--fake] [--time-scale <x>] [--no-build]`; `S6_DIR` (default `~/bapi-session6`). `--skip G1f,G1f2` or `--skip G1h-T,G1h-P` if a decision (D-S6-2, D-S6-3) is vetoed.
- Steps (PLAN-session-6 §3): `S6PRE` (P1–P6; only its failure stops the run; P6 = one `conn stomp open`: accepted → it stays open for LOC3, refused → the text is recorded), `S6SETUP` (`tools/session6/S6SETUP.scn`: `csub`, `dasub`, `lvsub 8 33`, `cfgsub`, `oersub`, `ptsub`, `resub on`), `LOC3` (only after P6 accepted: STOMP `streaming/contracts` + `streaming/localview/33`, the guarded GB LOCAL order cycle, our order ids as `I<n>` in the STOMP local view, `conn stomp stop` → receipt), `G1a-1…3` / `G1e-1…3` (cut the PMD / TRD flow, 60 s, drop; probe `15000;repeat`; after 10 min hold, final probe at +20 min), `G1g` (`net cut pmd,trd on`, 60 s, both dropped; `60000;repeat`, 25 min), `G1f` (`net outage 20`, `S6_OUTAGE_S`; the sockets are left alone; `60000;repeat`, 25 min; a socket that never ends within 3 min after the restore counts as "survived"), `G1f2` (only when G1f or G1g took > 8 min: the longer one again with `180000,300000;repeat`, 30 min), `G1h-T` / `G1h-P` (cut, 60 s, `conn <c> abortexisting once`, drop: the first reconnect carries `abortExisting=true`; then `15000;repeat`, 10 min), `S6END` (`trading cleanup`, `conn stomp stop`, `blackhole.sh clear` and an empty `status`, `quit`).
- Before every G1 step the runner waits until PMD and TRD are connected with unchanged sessions for 2 min. After every cut or outage step, and on any exit of the runner, it runs `blackhole.sh clear`. It never starts an outage longer than 60 s. Past 4 h it skips G1f2, G1e-3 and G1a-3 (whichever is still ahead).
- Probing (R-55): `probe_schedule <conn> "<ms>[,<ms>…][;repeat]"` before the trigger, then `s5lib.py probe-watch`, which sets the delay of each next attempt with `conn <c> backoff initial=max=loginonce=<ms> jitter=0`, holds at the cap, runs the final probe, and holds while `logins.last20s` ≥ 8 or `last20m` ≥ 600 (`S6_BUDGET_20S` / `S6_BUDGET_20M`, mark `probe.budget-wait`). The saved back-off is put back after each step.
- Outputs in the last session directory: `session6-summary.md` (steps with the probe results per connection, the ghost table with min / median / max per scenario, guard events, evidence commands), `ghost-table.csv`, `session6.log`, `session6.state.json`; copies in `D:\TestFolder\binary-api-session6\` (`S6_COPY_DIR`).
- `--fake`: FakePmdServer with `--ghost-seconds 60 --abort-existing trd` (PMD ignores `abortExisting`, to show that path) and FakeStompServer; G1f is simulated by `net cut` of both flows plus drops (loopback cannot be outaged); time scale applies to waits and caps (caps at least 90 s, above the fake's 60 s ghost), not to the 4 h limit.

---

## 15. Running in Azure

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

**Configuration layers (A34):** the image holds `appsettings.unattended.example.json` (§12: back-off, silence,
`AutoResubscribe`, `Pmd:StartupCommands` `csub` + `lvsub 8 9 10 11`, `Stomp:StartupCommands`); the Bicep sets only the
Azure deltas as `BinaryApi__…` env vars (folders, rotation, upload, credentials from Key Vault, prod hosts). Nobody
types subscriptions: the startup commands run on the first `connected` (§5). Check `startup.commands` `done`.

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


---

## 16. PowerDesk feature testing

A local client on member test drives the **Brady TEST company** like PowerDesk does, to test PowerDesk's reaction to order flows (batches, rejections, foreign actions, crosses). Everything here is trading: only when the user asked, and only after the user's "safe to run".

### Safety rules

1. **Test host only.** `force`, `foreign=yes` and `cross` check the test host themselves, also with `RequireTestHost` false and `cross` also with the guard off. `status.warnings` shows `"not a test host"` otherwise.
2. **Only the Brady TEST company and its `Guard:Portfolios`** (N03263-16, -24, -25 in the profile). Never another company's orders or portfolios.
3. **`trading cleanup` at the end of every run**, then check `stillActive` in `guard.cleanup`. A `no-ack:` entry is not deactivated: look it up by hand.
4. **Never act on other companies' orders.** `foreign=yes` and `cross` are for orders of the Brady TEST company. `cross` is an ordinary IOC order at the target's price, matched by price-time priority against **any** resting order at that price or better, not necessarily the named target, so it can trade with another company: check the `[CROSS]` output (contract, side, price) against the book (`localview area=<a> contract=<c>`) before you rely on it.
5. **A fill of a `cross` order does not trip the guard; any other fill of ours does** (`guard.tripped`, then every order is refused until restart). Do not restart to get round a trip: report it.
6. **`ca-binapi-mt` must be Stopped before a local pdtest run** (`binapi-az.sh status mt`: `runningStatus` Stopped, empty replica list). It uses the same users; one session per user, never both at once. `status.warnings` shows `"<CONN> refused: can login only once …"` when the user is active elsewhere: stop and report.
7. **`cross` only on Brady TEST orders.** With the guard on, a foreign target whose portfolio is unknown (found only in the local view) is refused as `portfolio`, and `force` does not bypass it: subscribe `oersub`, so the target shows in `orders`, and its portfolio must be in `Guard:Portfolios`. Our own orders as targets are unaffected. With the guard off there is no portfolio check and no `AllowForeign` is needed (the test host still applies). A cached target must be active: an inactive one (state not ACTI) fails the command, guard on or off, and `force` does not bypass it.
8. **Invalid orders need `force`.** A `batch` with `invalid=…` (default override `qty=0`) is refused by the guard as `quantity` (other invalid values may pass it), and one refusal refuses the whole batch. With `force` the batch goes out, and `force` then bypasses every rule except `tripped` and the test host **for every order of that batch**. Keep such batches small, on a Brady TEST portfolio and area from the profile.
9. `force` and `foreign=yes` are for the cases the user names. Do not add them to get a refused command through.

### Start (human)

```bash
export BINARY_API_SETTINGS=<path>/NPS.ID.PublicApi.BinaryApiClient/appsettings.pdtest.example.json
export BINARY_API_CONTROL_DIR=D:/TestFolder/binary-api-pdtest
dotnet run --project NPS.ID.PublicApi.BinaryApiClient
```

Credentials stay in `appsettings.local.json`. The control folder `D:\TestFolder\binary-api-pdtest` keeps these runs apart from the others.

### Recipe

```bash
B=D:/TestFolder/binary-api-pdtest/bapi.sh
$B status                                  # connected? warnings empty? lastSeq, wsSessions
$B exec cfgsub ; $B exec oersub ; $B exec ptsub ; $B exec csub ; $B exec lvsub 8 9
$B exec mark PDT1 start: <goal>
$B localview area=8 contract=<id>         # the book of the contract: <p> comes from here, at a distance that meets the guard
$B exec order side=buy qty=100 price=<p> contract=<id> tif=GTD expire=30 portfolio=N03263-16 area=8 market=xbid 'clientOrderId="  "'      # two spaces count as populated
$B exec batch n=20 invalid=10% force clientOrderId=T1 qty=10 price=<p> contract=<id> tif=GTD expire=30 portfolio=N03263-16 area=8 market=xbid
$B exec deac <foreignOrderId> portfolio=N03263-24 market=xbid foreign=yes
$B exec cross <targetOrderId>               # check the [CROSS] line against the book first
$B events after=<cursor> clientOrderId=T1-003 wait=10     # the frames of one order
$B exec trading cleanup
$B exec mark PDT1 end
$B evidence PDT1                          # evidence/PDT1/trading.json: request, ack, reports per requestId
```

- Subscribe `cfgsub`, `oersub`, `ptsub`, `csub` and `lvsub <areas>` first: the guard needs the contract and the local view (`book-unknown` otherwise), and `cross` needs the order cache or the book of the target.
- `<foreignOrderId>` and `<targetOrderId>` are different orders: the first is deactivated, the second must still be active (an inactive cached target is refused).
- The examples pass the pdtest guard as written (qty <= 1000, GTD with `expire` <= 60 or IOC, areas 8 / 9, listed portfolios, a `price` that satisfies the distance rule); the invalid-order batches carry `force`.
- Under the pdtest profile a plain `order` (qty 3000, GFS) is refused. Give `qty<=1000 tif=GTD expire=<min>` (`expire` <= 60) or `force`.
- Correlate with `sent[].requestId`, `sent[].clientOrderIds` / `orderIds` and `events clientOrderId=` / `orderId=` / `requestId=`. `sent[].sentAt` is the send time.
- `events clientOrderId=` is an exact string match. `orderId=` of a `cross` target finds the target's reports, not the cross request.

### Empty and odd client order ids

The tokenizer and `bapi.sh` quoting are in §5 (Quoting). In Git Bash the shell removes double quotes, so quote the whole token with single quotes:

| Client order id | `bapi.sh` | `.scn` |
|---|---|---|
| empty `""` (needs `force`) | `$B exec order 'clientOrderId=""' force …` | `exec order clientOrderId="" force …` |
| two spaces | `$B exec order 'clientOrderId="  "' …` | `exec order clientOrderId="  " …` |
| `abc/1#x` | `$B exec order 'clientOrderId=abc/1#x' …` | `exec order clientOrderId=abc/1#x …` |
| find the empty id | `$B events 'clientOrderId='` | `wait-for conn=TRD clientOrderId="" timeout=10` |
| find `abc/1#x` | `$B events 'clientOrderId=abc/1#x'` | `assert events conn=TRD clientOrderId=abc/1#x >= 1` |

Under the guard an empty id is refused as `client-order-id` unless `force`, because NP wants a unique, always populated id; the `force` order is then recognised by its label or fields (§5 Ownership on NP). `bapi.sh events` takes `key=value` arguments: `clientOrderId=` (empty) is the empty id. `text=` sends an empty text.

Scenario example:

```text
id: PDT2
title: batch with 10 percent invalid orders, then cleanup
exec batch n=10 invalid=10% force clientOrderId=${prefix} qty=10 price=${price} contract=${contract} tif=GTD expire=30 portfolio=N03263-16 area=8 market=xbid
wait-for conn=TRD type=trading_ack count=1 timeout=15
assert events conn=TRD clientOrderId=${prefix}-000 >= 1
exec trading cleanup
```

Our orders carry `[bapi <request id>.<index>]` in their label (`text`) unless `text=` is given. On NP (a PENDING ack without an order id) ownership comes from the execution report: by that label, a unique client order id, or the order fields (§5). Orders with a non-empty client order id are recognised by it; a forced empty-id order only by label or fields, within 60 s (§5).

### Reading the result

- `guard.order-refused` `rule`, `guard.order-forced` `bypassed`, `guard.foreign-action`, `guard.cross-fill`, `guard.tripped`, `guard.cleanup` (§7).
- `trading.json` in the evidence folder: one item per request, with its ack, errors and the reports that name its order ids. The fake server's rejections (`tools/FakePmdServer/README.md`) give `ILLEGAL_FIELD` to the good orders of a batch without `rejectPartially=true`; that is the fake only.

### Guard order of checks (pdtest)

- Per order the guard checks, in this order: `tripped`, `test-host`, `not-ours`, `market-area`, `portfolio`, `client-order-id` (an empty `""` id of an `order` or batch order; a whitespace id counts as populated; `force` bypasses it), `contract-state`, `lead-time`, `quantity`, `tif`, `expire`, `book-unknown`, `distance`, `self-cross`, then the limits. The first failing rule is reported.
- A `batch` checks its orders one after another and stops at the first refusal. A valid first order that would cross one of our resting opposite orders therefore refuses the whole batch as `self-cross`, before the invalid order's `quantity` is reached. Run `trading cleanup` between such tests, or pick the side and price accordingly.
- With an empty opposite side the bounds apply instead of the distance rule. The pdtest profile sets neither, so the defaults hold: a buy needs `price <= EmptyBookMaxBuy` (0), and a sell is refused (`EmptyBookMinSell` is `long.MaxValue`).
- `cross` without `portfolio=` takes the portfolio from the configuration: `cfgsub` must have answered first.
