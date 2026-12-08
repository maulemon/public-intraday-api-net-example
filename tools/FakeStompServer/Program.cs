// Offline fake of the Nord Pool STOMP/SockJS API (Trading API 2.0 and STOMP market data) for testing
// NPS.ID.PublicApi.Client without Nord Pool. Fake SSO, SockJS WebSocket, STOMP frames, control commands.
// See README.md.
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

var port = 5098;
var heartbeatMs = 25000;
for (var i = 0; i < args.Length - 1; i++)
{
    switch (args[i])
    {
        case "--port": port = int.Parse(args[i + 1]); break;
        case "--heartbeat-ms": heartbeatMs = int.Parse(args[i + 1]); break;
    }
}

var state = new FakeState(heartbeatMs);
var builder = WebApplication.CreateSlimBuilder();
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Logging.ClearProviders();
var app = builder.Build();
app.UseWebSockets();

app.MapPost("/connect/token", () =>
{
    Interlocked.Increment(ref state.Tokens);
    state.Log("sso token issued");
    return Results.Json(new Dictionary<string, object>
    {
        ["access_token"] = state.NewJwt(), ["expires_in"] = 3600, ["token_type"] = "Bearer", ["scope"] = "intraday_api",
    });
});

app.Map("/user/{server}/{session}/websocket", ctx => state.HandleWebSocketAsync(ctx));
app.MapMethods("/ctl/{*command}", ["GET", "POST"], (string command) => state.ControlAsync(command));

Console.WriteLine($"FakeStompServer on http://127.0.0.1:{port}  sockjs heartbeat={heartbeatMs} ms");
Console.WriteLine($"  WS  ws://127.0.0.1:{port}/user/{{server}}/{{session}}/websocket   SSO http://127.0.0.1:{port}/connect/token");
Console.WriteLine("  control: POST /ctl/<error|reject/on|reject/off|oer|oer-other|trade|close|stats>  or type the command on stdin");

_ = Task.Run(async () =>
{
    while (await Console.In.ReadLineAsync() is { } line)
    {
        if (line.Trim().Length > 0)
            Console.WriteLine(await state.ControlAsync(line.Trim()));
    }
});
await app.RunAsync();

internal sealed class Conn(int id, WebSocket ws)
{
    public int Id { get; } = id;
    public WebSocket Ws { get; } = ws;
    public ConcurrentDictionary<string, string> Subscriptions { get; } = new(); // id -> destination
    public ConcurrentDictionary<string, int> Frames { get; } = new();
    public SemaphoreSlim SendLock { get; } = new(1, 1);
    public volatile bool DisconnectSeen;
    public volatile bool Closed;
}

internal sealed class FakeState(int heartbeatMs)
{
    public long Tokens;
    private volatile bool _reject; // reject/on: every new CONNECT gets the login-once ERROR and a close
    private long _orderReceived;
    private long _disconnectSeen;
    private long _disconnectWithReceipt;
    private int _connectionCount;
    private readonly ConcurrentDictionary<int, Conn> _conns = new();
    private long _seq;
    private const string FakeUser = "fake-user";

