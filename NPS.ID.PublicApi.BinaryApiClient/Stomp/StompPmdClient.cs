using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using NPS.ID.PublicApi.BinaryApiClient.Connection;
using NPS.ID.PublicApi.BinaryApiClient.Recording;

namespace NPS.ID.PublicApi.BinaryApiClient.Stomp;

/// <summary>
/// Market-data-only client for the legacy STOMP (JSON over SockJS) PMD API, recorded with the same event model as
/// BPMD (<c>conn</c> STOMP) so the two can be compared side by side (R-11). It never trades.
/// <para>SockJS framing: the server sends <c>o</c> (open), <c>h</c> (heartbeat), <c>a["…"]</c> (STOMP frames),
/// <c>c[code,"reason"]</c> (close). Client frames are JSON arrays of STOMP frame strings.</para>
/// <para>Recorded frame types: <c>connected</c>, <c>error</c>, <c>heartbeat</c>, <c>receipt</c>, and for
/// MESSAGE the topic name (e.g. <c>localview</c>, <c>contracts</c>, <c>deliveryAreas</c>). Out: <c>connect</c>,
/// <c>subscribe</c>, <c>unsubscribe</c>, <c>send</c>. The <c>frame</c> is <c>{command, headers, body}</c>; JSON bodies
/// are parsed.</para>
/// </summary>
public sealed class StompPmdClient(BinaryApiSettings settings, SsoClient ssoClient, FrameRecorder recorder, LoginCounter? logins = null)
    : WebSocketConnection("STOMP", ssoClient, recorder, settings.Reconnect, settings.Stomp.Reconnect, logins, settings.Silence)
{
    private const string AuthHeader = "X-AUTH-TOKEN";
    private const string Redacted = "<redacted>";

    private readonly Lock _lock = new();
    private readonly Dictionary<string, string> _subscriptions = new(); // id -> destination
    private int _nextId;
    private readonly List<string> _desired = []; // destinations the operator subscribed to, in order (R-31)
    private Dictionary<string, string> _previousSubscriptions = new();
    private List<(string Destination, string NewId)> _plan = [];
    private volatile bool _stompConnected;
    private volatile bool _receiptSeen;

    public bool StompConnected => IsConnected && _stompConnected;

    public IReadOnlyDictionary<string, string> Subscriptions
    {
        get { lock (_lock) return new Dictionary<string, string>(_subscriptions); }
    }

    // -------------------------------------------------------------------------
    // Connection hooks
    // -------------------------------------------------------------------------

    protected override Uri BuildUri(string sessionId, bool isReconnect)
    {
        var serverId = Random.Shared.Next(0, 999).ToString("000");
        return new Uri($"{settings.Stomp.Host.TrimEnd('/')}/{serverId}/{sessionId}/websocket");
    }

    /// <summary>STOMP counts a login when the CONNECT frame is sent, not at the WebSocket upgrade (R-32).</summary>
    protected override bool CountsLoginOnUpgrade => false;

    /// <summary>The SockJS URL carries its own session id; <c>conn stomp session</c> is not supported (R-41).</summary>
    protected override bool SupportsSessionReuse => false;

    protected override long DefaultSilenceThresholdMs => settings.Silence.StompSilenceMs;

    protected override MessageParser FrameParser => Google.Protobuf.WellKnownTypes.Empty.Parser; // unused

    protected override IMessage BuildTokenRefreshFrame(string token) =>
        throw new NotSupportedException("STOMP sends token refreshes as a SEND command.");

    protected override Task OnFrameAsync(IMessage frame, CancellationToken ct) => Task.CompletedTask; // unused

    protected override void OnSessionStarted(string wsSession)
    {
        _stompConnected = false;
        // Server-side subscriptions die with the socket. Without AutoResubscribe nothing is re-subscribed (R-31).
        lock (_lock)
        {
            _previousSubscriptions = new Dictionary<string, string>(_subscriptions);
            _subscriptions.Clear();
        }
    }

    // Automatic resubscribe (R-31): one SUBSCRIBE per desired destination, with new sub-N ids.
    protected override bool SupportsResubscribe => true;

    protected override bool DefaultAutoResubscribe => settings.Stomp.AutoResubscribe;

    protected override IReadOnlyList<string> DesiredItems()
    {
        lock (_lock) return _desired.ToList();
    }

    protected override IDictionary<string, object?>? PrepareResubscribe()
    {
        lock (_lock)
        {
            _plan = _desired.Select(d => (d, $"sub-{Interlocked.Increment(ref _nextId)}")).ToList();
            var idMap = _plan.Select(p => new
            {
                destination = p.Destination,
                oldId = _subscriptions.FirstOrDefault(s => s.Value == p.Destination).Key
                        ?? _previousSubscriptions.FirstOrDefault(s => s.Value == p.Destination).Key,
                newId = p.NewId,
            }).ToList();
            return new Dictionary<string, object?> { ["idMap"] = idMap };
        }
    }

    protected override async Task SendDesiredAsync(CancellationToken ct)
    {
        List<(string Destination, string NewId)> plan;
        lock (_lock) plan = _plan.ToList();
        foreach (var (destination, id) in plan)
        {
            if (!StompConnected) return;
            if (!await SendStompAsync("SUBSCRIBE", [("destination", destination), ("id", id)], null, null, ct, auto: true)) return;
            lock (_lock) _subscriptions[id] = destination;
        }
    }

    /// <summary>R-29: leave cleanly (DISCONNECT with receipt, wait up to 2 s) so the server frees the user's session.</summary>
    protected override async Task BeforeCloseAsync(CancellationToken ct)
    {
        if (!_stompConnected) return;
        _receiptSeen = false;
        if (!await SendStompAsync("DISCONNECT", [("receipt", "bye")], null, null, ct)) return;
        for (var i = 0; i < 20 && !_receiptSeen && IsConnected; i++) await Task.Delay(100, ct);
    }

    protected override IEnumerable<Task> StartConnectionLoops(CancellationToken ct)
    {
        if (settings.Stomp.HeartbeatOutgoingMs > 0)
            yield return HeartbeatLoopAsync(ct);
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(settings.Stomp.HeartbeatOutgoingMs));
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (!IsConnected) return;
            if (_stompConnected) await SendBytesAsync("[\"\\n\"]"u8.ToArray(), WebSocketMessageType.Text, ct); // not recorded (1/s)
        }
    }

    protected override async Task<bool> SendTokenRefreshAsync(string token, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new { type = "TOKEN_REFRESH", oldToken = CurrentToken, newToken = token });
        return await SendStompAsync("SEND",
            [("destination", $"/{settings.Stomp.Version}/command"), ("content-type", "application/json;charset=UTF-8")],
            body, recordedBody: "{\"type\":\"TOKEN_REFRESH\",\"oldToken\":\"<redacted>\",\"newToken\":\"<redacted>\"}", ct);
    }

    // -------------------------------------------------------------------------
    // Receiving (SockJS + STOMP)
    // -------------------------------------------------------------------------

    protected override async Task OnMessageAsync(byte[] raw, WebSocketMessageType messageType, int fragments, CancellationToken ct)
    {
        var text = Encoding.UTF8.GetString(raw);
        if (text.Length == 0) return;

        switch (text[0])
        {
            case 'o':
                Recorder.RecordControl(LogPrefix, "sockjs.open", WsSession, new { });
                Logins?.Record(LogPrefix);
                await SendStompAsync("CONNECT",
                    [("accept-version", "1.2,1.1,1.0"), (AuthHeader, CurrentToken ?? ""), ("heart-beat", $"{settings.Stomp.HeartbeatOutgoingMs},0")],
                    null, null, ct);
                return;

            case 'h':
                NoteFrame(Recorder.RecordCustomFrame(LogPrefix, "in", "heartbeat", WsSession, raw.Length, fragments, "{\"sockjs\":\"h\"}"));
                return;

            case 'c':
                Recorder.RecordControl(LogPrefix, "sockjs.close", WsSession, new { text });
                Log("CLOSE", $"SockJS close {text}");
                return;

            case 'a':
                string[]? frames;
                try { frames = JsonSerializer.Deserialize<string[]>(text.AsSpan(1)); }
                catch (JsonException ex)
                {
                    Recorder.RecordControl(LogPrefix, "frame.parse-error", WsSession, new { bytes = raw.Length, error = ex.Message, text });
                    return;
                }
                foreach (var f in frames ?? []) await HandleStompFrameAsync(f, raw.Length, fragments, frames!.Length, ct);
                return;

            default:
                Recorder.RecordControl(LogPrefix, "ws.text-frame", WsSession, new { bytes = raw.Length, text });
                return;
        }
    }

    private async Task HandleStompFrameAsync(string frameText, int wsBytes, int fragments, int framesInMessage, CancellationToken ct)
    {
        var (command, headers, body) = Parse(frameText);
        var type = command switch
        {
            "MESSAGE" => TopicType(headers.GetValueOrDefault("destination")),
            "CONNECTED" => "connected",
            "ERROR" => "error",
            "RECEIPT" => "receipt",
            _ => command.ToLowerInvariant(),
        };

        var payload = new JsonObject
        {
            ["command"] = command,
            ["headers"] = new JsonObject(headers.Select(h => KeyValuePair.Create(h.Key, (JsonNode?)JsonValue.Create(h.Value)))),
            ["body"] = ParseBody(body),
        };
        if (framesInMessage > 1) payload["framesInMessage"] = framesInMessage;

        var bytes = framesInMessage == 1 ? wsBytes : Encoding.UTF8.GetByteCount(frameText);
        var evt = Recorder.RecordCustomFrame(LogPrefix, "in", type, WsSession, bytes, fragments, payload.ToJsonString());
        NoteFrame(evt);

        switch (command)
        {
            case "CONNECTED":
                _stompConnected = true;
                ArmSilence(settings.Silence.StompSilenceMs);
                Log("CONNECTED", $"version={headers.GetValueOrDefault("version")} heart-beat={headers.GetValueOrDefault("heart-beat")}");
                await HandleConnectedAsync(ct);
                break;
            case "RECEIPT":
                _receiptSeen = true;
                break;
            case "ERROR":
                LogError("ERROR", headers.GetValueOrDefault("message") ?? body);
                NoteServerText(headers.GetValueOrDefault("message") ?? body);
                break;
        }
    }

    /// <summary>Topic name from a destination such as /user/&lt;u&gt;/v1/streaming/localview/8 → "localview".</summary>
    private static string TopicType(string? destination)
    {
        if (destination is null) return "message";
        var parts = destination.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var i = Array.FindIndex(parts, p => p is "streaming" or "conflated");
        if (i >= 0 && i + 1 < parts.Length) return parts[i + 1];
        var v = Array.FindIndex(parts, p => p.Length > 1 && p[0] == 'v' && char.IsDigit(p[1]));
        return v >= 0 && v + 1 < parts.Length ? parts[v + 1] : parts.LastOrDefault() ?? "message";
    }

    private static JsonNode? ParseBody(string body)
    {
        if (body.Length == 0) return null;
        try { return JsonNode.Parse(body); }
        catch (JsonException) { return JsonValue.Create(body); }
    }

    private static (string Command, Dictionary<string, string> Headers, string Body) Parse(string frame)
    {
        var end = frame.IndexOf('\0');
        if (end >= 0) frame = frame[..end];
        var split = frame.IndexOf("\n\n", StringComparison.Ordinal);
        var head = split >= 0 ? frame[..split] : frame;
        var body = split >= 0 ? frame[(split + 2)..] : "";

        var lines = head.Replace("\r", "").Split('\n');
        var headers = new Dictionary<string, string>();
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) headers.TryAdd(line[..colon], line[(colon + 1)..]); // STOMP: first occurrence wins
        }
        return (lines[0].Trim(), headers, body);
    }

    // -------------------------------------------------------------------------
    // Sending
    // -------------------------------------------------------------------------

    /// <summary>Destination for a topic such as <c>streaming/localview/8</c>: /user/&lt;user&gt;/&lt;version&gt;/&lt;topic&gt;.</summary>
    public string Destination(string topic) =>
        topic.StartsWith('/') ? topic : $"/user/{settings.StompUsername}/{settings.Stomp.Version}/{topic.Trim('/')}";

    /// <summary>
    /// Subscribes to a topic. A destination already active on this socket is not subscribed twice (P4: a startup retry after
    /// an automatic resubscribe); <paramref name="ok"/> is false only when nothing could be sent.
    /// </summary>
    public async Task<(bool ok, string text)> SubscribeAsync(string topic, CancellationToken ct)
    {
        if (!StompConnected) return (false, "not connected (STOMP CONNECTED not received yet)");
        var destination = Destination(topic);
        lock (_lock)
        {
            var active = _subscriptions.FirstOrDefault(s => s.Value == destination).Key;
            if (active is not null) return (true, $"already subscribed ({active})");
        }
        var id = $"sub-{Interlocked.Increment(ref _nextId)}";
        if (!await SendStompAsync("SUBSCRIBE", [("destination", destination), ("id", id)], null, null, ct)) return (false, "not connected");
        lock (_lock)
        {
            _subscriptions[id] = destination;
            if (!_desired.Contains(destination)) _desired.Add(destination);
        }
        Log("SUB", $"{id} {Recorder.Redactor.Scrub(destination)}");
        return (true, id);
    }

    public async Task<string> UnsubscribeAsync(string idOrTopic, CancellationToken ct)
    {
        string? id;
        lock (_lock)
        {
            id = _subscriptions.ContainsKey(idOrTopic)
                ? idOrTopic
                : _subscriptions.FirstOrDefault(s => s.Value == Destination(idOrTopic)).Key;
        }
        if (id is null) return $"no subscription '{idOrTopic}' (use 'stomp subs')";
        if (!await SendStompAsync("UNSUBSCRIBE", [("id", id)], null, null, ct)) return "not connected";
        lock (_lock)
        {
            if (_subscriptions.TryGetValue(id, out var destination)) _desired.Remove(destination);
            _subscriptions.Remove(id);
        }
        return $"unsubscribed {id}";
    }

    private async Task<bool> SendStompAsync(string command, (string Key, string Value)[] headers, string? body,
        string? recordedBody, CancellationToken ct, bool auto = false)
    {
        var sb = new StringBuilder(command).Append('\n');
        foreach (var (k, v) in headers) sb.Append(k).Append(':').Append(v).Append('\n');
        if (body is not null) sb.Append("content-length:").Append(Encoding.UTF8.GetByteCount(body)).Append('\n');
        sb.Append('\n').Append(body).Append('\0');

        var wire = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { sb.ToString() }));
        if (!await SendBytesAsync(wire, WebSocketMessageType.Text, ct)) return false;

        var payload = new JsonObject
        {
            ["command"] = command,
            ["headers"] = new JsonObject(headers.Select(h =>
                KeyValuePair.Create(h.Key, (JsonNode?)JsonValue.Create(h.Key == AuthHeader ? Redacted : h.Value)))),
            ["body"] = recordedBody is not null ? ParseBody(recordedBody) : body is null ? null : ParseBody(body),
        };
        Recorder.RecordCustomFrame(LogPrefix, "out", command.ToLowerInvariant(), WsSession, wire.Length, 1, payload.ToJsonString(), auto);
        return true;
    }
}
