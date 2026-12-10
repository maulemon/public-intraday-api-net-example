using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Connection;
using NPS.ID.PublicApi.BinaryApiClient.Pmd;
using NPS.ID.PublicApi.BinaryApiClient.Recording;
using NPS.ID.PublicApi.BinaryApiClient.Trading;
using PmdServerFrame = NPS.Intraday.Edge.PMD.V2.ServerFrame;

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
    Connections connections,
    Action requestShutdown,
    string environment = "MemberTest",
    bool stompSeparateUser = false,
    UploadService? upload = null,
    string tradingHost = "",
    bool guardEnabled = false)
{
    private readonly PmdClient pmd = connections.Pmd;
    private readonly TradingClient? trading = connections.Trading;
    private readonly ScenarioRunner _scenarios = new(processor, recorder, connections);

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

    public string Root { get; } = ResolveRoot(settings);

    /// <summary>The control folder: BINARY_API_CONTROL_DIR, else <c>Control:Directory</c>.</summary>
    public static string ResolveRoot(ControlSettings settings) => Path.GetFullPath(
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

        body = recorder.Redactor.Scrub(body); // R-21: replies are copied into documents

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
                if (trading is null) return (404, Json(new { error = TradingCommands.DisabledMessage }), null);
                return (200, JsonArray(trading.Orders.All.OrderBy(o => o.OrderId).Select(recorder.Redactor.Order)), null);

            case "contracts":
            {
                var contracts = Bool(r, "tradable") ? pmd.Contracts.GetTradable() : pmd.Contracts.All;
                return (200, JsonArray(contracts.OrderBy(c => c.DeliveryStartMs)), null);
            }

            case "configuration":
            {
                if (trading is null) return (404, Json(new { error = TradingCommands.DisabledMessage }), null);
                var current = trading.Configuration.Current;
                return (200, current is null ? "null" : Formatter.Format(recorder.Redactor.Configuration(current)), null);
            }

            case "localview":
            {
                var client = PmdFor(r);
                var area = Int(r, "area");
                var contract = Long(r, "contract");
                if (area is not null && contract is not null)
                {
                    var book = client.LocalView.Book(area.Value, contract.Value);
                    return book is null
                        ? (404, Json(new { error = "No such book (subscribed? snapshot received?)." }), null)
                        : (200, Json(book), null);
                }
                return (200, Json(client.LocalView.Summary(area, client.Rates.Snapshot(area))), null);
            }

            case "rates":
            {
                var client = PmdFor(r);
                return (200, Json(new
                {
                    conn = client.LogPrefix,
                    framesPerSec1m = Math.Round(client.Rates.FramesPerSecond1m(), 2),
                    series = client.Rates.Snapshot(Int(r, "area")),
                }), null);
            }

            case "checks":
                return (200, Json(new
                {
                    pmd = pmd.Checks.Snapshot(),
                    pmd2 = connections.Pmd2.IsRunning ? connections.Pmd2.Checks.Snapshot() : null,
                    silence = connections.SilenceCounters(),
                    emitLimitPerSession = CheckReporter.EmitLimit,
                }), null);

            case "run":
                return await RunScenarioAsync(r, ct);

            case "bronze":
                return Bronze(r);

            case "export-replay":
                return (200, Json(ExportReplay(r)), null);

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
        logins = connections.Logins?.Snapshot(),
        recording = new { redact = recorder.Redactor.Enabled, includeRaw = recorder.IncludeRaw, files = recorder.DiskConnections },
        upload = upload?.Status() ?? new { enabled = false },
        pmd = new
        {
            connected = pmd.IsConnected, wsSession = pmd.WsSession, local = pmd.LocalEndPoint, remote = pmd.RemoteEndPoint,
            printFrames = pmd.PrintFrames,
            contracts = pmd.Contracts.Count, tradableContracts = pmd.Contracts.GetTradable().Count,
            framesPerSec1m = Math.Round(pmd.Rates.FramesPerSecond1m(), 2),
            hooks = pmd.TestHooks,
        },
        pmd2 = new
        {
            running = connections.Pmd2.IsRunning, connected = connections.Pmd2.IsConnected, wsSession = connections.Pmd2.WsSession,
            local = connections.Pmd2.LocalEndPoint, remote = connections.Pmd2.RemoteEndPoint,
            contracts = connections.Pmd2.Contracts.Count,
            framesPerSec1m = Math.Round(connections.Pmd2.Rates.FramesPerSecond1m(), 2),
            hooks = connections.Pmd2.TestHooks,
        },
        stomp = new
        {
            separateUser = stompSeparateUser,
            running = connections.Stomp.IsRunning, connected = connections.Stomp.IsConnected,
            stompConnected = connections.Stomp.StompConnected, wsSession = connections.Stomp.WsSession,
            local = connections.Stomp.LocalEndPoint, remote = connections.Stomp.RemoteEndPoint,
            subscriptions = connections.Stomp.Subscriptions, hooks = connections.Stomp.TestHooks,
        },
        environment,
        trading = trading is null ? (object)new { enabled = false } : new
        {
            enabled = true,
            connected = trading.IsConnected,
            wsSession = trading.WsSession,
            local = trading.LocalEndPoint,
            remote = trading.RemoteEndPoint,
            orders = trading.Orders.Count,
            lastEnteredClientOrderId = trading.Orders.LastEnteredClientOrderId,
            configurationLoaded = trading.Configuration.HasData,
            tradablePortfolios = trading.Configuration.GetTradablePortfolios().Select(p => p.Id),
            hooks = trading.TestHooks,
        },
        guard = connections.Guard?.Status(),
        warnings = StatusWarnings.Build(
            [("PMD", pmd.LoginRefusedAt), ("PMD2", connections.Pmd2.LoginRefusedAt), ("STOMP", connections.Stomp.LoginRefusedAt), ("TRD", trading?.LoginRefusedAt)],
            trading is not null, guardEnabled, tradingHost),
    };

    private async Task<string> EventsAsync(JsonElement r, CancellationToken ct)
    {
        FilterArgs.CheckKeys(r.EnumerateObject().Select(x => x.Name).Where(k => k != "command"),
            ["after", "conn", "type", "dir", "requestId", "clientOrderId", "orderId", "limit", "wait", "source"]);
        var after = Long(r, "after") ?? 0;
        var limit = Math.Clamp(Int(r, "limit") ?? 100, 1, MaxLimit);
        var wait = TimeSpan.FromSeconds(Math.Clamp(Double(r, "wait") ?? 0, 0, MaxWait.TotalSeconds));

        var source = Str(r, "source")?.ToLowerInvariant() ?? "auto";
        if (source is not ("auto" or "memory" or "disk")) throw new ArgumentException("source must be auto, memory or disk.");

        var conns = Set(Str(r, "conn"));
        var types = Set(Str(r, "type"));
        var dir = Str(r, "dir")?.ToLowerInvariant();
        var requestId = Str(r, "requestId");
        var clientOrderId = Str(r, "clientOrderId");
        var orderId = TradingIds.ParseOrderId(Str(r, "orderId"));

        bool Filter(RecordedEvent e) =>
            (conns is null || conns.Contains(e.Conn) || e.Conn == FrameRecorder.AllConnections) &&
            (types is null ? e.Type != "heartbeat" : types.Contains(e.Type)) &&
            (dir is null || e.Dir == dir) &&
            (requestId is null || e.RequestId == requestId) &&
            TradingIds.Matches(e.Conn, e.Json, clientOrderId, orderId);

        IReadOnlyList<RecordedEvent> events = [];
        long cursor;
        var used = "memory";
        var oldest = recorder.OldestSeqInMemory;
        var readDisk = recorder.CanReadDisk && (source == "disk" || (source == "auto" && after + 1 < oldest));

        // R-04: what memory no longer holds is read from the recording (auto), or everything is (disk).
        if (readDisk)
        {
            var before = source == "disk" ? recorder.LastSeq + 1 : oldest;
            var keys = conns?.Select(c => c.ToLowerInvariant()).ToList();
            if (keys is null && (clientOrderId is not null || orderId is not null)) keys = ["trd"]; // only TRD can match an id filter
            events = recorder.ScanDisk(after, before, keys, Filter).Take(limit).ToList();
            cursor = events.Count == limit ? events[^1].Seq : before - 1;
            used = "disk";
        }
        else
        {
            cursor = after;
        }

        if (!readDisk || (events.Count == 0 && source == "auto"))
        {
            var (memory, scanned) = await recorder.QueryAsync(cursor, Filter, limit, wait, ct);
            events = memory;
            cursor = memory.Count == limit ? memory[^1].Seq : Math.Max(cursor, scanned);
            used = "memory";
        }

        var sb = new StringBuilder();
        sb.Append("{\"cursor\":").Append(cursor)
          .Append(",\"oldestSeqInMemory\":").Append(recorder.OldestSeqInMemory)
          .Append(",\"source\":\"").Append(used).Append('"')
          .Append(",\"count\":").Append(events.Count)
          .Append(",\"events\":[");
        for (var i = 0; i < events.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(events[i].Json);
        }
        return sb.Append("]}").ToString();
    }

    private PmdClient PmdFor(JsonElement r) => Str(r, "conn")?.ToLowerInvariant() switch
    {
        null or "pmd" => pmd,
        "pmd2" => connections.Pmd2,
        var other => throw new ArgumentException($"conn must be pmd or pmd2, not '{other}'."),
    };

    // -------------------------------------------------------------------------
    // Scenario scripts (R-12)
    // -------------------------------------------------------------------------

    private static readonly HashSet<string> RunReserved =
        new(StringComparer.OrdinalIgnoreCase) { "command", "file", "script", "keepGoing", "timeout" };

    private async Task<(int, string, Action?)> RunScenarioAsync(JsonElement r, CancellationToken ct)
    {
        var file = Str(r, "file");
        var script = Str(r, "script");
        if (file is not null)
        {
            var path = Path.IsPathRooted(file) ? file : Path.Combine(Root, file);
            if (!File.Exists(path)) return (404, Json(new { error = $"Scenario file not found: {path}" }), null);
            script = await File.ReadAllTextAsync(path, ct);
        }
        if (string.IsNullOrWhiteSpace(script)) throw new ArgumentException("Give file=<path.scn> or script=<text>.");

        var vars = r.EnumerateObject().Where(p => !RunReserved.Contains(p.Name))
            .ToDictionary(p => p.Name, p => Str(r, p.Name) ?? "");

        var (ok, result) = await _scenarios.RunAsync(script, vars, Bool(r, "keepGoing"), ct);
        return (ok ? 200 : 400, Json(result), null);
    }

    // -------------------------------------------------------------------------
    // Bronze translation preview (R-17)
    // -------------------------------------------------------------------------

    private (int, string, Action?) Bronze(JsonElement r)
    {
        var pdAreas = (Str(r, "pdAreas") is { } csv
            ? csv.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray()
            : BronzePreview.DefaultPdAreas).ToHashSet();
        var client = PmdFor(r);

        if (Long(r, "seq") is { } seq)
        {
            var evt = recorder.Recent(e => e.Seq == seq, seq - 1).FirstOrDefault()
                ?? recorder.ScanDisk(seq - 1, seq + 1, null).FirstOrDefault();
            if (evt is null) return (404, Json(new { error = $"Event {seq} not found." }), null);
            if (evt.Dir != "in" || evt.Conn is not ("PMD" or "PMD2"))
                throw new ArgumentException($"Event {seq} is {evt.Conn} {evt.Dir} {evt.Type}; need an incoming PMD frame.");

            using var doc = JsonDocument.Parse(evt.Json);
            var root = doc.RootElement;
            var frame = root.TryGetProperty("frame", out var f)
                ? PmdServerFrame.Parser.WithDiscardUnknownFields(true).ParseJson(f.GetRawText())
                : PmdServerFrame.Parser.ParseFrom(Convert.FromBase64String(root.GetProperty("raw").GetString()!));
            var received = DateTimeOffset.Parse(root.GetProperty("ts").GetString()!, CultureInfo.InvariantCulture);
            return (200, Json(new
            {
                seq,
                ts = received,
                note = "S-L2 uses the live contract cache, not the cache as it was at this seq.",
                preview = BronzePreview.Frame(frame, received, client.Contracts, pdAreas),
            }), null);
        }

        var area = Int(r, "area");
        var contractId = Long(r, "contract") ?? throw new ArgumentException("Give seq=<n>, or contract=<id> [area=<id>].");
        var now = DateTimeOffset.UtcNow;
        var contract = client.Contracts.Get(contractId);
        var books = area is null ? [] : client.LocalView.Books(area.Value, contractId);
        if (contract is null && books.Count == 0)
            return (404, Json(new { error = "Unknown contract and no book (csub / lvsub first)." }), null);

        return (200, Json(new
        {
            note = "Current state, as a snapshot row. Names per BPMD-impact-analysis Appendix A.",
            contract = contract is null ? null : BronzePreview.Contract(contract, pdAreas, now),
            localView = books.Select(b => BronzePreview.Book(area!.Value, b.Market, contractId, b.Revision, true,
                b.Buy, b.Sell, new DateTimeOffset(b.LastUpdate, TimeSpan.Zero), client.Contracts, pdAreas, now)),
        }), null);
    }

    // -------------------------------------------------------------------------
    // Replay export for the simulator (R-18)
    // -------------------------------------------------------------------------

    private static readonly HashSet<string> ReplayCtlTypes =
        ["ws.open", "ws.close", "ws.close-sent", "ws.ended", "scenario.mark", "sockjs.open", "sockjs.close"];

    private object ExportReplay(JsonElement r)
    {
        if (recorder.SessionDirectory is null) throw new ArgumentException("Recording is disabled.");
        var from = Long(r, "from") ?? throw new ArgumentException("Give from=<seq> [to=<seq>].");
        var to = Long(r, "to") ?? recorder.LastSeq;
        var dirFilter = Str(r, "dir")?.ToLowerInvariant();
        var conns = Set(Str(r, "conn"));
        var gzip = Bool(r, "gzip");

        bool Keep(RecordedEvent e) =>
            (conns is null || conns.Contains(e.Conn) || e.Conn == FrameRecorder.AllConnections) &&
            (e.Dir == "ctl" ? ReplayCtlTypes.Contains(e.Type) : dirFilter is null || e.Dir == dirFilter);

        // Disk first; events not yet flushed come from memory.
        var keys = conns?.Select(c => c.ToLowerInvariant()).ToList();
        var fromDisk = recorder.ScanDisk(from - 1, to + 1, keys, Keep).ToList();
        var lastDisk = fromDisk.Count > 0 ? fromDisk[^1].Seq : from - 1;
        var all = fromDisk.Concat(recorder.Recent(e => e.Seq <= to && Keep(e), lastDisk)).ToList();

        var dir = Path.Combine(recorder.SessionDirectory, "exports");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"replay-{from}-{to}.ndjson" + (gzip ? ".gz" : ""));

        using var file = File.Create(path);
        using Stream stream = gzip ? new GZipStream(file, CompressionLevel.Optimal) : file;
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.NewLine = "\n";

        writer.WriteLine(JsonSerializer.Serialize(new
        {
            format = "bapi-replay/1",
            session = Path.GetFileName(recorder.SessionDirectory),
            fromSeq = from,
            toSeq = to,
            events = all.Count,
            schema = "../schema/schema.pb",
            messages = new Dictionary<string, string>
            {
                ["PMD in"] = PmdServerFrame.Descriptor.FullName,
                ["PMD out"] = NPS.Intraday.Edge.PMD.V2.ClientFrame.Descriptor.FullName,
                ["TRD in"] = NPS.Intraday.Edge.Trading.V2.ServerFrame.Descriptor.FullName,
                ["TRD out"] = NPS.Intraday.Edge.Trading.V2.ClientFrame.Descriptor.FullName,
            },
            line = "{seq, t: ms since the first event, conn, dir, type, wsSession, raw (base64) | frame (no raw: STOMP or redacted) | data (ctl)}",
        }, JsonOptions));

        DateTimeOffset? t0 = null;
        var stats = new Dictionary<string, int>();
        foreach (var e in all)
        {
            writer.WriteLine(ReplayLine(e, ref t0));
            var key = $"{e.Conn} {e.Dir}";
            stats[key] = stats.GetValueOrDefault(key) + 1;
        }

        return new { path, events = all.Count, byConnDir = stats, fromSeq = from, toSeq = to };
    }

    private static string ReplayLine(RecordedEvent e, ref DateTimeOffset? t0)
    {
        using var doc = JsonDocument.Parse(e.Json);
        var root = doc.RootElement;
        var ts = DateTimeOffset.Parse(root.GetProperty("ts").GetString()!, CultureInfo.InvariantCulture);
        t0 ??= ts;

        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("seq", e.Seq);
            w.WriteNumber("t", Math.Round((ts - t0.Value).TotalMilliseconds, 3));
            w.WriteString("conn", e.Conn);
            w.WriteString("dir", e.Dir);
            w.WriteString("type", e.Type);
            if (root.TryGetProperty("wsSession", out var ws)) { w.WritePropertyName("wsSession"); ws.WriteTo(w); }
            if (root.TryGetProperty("raw", out var raw)) { w.WritePropertyName("raw"); raw.WriteTo(w); }
            else if (root.TryGetProperty("frame", out var frame)) { w.WritePropertyName("frame"); frame.WriteTo(w); }
            if (root.TryGetProperty("data", out var data)) { w.WritePropertyName("data"); data.WriteTo(w); }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Installs the agent kit next to the requests: bapi.sh (client), README.md (agent guide = AGENTS.md),
    /// session_report.py and extract_evidence.py (offline analysis). Overwritten on every start so it always matches
    /// this build.
    /// </summary>
    private void InstallClientScript()
    {
        foreach (var name in new[] { "bapi.sh", "README.md", "session_report.py", "extract_evidence.py" })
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
                                     {ok, error, cursor, sent:[{seq,conn,type,requestId[,clientOrderIds,orderIds,sentAt]}], output:[lines], quit}
                                     Server responses arrive asynchronously: use 'events after=<cursor>' or requestId=<id>.
        events                       Recorded events (seq {{recorder.OldestSeqInMemory}}..{{recorder.LastSeq}} in memory).
                                     after=<seq> conn=PMD,TRD type=<t,...> dir=in|out|ctl requestId=<id> clientOrderId=<v> orderId=<n>
                                     limit=<1..{{MaxLimit}}, default 100> wait=<seconds 0..{{MaxWait.TotalSeconds}}; waits for a match>
                                     Heartbeats excluded unless type=heartbeat. Response {cursor, oldestSeqInMemory, count, events}
                                     — pass cursor back as 'after'.
        status                       Connection state, cache sizes, session + control directories, warnings (login refused
                                     elsewhere, trading guard off, not a test host).
                                     source=auto (default: read from the recording what memory no longer holds)
                                     | memory | disk. The response says which was used.
        localview [area=] [contract=] [conn=pmd2]  Rebuilt local view: summary with rates and cross-area
                                     duplication (sameAs); with area+contract the full book.
        rates [area=] [conn=pmd2]    Frames, bytes and books per second per type and area (1 min / 5 min).
        checks                       Consistency check counters (this WebSocket session and total).
        run file=<x.scn> [keepGoing=true] [name=value …]  Run a scenario script; marks start/end automatically.
        bronze seq=<n> | contract=<id> [area=<id>] [pdAreas=8,9,10,11]  Bronze rows the PD connector would write.
        export-replay from=<seq> [to=<seq>] [dir=in|out] [conn=PMD,...] [gzip=true]
                                     raw + relative timing per frame, written to <session>/exports/.
        contracts [tradable=true]    Cached contracts (needs 'csub').
        orders                       Latest execution report per order (needs 'oersub').
        configuration                User configuration / portfolios (needs 'cfgsub').
        help                         This text.

        Event types — PMD in: connected error heartbeat local_view delivery_area contract ticker
                              h2h_capacity public_statistic atc_capacity
                      TRD in: connected error trading_ack heartbeat order_execution_report private_trade
                              statistic throttling_limit configuration
                      out:    subscribe unsubscribe heartbeat token_refresh trading_request (TRD)
                      STOMP:  in: connected error heartbeat receipt <topic, e.g. localview contracts>
                              out: connect subscribe unsubscribe send
                      ctl:    scenario.mark control.request control.started guard.* checks.snapshot (conn ALL)
                              guard.order-allowed guard.order-refused guard.tripped guard.cleanup (order guard, conn ALL)
                              guard.order-forced guard.foreign-action guard.cross-fill (force / foreign=yes / cross)
                              contract.added contract.state-change check.localview check.contract check.cross
                              client.action connection.held connection.resumed receive.paused receive.resumed session.reuse net.cut ws.drop
                              token.bad-refresh token.refresh-skipped token.expired ws.injected sockjs.open sockjs.close
                              sso.request sso.token sso.error ws.connecting ws.open ws.handshake-failed ws.close-sent
                              ws.close ws.ended ws.error ws.text-frame frame.parse-error reconnect.wait connection.stopped

        Recording: {{recorder.SessionDirectory ?? "(disabled)"}}

        Console commands (for exec):
        {{CommandProcessor.HelpText}}
        """;
}
