using System.Reflection;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Pmd;
using NPS.ID.PublicApi.BinaryApiClient.Recording;
using NPS.ID.PublicApi.BinaryApiClient.Trading;

namespace NPS.ID.PublicApi.BinaryApiClient.Control;

/// <summary>
/// File-based control API (same protocol as the jira-bridge tool): lets an agent or script drive the running client
/// without network access or a restart.
/// <list type="number">
/// <item>Client writes <c>requests/&lt;id&gt;.tmp</c> and renames it to <c>requests/&lt;id&gt;.json</c> (atomic publish).
///   Body: <c>{"command":"&lt;name&gt;", ...parameters}</c>.</item>
/// <item>The client app claims it by renaming to <c>.work</c>, executes it, writes <c>responses/&lt;id&gt;.out</c>
///   (JSON, or text for help) and then <c>responses/&lt;id&gt;.status</c> (HTTP-like code) — written last, the
///   completion marker — and renames the request to <c>.done</c>.</item>
/// </list>
/// <c>bapi.sh</c> in the control folder wraps this. See AGENTS.md for the command reference.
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
    private static readonly JsonFormatter Formatter = new(JsonFormatter.Settings.Default.WithFormatDefaultValues(true));
    // Relaxed escaping keeps quotes and non-ASCII readable in response files (they are never embedded in HTML).
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly DateTime _startedAt = DateTime.UtcNow;
    private readonly HashSet<string> _busy = [];

    public string Root { get; } = Path.GetFullPath(
        Environment.GetEnvironmentVariable("BINARY_API_CONTROL_DIR") is { Length: > 0 } env ? env : settings.Directory);

    private string RequestDir => Path.Combine(Root, "requests");
    private string ResponseDir => Path.Combine(Root, "responses");

    public async Task RunAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(RequestDir);
        Directory.CreateDirectory(ResponseDir);
        InstallClientScript();

        ConsoleIO.Write($"[API] Control folder: {Root}  (agent guide: README.md, client: bapi.sh help)");
        recorder.RecordControl(FrameRecorder.AllConnections, "control.started", null, new { root = Root });

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(50, settings.PollIntervalMs)));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                foreach (var path in Directory.EnumerateFiles(RequestDir, "*.json"))
                {
                    var file = Path.GetFileName(path);
                    lock (_busy) if (!_busy.Add(file)) continue;

                    // Requests run concurrently so a long 'events' wait does not block 'exec'.
                    _ = Task.Run(async () =>
                    {
                        try { await HandleFileAsync(file, ct); }
                        finally { lock (_busy) _busy.Remove(file); }
                    }, CancellationToken.None);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    // -------------------------------------------------------------------------
    // Request handling
    // -------------------------------------------------------------------------

    private async Task HandleFileAsync(string file, CancellationToken ct)
    {
        var id = Path.GetFileNameWithoutExtension(file);
        if (!id.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.')) return;

        // Claim with an atomic rename so a request is handled once even if two clients watch the folder.
        var work = Path.Combine(RequestDir, file + ".work");
        try { File.Move(Path.Combine(RequestDir, file), work); }
        catch (IOException) { return; }

        int status;
        string body;
        Action? after = null;

        try
        {
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(work, ct));
            var request = doc.RootElement;
            var command = Str(request, "command")?.ToLowerInvariant()
                ?? throw new ArgumentException("Missing 'command'.");

            recorder.RecordControl(FrameRecorder.AllConnections, "control.request", null,
                new { id, request = JsonSerializer.Deserialize<object>(request.GetRawText()) });

            (status, body, after) = await DispatchAsync(command, request, ct);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException)
        {
            (status, body) = (400, Json(new { error = ex.Message }));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            (status, body) = (500, Json(new { error = ex.Message }));
        }

        var outBase = Path.Combine(ResponseDir, id);
        await File.WriteAllTextAsync(outBase + ".out", body, CancellationToken.None);
        await File.WriteAllTextAsync(outBase + ".status", status.ToString(), CancellationToken.None); // last = done marker
        try { File.Move(work, Path.Combine(RequestDir, file + ".done"), overwrite: true); } catch (IOException) { }

        after?.Invoke();
    }

    private async Task<(int Status, string Body, Action? After)> DispatchAsync(string command, JsonElement r, CancellationToken ct)
    {
        switch (command)
        {
            case "help":
                return (200, Help(), null);

            case "status":
                return (200, Json(Status()), null);

            case "exec":
            {
                var line = Str(r, "line");
                if (string.IsNullOrWhiteSpace(line)) throw new ArgumentException("Missing 'line' (console command line).");

                var cursor = recorder.LastSeq;
                var result = await processor.ExecuteAsync(line, ct);
                var json = Json(new
                {
                    ok = result.Ok, line, error = result.Error, cursor,
                    sent = result.Sent, output = result.Output, quit = result.Quit,
                });
                return (result.Ok ? 200 : 400, json, result.Quit ? requestShutdown : null);
            }

            case "events":
                return (200, await EventsAsync(r, ct), null);

            case "orders":
                return (200, JsonArray(trading.Orders.All.OrderBy(o => o.OrderId)), null);

            case "contracts":
            {
                var contracts = Bool(r, "tradable") ? pmd.Contracts.GetTradable() : pmd.Contracts.All;
                return (200, JsonArray(contracts.OrderBy(c => c.DeliveryStartMs)), null);
            }

            case "configuration":
            {
                var current = trading.Configuration.Current;
                return (200, current is null ? "null" : Formatter.Format(current), null);
            }

            case "localview":
            {
                var area = Int(r, "area");
                var contract = Long(r, "contract");
                if (area is not null && contract is not null)
                {
                    var book = pmd.LocalView.Book(area.Value, contract.Value);
                    return book is null
                        ? (404, Json(new { error = "No such book (subscribed? snapshot received?)." }), null)
                        : (200, Json(book), null);
                }
                return (200, Json(pmd.LocalView.Summary(area)), null);
            }

            case "checks":
                return (200, Json(new { pmd = pmd.Checks.Snapshot(), emitLimitPerSession = CheckReporter.EmitLimit }), null);

            default:
                return (404, Json(new { error = $"Unknown command '{command}'. Use 'help'." }), null);
        }
    }

    private object Status() => new
    {
        startedAt = _startedAt,
        controlDirectory = Root,
        sessionDirectory = recorder.SessionDirectory,
        lastSeq = recorder.LastSeq,
        oldestSeqInMemory = recorder.OldestSeqInMemory,
        pmd = new
        {
            connected = pmd.IsConnected, wsSession = pmd.WsSession, printFrames = pmd.PrintFrames,
            contracts = pmd.Contracts.Count, tradableContracts = pmd.Contracts.GetTradable().Count,
        },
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

    private async Task<string> EventsAsync(JsonElement r, CancellationToken ct)
    {
        var after = Long(r, "after") ?? 0;
        var limit = Math.Clamp(Int(r, "limit") ?? 100, 1, MaxLimit);
        var wait = TimeSpan.FromSeconds(Math.Clamp(Double(r, "wait") ?? 0, 0, MaxWait.TotalSeconds));

        var conns = Set(Str(r, "conn"));
        var types = Set(Str(r, "type"));
        var dir = Str(r, "dir")?.ToLowerInvariant();
        var requestId = Str(r, "requestId");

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
        return sb.Append("]}").ToString();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Installs the agent kit next to the requests: bapi.sh (client), README.md (agent guide = AGENTS.md) and
    /// session_report.py (offline analysis). Overwritten on every start so it always matches this build.
    /// </summary>
    private void InstallClientScript()
    {
        foreach (var name in new[] { "bapi.sh", "README.md", "session_report.py" })
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
            if (stream is null) continue;
            using var reader = new StreamReader(stream);
            File.WriteAllText(Path.Combine(Root, name), reader.ReadToEnd().Replace("\r\n", "\n"));
        }
    }

    /// <summary>Reads a parameter as string whether it was sent as a JSON string, number or bool.</summary>
    private static string? Str(JsonElement r, string name) =>
        r.ValueKind == JsonValueKind.Object && r.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => v.GetRawText(),
            }
            : null;

    private static int? Int(JsonElement r, string name) => Str(r, name) is { } s ? int.Parse(s) : null;
    private static long? Long(JsonElement r, string name) => Str(r, name) is { } s ? long.Parse(s) : null;
    private static double? Double(JsonElement r, string name) =>
        Str(r, name) is { } s ? double.Parse(s, System.Globalization.CultureInfo.InvariantCulture) : null;
    private static bool Bool(JsonElement r, string name) => Str(r, name) is "true" or "1";

    private static HashSet<string>? Set(string? csv) =>
        string.IsNullOrWhiteSpace(csv)
            ? null
            : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                 .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string Json(object value) => JsonSerializer.Serialize(value, JsonOptions);

    private static string JsonArray(IEnumerable<IMessage> messages) =>
        "[" + string.Join(",", messages.Select(m => Formatter.Format(m))) + "]";

    private string Help() => $$"""
        Binary API client — file-based control API
        Control folder: {{Root}}
        Client:         {{Path.Combine(Root, "bapi.sh")}} <command> [key=value ...]   (exec takes the command line as-is)

        Protocol: write requests/<id>.json = {"command":"<name>", ...params} (write .tmp, then rename);
                  wait for responses/<id>.status (written last), read responses/<id>.out.
                  Status codes: 200 ok, 400 bad request / command failed, 404 unknown / not found, 500 error.

        exec line=<console command>  Runs exactly what you would type in the console. Response:
                                     {ok, error, cursor, sent:[{seq,conn,type,requestId}], output:[lines], quit}
                                     Server responses arrive asynchronously: use 'events after=<cursor>' or requestId=<id>.
        events                       Recorded events (seq {{recorder.OldestSeqInMemory}}..{{recorder.LastSeq}} in memory).
                                     after=<seq> conn=PMD,TRD type=<t,...> dir=in|out|ctl requestId=<id>
                                     limit=<1..{{MaxLimit}}, default 100> wait=<seconds 0..{{MaxWait.TotalSeconds}}; waits for a match>
                                     Heartbeats excluded unless type=heartbeat. Response {cursor, oldestSeqInMemory, count, events}
                                     — pass cursor back as 'after'.
        status                       Connection state, cache sizes, session + control directories.
        localview [area=] [contract=] Rebuilt local view (summary; with area+contract the full book).
        checks                       Consistency check counters (this WebSocket session and total).
        contracts [tradable=true]    Cached contracts (needs 'csub').
        orders                       Latest execution report per order (needs 'oersub').
        configuration                User configuration / portfolios (needs 'cfgsub').
        help                         This text.

        Event types — PMD in: connected error heartbeat local_view delivery_area contract ticker
                              h2h_capacity public_statistic atc_capacity
                      TRD in: connected error trading_ack heartbeat order_execution_report private_trade
                              statistic throttling_limit configuration
                      out:    subscribe unsubscribe heartbeat token_refresh trading_request (TRD)
                      ctl:    scenario.mark control.request control.started (conn ALL)
                              contract.added contract.state-change check.localview check.contract
                              client.action connection.held connection.resumed
                              sso.request sso.token sso.error ws.connecting ws.open ws.handshake-failed ws.close-sent
                              ws.close ws.ended ws.error ws.text-frame frame.parse-error reconnect.wait connection.stopped

        Recording: {{recorder.SessionDirectory ?? "(disabled)"}}

        Console commands (for exec):
        {{CommandProcessor.HelpText}}
        """;
}