    public void Log(string text) => Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} {text}");

    public string NewJwt()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = B64Url(Encoding.UTF8.GetBytes("{\"alg\":\"none\",\"typ\":\"JWT\"}"));
        var payload = B64Url(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["iat"] = now, ["nbf"] = now, ["exp"] = now + 3600,
            ["preferred_username"] = FakeUser, ["client_id"] = "client_intraday_api",
            ["jti"] = Guid.NewGuid().ToString("N"),
        })));
        return $"{header}.{payload}.{B64Url(Guid.NewGuid().ToByteArray())}";
    }

    private static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public async Task HandleWebSocketAsync(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = 400;
            return;
        }

        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        var conn = new Conn(Interlocked.Increment(ref _connectionCount), ws);
        _conns[conn.Id] = conn;
        Log($"conn#{conn.Id} open {ctx.Request.Path}");

        await SendRawAsync(conn, "o");
        using var hb = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(heartbeatMs));
                while (await timer.WaitForNextTickAsync(hb.Token) && !conn.Closed)
                    await SendRawAsync(conn, "h");
            }
            catch (OperationCanceledException) { }
            catch (Exception) { /* socket gone */ }
        });

        var buffer = new byte[64 * 1024];
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buffer, CancellationToken.None);
                    if (r.MessageType == WebSocketMessageType.Close)
                    {
                        Log($"conn#{conn.Id} client close {r.CloseStatus}");
                        if (ws.State == WebSocketState.CloseReceived)
                            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                        return;
                    }
                    ms.Write(buffer, 0, r.Count);
                } while (!r.EndOfMessage);

                await OnTextAsync(conn, Encoding.UTF8.GetString(ms.ToArray()));
            }
        }
        catch (WebSocketException) { }
        finally
        {
            conn.Closed = true;
            hb.Cancel();
            Log($"conn#{conn.Id} closed");
        }
    }

    private async Task OnTextAsync(Conn conn, string text)
    {
        string[] frames;
        try
        {
            frames = JsonSerializer.Deserialize<string[]>(text) ?? [];
        }
        catch (JsonException)
        {
            Log($"conn#{conn.Id} non-SockJS text ignored");
            return;
        }

        foreach (var frame in frames)
        {
            if (frame == "\n")
            {
                conn.Frames.AddOrUpdate("HEARTBEAT", 1, (_, v) => v + 1);
                continue;
            }
            if (frame == "1000")
            {
                conn.Frames.AddOrUpdate("LEGACY-1000", 1, (_, v) => v + 1);
                Log($"conn#{conn.Id} legacy SockJS \"1000\" text received (not a STOMP DISCONNECT)");
                continue;
            }

            var (command, headers, body) = ParseStomp(frame);
            conn.Frames.AddOrUpdate(command, 1, (_, v) => v + 1);
            switch (command)
            {
                case "CONNECT" when _reject:
                    await SendStompAsync(conn, "ERROR", new() { ["message"] = $"Error: API User {FakeUser} can login only once. Disconnecting" });
                    await CloseAsync(conn, graceful: false);
                    break;
                case "CONNECT":
                    await SendStompAsync(conn, "CONNECTED", new() { ["version"] = "1.2", ["heart-beat"] = "0,0" });
                    break;
                case "SUBSCRIBE":
                {
                    var id = headers.GetValueOrDefault("id", "?");
                    var dest = headers.GetValueOrDefault("destination", "?");
                    conn.Subscriptions[id] = dest;
                    Log($"conn#{conn.Id} SUBSCRIBE id={id} destination={dest}");
                    await SendMessageAsync(conn, id, dest, SnapshotBody(dest), snapshot: true);
                    break;
                }
                case "UNSUBSCRIBE":
                    conn.Subscriptions.TryRemove(headers.GetValueOrDefault("id", "?"), out _);
                    Log($"conn#{conn.Id} UNSUBSCRIBE id={headers.GetValueOrDefault("id", "?")}");
                    break;
                case "SEND":
                {
                    var dest = headers.GetValueOrDefault("destination", "?");
                    if (dest.Contains("orderEntryRequest") || dest.Contains("orderModificationRequest"))
                    {
                        Interlocked.Increment(ref _orderReceived);
                        Log($"conn#{conn.Id} ORDER RECEIVED destination={dest}");
                    }
                    else
                    {
                        Log($"conn#{conn.Id} SEND destination={dest}");
                    }
                    break;
                }
                case "DISCONNECT":
                {
                    conn.DisconnectSeen = true;
                    Interlocked.Increment(ref _disconnectSeen);
                    var hasReceipt = headers.TryGetValue("receipt", out var receipt);
                    if (hasReceipt) Interlocked.Increment(ref _disconnectWithReceipt);
                    Log($"conn#{conn.Id} DISCONNECT receipt={(hasReceipt ? receipt : "none")}");
                    if (hasReceipt)
                        await SendStompAsync(conn, "RECEIPT", new() { ["receipt-id"] = receipt! });
                    await CloseAsync(conn, graceful: true);
                    break;
                }
                default:
                    Log($"conn#{conn.Id} unexpected frame {command}");
                    break;
            }
        }
    }

    private static string SnapshotBody(string destination)
    {
        if (destination.EndsWith("/configuration"))
        {
            return JsonSerializer.Serialize(new object[]
            {
                new
                {
                    userUUID = "fake-user-uuid",
                    throttlingLimit = Array.Empty<object>(),
                    portfolios = new[]
                    {
                        new { id = "fake-portfolio-1", name = "Fake portfolio", shortName = "FP1", companyId = "fake-company",
                              areas = new[] { new { areaId = 3 } } },
                    },
                    companyUsers = Array.Empty<object>(),
                    marketConfiguration = new Dictionary<string, object>(),
                },
            });
        }
        if (destination.EndsWith("/contracts"))
        {
            // One tradable contract, so a client that picks a random ACTI contract for a demo order finds one.
            return JsonSerializer.Serialize(new object[]
            {
                new
                {
                    contractId = "fake-contract-1", contractName = "FAKE-CONTRACT", productType = "P60MIN", predefined = true,
                    deleted = false, marketId = "fake-market",
                    dlvryAreaState = new[] { new { dlvryAreaId = 3, state = "ACTI" } },
                },
            });
        }
        return "[]";
    }

    private static (string Command, Dictionary<string, string> Headers, string Body) ParseStomp(string frame)
    {
        var nul = frame.IndexOf('\0');
        if (nul >= 0) frame = frame[..nul];
        var split = frame.IndexOf("\n\n", StringComparison.Ordinal);
        var head = split >= 0 ? frame[..split] : frame;
        var body = split >= 0 ? frame[(split + 2)..] : "";
        var lines = head.Split('\n');
        var headers = new Dictionary<string, string>();
        foreach (var line in lines.Skip(1))
        {
            var c = line.IndexOf(':');
            if (c > 0) headers.TryAdd(line[..c], line[(c + 1)..]);
        }
        return (lines[0], headers, body);
    }

    private Task SendMessageAsync(Conn conn, string subscriptionId, string destination, string body, bool snapshot)
    {
        var headers = new Dictionary<string, string>
        {
            ["subscription"] = subscriptionId,
            ["destination"] = destination,
            ["message-id"] = Guid.NewGuid().ToString("N"),
            ["content-type"] = "application/json;charset=UTF-8",
            ["x-nps-snapshot"] = snapshot ? "true" : "false",
            ["x-nps-sent-at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(),
            ["x-nps-sequenceNo"] = Interlocked.Increment(ref _seq).ToString(),
        };
        return SendStompAsync(conn, "MESSAGE", headers, body);
    }

    private Task SendStompAsync(Conn conn, string command, Dictionary<string, string> headers, string? body = null)
    {
        var sb = new StringBuilder(command).Append('\n');
        if (body != null) headers["content-length"] = Encoding.UTF8.GetByteCount(body).ToString();
        foreach (var (k, v) in headers) sb.Append(k).Append(':').Append(v).Append('\n');
        sb.Append('\n');
        if (body != null) sb.Append(body);
        sb.Append('\0');
        return SendRawAsync(conn, "a" + JsonSerializer.Serialize(new[] { sb.ToString() }));
    }

    private static async Task SendRawAsync(Conn conn, string text)
    {
        await conn.SendLock.WaitAsync();
        try
        {
            if (conn.Ws.State == WebSocketState.Open)
                await conn.Ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch (WebSocketException) { }
        finally
        {
            conn.SendLock.Release();
        }
    }

    private async Task CloseAsync(Conn conn, bool graceful)
    {
        try
        {
            if (conn.Ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await conn.Ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, graceful ? "" : "fake", CancellationToken.None);
        }
        catch (WebSocketException) { }
    }

    public async Task<string> ControlAsync(string commandLine)
    {
        var command = commandLine.Trim('/').Trim().ToLowerInvariant().Replace(' ', '/');
        var open = _conns.Values.Where(c => !c.Closed).ToList();
        switch (command)
        {
            case "error":
                foreach (var c in open)
                {
                    await SendStompAsync(c, "ERROR", new() { ["message"] = $"Error: API User {FakeUser} can login only once. Disconnecting" });
                    await CloseAsync(c, graceful: false);
                }
                return $"error sent to {open.Count} connection(s)";
            case "reject/on" or "reject/off":
                _reject = command == "reject/on";
                return $"reject {(_reject ? "on" : "off")}: new CONNECTs are {(_reject ? "refused" : "accepted")}, open connections untouched";
            case "close":
                foreach (var c in open)
                {
                    await SendRawAsync(c, "c[1000,\"fake\"]");
                    await CloseAsync(c, graceful: false);
                }
                return $"close sent to {open.Count} connection(s)";
            case "oer":
            case "oer-other":
                return await PushAsync(open, "orderExecutionReport", OerBody(command == "oer-other"));
            case "trade":
                return await PushAsync(open, "privateTrade", TradeBody());
            case "stats":
                return Stats();
            default:
                return "unknown command; use error | reject/on | reject/off | oer | oer-other | trade | close | stats";
        }
    }

    private async Task<string> PushAsync(List<Conn> open, string topic, string body)
    {
        var n = 0;
        foreach (var c in open)
        foreach (var (id, dest) in c.Subscriptions)
        {
            if (!dest.EndsWith("/" + topic)) continue;
            await SendMessageAsync(c, id, dest, body, snapshot: false);
            n++;
        }
        return $"{topic} pushed on {n} subscription(s)";
    }

    private static string OerBody(bool withOtherUser)
    {
        var orders = new List<object>
        {
            new { orderId = "I1234567", userId = FakeUser, clientOrderId = "fake-client-order-1", portfolioId = "fake-portfolio-1",
                  contractIds = new[] { "fake-contract-1" }, deliveryAreaId = 3, side = "SELL", orderType = "LIMIT",
                  unitPrice = 2500, quantity = 3000, state = "ACTI", text = "own free text", revisionNo = 1 },
        };
        if (withOtherUser)
        {
            orders.Add(new { orderId = "I7654321", userId = "colleague-user", clientOrderId = "fake-client-order-2", portfolioId = "fake-portfolio-1",
                  contractIds = new[] { "fake-contract-1" }, deliveryAreaId = 3, side = "BUY", orderType = "LIMIT",
                  unitPrice = 2000, quantity = 1000, state = "ACTI", text = "colleague secret text", revisionNo = 1 });
        }
        return JsonSerializer.Serialize(new object[] { new { requestId = "fake-request-1", orders } });
    }

    private static string TradeBody() => JsonSerializer.Serialize(new object[]
    {
        new { tradeId = "T1", revisionNo = 1, eventSequenceNo = 1, contractPhase = "CONTINUOUS", state = "ACTIVE",
              legs = new object[]
              {
                  new { userId = FakeUser, text = "own leg text", orderId = "I1234567" },
                  new { userId = "colleague-user", text = "colleague leg text", orderId = "I7654321" },
              } },
    });

    private string Stats()
    {
        var all = _conns.Values.OrderBy(c => c.Id).ToList();
        return JsonSerializer.Serialize(new
        {
            tokensIssued = Interlocked.Read(ref Tokens),
            connections = all.Count,
            open = all.Count(c => !c.Closed),
            orderReceived = Interlocked.Read(ref _orderReceived),
            disconnectSeen = Interlocked.Read(ref _disconnectSeen),
            disconnectWithReceipt = Interlocked.Read(ref _disconnectWithReceipt),
            perConnection = all.Select(c => new
            {
                id = c.Id, closed = c.Closed, disconnectSeen = c.DisconnectSeen,
                subscriptions = c.Subscriptions.Values.OrderBy(v => v).ToArray(),
                frames = c.Frames.OrderBy(f => f.Key).ToDictionary(f => f.Key, f => f.Value),
            }),
        });
    }
}
