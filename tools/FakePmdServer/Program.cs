// Offline fake of the Nord Pool Binary API (PMD and a minimal TRD) for testing the client without Nord Pool.
// Fake SSO, WebSocket endpoints, heartbeats, snapshots, failure modes, ghost sessions, a minimal order flow. See README.md.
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
var ghostSeconds = 0;
var ghostSameSessionReleases = false;
var otherUserOer = false;
var ackWithoutOrderId = false;
var abortExisting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--port" when i + 1 < args.Length: port = int.Parse(args[++i]); break;
        case "--heartbeat-ms" when i + 1 < args.Length: heartbeatMs = int.Parse(args[++i]); break;
        case "--expires-in" when i + 1 < args.Length: expiresIn = int.Parse(args[++i]); break;
        case "--ghost-seconds" when i + 1 < args.Length: ghostSeconds = int.Parse(args[++i]); break;
        case "--ghost-same-session-releases": ghostSameSessionReleases = true; break;
        case "--other-user-oer": otherUserOer = true; break;
        case "--ack-without-order-id": ackWithoutOrderId = true; break;
        case "--abort-existing" when i + 1 < args.Length:
            foreach (var e in args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries)) abortExisting.Add(e.Trim().ToUpperInvariant());
            break;
    }
}

var state = new FakeState(heartbeatMs, expiresIn)
{
    GhostSeconds = ghostSeconds, GhostSameSessionReleases = ghostSameSessionReleases, OtherUserOer = otherUserOer, AckWithoutOrderId = ackWithoutOrderId,
    AbortExistingEndpoints = abortExisting,
};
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

app.MapMethods("/ctl/{*command}", ["GET", "POST"], (string command, HttpRequest req) => state.Control(command, req.Query));

