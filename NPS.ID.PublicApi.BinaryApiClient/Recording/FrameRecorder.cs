using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Google.Protobuf;
using NPS.ID.PublicApi.BinaryApiClient.Cli;

namespace NPS.ID.PublicApi.BinaryApiClient.Recording;

/// <summary>One recorded event. <see cref="Json"/> is the complete NDJSON line as persisted.</summary>
public sealed record RecordedEvent(long Seq, string Conn, string Dir, string Type, string? RequestId, string Json);

/// <summary>Transport-level facts about one frame.</summary>
/// <param name="Raw">Exact bytes as sent / received (after permessage-deflate decompression).</param>
/// <param name="Fragments">Number of WebSocket message fragments the frame arrived in.</param>
/// <param name="WsSession">Session id of the WebSocket the frame travelled on (changes on reconnect).</param>
/// <param name="UnknownFields">True when the frame carried fields not present in the compiled .proto schema.</param>
public sealed record FrameMeta(byte[] Raw, int Fragments, string? WsSession, bool UnknownFields = false);

/// <summary>
/// Persists everything observable about both connections into a per-run session folder, and keeps the most
/// recent events in memory for querying:
/// <list type="bullet">
/// <item><c>pmd.ndjson</c> / <c>trd.ndjson</c> — every frame (<c>dir</c> in/out) and lifecycle event (<c>dir</c> ctl)</item>
/// <item><c>console.log</c> — console output</item>
/// <item><c>session.json</c>, <c>schema/</c> — run manifest and the exact compiled protobuf schema</item>
/// </list>
/// See AGENTS.md for the line format.
/// </summary>
public sealed class FrameRecorder : IAsyncDisposable
{
    private const string Redacted = "<redacted>";

    // Default values are written so every message is self-describing; fields with explicit presence
    // (proto3 'optional') are still omitted when unset, so presence information is preserved.
    private static readonly JsonFormatter Formatter =
        new(JsonFormatter.Settings.Default.WithFormatDefaultValues(true));

    private static readonly JsonSerializerOptions DataJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly int _capacity;
    private readonly bool _includeRaw;
    private readonly Queue<RecordedEvent> _recent = new();
    private readonly Lock _lock = new();
    private TaskCompletionSource _appended = NewSignal();
    private long _seq;

    private readonly Channel<(string File, string Line)>? _writes;
    private readonly Task _writerTask = Task.CompletedTask;

    /// <summary>Absolute path of this run's session folder, or null when persistence is disabled.</summary>
    public string? SessionDirectory { get; }

    public long LastSeq => Interlocked.Read(ref _seq);

    public FrameRecorder(RecordingSettings settings)
    {
        _capacity = Math.Max(100, settings.MemoryCapacity);
        _includeRaw = settings.IncludeRaw;

        if (!settings.Enabled) return;

        SessionDirectory = Path.GetFullPath(Path.Combine(
            settings.Directory, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "Z"));
        Directory.CreateDirectory(SessionDirectory);

        _writes = Channel.CreateUnbounded<(string, string)>(new UnboundedChannelOptions { SingleReader = true });
        _writerTask = Task.Run(WriterLoopAsync);
    }

    // -------------------------------------------------------------------------
    // Recording
    // -------------------------------------------------------------------------

    /// <summary>Records a protobuf frame. <paramref name="dir"/> is "in" (server → client) or "out".</summary>
    public RecordedEvent Record(string conn, string dir, IMessage frame, FrameMeta meta)
    {
        var type = PayloadName(frame);
        var requestId = RequestId(frame);
        var raw = meta.Raw;
        if (type == "token_refresh")
        {
            frame = RedactToken(frame);
            raw = frame.ToByteArray();
        }

        var frameJson = Formatter.Format(frame);

        var evt = Append(conn, dir, type, requestId, w =>
        {
            w.WriteString("wsSession", meta.WsSession);
            w.WriteNumber("bytes", meta.Raw.Length);
            if (meta.Fragments != 1) w.WriteNumber("fragments", meta.Fragments);
            if (meta.UnknownFields) w.WriteBoolean("unknownFields", true);
            if (_includeRaw) w.WriteString("raw", Convert.ToBase64String(raw));
            w.WritePropertyName("frame");
            w.WriteRawValue(frameJson, skipInputValidation: true);
        });

        if (dir == "out")
            CommandCapture.Current?.AddSent(new SentFrame(evt.Seq, conn, type, requestId));

        return evt;
    }

    /// <summary>
    /// Records a connection lifecycle / control event (<c>dir</c> = "ctl"), e.g. <c>ws.connecting</c>,
    /// <c>ws.open</c>, <c>ws.close</c>, <c>sso.token</c>. <paramref name="data"/> is serialised as JSON.
    /// </summary>
    public RecordedEvent RecordControl(string conn, string type, string? wsSession, object data)
    {
        var dataJson = JsonSerializer.Serialize(data, DataJsonOptions);
        return Append(conn, "ctl", type, null, w =>
        {
            w.WriteString("wsSession", wsSession);
            w.WritePropertyName("data");
            w.WriteRawValue(dataJson, skipInputValidation: true);
        });
    }

    /// <summary>Connection name used for events that belong to the whole session (scenario markers).</summary>
    public const string AllConnections = "ALL";

    /// <summary>
    /// Records a scenario marker (<c>type</c> = <c>scenario.mark</c>, <c>conn</c> = ALL) into every connection file,
    /// so a recording can be cut into named scenarios.
    /// </summary>
    public RecordedEvent RecordMarker(string text) =>
        RecordControl(AllConnections, "scenario.mark", null, new { text });

