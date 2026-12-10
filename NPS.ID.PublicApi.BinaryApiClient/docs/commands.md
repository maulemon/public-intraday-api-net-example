# Binary API client: console commands

Every console command for `exec`: PMD, STOMP, connection flows, network, injection, and trading with its order guard.

## Console commands (for `exec`)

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

**Startup commands** (`Pmd:StartupCommands`, `Stomp:StartupCommands` in the settings, [operations](operations.md)). Subscribe lines run by the client itself, so an unattended process needs nobody to type them:

- PMD lines start with `csub`, `dasub`, `lvsub`, `tsub`, `pssub`, `h2hsub` or `atcsub`; STOMP lines with `stomp sub`. Anything else (trading, disruptive, `unsub`) is a startup error naming the line. Only PMD and STOMP have them (not PMD2, not TRD).
- They run in order, as if typed for `exec`, on the **first** `connected` of that connection in this process, even when earlier logins were refused. A line fails when it is not ok or (PMD) sends nothing; then all lines run again on the next `connected`. After the first run where every line is ok they never run again: `AutoResubscribe` covers later reconnects.
- Each run is recorded as a `startup.commands` ctl event ([events](events.md)).

**Connection flows** (`<c>` = `pmd`, `trd`, `pmd2` or `stomp`)

| Command | Effect |
|---|---|
| `conn <c> close` | Graceful close (code 1000). Auto-reconnects **immediately** with a **new `wsSession`** |
| `conn <c> abort` | Kills the socket without a close handshake (simulated network failure). Reconnects after the back-off (default 1 s, doubling to 30 s; configurable, see `conn <c> backoff` and `Reconnect` in [operations](operations.md)) |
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

**Quoting.** The console, `exec` and `.scn` `exec` lines split on whitespace (spaces and tabs). A `"` starts a quoted part that ends at the next unescaped `"`; inside quotes `\"` is a quote and `\\` a backslash, any other `\` is literal (`abc\1` stays `abc\1`). Quotes may sit inside a token: `clientOrderId="  "` gives `clientOrderId=` plus two spaces. An unterminated quote fails the command. `send` and `mark` keep the plain split: their text is raw (JSON quotes are kept, a `mark` text is not unquoted). An empty value (`key=`) is allowed only for `clientOrderId` and `text`. **`bapi.sh` joins its arguments with spaces and the shell removes double quotes first**, so from Git Bash put single quotes around a token that holds them: `bapi.sh exec order 'clientOrderId=""' force` (an empty id needs `force` under the guard, [pdtest](pdtest.md)). In a `.scn` file write the quotes as they are ([pdtest](pdtest.md)). `clientOrderId` and `text` are sent verbatim (never trimmed or padded).

**Trading. Only when the user asks.** With `Trading:Enabled=false` ([operations](operations.md)) there is no TRD connection: every command below, `trading …`, `hb trd`, `conn trd …`, `send trd …`, `net cut …trd…` and the `.scn` step `assert connected trd` fail with `ok:false`, "Trading is disabled", and `orders` / `configuration` answer 404 with the same text. `status.trading` is `{"enabled":false}`.

| Command | Effect |
|---|---|
| `oersub [n]` / `oerunsub` | Order execution reports |
| `ptsub [n]` / `ptunsub` | Private trades |
| `cfgsub` / `cfgunsub` | Configuration and portfolios |
| `tlsub` / `tlunsub` | Throttling limits |
| `order [k=v …] [force]` | Enters an order. Keys: `side qty price contract portfolio area market tif expire expireAt state text clientOrderId`. Defaults: SELL LIMIT GFS qty=3000 price=2500 on a random tradable contract. Needs `csub`, `cfgsub` and `oersub` first. `clientOrderId` is sent verbatim (`""`, spaces, `abc/1#x`); without the key it is a GUID. Nord Pool rejects an id used before, also of a hibernated or deleted order (seen on NP TEST: a PENDING ack, then a second ack REJECTED `ILLEGAL_FIELD`), and rejects an empty id (`MISSING_REQUIRED_FIELD`); the order guard refuses an empty id unless `force` ([pdtest](pdtest.md)). `expireAt=<ISO-8601 UTC \| unix ms>` is sent unrounded (past values allowed), implies GTD unless `tif=` is given, and wins over `expire=`. `expire=<min>` is rounded down to 5 minutes; `expire<=0` needs `force` (and is still rounded). **Unknown keys are refused** (a typo such as `qtty=50` would send the default), naming the key and listing the allowed ones; the same for `batch`, `modify` and `cross`. **Label:** without `text=` the order's `text` is `[bapi <first 8 of the request id>.<index in the entry>]`; with `text=` (also empty) it is sent verbatim, no marker. `force`: see the guard paragraph |
| `batch …` | One order entry with several orders. **Explicit:** `batch [rejectPartially=true\|false] [force] [common k=v …] ; <k=v …> ; <k=v …>` (tokens before the first `;` are common; `;` alone or as the suffix of a token; a value cannot end in `;`, there is no escape). **Generator:** `batch n=<1..500> [invalid=<pct>%\|<count>] [invalid.<key>=<value> …] [clientOrderId=<prefix>] [rejectPartially=…] [force] [k=v …]`: the invalid orders are spread evenly, they get the `invalid.` overrides (default `qty=0`); ids are `<prefix>-000`, `-001`, … (0-based), GUIDs without a prefix. `rejectPartially` is sent only when typed. A common `clientOrderId=` in the explicit form gives every order the same id. The reply lists every order once (`[BATCH] #i …`); the console and `console.log` show at most 20 and then `... N more`. The contract is resolved per distinct (portfolio, area, market) when `contract=` is not given. Keys per order are those of `order`; the generator also takes `n`, `invalid`, `invalid.<order key>`, `rejectPartially`; in the explicit form `rejectPartially` is allowed in the common group only. Each order without `text=` gets its own `[bapi <request id>.<index>]` label |
| `cross <orderId> [qty=] [tif=] [portfolio=] [area=] [force]` | Enters the opposite order at the target's price (default `tif` IOC, default `qty` = the target's remaining quantity). The target comes from the order cache, else from the local view of any subscribed area; `[CROSS]` in `output` names the source (`order cache` / `local view area N`). Portfolio: `portfolio=` or the first of `Guard:Portfolios` with WRITE on the area. Other keys are refused. A remaining quantity above `MaxQuantity` is refused as `quantity`: give `qty=` or `force`. With the guard on, a target that is not ours and whose portfolio is unknown (found only in the local view, which carries no portfolio) is refused as `portfolio`; `force` does not bypass that, as it does not bypass `tripped` or `test-host`. A foreign `cross` therefore needs `oersub` (the target must appear in `orders`) and its portfolio in `Guard:Portfolios`; our own orders as targets are unaffected. With the guard off there is no portfolio check (the test host still applies). `cross` is an ordinary IOC order at the target's price: the exchange matches it by price-time priority against **any** resting order at that price or better, not necessarily the named target, so it can trade with another company. Check the `[CROSS]` output (contract, side, price) against the book (`localview area=<a> contract=<c>`) first. A cached target must be active: a cached target whose last report state is not ACTI fails the command (`cross target <id> is not active (state IACT)`, before the guard, so also with the guard off, and `force` does not bypass it); local-view targets are resting by definition. With the guard off `cross` needs no `AllowForeign`. Use `cross` only on Brady TEST orders |
| `modify <id\|last> [k=v …] [force]` | Modifies a cached order. Keys: `qty price tif expire expireAt text`. `force` must come **after** the id (`modify <id> force`; `modify force <id>` fails the lookup). `foreign=yes`: any company order ([pdtest](pdtest.md)). An order that is not cached needs `foreign=yes` and `contract= qty= price= tif= portfolio= market= area= side=` (plus `expire=` / `expireAt=` for GTD); `area` and `side` are for the guard only and are not sent |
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

