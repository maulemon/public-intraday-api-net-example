# FakePmdServer

Offline fake of the Nord Pool Binary API, for testing the Binary API client without ever connecting to Nord Pool.
It is **not** part of `NPS.ID.PublicApi.Example.sln`; build it on its own.

What it fakes:

| Endpoint | Behaviour |
|---|---|
| `POST /connect/token` | Fake SSO. Returns `{"access_token": <jwt>, "expires_in", "token_type": "Bearer", "scope": "intraday_api"}`. The JWT carries `exp`, `iat`, `preferred_username: fake-user`, `client_id`; the signature is random. Requests are counted |
| `ws://…/api/v2/{sessionId}` | PMD. Needs an `Authorization: Bearer …` header. Sends `connected{heartbeat_interval_ms}` after the upgrade, then a heartbeat every interval |
| `ws://…/trd/api/v2/{sessionId}` | Minimal TRD: `connected`, heartbeats and the order flow below (no matching, no trades unless injected) |

Subscriptions on PMD: every `ClientFrame` is logged as JSON. `subscribe contract` gets one snapshot of 5 fake contracts, all ACTI: 1001–1003 LOCAL area 8 (delivery in 2 h, 15 min apart), 1004 LOCAL area 33 (delivery in 13 h) and 1005 XBID areas 3 and 8 (delivery in 4 h). `subscribe delivery_area` gets one snapshot (area 8), `subscribe local_view` one snapshot per area (one empty book for contract 1001, revision 1). With `deltas/on` each subscribed area also gets one delta per second. `token_refresh` frames are logged (last 8 characters of the token) and not answered.

## Start

```bash
dotnet build tools/FakePmdServer
dotnet tools/FakePmdServer/bin/Debug/net10.0/FakePmdServer.dll [--port 5099] [--heartbeat-ms 30000] [--expires-in 3600]     [--ghost-seconds 0] [--ghost-same-session-releases] [--other-user-oer] [--abort-existing pmd,trd]
```

It listens on `127.0.0.1` only.

| Option | Default | Effect |
|---|---|---|
| `--ghost-seconds <n>` | 0 (off) | Ghost sessions, see below |
| `--ghost-same-session-releases` | off | A login whose path `sessionId` equals the ghost's `sessionId` is accepted and ends the ghost (tests the client's `conn <c> session keep`) |
| `--abort-existing <pmd,trd>` | none | Endpoints that honour `?abortExisting=true` (R-54), see below; on the others the parameter is ignored |
| `--other-user-oer` | off | After the first order entry of a TRD session, one more ADDED report for an order of another user (`colleague-user`, its own `client_order_id`, same contract/area/portfolio), to test that a cleanup only touches the client's own orders |

## Ghost sessions (`--ghost-seconds`)

Models Nord Pool's "can login only once" after a lost connection (NPQ33), per endpoint (PMD and TRD separately; the user is always `fake-user`):