    /// <summary>Appends a line to <c>console.log</c>.</summary>
    public void RecordConsole(string text) =>
        _writes?.Writer.TryWrite(("console.log", $"{DateTime.UtcNow:O} {text}"));

    /// <summary>Writes a whole file into the session folder (manifest, schema).</summary>
    public void WriteSessionFile(string relativePath, byte[] content)
    {
        if (SessionDirectory is null) return;
        var path = Path.Combine(SessionDirectory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    private RecordedEvent Append(string conn, string dir, string type, string? requestId, Action<Utf8JsonWriter> body)
    {
        lock (_lock)
        {
            var seq = ++_seq;
            var evt = new RecordedEvent(seq, conn, dir, type, requestId, BuildLine(seq, conn, dir, type, requestId, body));

            _recent.Enqueue(evt);
            while (_recent.Count > _capacity) _recent.Dequeue();

            // Enqueue under the lock so files keep seq order. Markers (conn ALL) go to every connection file.
            if (conn == AllConnections)
            {
                _writes?.Writer.TryWrite(("pmd.ndjson", evt.Json));
                _writes?.Writer.TryWrite(("trd.ndjson", evt.Json));
            }
            else
            {
                _writes?.Writer.TryWrite(($"{conn.ToLowerInvariant()}.ndjson", evt.Json));
            }

            var signal = _appended;
            _appended = NewSignal();
            signal.TrySetResult();
            return evt;
        }
    }

    // -------------------------------------------------------------------------
    // Querying
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns in-memory events with <c>seq &gt; after</c> matching <paramref name="filter"/>. When none match,
    /// waits up to <paramref name="wait"/> for new ones to arrive. <c>ScannedUpTo</c> is the last seq examined.
    /// </summary>
    public async Task<(IReadOnlyList<RecordedEvent> Events, long ScannedUpTo)> QueryAsync(
        long after, Func<RecordedEvent, bool> filter, int limit, TimeSpan wait, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + wait;

        while (true)
        {
            Task signal;
            List<RecordedEvent> matches;
            long scanned;

            lock (_lock)
            {
                matches = _recent.Where(e => e.Seq > after && filter(e)).Take(limit).ToList();
                signal = _appended.Task;
                scanned = _seq;
            }

            var remaining = deadline - DateTime.UtcNow;
            if (matches.Count > 0 || remaining <= TimeSpan.Zero) return (matches, scanned);

            try { await signal.WaitAsync(remaining, ct); }
            catch (TimeoutException) { /* loop once more, then return empty */ }
        }
    }

    /// <summary>Oldest sequence number still held in memory (older ones are only on disk).</summary>
    public long OldestSeqInMemory
    {
        get { lock (_lock) return _recent.Count > 0 ? _recent.Peek().Seq : _seq + 1; }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static string BuildLine(long seq, string conn, string dir, string type, string? requestId, Action<Utf8JsonWriter> body)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("seq", seq);
            w.WriteString("ts", DateTime.UtcNow.ToString("O"));
            w.WriteString("conn", conn);
            w.WriteString("dir", dir);
            w.WriteString("type", type);
            w.WriteString("requestId", requestId);
            body(w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>Name of the set field of the frame's <c>payload</c> oneof, e.g. "local_view".</summary>
    private static string PayloadName(IMessage frame)
    {
        var oneof = frame.Descriptor.Oneofs.FirstOrDefault(o => o.Name == "payload");
        return oneof?.Accessor.GetCaseFieldDescriptor(frame)?.Name ?? "unknown";
    }

    private static string? RequestId(IMessage frame)
    {
        var field = frame.Descriptor.FindFieldByName("request_id");
        return field is not null && field.Accessor.HasValue(frame) ? (string)field.Accessor.GetValue(frame) : null;
    }

    /// <summary>Returns a copy of the frame with <c>token_refresh.token</c> replaced so the token never hits disk.</summary>
    private static IMessage RedactToken(IMessage frame)
    {
        var copy = frame.Descriptor.Parser.ParseFrom(frame.ToByteString());
        var refreshField = copy.Descriptor.FindFieldByName("token_refresh");
        var refresh = (IMessage)refreshField.Accessor.GetValue(copy);
        refresh.Descriptor.FindFieldByName("token").Accessor.SetValue(refresh, Redacted);
        return copy;
    }

    // -------------------------------------------------------------------------
    // Background file writer
    // -------------------------------------------------------------------------

    private async Task WriterLoopAsync()
    {
        var writers = new Dictionary<string, StreamWriter>();
        try
        {
            var reader = _writes!.Reader;
            while (await reader.WaitToReadAsync())
            {
                while (reader.TryRead(out var item))
                {
                    if (!writers.TryGetValue(item.File, out var writer))
                    {
                        var stream = new FileStream(Path.Combine(SessionDirectory!, item.File),
                            FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                        writers[item.File] = writer = new StreamWriter(stream, new UTF8Encoding(false));
                    }
                    await writer.WriteLineAsync(item.Line);
                }

                // Flush once the queue is drained so readers (tail/grep) see complete lines promptly.
                foreach (var w in writers.Values) await w.FlushAsync();
            }
        }
        finally
        {
            foreach (var w in writers.Values) await w.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _writes?.Writer.TryComplete();
        await _writerTask;
    }
}
