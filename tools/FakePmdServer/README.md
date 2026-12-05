# FakePmdServer

Offline fake of the Nord Pool Binary API, for testing the Binary API client without ever connecting to Nord Pool.
It is **not** part of `NPS.ID.PublicApi.Example.sln`; build it on its own.

What it fakes:

| Endpoint | Behaviour |
|---|---|
| `POST /connect/token` | Fake SSO. Returns `{"access_token": <jwt>, "expires_in", "token_type": "Bearer", "scope": "intraday_api"}`. The JWT carries `exp`, `iat`, `preferred_username: fake-user`, `client_id`; the signature is random. Requests are counted |
| `ws://…/api/v2/{sessionId}` | PMD. Needs an `Authorization: Bearer …` header. Sends `connected{heartbeat_interval_ms}` after the upgrade, then a heartbeat every interval |
| `ws://…/trd/api/v2/{sessionId}` | Minimal TRD: `connected` and heartbeats only (so the client's TRD connection stays quiet) |

Subscriptions on PMD: every `ClientFrame` is logged as JSON. `subscribe contract` gets one snapshot of 3 fake contracts (ids 1001–1003), `subscribe delivery_area` one snapshot (area 8), `subscribe local_view` one snapshot per area (one empty book for contract 1001, revision 1). With `deltas/on` each subscribed area also gets one delta per second. `token_refresh` frames are logged (last 8 characters of the token) and not answered.

## Start

```bash
dotnet build tools/FakePmdServer
dotnet tools/FakePmdServer/bin/Debug/net10.0/FakePmdServer.dll [--port 5099] [--heartbeat-ms 30000] [--expires-in 3600]
```

It listens on `127.0.0.1` only.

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
There is no STOMP fake; keep `Stomp:Enabled` false.

## Control

`POST` (or `GET`) `http://127.0.0.1:5099/ctl/<command>`, for example `curl -X POST localhost:5099/ctl/close`.

| Command | Effect |
|---|---|
| `close` | Closes every open session with 1000 "Fake close" |
| `abort` | Drops every TCP connection without a close frame |
| `reject/on`, `reject/off` | New upgrades succeed (101), then get `error{"Error: API User fake-user can login only once. Disconnecting"}` and a 1000 close with the same text. Open sessions are not touched; use `close` to force a reconnect |
| `throttle/on`, `throttle/off` | Same with the text `Error: Login Throttling limit reached. Disconnecting` |
| `mute/on`, `mute/off` | Stops heartbeats and data on open sessions, socket stays open |
| `deltas/on`, `deltas/off` | One local view delta per second per subscribed area |
| `heartbeat/<ms>` | Heartbeat interval announced to **new** sessions |
| `expires/<seconds>` | `expires_in` of **new** tokens |
| `stats` | JSON: SSO requests, upgrades, active sessions, frames received by type, `token_refresh` lines with timestamps, modes |
| `log[/<n>]` | The last n log lines (default 200) |
| `reset` | Zeroes the counters |
