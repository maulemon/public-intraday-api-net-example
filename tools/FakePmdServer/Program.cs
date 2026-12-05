// Offline fake of the Nord Pool Binary API (PMD and a minimal TRD) for testing the client without Nord Pool.
// Fake SSO, WebSocket endpoints, heartbeats, snapshots, failure modes. See README.md.
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using NPS.Intraday.Edge.PMD.V2;
using Trd = NPS.Intraday.Edge.Trading.V2;

var port = 5099;
var heartbeatMs = 30000;
var expiresIn = 3600;
for (var i = 0; i < args.Length - 1; i++)
{
    switch (args[i])
    {
        case "--port": port = int.Parse(args[i + 1]); break;
        case "--heartbeat-ms": heartbeatMs = int.Parse(args[i + 1]); break;
        case "--expires-in": expiresIn = int.Parse(args[i + 1]); break;
    }
}

var state = new FakeState(heartbeatMs, expiresIn);
var builder = WebApplication.CreateSlimBuilder();
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Logging.ClearProviders();
var app = builder.Build();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

app.MapPost("/connect/token", () =>
{
    Interlocked.Increment(ref state.SsoRequests);
    var token = state.NewJwt();
    state.Log($"sso token issued ...{token[^8..]}");
    return Results.Json(new Dictionary<string, object>
    {
        ["access_token"] = token, ["expires_in"] = state.ExpiresIn, ["token_type"] = "Bearer", ["scope"] = "intraday_api",
    });
});

app.Map("/api/v2/{sessionId}", ctx => state.HandleWebSocketAsync(ctx, trading: false));
app.Map("/trd/api/v2/{sessionId}", ctx => state.HandleWebSocketAsync(ctx, trading: true));

app.MapMethods("/ctl/{*command}", ["GET", "POST"], (string command) => state.Control(command));

Console.WriteLine($"FakePmdServer on http://127.0.0.1:{port}  heartbeat={heartbeatMs} ms  expires_in={expiresIn} s");
Console.WriteLine($"  PMD   ws://127.0.0.1:{port}/api/v2/{{0}}      TRD ws://127.0.0.1:{port}/trd/api/v2/{{0}}");
Console.WriteLine($"  SSO   http://127.0.0.1:{port}/connect/token   control: POST /ctl/<command>  (see README.md)");
await app.RunAsync();

internal sealed class FakeState(int heartbeatMs, int expiresIn)
{
    public int HeartbeatMs { get; set; } = heartbeatMs;
    public int ExpiresIn { get; set; } = expiresIn;
    public long SsoRequests;
    public long Upgrades;
    public volatile bool Reject, Throttle, Mute, Deltas;

    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly ConcurrentDictionary<string, long> _frames = new();
    private readonly ConcurrentQueue<string> _tokenRefreshes = new();
    private readonly ConcurrentQueue<string> _log = new();
    private readonly object _logLock = new();

    public const string RejectText = "Error: API User fake-user can login only once. Disconnecting";
    public const string ThrottleText = "Error: Login Throttling limit reached. Disconnecting";

    public void Log(string text)
    {
        var line = $"{DateTime.UtcNow:HH:mm:ss.fff}Z {text}";
        lock (_logLock)
        {
            Console.WriteLine(line);
            _log.Enqueue(line);
            while (_log.Count > 5000) _log.TryDequeue(out _);
        }
    }