**Ownership on NP (PENDING ack without an order id).** The order id first appears in the order execution report, so an unacked entry slot of ours is matched to a report by (a) its unique non-empty client order id, (b) the `[bapi …]` label in the report's `text`, (c) all sent fields (market, portfolio, client order id compared exactly, contract, area, side, price, quantity, time in force), the oldest slot first. Rule (c) applies only to a slot sent within the last 60 s, and only when the report's `text` is empty or equals the text we sent (marker, or the typed `text=`); a different non-empty text means a foreign order and the slot stays free for our own report. Rules (a) and (b) have no age limit. A stale slot is not dropped: cleanup still lists it under `noAck`. So an order with a typed `text=` and an empty client order id is recognised by its fields and text only within 60 s of sending; after that it is ours only if its order id was acked. One report takes one slot; a slot that already has an order id is never matched; a private-trade leg is ours by order id (or client order id) only, with no field matching. Once matched, the order is deactivated by order id in `trading cleanup`. **On NP TEST** (2026-12-10): the label comes back in the report's `text`; an empty client order id is rejected per order (`MISSING_REQUIRED_FIELD`), so no order with an empty id exists there; a reused id is rejected even when the earlier order is hibernated or deleted. So on NP every order has a unique, non-empty id and rule (a) recognises our report exactly. Rules (b) and (c) matter only where ids can repeat or be empty, such as the fake server, which enforces neither.

**Fills.** A fill or private trade of an order entered by `cross` records `guard.cross-fill` and does **not** trip the guard (a modified resting cross order keeps this); a fill of any other order of ours trips it. A cross fill reported only by client order id after the ack trips (fails safe).

**Cleanup of unacked entries.** Acked orders are deactivated by order id. An entry with no ack yet is deactivated by client order id only when that id is non-empty and unique among our orders; otherwise it is listed in `stillActive` as `no-ack:<requestId>` (`<requestId>#<i>` for the orders after the first of a batch) and never guessed. Cleanup runs at the end of every `run` scenario that entered an order, on `quit`, Ctrl+C / SIGTERM and on a trip. The guard trips on a fill or private trade of one of our orders, on `trading trip`, and when the file `control/STOP` exists (checked every 5 s). `status` shows a `guard` block.