- A PMD or TRD connection that ends **without a WebSocket close handshake** (client abort, TCP reset, EOF) leaves a ghost for `n` seconds. A clean close (the client's close frame) and anything the server ends itself (`ctl/close`, `ctl/abort`) leave none.
- While a ghost exists, and while **another session of the user on that endpoint is still open** (for example its flow is cut, so the server never saw it end), a new login gets HTTP 101, then an `error` frame `API User fake-user can login only once. Disconnecting` and close 1000 with the same text. On TRD the error also carries `code = SESSION_ERROR_CODE_MULTIPLE_SESSIONS_NOT_ALLOWED` and `is_fatal = true`.
- The first login after the ghost expired is accepted. With `--ghost-same-session-releases` a login with the ghost's `sessionId` is accepted at once (an old session still open with that id is dropped).
- Log lines: `ghost start`, `ghost refused`, `ghost released`; each upgrade logs the client's `ip:port`, each end `clean`, `refused` or `no close handshake`. `stats` has a `ghost` block (seconds, refusals, active ghosts).

Ghost mode is off with `n` = 0, and `ctl/ghost/<n>` changes it at runtime (0 clears active ghosts).

## abortExisting (`--abort-existing`, R-54)

Models the documented TRD recovery aid `?abortExisting=true` (and, for tests, the same on PMD, where Nord Pool does not document it):

- On a listed endpoint, a login whose URL carries `abortExisting=true` is **accepted at once**: the endpoint's ghost is released (`ghost released (…, abortExisting by …)`), and every other open session of the user on that endpoint gets an `error` frame `Session disconnected by other session (abortExisting)` (TRD: `code = SESSION_ERROR_CODE_DISCONNECTED_BY_OTHER_SESSION`, `is_fatal = true`) and a 1000 close. The kicked session leaves no ghost.
- On TRD the `connected` frame then echoes `abort_existing = true` (`false` when asked for on an endpoint that does not honour it; not set when not asked for).
- On an endpoint that is not listed the parameter is **ignored** (log `abortExisting=true ignored`): the login is checked like any other, so during a ghost it is refused.
- `ctl/abort-existing/<pmd,trd|none>` changes the list at runtime.

`--ack-without-order-id` (default off) makes order-entry PENDING acks carry no order id, as on NP; the id then appears only in the execution report (also `ctl/ack-without-order-id/on|off`).

Session 6's fake run uses `--ghost-seconds 60 --abort-existing trd`: G1h-T is released at once, G1h-P shows the "ignored" path.

## Minimal order flow (TRD)

Only what the client's order guard needs; no matching engine:

- `subscribe order_execution_report` → a snapshot of every order the fake knows; `subscribe private_trade` → an empty snapshot. Other subscriptions are logged, not answered.
- Order entry → `trading_ack` (echoes `request_id`, one `PENDING` ack per order) and an ADDED report (`ORDER_ACTION_USER_ADDED`, ACTI) to every OER subscriber: order ids from 9000001, `created_at_ms` = now, `client_order_id`, contract, area, portfolio, side, price, quantity, time in force and expiry echoed.
- Order entry rejections (ack `REJECTED`, `OrderAck.errors`; no report, nothing added). `reject_partially` unset/false and any bad order: **all** orders of the entry are `REJECTED` (the good ones with `ILLEGAL_FIELD`); `true`: only the bad ones, the rest `PENDING` as above. An entry with no orders: `request_errors` `MISSING_REQUIRED_FIELD`.

  | Rule | Code |
  |---|---|
  | `client_order_id` longer than 40 | `FIELD_LENGTH_INVALID` |
  | `client_order_id` not ASCII | `NON_ASCII_CHARACTERS_NOT_ALLOWED` |
  | `quantity` missing or <= 0 | `FIELD_OUT_OF_RANGE` |
  | `unit_price` outside +-999999999 | `FIELD_OUT_OF_RANGE` |
  | `portfolio_id` missing or empty | `MISSING_REQUIRED_FIELD` |

- Modify (price and/or quantity) → `USER_MODIFIED` on the **same** order id, revision + 1. Deactivate → state HIBE, `USER_HIBERNATED`. Unknown order → ack with `ORDER_ERROR_CODE_ITEM_NOT_FOUND`.
- `ctl/trade/<orderId>` sends one private trade (completed, one leg referencing the order) to every private-trade subscriber; `ctl/other-oer` pushes one other-user ADDED report on demand (query parameters in the table below). The local view snapshot of areas 8 and 9 also carries a book for XBID contract 1005 with one bid (4000) and one ask (6000), so guarded prices in normal range pass the distance rule.

## Point the client at it

Never use `appsettings.local.json` (real credentials). Copy the client's build output to a scratch folder, delete `appsettings.local.json` there and write an `appsettings.json` like this (the client reads only these two files, not environment variables):

```json
{ "BinaryApi": {
    "Pmd":     { "Host": "ws://127.0.0.1:5099/api/v2/{0}" },
    "Trading": { "Host": "ws://127.0.0.1:5099/trd/api/v2/{0}" },
    "SsoUrl":  "http://127.0.0.1:5099/connect/token",
    "Username": "fake-user", "Password": "fake-password", "ClientId": "fake", "ClientSecret": "fake",
    "Stomp":   { "Enabled": false },
    "Recording": { "Directory": "<scratch>/sessions" },
    "Control":   { "Directory": "<scratch>/control" } } }
```

Run `dotnet NPS.ID.PublicApi.BinaryApiClient.dll < /dev/null` from that folder and drive it with `<scratch>/control/bapi.sh`.
For STOMP use `tools/FakeStompServer` (`Stomp:Host` `ws://127.0.0.1:5098/user`, `Stomp:SsoUrl` `http://127.0.0.1:5098/connect/token`), or keep `Stomp:Enabled` false.

Examples:

```bash
# Ghosts for 30 s: 'conn pmd abort' → refusals for ~30 s, then accepted; 'conn pmd close' → accepted at once
dotnet tools/FakePmdServer/bin/Debug/net10.0/FakePmdServer.dll --heartbeat-ms 5000 --ghost-seconds 30
# Order flow with a colleague's order, then a trade for our order 9000001
dotnet tools/FakePmdServer/bin/Debug/net10.0/FakePmdServer.dll --other-user-oer
bapi.sh exec oersub; bapi.sh exec ptsub
bapi.sh exec order side=buy qty=1000 price=10 contract=1004 area=33 portfolio=FAKE-PF expire=60
curl -X POST localhost:5099/ctl/trade/9000001
```

## Control

`POST` (or `GET`) `http://127.0.0.1:5099/ctl/<command>`, for example `curl -X POST localhost:5099/ctl/close`.

| Command | Effect |
|---|---|
| `close` | Closes every open session with 1000 "Fake close" |
| `abort` | Drops every TCP connection without a close frame |
| `reject/on`, `reject/off` | New upgrades succeed (101), then get `error{"Error: API User fake-user can login only once. Disconnecting"}` and a 1000 close with the same text. Open sessions are not touched; use `close` to force a reconnect |
| `throttle/on`, `throttle/off` | Same with the text `Error: Login Throttling limit reached. Disconnecting` |
| `ack-without-order-id/on`, `…/off` | Same as `--ack-without-order-id`: the PENDING ack of an order **entry** has no `order_id` (as on NP in T2); the id is only in the execution report. Deactivate and modify acks are unchanged. Default off |
| `mute/on`, `mute/off` | Stops heartbeats and data on open sessions, socket stays open |
| `deltas/on`, `deltas/off` | One local view delta per second per subscribed area |
| `heartbeat/<ms>` | Heartbeat interval announced to **new** sessions |
| `expires/<seconds>` | `expires_in` of **new** tokens |
| `ghost/<seconds>` | Ghost sessions on (`n` s) or off (0); see above |
| `ghost-same-session/on`, `…/off` | Same as `--ghost-same-session-releases` |
| `abort-existing/<pmd,trd\|none>` | Endpoints that honour `abortExisting=true` (same as `--abort-existing`) |
| `trade/<orderId>` | One private trade for that order to every private-trade subscriber (test hook for the client's guard) |
| `other-oer` | One ADDED report of another user to every OER subscriber. Optional query `portfolio market=LOCAL\|XBID area contract side=buy\|sell price qty` (defaults: FAKE-PF, LOCAL, area 8, contract 1001, sell, 99000, 500), e.g. `ctl/other-oer?portfolio=N03263-24&market=XBID&area=8&contract=1005` |
| `stats` | JSON: SSO requests, upgrades, active sessions, frames received by type, `token_refresh` lines with timestamps, ghost state, orders, modes (incl. `abortExisting`) |
| `log[/<n>]` | The last n log lines (default 200) |
| `reset` | Zeroes the counters |