    private static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public string NewJwt()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = B64Url(Encoding.UTF8.GetBytes("{\"alg\":\"none\",\"typ\":\"JWT\"}"));
        var payload = B64Url(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["iat"] = now, ["nbf"] = now, ["exp"] = now + ExpiresIn,
            ["preferred_username"] = "fake-user", ["client_id"] = "client_intraday_api",
            ["jti"] = Guid.NewGuid().ToString("N"),
        })));
        return $"{header}.{payload}.{B64Url(Guid.NewGuid().ToByteArray())}";
    }

    // ---------------------------------------------------------------- control

    public IResult Control(string command)
    {
        var parts = command.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var name = parts.FirstOrDefault()?.ToLowerInvariant();
        var arg = parts.Skip(1).FirstOrDefault()?.ToLowerInvariant();
        bool? on = arg switch { "on" => true, "off" => false, _ => null };
        if (name is not ("log" or "stats")) Log($"ctl {command}");
        switch (name)
        {
            case "close":
                var closing = _sessions.Count;
                foreach (var s in _sessions.Values) s.Close(1000, "Fake close");
                return Results.Text($"closing {closing} session(s)");
            case "abort":
                var aborting = _sessions.Count;
                foreach (var s in _sessions.Values) s.Abort();
                return Results.Text($"aborted {aborting} session(s)");
            case "reject": Reject = on ?? throw Usage("reject/on|off"); return Results.Text($"reject {Reject}");
            case "throttle": Throttle = on ?? throw Usage("throttle/on|off"); return Results.Text($"throttle {Throttle}");
            case "mute": Mute = on ?? throw Usage("mute/on|off"); return Results.Text($"mute {Mute}");
            case "deltas": Deltas = on ?? throw Usage("deltas/on|off"); return Results.Text($"deltas {Deltas}");
            case "heartbeat": HeartbeatMs = int.Parse(arg ?? throw Usage("heartbeat/<ms> (next sessions)")); return Results.Text($"heartbeat {HeartbeatMs} ms");
            case "expires": ExpiresIn = int.Parse(arg ?? throw Usage("expires/<seconds>")); return Results.Text($"expires_in {ExpiresIn} s");
            case "reset":
                Interlocked.Exchange(ref SsoRequests, 0);
                Interlocked.Exchange(ref Upgrades, 0);
                _frames.Clear();
                _tokenRefreshes.Clear();
                return Results.Text("counters reset");
            case "stats":
                return Results.Json(new
                {
                    ssoRequests = Interlocked.Read(ref SsoRequests),
                    upgrades = Interlocked.Read(ref Upgrades),
                    activeSessions = _sessions.Count,
                    framesReceived = _frames.ToDictionary(f => f.Key, f => f.Value),
                    tokenRefreshes = _tokenRefreshes.ToArray(),
                    modes = new { Reject, Throttle, Mute, Deltas, heartbeatMs = HeartbeatMs, expiresIn = ExpiresIn },
                });
            case "log":
                var count = int.TryParse(arg, out var c) ? c : 200;
                return Results.Text(string.Join('\n', _log.TakeLast(count)));
            default:
                return Results.Text("commands: close abort reject/on|off throttle/on|off mute/on|off deltas/on|off heartbeat/<ms> expires/<s> reset stats log[/<n>]", statusCode: 404);
        }
    }

    private static ArgumentException Usage(string text) => new("usage: " + text);

    // ---------------------------------------------------------------- websocket

    public async Task HandleWebSocketAsync(HttpContext ctx, bool trading)
    {
        var sessionId = (string)ctx.Request.RouteValues["sessionId"]!;
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
        var auth = ctx.Request.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.Ordinal) || auth.Length < 15)
        {
            ctx.Response.StatusCode = 401;
            Log($"[{sessionId[..8]}] upgrade refused: no bearer token");
            return;
        }

        var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        Interlocked.Increment(ref Upgrades);
        var session = new Session(this, ws, ctx, sessionId, trading);
        _sessions[sessionId] = session;
        Log($"[{session.Id}] upgrade ({(trading ? "TRD" : "PMD")}) token ...{auth[^8..]}");
        try { await session.RunAsync(); }
        finally { _sessions.TryRemove(sessionId, out _); session.Dispose(); Log($"[{session.Id}] ended"); }
    }

    public void CountFrame(string type) => _frames.AddOrUpdate(type, 1, (_, v) => v + 1);

    public void NoteTokenRefresh(string sessionId, string token)
    {
        var line = $"{DateTime.UtcNow:O} session={sessionId} suffix={token[^Math.Min(8, token.Length)..]}";
        _tokenRefreshes.Enqueue(line);
        Log($"[{sessionId}] token_refresh suffix={token[^Math.Min(8, token.Length)..]}");
    }

    private sealed class Session(FakeState s, WebSocket ws, HttpContext ctx, string fullId, bool trading) : IDisposable
    {
        private readonly SemaphoreSlim _send = new(1, 1);
        private readonly CancellationTokenSource _cts = new();
        private readonly List<int> _lvAreas = [];
        private readonly Dictionary<int, long> _revisions = [];
        private long _orderId = 1;

        public string Id { get; } = fullId[..8];

        public void Close(int status, string text) =>
            _ = Task.Run(async () =>
            {
                try { await Send([], (WebSocketCloseStatus)status, text); }
                catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { /* already gone */ }
            });

        public void Abort()
        {
            _cts.Cancel();
            ws.Abort();
            ctx.Abort();
        }

        public void Dispose() => _cts.Dispose();

        private async Task Send(byte[] bytes, WebSocketCloseStatus? close = null, string? closeText = null)
        {
            await _send.WaitAsync();
            try
            {
                if (ws.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
                if (close is { } status) await ws.CloseOutputAsync(status, closeText, CancellationToken.None);
                else await ws.SendAsync(bytes, WebSocketMessageType.Binary, true, CancellationToken.None);
            }
            finally { _send.Release(); }
        }

        private Task SendPmd(ServerFrame f) => Send(f.ToByteArray());

        public async Task RunAsync()
        {
            if (s.Reject || s.Throttle)
            {
                var text = s.Throttle ? ThrottleText : RejectText;
                s.Log($"[{Id}] rejecting: {text}");
                await Send(trading
                    ? new Trd.ServerFrame { Error = new Trd.ErrorPayload { Message = text } }.ToByteArray()
                    : new ServerFrame { Error = new ErrorPayload { Message = text } }.ToByteArray());
                await Send([], WebSocketCloseStatus.NormalClosure, text);
                await DrainAsync();
                return;
            }

            var interval = s.HeartbeatMs;
            await Send(trading
                ? new Trd.ServerFrame { Connected = new Trd.ConnectedPayload { HeartbeatIntervalMs = interval } }.ToByteArray()
                : new ServerFrame { Connected = new ConnectedPayload { HeartbeatIntervalMs = interval } }.ToByteArray());
            s.Log($"[{Id}] connected sent (heartbeat {interval} ms)");

            var loops = Task.WhenAll(HeartbeatLoop(interval), trading ? Task.CompletedTask : DeltaLoop());
            await DrainAsync();
            await _cts.CancelAsync();
            await loops;
        }

        private async Task HeartbeatLoop(int interval)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(100, interval)));
            try
            {
                while (await timer.WaitForNextTickAsync(_cts.Token))
                {
                    if (s.Mute) continue;
                    await Send(trading
                        ? new Trd.ServerFrame { Heartbeat = new Trd.Heartbeat() }.ToByteArray()
                        : new ServerFrame { Heartbeat = new Heartbeat() }.ToByteArray());
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
        }

        private async Task DeltaLoop()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(_cts.Token))
                {
                    if (s.Mute || !s.Deltas) continue;
                    int[] areas;
                    lock (_lvAreas) areas = [.. _lvAreas];
                    foreach (var area in areas)
                    {
                        long rev;
                        lock (_revisions) rev = _revisions[area] = _revisions.GetValueOrDefault(area) + 1;
                        var book = new LocalView { MarketType = MarketType.Local, ContractId = 1001, RevisionNo = rev };
                        book.BuyOrders.Add(new Order { OrderId = Interlocked.Increment(ref _orderId), Price = 4000, Quantity = 1, CreatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                        await SendPmd(new ServerFrame { LocalView = new LocalViewPayload { IsSnapshot = false, DeliveryAreaId = area, LocalViews = { book } } });
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
        }

        private async Task DrainAsync()
        {
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            try
            {
                while (ws.State is WebSocketState.Open or WebSocketState.CloseSent)
                {
                    message.SetLength(0);
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await ws.ReceiveAsync(buffer, CancellationToken.None);
                        if (r.MessageType == WebSocketMessageType.Close)
                        {
                            s.Log($"[{Id}] client close {(int?)r.CloseStatus} {r.CloseStatusDescription}");
                            if (ws.State == WebSocketState.CloseReceived)
                                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                            return;
                        }
                        message.Write(buffer, 0, r.Count);
                    } while (!r.EndOfMessage);

                    if (r.MessageType == WebSocketMessageType.Binary) await HandleClientFrame(message.ToArray());
                    else s.Log($"[{Id}] in text {Encoding.UTF8.GetString(message.ToArray())}");
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                s.Log($"[{Id}] socket dropped");
            }
        }

        private async Task HandleClientFrame(byte[] bytes)
        {
            if (trading)
            {
                Trd.ClientFrame t;
                try { t = Trd.ClientFrame.Parser.ParseFrom(bytes); }
                catch (InvalidProtocolBufferException) { s.CountFrame("unparsable"); return; }
                s.CountFrame("trd." + t.PayloadCase.ToString().ToLowerInvariant());
                if (t.PayloadCase == Trd.ClientFrame.PayloadOneofCase.TokenRefresh) s.NoteTokenRefresh(Id, t.TokenRefresh.Token);
                return;
            }

            ClientFrame f;
            try { f = ClientFrame.Parser.ParseFrom(bytes); }
            catch (InvalidProtocolBufferException) { s.CountFrame("unparsable"); s.Log($"[{Id}] in unparsable {bytes.Length} bytes"); return; }

            var type = f.PayloadCase switch
            {
                ClientFrame.PayloadOneofCase.Subscribe => "subscribe",
                ClientFrame.PayloadOneofCase.Unsubscribe => "unsubscribe",
                ClientFrame.PayloadOneofCase.TokenRefresh => "token_refresh",
                ClientFrame.PayloadOneofCase.Heartbeat => "heartbeat",
                _ => "empty",
            };
            s.CountFrame(type);
            if (f.PayloadCase == ClientFrame.PayloadOneofCase.TokenRefresh) { s.NoteTokenRefresh(Id, f.TokenRefresh.Token); return; }
            if (f.PayloadCase == ClientFrame.PayloadOneofCase.Heartbeat) return;

            s.Log($"[{Id}] in {JsonFormatter.Default.Format(f)}");

            if (f.PayloadCase == ClientFrame.PayloadOneofCase.Subscribe)
            {
                var sub = f.Subscribe;
                switch (sub.TargetCase)
                {
                    case Subscribe.TargetOneofCase.Contract:
                        await SendPmd(new ServerFrame { Contract = Contracts() });
                        break;
                    case Subscribe.TargetOneofCase.DeliveryArea:
                        await SendPmd(new ServerFrame
                        {
                            DeliveryArea = new DeliveryAreaPayload
                            {
                                IsSnapshot = true,
                                DeliveryAreas = { new DeliveryArea { DeliveryAreaId = 8, AreaCode = "FAKE8", CurrencyCode = "EUR", TimeZone = "UTC", CountryIsoCode = "XX" } },
                            },
                        });
                        break;
                    case Subscribe.TargetOneofCase.LocalView:
                        foreach (var area in sub.LocalView.DeliveryAreas)
                        {
                            lock (_lvAreas) if (!_lvAreas.Contains(area)) _lvAreas.Add(area);
                            lock (_revisions) _revisions[area] = 1;
                            var book = new LocalView { MarketType = MarketType.Local, ContractId = 1001, RevisionNo = 1 };
                            await SendPmd(new ServerFrame { LocalView = new LocalViewPayload { IsSnapshot = true, DeliveryAreaId = area, LocalViews = { book } } });
                        }
                        break;
                }
            }
            else if (f.PayloadCase == ClientFrame.PayloadOneofCase.Unsubscribe && f.Unsubscribe.TargetCase == Unsubscribe.TargetOneofCase.LocalView)
            {
                var areas = f.Unsubscribe.LocalView.DeliveryAreas;
                lock (_lvAreas)
                {
                    if (areas.Count == 0) _lvAreas.Clear();
                    else foreach (var a in areas) _lvAreas.Remove(a);
                }
            }
        }

        private static ContractPayload Contracts()
        {
            var p = new ContractPayload { IsSnapshot = true };
            var now = DateTimeOffset.UtcNow;
            var start = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero).AddHours(2);
            for (var i = 0; i < 3; i++)
            {
                var from = start.AddMinutes(15 * i);
                var c = new Contract
                {
                    ContractId = 1001 + i, ContractName = $"FAKE-{i + 1}", MarketType = MarketType.Local, MarketId = "FAKE",
                    ProductType = ProductType.P15Min, DeliveryStartMs = from.ToUnixTimeMilliseconds(),
                    DeliveryEndMs = from.AddMinutes(15).ToUnixTimeMilliseconds(), DurationSeconds = 900, ResolutionSeconds = 900,
                    Predefined = true, UpdatedAtMs = now.ToUnixTimeMilliseconds(),
                };
                c.DeliveryAreaStates.Add(new ContractDeliveryAreaState
                {
                    DeliveryAreaId = 8, State = ContractState.Acti,
                    OpenAtMs = now.AddHours(-1).ToUnixTimeMilliseconds(), ClosedAtMs = from.ToUnixTimeMilliseconds(),
                });
                p.Contracts.Add(c);
            }
            return p;
        }
    }
}