Console.WriteLine($"FakePmdServer on http://127.0.0.1:{port}  heartbeat={heartbeatMs} ms  expires_in={expiresIn} s" +
                  $"  ghost={ghostSeconds} s{(ghostSameSessionReleases ? " (same sessionId releases)" : "")}{(otherUserOer ? "  other-user-oer" : "")}" +
                  $"{(abortExisting.Count > 0 ? $"  abort-existing={string.Join(',', abortExisting)}" : "")}");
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

    /// <summary>Ghost sessions (R-43): 0 = off. Seconds a user stays "logged in" after a connection ended without a close handshake.</summary>
    public volatile int GhostSeconds;

    /// <summary>A login with the ghost's own sessionId is accepted and ends the ghost.</summary>
    public volatile bool GhostSameSessionReleases;

    /// <summary>
    /// Endpoints ("PMD", "TRD") that honour <c>?abortExisting=true</c> (R-54): such a login ends a ghost or a live session
    /// of the user on that endpoint and is accepted. Elsewhere the parameter is ignored.
    /// </summary>
    public HashSet<string> AbortExistingEndpoints { get; init; } = [];

    /// <summary>After the first order entry of a TRD session, also report an order of another user (cleanup ownership test).</summary>
    public volatile bool OtherUserOer;
    /// <summary>NP (T2): the PENDING ack of an order entry has no order id; it first appears in the execution report.</summary>
    public volatile bool AckWithoutOrderId;

    private readonly ConcurrentDictionary<string, Session> _sessions = new(); // key: unique per connection
    private readonly ConcurrentDictionary<string, long> _frames = new();
    private readonly ConcurrentQueue<string> _tokenRefreshes = new();
    private readonly ConcurrentQueue<string> _log = new();
    private readonly object _logLock = new();

    // Ghosts per endpoint ("PMD" / "TRD"): the session the server still believes is logged in.
    private readonly object _ghostLock = new();
    private readonly Dictionary<string, Ghost> _ghosts = new();
    private long _ghostRefusals;

    private sealed record Ghost(string SessionId, DateTime Since, DateTime Until);

    // Minimal order book of the fake TRD (no matching): latest report per order id.
    private readonly ConcurrentDictionary<long, Trd.OrderExecutionReport> _orders = new();
    private long _nextOrderId = 9000000;
    private long _eventSequence;

    public const string User = "fake-user";
    public const string OtherUser = "colleague-user";
    public const string RejectText = "Error: API User fake-user can login only once. Disconnecting";
    public const string ThrottleText = "Error: Login Throttling limit reached. Disconnecting";
    public const string GhostText = "API User fake-user can login only once. Disconnecting";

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
            ["preferred_username"] = User, ["client_id"] = "client_intraday_api",
            ["jti"] = Guid.NewGuid().ToString("N"),
        })));
        return $"{header}.{payload}.{B64Url(Guid.NewGuid().ToByteArray())}";
    }

    // ---------------------------------------------------------------- control

    public IResult Control(string command, IQueryCollection? query = null)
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
            case "ack-without-order-id": AckWithoutOrderId = on ?? throw Usage("ack-without-order-id/on|off"); return Results.Text($"ack-without-order-id {AckWithoutOrderId}");
            case "mute": Mute = on ?? throw Usage("mute/on|off"); return Results.Text($"mute {Mute}");
            case "deltas": Deltas = on ?? throw Usage("deltas/on|off"); return Results.Text($"deltas {Deltas}");
            case "heartbeat": HeartbeatMs = int.Parse(arg ?? throw Usage("heartbeat/<ms> (next sessions)")); return Results.Text($"heartbeat {HeartbeatMs} ms");
            case "expires": ExpiresIn = int.Parse(arg ?? throw Usage("expires/<seconds>")); return Results.Text($"expires_in {ExpiresIn} s");
            case "ghost":
                GhostSeconds = int.Parse(arg ?? throw Usage("ghost/<seconds> (0 = off)"));
                if (GhostSeconds == 0) lock (_ghostLock) _ghosts.Clear();
                return Results.Text($"ghost {GhostSeconds} s");
            case "ghost-same-session": GhostSameSessionReleases = on ?? throw Usage("ghost-same-session/on|off"); return Results.Text($"ghost-same-session {GhostSameSessionReleases}");
            case "abort-existing":
                lock (AbortExistingEndpoints)
                {
                    AbortExistingEndpoints.Clear();
                    foreach (var e in (arg ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
                        if (e.ToUpperInvariant() is "PMD" or "TRD") AbortExistingEndpoints.Add(e.ToUpperInvariant());
                    return Results.Text($"abort-existing {(AbortExistingEndpoints.Count == 0 ? "none" : string.Join(',', AbortExistingEndpoints))}");
                }
            case "other-oer":
                var pushed = PushOtherUserOrder(null, query);
                return Results.Text($"other-user order {pushed}");
            case "trade":
                if (!long.TryParse(arg, out var tradeOrderId)) throw Usage("trade/<orderId>");
                return Results.Text(EmitTrade(tradeOrderId));
            case "reset":
                Interlocked.Exchange(ref SsoRequests, 0);
                Interlocked.Exchange(ref Upgrades, 0);
                Interlocked.Exchange(ref _ghostRefusals, 0);
                _frames.Clear();
                _tokenRefreshes.Clear();
                return Results.Text("counters reset");
            case "stats":
                Ghost[] ghosts;
                lock (_ghostLock) ghosts = [.. _ghosts.Values];
                return Results.Json(new
                {
                    ssoRequests = Interlocked.Read(ref SsoRequests),
                    upgrades = Interlocked.Read(ref Upgrades),
                    activeSessions = _sessions.Count,
                    framesReceived = _frames.ToDictionary(f => f.Key, f => f.Value),
                    tokenRefreshes = _tokenRefreshes.ToArray(),
                    ghost = new
                    {
                        seconds = GhostSeconds, sameSessionReleases = GhostSameSessionReleases,
                        refusals = Interlocked.Read(ref _ghostRefusals),
                        active = ghosts.Select(g => new { sessionId = g.SessionId, since = g.Since, until = g.Until }),
                    },
                    orders = _orders.Values.OrderBy(o => o.OrderId).Select(o => new
                    {
                        orderId = o.OrderId, userId = o.UserId, clientOrderId = o.ClientOrderId, state = o.State.ToString(),
                        side = o.Side.ToString(), price = o.UnitPrice, qty = o.Quantity, revision = o.RevisionNo,
                    }),
                    modes = new { Reject, Throttle, Mute, Deltas, heartbeatMs = HeartbeatMs, expiresIn = ExpiresIn, OtherUserOer, abortExisting = AbortExistingEndpoints.ToArray() },
                });
            case "log":
                var count = int.TryParse(arg, out var c) ? c : 200;
                return Results.Text(string.Join('\n', _log.TakeLast(count)));
            default:
                return Results.Text("commands: close abort reject/on|off throttle/on|off mute/on|off deltas/on|off heartbeat/<ms> expires/<s> " +
                                    "ghost/<s> ghost-same-session/on|off abort-existing/<pmd,trd|none> other-oer trade/<orderId> reset stats log[/<n>]", statusCode: 404);
        }
    }

    private static ArgumentException Usage(string text) => new("usage: " + text);

    // ---------------------------------------------------------------- ghost sessions (R-43)

    /// <summary>
    /// Ghost mode only (GhostSeconds &gt; 0). Returns the refusal reason, or null to accept. A login is refused while the
    /// endpoint has a ghost (a connection that ended without a close handshake less than GhostSeconds ago) or another
    /// open session of the user (the server still believes it is alive, e.g. its flow is cut).
    /// </summary>
    private string? CheckLogin(string endpoint, string sessionId, string key)
    {
        if (GhostSeconds <= 0) return null;
        lock (_ghostLock)
        {
            if (_ghosts.TryGetValue(endpoint, out var ghost))
            {
                var now = DateTime.UtcNow;
                if (now >= ghost.Until)
                {
                    _ghosts.Remove(endpoint);
                    Log($"[{Short(ghost.SessionId)}] ghost released ({endpoint}, expired after {(now - ghost.Since).TotalSeconds:0.0} s)");
                }
                else if (GhostSameSessionReleases && ghost.SessionId == sessionId)
                {
                    _ghosts.Remove(endpoint);
                    Log($"[{Short(sessionId)}] ghost released ({endpoint}, same sessionId, after {(now - ghost.Since).TotalSeconds:0.0} s)");
                }
                else
                {
                    return $"ghost of {Short(ghost.SessionId)} until {ghost.Until:HH:mm:ss}Z";
                }
            }

            var open = _sessions.Where(kv => kv.Key != key && kv.Value.Endpoint == endpoint && kv.Value.CountsAsLoggedIn).Select(kv => kv.Value).FirstOrDefault();
            if (open is null) return null;
            if (GhostSameSessionReleases && open.FullId == sessionId)
            {
                Log($"[{open.Id}] ghost released ({endpoint}, same sessionId reconnected while the old flow is still open; old one dropped)");
                open.Abort();
                return null;
            }
            return $"session {open.Id} still open";
        }
    }

    /// <summary>
    /// abortExisting=true on an endpoint that honours it (R-54): the ghost is released, and every other open session of
    /// the user on that endpoint gets an error (TRD: DISCONNECTED_BY_OTHER_SESSION) and is closed.
    /// </summary>
    private void AbortExisting(Session session, string key)
    {
        lock (_ghostLock)
        {
            if (_ghosts.Remove(session.Endpoint, out var ghost))
                Log($"[{Short(ghost.SessionId)}] ghost released ({session.Endpoint}, abortExisting by {session.Id}, after {(DateTime.UtcNow - ghost.Since).TotalSeconds:0.0} s)");
            foreach (var (k, open) in _sessions)
            {
                if (k == key || open.Endpoint != session.Endpoint || !open.CountsAsLoggedIn) continue;
                Log($"[{open.Id}] disconnected by other session {session.Id} (abortExisting)");
                open.KickedByOtherSession();
            }
        }
        Log($"[{session.Id}] abortExisting=true honoured ({session.Endpoint})");
    }

    /// <summary>A connection ended: one without a close handshake (and not ended by the server) leaves a ghost.</summary>
    private void SessionEnded(Session session)
    {
        if (GhostSeconds <= 0 || session.Refused || session.Clean) return;
        var now = DateTime.UtcNow;
        lock (_ghostLock) _ghosts[session.Endpoint] = new Ghost(session.FullId, now, now.AddSeconds(GhostSeconds));
        Log($"[{session.Id}] ghost start ({session.Endpoint}, {GhostSeconds} s: ended without a close handshake)");
    }

    private static string Short(string id) => id.Length > 8 ? id[..8] : id;

    // ---------------------------------------------------------------- websocket

    public async Task HandleWebSocketAsync(HttpContext ctx, bool trading)
    {
        var sessionId = (string)ctx.Request.RouteValues["sessionId"]!;
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
        var auth = ctx.Request.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.Ordinal) || auth.Length < 15)
        {
            ctx.Response.StatusCode = 401;
            Log($"[{Short(sessionId)}] upgrade refused: no bearer token");
            return;
        }

        var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        Interlocked.Increment(ref Upgrades);
        var key = Guid.NewGuid().ToString("N");
        var session = new Session(this, ws, ctx, sessionId, trading);
        _sessions[key] = session;
        var remote = $"{ctx.Connection.RemoteIpAddress}:{ctx.Connection.RemotePort}";
        Log($"[{session.Id}] upgrade ({session.Endpoint}) from {remote} token ...{auth[^8..]}");

        session.AbortExistingRequested = string.Equals(ctx.Request.Query["abortExisting"], "true", StringComparison.OrdinalIgnoreCase);
        string? refusal;
        if (session.AbortExistingRequested && AbortExistingEndpoints.Contains(session.Endpoint))
        {
            session.AbortExistingHonoured = true;
            AbortExisting(session, key);
            refusal = null;
        }
        else
        {
            if (session.AbortExistingRequested) Log($"[{session.Id}] abortExisting=true ignored ({session.Endpoint} not in --abort-existing)");
            refusal = CheckLogin(session.Endpoint, sessionId, key);
        }
        if (refusal is not null)
        {
            session.Refused = true;
            Interlocked.Increment(ref _ghostRefusals);
            Log($"[{session.Id}] ghost refused ({session.Endpoint}: {refusal})");
        }

        try { await session.RunAsync(); }
        finally
        {
            _sessions.TryRemove(key, out _);
            SessionEnded(session);
            session.Dispose();
            Log($"[{session.Id}] ended ({(session.Refused ? "refused" : session.Clean ? "clean" : "no close handshake")}) from {remote}");
        }
    }

    public void CountFrame(string type) => _frames.AddOrUpdate(type, 1, (_, v) => v + 1);

    public void NoteTokenRefresh(string sessionId, string token)
    {
        var line = $"{DateTime.UtcNow:O} session={sessionId} suffix={token[^Math.Min(8, token.Length)..]}";
        _tokenRefreshes.Enqueue(line);
        Log($"[{sessionId}] token_refresh suffix={token[^Math.Min(8, token.Length)..]}");
    }

    // ---------------------------------------------------------------- minimal order flow (R-43)

    private Trd.OrderExecutionReport Store(Trd.OrderExecutionReport r)
    {
        r.EventSequenceNo = Interlocked.Increment(ref _eventSequence);
        r.UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _orders[r.OrderId] = r;
        return r;
    }

    private Trd.OrderExecutionReport Added(Trd.MarketType market, Trd.Order o, string user)
    {
        var id = Interlocked.Increment(ref _nextOrderId); // first id 9000001
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var r = new Trd.OrderExecutionReport
        {
            MarketType = market, UserId = user, OrderId = id, RevisionNo = 1, OriginalOrderId = id, CreatedAtMs = now,
            ClientOrderId = o.ClientOrderId ?? "", PortfolioId = o.PortfolioId ?? "", ContractId = o.ContractIds.FirstOrDefault(),
            DeliveryAreaId = o.DeliveryAreaId, Side = o.Side, OrderType = o.Type == Trd.OrderType.Unspecified ? Trd.OrderType.Limit : o.Type,
            UnitPrice = o.UnitPrice, Quantity = o.Quantity, RemainingQuantity = o.Quantity, TimeInForce = o.TimeInForce,
            State = o.State == Trd.OrderEntryState.Hibe ? Trd.OrderState.Hibe : Trd.OrderState.Acti,
            Action = Trd.OrderAction.UserAdded, ActionIssuer = Trd.OrderActionIssuer.User,
        };
        if (o.HasExpireTimeMs) r.ExpireTimeMs = o.ExpireTimeMs;
        if (o.HasText) r.Text = o.Text;
        return Store(r);
    }

    private static Trd.OrderExecutionReport Next(Trd.OrderExecutionReport old, Trd.OrderAction action)
    {
        var r = old.Clone();
        r.RevisionNo++;
        r.Action = action;
        r.ActionIssuer = Trd.OrderActionIssuer.User;
        return r;
    }

    /// <summary>Pushes one ADDED report of another user (a copy of <paramref name="like"/>'s contract/area/portfolio, or defaults).</summary>
    public string PushOtherUserOrder(Trd.OrderExecutionReport? like, IQueryCollection? q = null)
    {
        // ctl/other-oer?portfolio=&market=LOCAL|XBID&area=&contract=&side=buy|sell&price=&qty= override the defaults.
        string? Q(string k) => q is not null && q.TryGetValue(k, out var v) && v.Count > 0 && v[0] != "" ? v[0] : null;
        var market = Q("market") is { } m ? Enum.Parse<Trd.MarketType>(m, true) : like?.MarketType ?? Trd.MarketType.Local;
        var order = new Trd.Order
        {
            ClientOrderId = "other-" + Guid.NewGuid().ToString("N")[..12], PortfolioId = Q("portfolio") ?? like?.PortfolioId ?? "FAKE-PF",
            DeliveryAreaId = Q("area") is { } a ? int.Parse(a) : like?.DeliveryAreaId ?? 8,
            ContractIds = { Q("contract") is { } c ? long.Parse(c) : like?.ContractId ?? 1001 }, Type = Trd.OrderType.Limit,
            Side = Q("side") is { } sd ? Enum.Parse<Trd.OrderSide>(sd, true) : Trd.OrderSide.Sell,
            Quantity = Q("qty") is { } qt ? long.Parse(qt) : 500, UnitPrice = Q("price") is { } pr ? long.Parse(pr) : 99000, State = Trd.OrderEntryState.Acti,
            TimeInForce = Trd.OrderTimeInForce.Gfs, Text = "colleague order",
        };
        var r = Added(market, order, OtherUser);
        BroadcastOer(r);
        Log($"other-user order {r.OrderId} ({OtherUser}) client_order_id={r.ClientOrderId}");
        return $"{r.OrderId}";
    }

    private string EmitTrade(long orderId)
    {
        if (!_orders.TryGetValue(orderId, out var o)) return $"order {orderId} unknown";
        var trade = new Trd.PrivateTradeRow
        {
            MarketType = o.MarketType, TradeId = 7000000 + orderId % 1000000, EventSequenceNo = Interlocked.Increment(ref _eventSequence),
            RevisionNo = 1, TradeTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            State = Trd.TradeState.Completed, ContractPhase = Trd.TradeContractPhase.Cont, CompanyTrade = false,
            Legs =
            {
                new Trd.PrivateTradeLeg
                {
                    ContractId = o.ContractId, RefOrderId = o.OrderId, ClientOrderId = o.ClientOrderId, UserId = o.UserId,
                    PortfolioId = o.PortfolioId, Side = o.Side, OrderType = o.OrderType, UnitPrice = o.UnitPrice,
                    Quantity = o.Quantity, DeliveryAreaId = o.DeliveryAreaId, Aggressor = false,
                },
            },
        };
        var sent = 0;
        foreach (var s in _sessions.Values.Where(s => s.Trading && s.PrivateTradeSubscribed))
        {
            s.Push(new Trd.ServerFrame { PrivateTrade = new Trd.PrivateTradePayload { IsSnapshot = false, PrivateTrades = { trade } } });
            sent++;
        }
        Log($"trade for order {orderId} sent to {sent} session(s)");
        return $"trade {trade.TradeId} for order {orderId} sent to {sent} session(s)";
    }

    private void BroadcastOer(params Trd.OrderExecutionReport[] reports)
    {
        foreach (var s in _sessions.Values.Where(s => s.Trading && s.OerSubscribed))
            s.Push(new Trd.ServerFrame { OrderExecutionReport = new Trd.OrderExecutionReportPayload { IsSnapshot = false, OrderExecutionReports = { reports } } });
    }

    /// <summary>The fake's per-order validation (README table). Empty = valid.</summary>
    private static List<Trd.Error> OrderChecks(Trd.Order o)
    {
        var errors = new List<Trd.Error>();
        void Add(Trd.OrderErrorCode code, string text) => errors.Add(new Trd.Error { Code = code, Message = "Fake: " + text });
        var id = o.ClientOrderId ?? "";
        if (id.Length > 40) Add(Trd.OrderErrorCode.FieldLengthInvalid, "client_order_id longer than 40");
        if (id.Any(ch => ch > 127)) Add(Trd.OrderErrorCode.NonAsciiCharactersNotAllowed, "client_order_id not ASCII");
        if (o.HasQuantity && o.Quantity <= 0 || !o.HasQuantity) Add(Trd.OrderErrorCode.FieldOutOfRange, "quantity must be > 0");
        if (o.HasUnitPrice && Math.Abs(o.UnitPrice) > 999999999) Add(Trd.OrderErrorCode.FieldOutOfRange, "unit_price outside +-999999999");
        if (string.IsNullOrEmpty(o.PortfolioId)) Add(Trd.OrderErrorCode.MissingRequiredField, "portfolio_id missing");
        return errors;
    }

    /// <summary>Handles a trading request: ack, then execution reports to every OER subscriber.</summary>
    public Trd.ServerFrame HandleTradingRequest(Session session, string? requestId, Trd.TradingRequest request, out List<Trd.OrderExecutionReport> reports)
    {
        reports = [];
        var ack = new Trd.TradingAckPayload();
        switch (request.RequestCase)
        {
            case Trd.TradingRequest.RequestOneofCase.Entry:
                if (request.Entry.Orders.Count == 0)
                {
                    ack.RequestErrors.Add(new Trd.Error { Code = Trd.OrderErrorCode.MissingRequiredField, Message = "Fake: entry has no orders" });
                    break;
                }

                var checks = request.Entry.Orders.Select(OrderChecks).ToList();
                var rejectAll = checks.Any(c => c.Count > 0) && !(request.Entry.HasRejectPartially && request.Entry.RejectPartially);
                for (var i = 0; i < checks.Count; i++)
                {
                    var o = request.Entry.Orders[i];
                    if (checks[i].Count > 0 || rejectAll)
                    {
                        var rej = new Trd.OrderAck { ClientOrderId = o.ClientOrderId ?? "", State = Trd.OrderAckState.Rejected, MarketType = request.Entry.MarketType };
                        rej.Errors.AddRange(checks[i].Count > 0 ? checks[i] : [new Trd.Error { Code = Trd.OrderErrorCode.IllegalField, Message = "Fake: another order of the entry was rejected (rejectPartially off)" }]);
                        ack.Acks.Add(rej);
                        Log($"[{session.Id}] order entry REJECTED client_order_id={o.ClientOrderId}: {string.Join(", ", rej.Errors.Select(e => e.Code))}");
                        continue;
                    }

                    var r = Added(request.Entry.MarketType, o, User);
                    reports.Add(r);
                    var pending = new Trd.OrderAck { ClientOrderId = o.ClientOrderId ?? "", State = Trd.OrderAckState.Pending, MarketType = request.Entry.MarketType };
                    if (!AckWithoutOrderId) pending.OrderId = r.OrderId;
                    ack.Acks.Add(pending);
                    Log($"[{session.Id}] order entry -> {r.OrderId} {r.Side} {r.Quantity}@{r.UnitPrice} contract {r.ContractId} area {r.DeliveryAreaId} client_order_id={r.ClientOrderId}");
                }
                break;

            case Trd.TradingRequest.RequestOneofCase.Modification:
            {
                var m = request.Modification;
                IEnumerable<Trd.OrderRef> refs = m.OpCase switch
                {
                    Trd.OrderModification.OpOneofCase.Modify => m.Modify.Items.Select(i => i.Ref),
                    Trd.OrderModification.OpOneofCase.Deactivate => m.Deactivate.Refs,
                    _ => [],
                };
                var payloads = m.OpCase == Trd.OrderModification.OpOneofCase.Modify ? m.Modify.Items.Select(i => i.Payload).ToList() : [];
                var index = 0;
                foreach (var orderRef in refs)
                {
                    var payload = index < payloads.Count ? payloads[index] : null;
                    index++;
                    var old = orderRef.IdCase == Trd.OrderRef.IdOneofCase.OrderId
                        ? _orders.GetValueOrDefault(orderRef.OrderId)
                        : _orders.Values.FirstOrDefault(x => x.ClientOrderId == orderRef.ClientOrderId);
                    if (old is null)
                    {
                        ack.RequestErrors.Add(new Trd.Error { Code = Trd.OrderErrorCode.ItemNotFound, Message = "Fake: order not found" });
                        continue;
                    }

                    Trd.OrderExecutionReport r;
                    if (payload is null) // deactivate
                    {
                        r = Next(old, Trd.OrderAction.UserHibernated);
                        r.State = Trd.OrderState.Hibe;
                    }
                    else
                    {
                        r = Next(old, Trd.OrderAction.UserModified);
                        if (payload.HasQuantity) { r.Quantity = payload.Quantity; r.RemainingQuantity = payload.Quantity; }
                        if (payload.HasUnitPrice) r.UnitPrice = payload.UnitPrice;
                        if (payload.HasExpireTimeMs) r.ExpireTimeMs = payload.ExpireTimeMs;
                        if (payload.TimeInForce != Trd.OrderTimeInForce.Unspecified) r.TimeInForce = payload.TimeInForce;
                    }
                    reports.Add(Store(r));
                    ack.Acks.Add(new Trd.OrderAck { ClientOrderId = r.ClientOrderId, OrderId = r.OrderId, State = Trd.OrderAckState.Pending, MarketType = r.MarketType });
                    Log($"[{session.Id}] {m.OpCase.ToString().ToLowerInvariant()} {r.OrderId} -> {r.State} {r.Action} {r.Quantity}@{r.UnitPrice} rev {r.RevisionNo}");
                }
                if (m.OpCase is not (Trd.OrderModification.OpOneofCase.Modify or Trd.OrderModification.OpOneofCase.Deactivate))
                    Log($"[{session.Id}] modification {m.OpCase} not supported by the fake (ack only)");
                break;
            }

            default:
                Log($"[{session.Id}] trading request {request.RequestCase} not supported by the fake (ack only)");
                break;
        }

        var frame = new Trd.ServerFrame { TradingAck = ack };
        if (requestId is not null) frame.RequestId = requestId;
        return frame;
    }

    public void AfterTradingRequest(Session session, List<Trd.OrderExecutionReport> reports, bool wasEntry)
    {
        if (reports.Count == 0) return;
        BroadcastOer([.. reports]);
        if (wasEntry && OtherUserOer && session.MarkOtherUserPushed())
            PushOtherUserOrder(reports[0]);
    }

    public Trd.OrderExecutionReportPayload OerSnapshot() =>
        new() { IsSnapshot = true, OrderExecutionReports = { _orders.Values.OrderBy(o => o.EventSequenceNo) } };

    internal sealed class Session(FakeState s, WebSocket ws, HttpContext ctx, string fullId, bool trading) : IDisposable
    {
        private readonly SemaphoreSlim _send = new(1, 1);
        private readonly CancellationTokenSource _cts = new();
        private readonly List<int> _lvAreas = [];
        private readonly Dictionary<int, long> _revisions = [];
        private long _orderId = 1;
        private int _otherUserPushed;

        public string Id { get; } = Short(fullId);
        public string FullId { get; } = fullId;
        public bool Trading { get; } = trading;
        public string Endpoint { get; } = trading ? "TRD" : "PMD";

        /// <summary>Refused at login (ghost mode, reject or throttle).</summary>
        public bool Refused { get; set; }

        /// <summary>The login URL carried abortExisting=true / the endpoint honoured it (R-54).</summary>
        public bool AbortExistingRequested { get; set; }
        public bool AbortExistingHonoured { get; set; }

        /// <summary>Ended with a close handshake, or by the server (close/abort): leaves no ghost.</summary>
        public bool Clean { get; private set; }

        /// <summary>The server still counts this session as the user's login (not refused, not closing).</summary>
        public bool CountsAsLoggedIn => !Refused && !Clean;

        public volatile bool OerSubscribed, PrivateTradeSubscribed;

        public bool MarkOtherUserPushed() => Interlocked.Exchange(ref _otherUserPushed, 1) == 0;

        public void Close(int status, string text) =>
            _ = Task.Run(async () =>
            {
                Clean = true;
                try { await Send([], (WebSocketCloseStatus)status, text); }
                catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { /* already gone */ }
            });

        /// <summary>Another login with abortExisting=true took over (R-54): error frame, then close. Leaves no ghost.</summary>
        public void KickedByOtherSession() =>
            _ = Task.Run(async () =>
            {
                Clean = true;
                const string text = "Session disconnected by other session (abortExisting)";
                try
                {
                    await Send(Trading
                        ? new Trd.ServerFrame
                        {
                            Error = new Trd.ErrorPayload { Message = text, Code = Trd.SessionErrorCode.DisconnectedByOtherSession, IsFatal = true },
                        }.ToByteArray()
                        : new ServerFrame { Error = new ErrorPayload { Message = text } }.ToByteArray());
                    await Send([], WebSocketCloseStatus.NormalClosure, text);
                }
                catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { /* already gone */ }
            });

        public void Abort()
        {
            Clean = true; // the server ended it: no ghost
            _cts.Cancel();
            ws.Abort();
            ctx.Abort();
        }

        public void Dispose() => _cts.Dispose();

        public void Push(Trd.ServerFrame frame) =>
            _ = Task.Run(async () =>
            {
                try { await Send(frame.ToByteArray()); }
                catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException) { }
            });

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
            if (Refused || s.Reject || s.Throttle)
            {
                Refused = true;
                var text = s.Throttle ? ThrottleText : s.Reject ? RejectText : GhostText;
                s.Log($"[{Id}] rejecting: {text}");
                var error = new Trd.ErrorPayload { Message = text };
                if (text == GhostText) { error.Code = Trd.SessionErrorCode.MultipleSessionsNotAllowed; error.IsFatal = true; }
                await Send(Trading
                    ? new Trd.ServerFrame { Error = error }.ToByteArray()
                    : new ServerFrame { Error = new ErrorPayload { Message = text } }.ToByteArray());
                await Send([], WebSocketCloseStatus.NormalClosure, text);
                await DrainAsync();
                return;
            }

            var interval = s.HeartbeatMs;
            var connected = new Trd.ConnectedPayload { HeartbeatIntervalMs = interval };
            if (AbortExistingRequested) connected.AbortExisting = AbortExistingHonoured; // echoed only when asked for
            await Send(Trading
                ? new Trd.ServerFrame { Connected = connected }.ToByteArray()
                : new ServerFrame { Connected = new ConnectedPayload { HeartbeatIntervalMs = interval } }.ToByteArray());
            s.Log($"[{Id}] connected sent (heartbeat {interval} ms)");

            var loops = Task.WhenAll(HeartbeatLoop(interval), Trading ? Task.CompletedTask : DeltaLoop());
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
                    await Send(Trading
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
                            Clean = true;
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
                s.Log($"[{Id}] socket dropped{(Clean ? "" : " (no close handshake)")}");
            }
        }

        private async Task HandleClientFrame(byte[] bytes)
        {
            if (Trading)
            {
                Trd.ClientFrame t;
                try { t = Trd.ClientFrame.Parser.ParseFrom(bytes); }
                catch (InvalidProtocolBufferException) { s.CountFrame("unparsable"); return; }
                s.CountFrame("trd." + t.PayloadCase.ToString().ToLowerInvariant());
                await HandleTradingFrame(t);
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
                            var payload = new LocalViewPayload { IsSnapshot = true, DeliveryAreaId = area, LocalViews = { book } };
                            if (area is 8 or 9) // XBID contract 1005: one bid 4000, one ask 6000 (cents), so normal prices pass the guard's distance rule
                            {
                                var xbid = new LocalView { MarketType = MarketType.Xbid, ContractId = 1005, RevisionNo = 1 };
                                xbid.BuyOrders.Add(new Order { OrderId = Interlocked.Increment(ref _orderId), Price = 4000, Quantity = 1000, CreatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                                xbid.SellOrders.Add(new Order { OrderId = Interlocked.Increment(ref _orderId), Price = 6000, Quantity = 1000, CreatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                                payload.LocalViews.Add(xbid);
                            }
                            await SendPmd(new ServerFrame { LocalView = payload });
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

        private async Task HandleTradingFrame(Trd.ClientFrame t)
        {
            var requestId = t.HasRequestId ? t.RequestId : null;
            switch (t.PayloadCase)
            {
                case Trd.ClientFrame.PayloadOneofCase.TokenRefresh:
                    s.NoteTokenRefresh(Id, t.TokenRefresh.Token);
                    break;

                case Trd.ClientFrame.PayloadOneofCase.Subscribe:
                    switch (t.Subscribe.TargetCase)
                    {
                        case Trd.Subscribe.TargetOneofCase.OrderExecutionReport:
                            OerSubscribed = true;
                            var snapshot = new Trd.ServerFrame { OrderExecutionReport = s.OerSnapshot() };
                            if (requestId is not null) snapshot.RequestId = requestId;
                            await Send(snapshot.ToByteArray());
                            s.Log($"[{Id}] oer subscribed (snapshot {snapshot.OrderExecutionReport.OrderExecutionReports.Count} report(s))");
                            break;
                        case Trd.Subscribe.TargetOneofCase.PrivateTrade:
                            PrivateTradeSubscribed = true;
                            var pt = new Trd.ServerFrame { PrivateTrade = new Trd.PrivateTradePayload { IsSnapshot = true } };
                            if (requestId is not null) pt.RequestId = requestId;
                            await Send(pt.ToByteArray());
                            s.Log($"[{Id}] private trades subscribed");
                            break;
                        default:
                            s.Log($"[{Id}] subscribe {t.Subscribe.TargetCase} (not answered by the fake)");
                            break;
                    }
                    break;

                case Trd.ClientFrame.PayloadOneofCase.Unsubscribe:
                    if (t.Unsubscribe.TargetCase == Trd.Unsubscribe.TargetOneofCase.OrderExecutionReport) OerSubscribed = false;
                    if (t.Unsubscribe.TargetCase == Trd.Unsubscribe.TargetOneofCase.PrivateTrade) PrivateTradeSubscribed = false;
                    break;

                case Trd.ClientFrame.PayloadOneofCase.TradingRequest:
                {
                    var ack = s.HandleTradingRequest(this, requestId, t.TradingRequest, out var reports);
                    await Send(ack.ToByteArray());
                    s.AfterTradingRequest(this, reports, t.TradingRequest.RequestCase == Trd.TradingRequest.RequestOneofCase.Entry);
                    break;
                }
            }
        }

        /// <summary>
        /// Contracts: 1001–1003 LOCAL area 8 (delivery +2 h, 15 min each), 1004 LOCAL area 33 (+13 h),
        /// 1005 XBID areas 3 and 8 (+4 h). All ACTI.
        /// </summary>
        private static ContractPayload Contracts()
        {
            var p = new ContractPayload { IsSnapshot = true };
            var now = DateTimeOffset.UtcNow;
            var hour = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero);
            var start = hour.AddHours(2);
            for (var i = 0; i < 3; i++)
                p.Contracts.Add(Contract(1001 + i, $"FAKE-{i + 1}", MarketType.Local, start.AddMinutes(15 * i), now, 8));
            p.Contracts.Add(Contract(1004, "FAKE-GB-LOCAL", MarketType.Local, hour.AddHours(13), now, 33));
            p.Contracts.Add(Contract(1005, "FAKE-XBID", MarketType.Xbid, hour.AddHours(4), now, 3, 8));
            return p;
        }

        private static Contract Contract(long id, string name, MarketType market, DateTimeOffset from, DateTimeOffset now, params int[] areas)
        {
            var c = new Contract
            {
                ContractId = id, ContractName = name, MarketType = market, MarketId = "FAKE",
                ProductType = ProductType.P15Min, DeliveryStartMs = from.ToUnixTimeMilliseconds(),
                DeliveryEndMs = from.AddMinutes(15).ToUnixTimeMilliseconds(), DurationSeconds = 900, ResolutionSeconds = 900,
                Predefined = true, UpdatedAtMs = now.ToUnixTimeMilliseconds(),
            };
            foreach (var area in areas)
                c.DeliveryAreaStates.Add(new ContractDeliveryAreaState
                {
                    DeliveryAreaId = area, State = ContractState.Acti,
                    OpenAtMs = now.AddHours(-1).ToUnixTimeMilliseconds(), ClosedAtMs = from.ToUnixTimeMilliseconds(),
                });
            return c;
        }
    }
}
