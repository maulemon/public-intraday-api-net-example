# Binary API client: events, checks, gotchas

The event model, the consistency checks, and the less common gotchas.

## Gotchas

The five most common are in the agent guide (`AGENTS.md` in the repo, `README.md` in the control folder), section Gotchas.

| Situation | What it means / what to do |
|---|---|
| `ok:false`, `error:"Unknown command…"` | Typo. Run `bapi.sh help` |
| A PMD "already exists" error after a reconnect, with startup commands and `AutoResubscribe` on | Expected, not a finding about the server. If a socket was lost while a startup run was in progress, the next `connected` runs `AutoResubscribe` first and then repeats the startup lines, so a subscribe can be sent twice. STOMP answers the repeat with `sent:[]` ("already subscribed") instead |
| `status.trading` is `{"enabled":false}` and `order` says "Trading is disabled" | `Trading:Enabled=false`. Not a fault; the client cannot trade and you must not try to enable it |
| A connection stays disconnected and `status` shows `hooks.backoff.givenUp: true` | `MaxAttempts` was reached (`connection.given-up`). It is held like `conn <c> hold`; `conn <c> resume` retries and resets the counter |
| `conn pmd2 open` → "API User … can login only once. Disconnecting" | MT allows **one PMD session per user** (A5, 2026-12-04). The rejected connection keeps retrying with back-off; run `conn pmd2 stop`. Repeated logins trigger "Login Throttling limit reached" |
| `wsSession` changed between two `status` calls | A reconnect happened. Look for `ws.ended`, `ws.close` and `ws.error` events to see why |
| `events` reply has `"source":"disk"` | Memory no longer holds that range; the events were read from the recording. `wait` does not apply to disk reads |
| Event data looks truncated in the console | The console is not the source of truth. Use `events` or the `.ndjson` files |
| `localview area=X contract=Y` gives 404 | Not subscribed to that area, no snapshot yet, or the wrong contract id. Use `localview area=X` to list books |
| `type` filter returns nothing | Types use snake_case (`local_view`, not `localView`); the frame's own fields use camelCase. STOMP message types are the topic names (`localview`, `contracts`) |
| A frame has `"compact": true` and no `frame` | `Recording:CompactDeltas` is on: decode `raw` with `schema/schema.pb` ([recordings](recordings.md)). Memory and `events` from memory still have the full frame. Only incoming PMD / PMD2 deltas are compacted; TRD frames never are. Older recordings may hold compact TRD lines that `clientOrderId=` / `orderId=` cannot match |
| `status.warnings` is not empty | Strings: `"<CONN> refused: can login only once at <ts> (same user active elsewhere?)"` (cleared by the next accepted `connected`; stays through `conn <c> stop` / `hold`), `"trading guard off"`, `"not a test host"` (the last two only with trading on). With the shipped settings: `["trading guard off"]` |
| A frame has `"rawRemoved": true` | Redacted (username or company users); the wire bytes were dropped on purpose |
| Files are `pmd-0001.ndjson`, `pmd-0002.ndjson.gz`, … | Hourly rotation (and optional gzip). The bundled tools read all segments |
| `localview.unknown-contract` appears 10 s late | A book for an unknown contract waits 10 s for its contract. If the contract arrives, `check.cross` `book-before-contract` is recorded instead |
| `crossed-book` is quiet but books are crossed | Crossed custom blocks are counted (`localview.crossed-book-custom-block` in `checks`), not recorded as events |

