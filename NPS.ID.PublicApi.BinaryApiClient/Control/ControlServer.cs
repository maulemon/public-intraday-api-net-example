using System.Net;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Pmd;
using NPS.ID.PublicApi.BinaryApiClient.Recording;
using NPS.ID.PublicApi.BinaryApiClient.Trading;

namespace NPS.ID.PublicApi.BinaryApiClient.Control;

/// <summary>
/// Local HTTP API that lets an agent or script drive the running client without restarting it:
/// execute console commands, read recorded frames (with long-polling) and inspect cached state.
/// Listens on <c>http://localhost:{port}/</c> only. See AGENTS.md for the full contract.
/// </summary>
public sealed class ControlServer(
    ControlSettings settings,
    CommandProcessor processor,
    FrameRecorder recorder,
    PmdClient pmd,
    TradingClient trading,
    Action requestShutdown)
{
    private const int MaxLimit = 1000;
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(60);
    private static readonly JsonFormatter Formatter = new(JsonFormatter.Settings.Default);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    private readonly DateTime _startedAt = DateTime.UtcNow;

    public string BaseUrl => $"http://localhost:{settings.Port}/";

    public async Task RunAsync(CancellationToken ct)
    {
        using var listener = new HttpListener();
        listener.Prefixes.Add(BaseUrl);

        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            ConsoleIO.WriteError($"[API] Could not start control API on {BaseUrl}: {ex.Message}. Continuing without it.");
            await Task.Delay(Timeout.Infinite, ct);
            return;
        }

        ConsoleIO.Write($"[API] Control API listening on {BaseUrl}  (GET {BaseUrl}help)");
        await using var stopOnCancel = ct.Register(listener.Stop);

        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (HttpListenerException ex)
            {
                ConsoleIO.WriteError($"[API] Listener error: {ex.Message}");
                continue;
            }

            _ = Task.Run(() => HandleAsync(context, ct), CancellationToken.None);
        }
    }

    // -------------------------------------------------------------------------
    // Routing
    // -------------------------------------------------------------------------

    private async Task HandleAsync(HttpListenerContext context, CancellationToken ct)
    {
        var request = context.Request;
        var response = context.Response;
        Action? afterResponse = null;

        try
        {
            // Browsers always send Origin on cross-site requests: refuse them so a web page cannot drive trading.
            if (!string.IsNullOrEmpty(request.Headers["Origin"]))
            {
                await WriteJsonAsync(response, 403, new { error = "Cross-origin requests are not allowed." });
                return;
            }

            var path = request.Url!.AbsolutePath.TrimEnd('/').ToLowerInvariant();
            switch (request.HttpMethod, path)
            {
                case ("GET", "" or "/help"):
                    await WriteTextAsync(response, 200, ApiHelp());
                    break;
                case ("GET", "/status"):
                    await WriteJsonAsync(response, 200, Status());
                    break;
                case ("POST", "/command"):
                    afterResponse = await CommandAsync(request, response, ct);
                    break;
                case ("GET", "/events"):
                    await EventsAsync(request, response, ct);
                    break;
                case ("GET", "/orders"):
                    await WriteRawJsonAsync(response, 200, JsonArray(trading.Orders.All.OrderBy(o => o.OrderId)));
                    break;
                case ("GET", "/contracts"):
                {
                    var tradableOnly = request.QueryString["tradable"] is "true" or "1";
                    var contracts = tradableOnly ? pmd.Contracts.GetTradable() : pmd.Contracts.All;
                    await WriteRawJsonAsync(response, 200, JsonArray(contracts.OrderBy(c => c.DeliveryStartMs)));
                    break;
                }
                case ("GET", "/localview"):
                {
                    var q = request.QueryString;
                    int? area = int.TryParse(q["area"], out var ar) ? ar : null;
                    if (area is not null && long.TryParse(q["contract"], out var contractId))
                    {
                        var book = pmd.LocalView.Book(area.Value, contractId);
                        await WriteJsonAsync(response, book is null ? 404 : 200, book ?? new { error = "No such book (subscribed? snapshot received?)." });
                    }
                    else
                    {
                        await WriteJsonAsync(response, 200, pmd.LocalView.Summary(area));
                    }
                    break;
                }
                case ("GET", "/checks"):
                    await WriteJsonAsync(response, 200, new { pmd = pmd.Checks.Snapshot(), emitLimitPerSession = CheckReporter.EmitLimit });
                    break;
                case ("GET", "/configuration"):
                {
                    var current = trading.Configuration.Current;
                    await WriteRawJsonAsync(response, 200, current is null ? "null" : Formatter.Format(current));
                    break;
                }
                default:
                    await WriteJsonAsync(response, 404, new { error = $"No route {request.HttpMethod} {path}. See GET /help." });
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            try { await WriteJsonAsync(response, 500, new { error = ex.Message }); } catch { /* client gone */ }
        }
        finally
        {
            response.Close();
            afterResponse?.Invoke();
        }
    }

    // -------------------------------------------------------------------------
    // Handlers
    // -------------------------------------------------------------------------

    private object Status() => new
    {
        startedAt = _startedAt,
        sessionDirectory = recorder.SessionDirectory,
        lastSeq = recorder.LastSeq,
        oldestSeqInMemory = recorder.OldestSeqInMemory,
        pmd = new { connected = pmd.IsConnected, wsSession = pmd.WsSession, contracts = pmd.Contracts.Count, tradableContracts = pmd.Contracts.GetTradable().Count },
        trading = new
        {
            connected = trading.IsConnected,
            wsSession = trading.WsSession,
            orders = trading.Orders.Count,
            lastEnteredClientOrderId = trading.Orders.LastEnteredClientOrderId,
            configurationLoaded = trading.Configuration.HasData,
            tradablePortfolios = trading.Configuration.GetTradablePortfolios().Select(p => p.Id),
        },
    };

    private async Task<Action?> CommandAsync(HttpListenerRequest request, HttpListenerResponse response, CancellationToken ct)
    {
        // Requiring application/json also forces a CORS preflight for any browser-originated request.
        if (request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true)
        {
            await WriteJsonAsync(response, 415, new { error = "Content-Type must be application/json, body: {\"command\":\"<command line>\"}" });
            return null;
        }

        CommandRequest? body;
        try
        {
            body = await JsonSerializer.DeserializeAsync<CommandRequest>(request.InputStream, JsonOptions, ct);
        }
        catch (JsonException ex)
        {
            await WriteJsonAsync(response, 400, new { error = $"Invalid JSON: {ex.Message}" });
            return null;
        }

        if (string.IsNullOrWhiteSpace(body?.Command))
        {
            await WriteJsonAsync(response, 400, new { error = "Missing 'command'." });
            return null;
        }

        var cursor = recorder.LastSeq;
        var result = await processor.ExecuteAsync(body.Command, ct);

        await WriteJsonAsync(response, result.Ok ? 200 : 400, new
        {
            ok = result.Ok,
            command = body.Command,
            error = result.Error,
            cursor,
            sent = result.Sent,
            output = result.Output,
            quit = result.Quit,
        });

        return result.Quit ? requestShutdown : null;
    }

    private async Task EventsAsync(HttpListenerRequest request, HttpListenerResponse response, CancellationToken ct)
    {
        var q = request.QueryString;
        var after = long.TryParse(q["after"], out var a) ? a : 0;
        var limit = Math.Clamp(int.TryParse(q["limit"], out var l) ? l : 100, 1, MaxLimit);
        var wait = TimeSpan.FromSeconds(Math.Clamp(double.TryParse(q["wait"], out var w) ? w : 0, 0, MaxWait.TotalSeconds));

        var conns = Set(q["conn"]);
        var types = Set(q["type"]);
        var dir = q["dir"]?.ToLowerInvariant();
        var requestId = q["requestId"];

        bool Filter(RecordedEvent e) =>
            (conns is null || conns.Contains(e.Conn) || e.Conn == FrameRecorder.AllConnections) &&
            (types is null ? e.Type != "heartbeat" : types.Contains(e.Type)) &&
            (dir is null || e.Dir == dir) &&
            (requestId is null || e.RequestId == requestId);

        var (events, scanned) = await recorder.QueryAsync(after, Filter, limit, wait, ct);
        var cursor = events.Count == limit ? events[^1].Seq : Math.Max(after, scanned);

        var sb = new StringBuilder();
        sb.Append("{\"cursor\":").Append(cursor)
          .Append(",\"oldestSeqInMemory\":").Append(recorder.OldestSeqInMemory)
          .Append(",\"count\":").Append(events.Count)
          .Append(",\"events\":[");
        for (var i = 0; i < events.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(events[i].Json);
        }
        sb.Append("]}");

        await WriteRawJsonAsync(response, 200, sb.ToString());
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private sealed record CommandRequest(string? Command);

    private static HashSet<string>? Set(string? csv) =>
        string.IsNullOrWhiteSpace(csv)
            ? null
            : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                 .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string JsonArray(IEnumerable<IMessage> messages) =>
        "[" + string.Join(",", messages.Select(m => Formatter.Format(m))) + "]";

    private static Task WriteJsonAsync(HttpListenerResponse response, int status, object body) =>
        WriteRawJsonAsync(response, status, JsonSerializer.Serialize(body, JsonOptions));

    private static Task WriteRawJsonAsync(HttpListenerResponse response, int status, string json) =>
        WriteAsync(response, status, "application/json; charset=utf-8", json);

    private static Task WriteTextAsync(HttpListenerResponse response, int status, string text) =>
        WriteAsync(response, status, "text/plain; charset=utf-8", text);

    private static async Task WriteAsync(HttpListenerResponse response, int status, string contentType, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        response.StatusCode = status;
        response.ContentType = contentType;
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
    }

    private string ApiHelp() => $$"""
        Binary API client — control API ({{BaseUrl}})

        POST /command        Body {"command":"<console command line>"} (Content-Type: application/json).
                             Runs exactly what you would type in the console. Response:
                             {ok, error, cursor, sent:[{seq,conn,type,requestId}], output:[lines], quit}
                             Server responses arrive asynchronously: poll /events?after=<cursor> or ?requestId=<id>.
        GET  /events         Recorded frames (newest {{recorder.OldestSeqInMemory}}..{{recorder.LastSeq}} kept in memory).
                             Query: after=<seq> conn=PMD,TRD type=<payload,...> dir=in|out requestId=<id>
                                    limit=<1..{{MaxLimit}}, default 100> wait=<seconds, 0..{{MaxWait.TotalSeconds}}; long-poll until a match>
                             Heartbeats are excluded unless requested via type=heartbeat.
                             Response: {cursor, oldestSeqInMemory, count, events:[...]} — pass cursor back as 'after'.
        GET  /status         Connection state, cache sizes, session directory.
        GET  /orders         Latest order execution report per order (needs 'oersub').
        GET  /contracts      Cached contracts (needs 'csub'); ?tradable=true for ACTI only.
        GET  /configuration  Cached user configuration / portfolios (needs 'cfgsub').
        GET  /localview      Rebuilt local view books: per-area frame counts + per-book summary (?area=<id> to filter).
                             ?area=<id>&contract=<id> returns the full book (bids desc, asks asc).
        GET  /checks         Consistency check counters (this WebSocket session and total).

        Payload types — PMD in: connected error heartbeat local_view delivery_area contract ticker
                                h2h_capacity public_statistic atc_capacity
                        TRD in: connected error trading_ack heartbeat order_execution_report private_trade
                                statistic throttling_limit configuration
                        out:    subscribe unsubscribe heartbeat token_refresh trading_request (TRD)
                        ctl:    scenario.mark (conn ALL) contract.added contract.state-change check.localview check.contract
                                client.action connection.held connection.resumed
                                sso.request sso.token sso.error ws.connecting ws.open ws.handshake-failed ws.close-sent
                                ws.close ws.ended ws.error ws.text-frame frame.parse-error reconnect.wait connection.stopped

        All frames are also persisted to {{recorder.SessionDirectory ?? "(recording disabled)"}}

        Console commands:
        {{CommandProcessor.HelpText}}
        """;
}
