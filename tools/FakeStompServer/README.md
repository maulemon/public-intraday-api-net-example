# FakeStompServer

Offline fake of the Nord Pool **STOMP over SockJS** API (Trading API 2.0 and STOMP market data), for testing
`NPS.ID.PublicApi.Client` without connecting to Nord Pool. Never use real credentials with it.

```text
dotnet run --project tools/FakeStompServer -- [--port 5098] [--heartbeat-ms 25000]
```

What it does:

- `POST /connect/token` returns a fake JWT (`exp`, `iat`, `preferred_username: fake-user`) with `expires_in` 3600.
- WebSocket on `/user/{server}/{session}/websocket` (SockJS layout). Sends `o` on open and `h` every 25 s.
- STOMP: `CONNECT` → `CONNECTED` (`heart-beat:0,0`). `SUBSCRIBE` → one snapshot `MESSAGE` (`subscription`,
  `destination`, `x-nps-snapshot:true`, `x-nps-sent-at`, `x-nps-sequenceNo`). Body `[]`, except `configuration` (one fake
  portfolio) and `contracts` (one ACTI contract, so a demo order can be built). `UNSUBSCRIBE` and `SEND /v1/command`
  (token refresh): nothing. `SEND` to `orderEntryRequest` / `orderModificationRequest`: logged as **`ORDER RECEIVED`**.
  `DISCONNECT` with a `receipt` header → `RECEIPT` (`receipt-id`), then the WebSocket is closed.
- The legacy SockJS text `["1000"]` is counted as `LEGACY-1000` (it is not a STOMP `DISCONNECT`).

## Control

Type on stdin, or `POST /ctl/<command>` (GET works too):

| Command | Effect |
|---|---|
| `error` | STOMP `ERROR` (`message:Error: API User fake-user can login only once. Disconnecting`) on every open connection, then close |
| `reject/on` / `reject/off` | `on`: every new `CONNECT` gets that same `ERROR` and a close (a refused login); open connections are untouched. `off`: logins are accepted again. Also `POST /ctl/reject/on` |
| `oer` | pushes one execution report on every execution-report subscription (`orderId` `I1234567`, user `fake-user`) |
| `oer-other` | same, plus a row of another user (`colleague-user`, free text `colleague secret text`) |
| `trade` | pushes one private trade with an own leg and a `colleague-user` leg |
| `close` | SockJS `c[1000,"fake"]`, then close |
| `stats` | JSON: tokens issued, connections, `orderReceived`, `disconnectSeen`, `disconnectWithReceipt`, per connection subscriptions and frame counts by command |

## Point the client at it

Run the client from a **scratch copy** (`dotnet publish -o <dir>`, then delete `appsettings.local.json` there):
the client reads `appsettings.local.json` after the environment variables, so a local file with real
settings would win.

```text
Endpoints__Trading__Host=localhost       Endpoints__Trading__SslPort=5098       Endpoints__Trading__UseTls=false
Endpoints__MarketData__Host=localhost    Endpoints__MarketData__SslPort=5098    Endpoints__MarketData__UseTls=false
Sso__Uri=http://localhost:5098/connect/token
Credentials__UserName=fake-user          Credentials__Password=fake-password
```