## Event model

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
| `guard.order-forced` | conn `ALL`. Recorded instead of `guard.order-allowed` for a command with `force`: the same fields plus `bypassed` (the rule that would have refused, or `none`). With the guard off: `{cmd, guard:"off"}` and nothing else changes ([pdtest](pdtest.md)) |
| `guard.foreign-action` | conn `ALL`. `deac` / `modify` with `foreign=yes`, or `cross`: `cmd`, `orderId` / `clientOrderId`, `portfolio`, `market`, `cached`; `cross` adds `ours`. Guard off: the same with `guard:"off"`, recorded only ([pdtest](pdtest.md)) |
| `guard.cross-fill` | conn `ALL`. A fill (`orderId`, `action`) or private trade (`tradeId`, `orderId`) of an order entered by `cross`. Does **not** trip the guard ([pdtest](pdtest.md)) |
| `guard.cleanup` / `guard.tripped` | cleanup: `trigger` (`command`, `scenario <ID>`, `quit`, `ctrl-c`, `sigterm`, `trip`), `deactivated`, `stillActive` (order ids, or `no-ack:<requestId>` / `no-ack:<requestId>#<i>` for an entry never acked and not addressable by a unique client order id), `noAck`, `skipped` (`<orderId>:portfolio-not-in-guard-list`: ours but outside a non-empty `Guard:Portfolios`, never deactivated, still in `stillActive`); trip: `reason` (R-42) |
| `send.start` | `bytes`, `messageType`. Recorded before sending a frame of 64 KiB or more; the `out` frame follows when the send completes |
| `ws.close-sent` / `ws.close` | `initiator` (client or server), `status`, `statusName`, `description` |
| `ws.ended` | `endedBy`, `state`, `closeStatus`, `connectedForMs` |
| `ws.error` / `reconnect.wait` / `connection.stopped` | the exception; the back-off: `delayMs`, `nextAttempt`, and (R-32) `attempt` (consecutive failed attempts), `maxAttempts`, `reason` (`handshake-failed` \| `server-close` \| `abort` \| `error` \| `silence`), `capped` (delay hit `MaxDelayMs`), `textRule` (`throttled` \| `login-once` \| null: a configured minimum delay applied because of the server text; TRD also `disconnected-by-other-session` \| `disconnected-by-operator` from the error code, R-54: these reconnect at the normal delay); the final attempt count |
| `connection.given-up` | `attempts`, `maxAttempts`, `lastReason`, `lastCloseStatus`, `lastCloseDescription`, `lastError`, `sinceFirstFailureMs`. The connection is then held (`connection.held`) until `conn <c> resume` (R-32) |
| `logins.warning` | `last20s`, `last20m`, `byConn`. Recorded once each time the login counter crosses `LoginWarn20s` / `LoginWarn20m` (conn `ALL`). A login = an HTTP 101 upgrade on PMD, PMD2 or TRD, or one STOMP `CONNECT` sent. Record-only: logins are never blocked. The counts are in `status` `logins` (R-32) |
| `resubscribe.auto` | Just before the automatic (or manual) resubscribe frames are sent: `conn`, `wsSession`, `previousWsSession`, `items` (e.g. `["contracts","deliveryAreas","localView:[8,3,9]"]`), `trigger` (`reconnect` \| `resume` \| `manual`); STOMP adds `idMap` (old → new `sub-N`) (R-31) |
| `startup.commands` | One run of a connection's startup commands ([commands](commands.md)): `conn` (`PMD` or `STOMP`), `wsSession`, `attempt` (1, 2, … until `done`), `lines` (per line `line`, `ok`, `error`), `done` (true = every line ok, never runs again in this process). Failure is recorded, never fatal |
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
| `check.localview` / `check.contract` / `check.cross` | `kind`, `occurrence`, `details`. See [events](#consistency-checks) |
| `guard.print-off` / `guard.disk-low` / `guard.disk-critical` | long-run protections ([operations](operations.md)) |
| `checks.snapshot` | every hour: all check counters and rates per connection |

**`status` fields for the unattended profile** (no names or secrets in them):

| Field | Meaning |
|---|---|
| `environment` | `MemberTest` or `Production` (`Production` refuses to start with trading on). Also in `session.json` |
| `trading.enabled` | `false` = `Trading:Enabled=false`: no TRD socket; the other `trading` fields are absent |
| `stomp.separateUser` | `true` = STOMP logs in with `Stomp:Username` (a different name from the main user); `false` = it uses the main user |

## Consistency checks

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
