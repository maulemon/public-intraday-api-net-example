# NPS.ID.PublicApi.Client: STOMP client as a read-only recorder

The reference client for the Nord Pool **STOMP over SockJS** APIs: Trading API 2.0 (`Endpoints:Trading`) and STOMP
market data (`Endpoints:MarketData`). With the settings below it connects, subscribes, **records everything**
to NDJSON and disconnects cleanly. It sends **no orders** unless `Demo:SendOrders` is true.

## Settings

Standard .NET configuration: `appsettings.json`, then the git-ignored `appsettings.local.json`, then environment
variables (`Section__Key`). Note that `appsettings.local.json` is read after the environment, so it wins.

| Setting | Default | Meaning |
|---|---|---|
| `Credentials:UserName`, `Credentials:Password` | none | SSO user. Never commit them |
| `Demo:SendOrders` | `false` | `true` enters a demo order (SELL LIMIT 3000 @ 2500 on a random ACTI contract), deactivates it, and sends two invalid requests. **Real orders** on the environment. Needs trading and market data enabled |
| `Demo:TradingSubscriptions` | not set = all four | Subset of `configuration`, `orderExecutionReport`, `privateTrade`, `throttlingLimits` (case-insensitive). Unknown value: error, exit before connecting. Do not put a default list into `appsettings.json`: arrays from several sources are merged by index |
| `Endpoints:Trading:Enabled`, `Endpoints:MarketData:Enabled` | `true` | `false`: that connection is not opened and its subscriptions are skipped. At least one must be enabled |
| `Endpoints:<x>:UseTls` | `true` | `false`: plain `ws://` (local fakes only). The port is still `SslPort` |
| `Endpoints:<x>:Host`, `SslPort`, `Uri`, `HeartbeatOutgoingInterval`, `EnablePermessageDeflate` | see `appsettings.json` | unchanged |
| `Sso:Uri`, `Sso:ClientId`, `Sso:ClientSecret` | see `appsettings.json` | unchanged |
| `Recording:Enabled` | `true` | write the NDJSON recording |
| `Recording:Directory` | `recordings` | parent folder (relative to the working directory); each run gets `<yyyyMMdd-HHmmssZ>/` |
| `Recording:Redact` | `true` | see Redaction |

Market data subscriptions (when enabled) are unchanged: delivery areas, contracts, local view (area 3), ticker, my ticker,
public statistics, capacities and ATC capacities.

## Session 4 A5 configuration (trading only, read-only)

```json
{
  "Demo": { "SendOrders": false, "TradingSubscriptions": ["orderExecutionReport", "privateTrade"] },
  "Endpoints": { "MarketData": { "Enabled": false } },
  "Recording": { "Enabled": true, "Directory": "D:\TestFolder\stomp-trading", "Redact": true }
}
```

Put it into `appsettings.local.json` (next to the credentials). Stop with Ctrl+C and wait for `Client stopped`.

## Recording format

`<Directory>/<run>/` contains `session.json` (start time, tool version, endpoints with host and port only, requested
subscriptions, `demoSendOrders`; no credentials), `stomp-trading.ndjson` and `stomp-md.ndjson`. One JSON object per line,
flushed when written:

| Field | Meaning |
|---|---|
| `seq` | increasing across both files of the run |
| `ts` | UTC, ISO-8601, milliseconds |
| `conn` | `TRADING` or `MARKET_DATA` |
| `dir` | `in` (server to client), `out` (client to server), `ctl` (lifecycle) |
| `type` | for frames the lower-case STOMP command (`message`, `error`, `receipt`, `connected`, `connect`, `subscribe`, `unsubscribe`, `send`, `disconnect`); else the event name |
| `command`, `headers`, `body` | frames only: all headers (`subscription`, `destination`, `x-nps-sent-at`, `x-nps-snapshot`, `x-nps-sequenceNo`, ...), the full body (parsed JSON when valid, else text) |

Events:

- **in:** every received STOMP frame of any command, and SockJS `o` (`sockjs.open`) and `c[...]` (`sockjs.close`, `text`). Other text is `ws.text-frame`.
  SockJS `h` is not written per heartbeat. `ctl` `sockjs.heartbeats` (`in`, `out` counts, cumulative) appears every 10 minutes and once at close.
- **out:** every sent STOMP frame. Heartbeat frames are only counted.
- **ctl:** `sso.token` (`reason`, `expiresIn`, `validTo`; never the token), `connection.open` (`host`, `port`, `tls`),
  `connection.closed` (`initiator` client, server or error; `code`, `status`, `reason`), `error` (exceptions), `client.stopping`, `client.stopped` (`receipts`: whether the RECEIPT of each DISCONNECT arrived).

Where it hooks in: `WebSocketConnector.HandleReceivedMessageAsync` records each received WebSocket text message before
anything filters it (so `ERROR`, `RECEIPT`, `CONNECTED` are included); `WebSocketConnector.SendAsync` records each sent message.

### Redaction (`Recording:Redact` = true)

- Tokens (`X-AUTH-TOKEN`, token refresh `newToken` / `oldToken`, any token seen) and the password are **always** replaced by `<token>`, also when `Redact` is false.
- The username is replaced by `<username>` everywhere (headers, `/user/<username>/...` destinations, bodies).
- In any JSON object with a `userId` that is not the own user, `userId` becomes `<company-user>` and `text` becomes `<redacted>`
  (order execution entries, private trade legs). The own user is the username or the `userUUID` of the configuration message, which is learned from the configuration snapshot (subscribe `configuration` to get it). Until it is known, other ids count as foreign.
- `companyUsers` in the configuration becomes a count.
- `orderId` and the other order fields stay intact.

## Stopping

Ctrl+C and process termination (`ProcessExit`) run one clean stop: UNSUBSCRIBE for the open subscriptions, then a STOMP `DISCONNECT`
with a `receipt` header on every open connection, up to 2 s for the `RECEIPT`, then WebSocket close 1000. The process exits after that
(normally well under a second; worst case about 6 s). A STOMP session left open on the server can block new logins of the same user.

## Running against the fake server

See [`tools/FakeStompServer/README.md`](../tools/FakeStompServer/README.md). Run the client from a **scratch copy**
(`dotnet publish -o <dir>`, then delete `appsettings.local.json` there), because `appsettings.local.json` overrides the environment:

```text
Endpoints__Trading__Host=localhost       Endpoints__Trading__SslPort=5098       Endpoints__Trading__UseTls=false
Endpoints__MarketData__Host=localhost    Endpoints__MarketData__SslPort=5098    Endpoints__MarketData__UseTls=false
Sso__Uri=http://localhost:5098/connect/token
Credentials__UserName=fake-user          Credentials__Password=fake-password
```
