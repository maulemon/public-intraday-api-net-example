using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Google.Protobuf;
using NPS.ID.PublicApi.BinaryApiClient.Cli;

namespace NPS.ID.PublicApi.BinaryApiClient.Recording;

/// <summary>One recorded event. <see cref="Json"/> is the complete NDJSON line (as kept in memory).</summary>
public sealed record RecordedEvent(long Seq, string Conn, string Dir, string Type, string? RequestId, string Json);

/// <summary>Transport-level facts about one frame.</summary>
/// <param name="Raw">Exact bytes as sent / received (after permessage-deflate decompression).</param>
/// <param name="Fragments">Number of WebSocket message fragments the frame arrived in.</param>
/// <param name="WsSession">Session id of the WebSocket the frame travelled on (changes on reconnect).</param>
/// <param name="UnknownFields">True when the frame carried fields not present in the compiled .proto schema.</param>
/// <param name="Injected">True for frames sent with the <c>send</c> command (hand-built / raw injection).</param>
/// <param name="Auto">True for frames the client sent by itself on the operator's behalf (automatic resubscribe, R-31).</param>
public sealed record FrameMeta(byte[] Raw, int Fragments, string? WsSession, bool UnknownFields = false, bool Injected = false, bool Auto = false);

/// <summary>
/// Persists everything observable about all connections into a per-run session folder, and keeps the most
/// recent events in memory for querying:
/// <list type="bullet">
/// <item><c>pmd-0001.ndjson</c>, <c>trd-0001.ndjson</c>, … — every frame (<c>dir</c> in/out) and lifecycle event
///   (<c>dir</c> ctl), one segment per <see cref="RecordingSettings.RotateMinutes"/> (<c>pmd.ndjson</c> without rotation)</item>
/// <item><c>console.log</c> — console output</item>
/// <item><c>session.json</c>, <c>schema/</c> — run manifest and the exact compiled protobuf schema</item>
/// </list>
/// Older events can be read back from disk (<see cref="ScanDisk"/>) through a seq → file offset index.
/// See AGENTS.md for the line format.
/// </summary>
public sealed class FrameRecorder : IAsyncDisposable
{
    private const string RedactedToken = "<redacted>";

    // Default values are written so every message is self-describing; fields with explicit presence
    // (proto3 'optional') are still omitted when unset, so presence information is preserved.
    private static readonly JsonFormatter Formatter =
        new(JsonFormatter.Settings.Default.WithFormatDefaultValues(true));

    private static readonly JsonSerializerOptions DataJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly RecordingSettings _settings;
    private readonly int _capacity;
    private readonly Queue<RecordedEvent> _recent = new();
    private readonly Lock _lock = new();
    private TaskCompletionSource _appended = NewSignal();
    private long _seq;

    /// <summary>Connection files that receive markers (conn ALL). Grows when a new connection records its first event.</summary>
    private readonly List<string> _connKeys = ["pmd", "trd"];

    private readonly Channel<WriteItem>? _writes;
    private readonly Task _writerTask = Task.CompletedTask;

    // Disk index (R-04): per connection key, its segments and seq → offset entries.
    private readonly Lock _indexLock = new();
    private readonly Dictionary<string, List<Segment>> _segments = new();
    private readonly Dictionary<string, List<IndexEntry>> _index = new();

    private sealed record WriteItem(string Key, long Seq, string Line);

    private sealed class Segment(string key, int number, string path)
    {
        public string Key { get; } = key;
        public int Number { get; } = number;
        public string Path { get; set; } = path;
        public bool Compressed { get; set; }
        public long FirstSeq { get; set; } = long.MaxValue;
        public long LastSeq { get; set; }
    }

    private sealed record IndexEntry(long Seq, Segment Segment, long Offset);

    /// <summary>Absolute path of this run's session folder, or null when persistence is disabled.</summary>
    public string? SessionDirectory { get; }

    public long LastSeq => Interlocked.Read(ref _seq);

    /// <summary>Personal-data redaction applied to everything recorded (and reused by the control API).</summary>
    public Redactor Redactor { get; }

    /// <summary>Whether the base64 <c>raw</c> field is written. Switched off by the disk guard when space runs out.</summary>
    public bool IncludeRaw { get; set; }

    /// <summary>Raised on the writer thread after a rotated segment is closed (file name only). Keep handlers short.</summary>
    public event Action<string>? SegmentClosed;

    public FrameRecorder(RecordingSettings settings, Redactor redactor)
    {
        _settings = settings;
        _capacity = Math.Max(100, settings.MemoryCapacity);
        IncludeRaw = settings.IncludeRaw;
        Redactor = redactor;

        if (!settings.Enabled) return;

        SessionDirectory = Path.GetFullPath(Path.Combine(
            settings.Directory, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "Z"));
        Directory.CreateDirectory(SessionDirectory);

        _writes = Channel.CreateUnbounded<WriteItem>(new UnboundedChannelOptions { SingleReader = true });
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
        byte[]? raw = meta.Raw;
        var rawRemoved = false;

        if (type == "token_refresh")
        {
            frame = RedactToken(frame);
            raw = frame.ToByteArray();
        }

        if (frame is NPS.Intraday.Edge.Trading.V2.ServerFrame trd && Redactor.ConfigurationFrame(trd) is { } redacted)
        {
            frame = redacted;
            raw = null;
            rawRemoved = true;
        }

        var frameJson = Formatter.Format(frame);
        if (Redactor.ContainsUsername(frameJson))
        {
            frameJson = Redactor.Scrub(frameJson);
            raw = null; // the wire bytes would still carry it
            rawRemoved = true;
        }

        var includeRaw = IncludeRaw && raw is not null;
        var compactOnDisk = _settings.CompactDeltas && dir == "in" && includeRaw && IsDelta(frame);

        void Body(Utf8JsonWriter w, bool withFrame)
        {
            w.WriteString("wsSession", meta.WsSession);
            w.WriteNumber("bytes", meta.Raw.Length);
            if (meta.Fragments != 1) w.WriteNumber("fragments", meta.Fragments);
            if (meta.UnknownFields) w.WriteBoolean("unknownFields", true);
            if (meta.Injected) w.WriteBoolean("injected", true);
            if (meta.Auto) w.WriteBoolean("auto", true);
            if (rawRemoved) w.WriteBoolean("rawRemoved", true);
            if (includeRaw) w.WriteString("raw", Convert.ToBase64String(raw!));
            if (withFrame)
            {
                w.WritePropertyName("frame");
                w.WriteRawValue(frameJson, skipInputValidation: true);
            }
            else
            {
                w.WriteBoolean("compact", true); // frame JSON omitted on disk; decode 'raw' with schema/schema.pb
            }
        }

        var evt = Append(conn, dir, type, requestId, w => Body(w, true),
            compactOnDisk ? w => Body(w, false) : null);

        if (dir == "out")
            CommandCapture.Current?.AddSent(new SentFrame(evt.Seq, conn, type, requestId));

        return evt;
    }

    /// <summary>
    /// Records a non-protobuf frame (STOMP). <paramref name="payloadJson"/> is written under <c>frame</c> as-is
    /// (after username redaction).
    /// </summary>
    public RecordedEvent RecordCustomFrame(string conn, string dir, string type, string? wsSession,
        int bytes, int fragments, string payloadJson, bool auto = false)
    {
        payloadJson = Redactor.Scrub(payloadJson);
        var evt = Append(conn, dir, type, null, w =>
        {
            w.WriteString("wsSession", wsSession);
            w.WriteNumber("bytes", bytes);
            if (fragments != 1) w.WriteNumber("fragments", fragments);
            if (auto) w.WriteBoolean("auto", true);
            w.WritePropertyName("frame");
            w.WriteRawValue(payloadJson, skipInputValidation: true);
        });
        if (dir == "out")
            CommandCapture.Current?.AddSent(new SentFrame(evt.Seq, conn, type, null));
        return evt;
    }

    /// <summary>
    /// Records a connection lifecycle / control event (<c>dir</c> = "ctl"), e.g. <c>ws.connecting</c>,
    /// <c>ws.open</c>, <c>ws.close</c>, <c>sso.token</c>. <paramref name="data"/> is serialised as JSON.
    /// </summary>
    public RecordedEvent RecordControl(string conn, string type, string? wsSession, object data)
    {
        var dataJson = Redactor.Scrub(JsonSerializer.Serialize(data, DataJsonOptions));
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
        _writes?.Writer.TryWrite(new WriteItem("console", 0, $"{DateTime.UtcNow:O} {Redactor.Scrub(text)}"));

    /// <summary>Writes a whole file into the session folder (manifest, schema).</summary>
    public void WriteSessionFile(string relativePath, byte[] content)
    {
        if (SessionDirectory is null) return;
        var path = Path.Combine(SessionDirectory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    private RecordedEvent Append(string conn, string dir, string type, string? requestId,
        Action<Utf8JsonWriter> body, Action<Utf8JsonWriter>? diskBody = null)
    {
        lock (_lock)
        {
            var seq = ++_seq;
            var ts = DateTime.UtcNow.ToString("O");
            var evt = new RecordedEvent(seq, conn, dir, type, requestId, BuildLine(seq, ts, conn, dir, type, requestId, body));
            var diskLine = diskBody is null ? evt.Json : BuildLine(seq, ts, conn, dir, type, requestId, diskBody);

            _recent.Enqueue(evt);
            while (_recent.Count > _capacity) _recent.Dequeue();

            // Enqueue under the lock so files keep seq order. Markers (conn ALL) go to every connection file.
            if (conn == AllConnections)
            {
                foreach (var key in _connKeys) _writes?.Writer.TryWrite(new WriteItem(key, seq, diskLine));
            }
            else
            {
                var key = conn.ToLowerInvariant();
                if (!_connKeys.Contains(key)) _connKeys.Add(key);
                _writes?.Writer.TryWrite(new WriteItem(key, seq, diskLine));
            }

            var signal = _appended;
            _appended = NewSignal();
            signal.TrySetResult();
            return evt;
        }
    }

    // -------------------------------------------------------------------------
    // Querying (memory)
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

    /// <summary>Latest in-memory events (newest last), unfiltered. Used by the scenario runner and guards.</summary>
    public IReadOnlyList<RecordedEvent> Recent(Func<RecordedEvent, bool> filter, long after)
    {
        lock (_lock) return _recent.Where(e => e.Seq > after && filter(e)).ToList();
    }

    // -------------------------------------------------------------------------
    // Querying (disk, R-04)
    // -------------------------------------------------------------------------

    public bool CanReadDisk => SessionDirectory is not null;

    /// <summary>Connection keys that have files on disk (pmd, trd, pmd2, stomp).</summary>
    public IReadOnlyList<string> DiskConnections
    {
        get { lock (_indexLock) return _segments.Keys.ToList(); }
    }

    /// <summary>
    /// Streams recorded events from disk with <c>after &lt; seq &lt; before</c>, in seq order, merging the connection
    /// files (markers appear once). <paramref name="connKeys"/> limits the files read (null = all). Lines are parsed
    /// only up to <c>requestId</c> before <paramref name="filter"/> runs, so skipping large frames is cheap.
    /// </summary>
    public IEnumerable<RecordedEvent> ScanDisk(long after, long before, IReadOnlyCollection<string>? connKeys,
        Func<RecordedEvent, bool>? filter = null)
    {
        if (SessionDirectory is null) yield break;

        var streams = DiskConnections
            .Where(k => connKeys is null || connKeys.Contains(k))
            .Select(k => ScanConnection(k, after, before).GetEnumerator())
            .ToList();

        var heads = new List<IEnumerator<RecordedEvent>>();
        foreach (var s in streams)
            if (s.MoveNext()) heads.Add(s); else s.Dispose();

        try
        {
            long lastSeq = after;
            while (heads.Count > 0)
            {
                var next = heads.MinBy(h => h.Current.Seq)!;
                var evt = next.Current;
                if (!next.MoveNext()) { next.Dispose(); heads.Remove(next); }

                if (evt.Seq <= lastSeq) continue; // markers are in every file
                lastSeq = evt.Seq;
                if (filter is null || filter(evt)) yield return evt;
            }
        }
        finally
        {
            foreach (var h in heads) h.Dispose();
        }
    }

    /// <summary>Segments to read for (after, before) and the byte offset to start at in each.</summary>
    private List<(Segment Segment, long Offset)> PlanScan(string key, long after, long before)
    {
        lock (_indexLock)
        {
            var segments = _segments[key].Where(s => s.LastSeq > after && s.FirstSeq < before).ToList();
            if (segments.Count == 0) return [];

            // Start of the first segment, or the last indexed line at or before after+1 within it.
            var first = segments[0];
            var start = first.Compressed ? null : _index[key].LastOrDefault(e => e.Segment == first && e.Seq <= after + 1);
            return segments.Select((s, i) => (s, i == 0 && start is not null ? start.Offset : 0L)).ToList();
        }
    }

    private (string Path, bool Compressed) SegmentFile(Segment segment)
    {
        lock (_indexLock) return (segment.Path, segment.Compressed);
    }

    private readonly HashSet<string> _missingReported = [];

    private void ReportMissing(string path)
    {
        lock (_missingReported)
        {
            if (!_missingReported.Add(path)) return;
        }
        ConsoleIO.Write($"[REC] segment {path} missing, skipped"); // expected after an uploader removed it: not an error
    }

    private IEnumerable<RecordedEvent> ScanConnection(string key, long after, long before)
    {
        foreach (var (segment, plannedOffset) in PlanScan(key, after, before))
        {
            var opened = SegmentOpener.Open(() => SegmentFile(segment), ReportMissing);
            if (opened is null) continue; // deleted or compressed away meanwhile: skip, keep scanning
            var (file0, _, compressed) = opened.Value;
            using var file = file0;
            var offset = compressed ? 0 : plannedOffset;
            Stream stream = file;
            if (compressed) stream = new GZipStream(file, CompressionMode.Decompress);
            else file.Seek(offset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            while (reader.ReadLine() is { } line)
            {
                if (!line.EndsWith('}')) yield break; // partial last line still being written
                var evt = ParseHeader(line);
                if (evt is null) continue;
                if (evt.Seq <= after) continue;
                if (evt.Seq >= before) yield break;
                yield return evt;
            }
        }
    }

    /// <summary>Reads seq, conn, dir, type and requestId — the first properties of every line.</summary>
    private static RecordedEvent? ParseHeader(string line)
    {
        var prefix = Encoding.UTF8.GetBytes(line.Length > 600 ? line[..600] : line);
        var reader = new Utf8JsonReader(prefix, isFinalBlock: false, state: default);
        long seq = 0;
        string? conn = null, dir = null, type = null, requestId = null, property = null;
        var found = 0;
        try
        {
            while (found < 5 && reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName) { property = reader.GetString(); continue; }
                if (reader.CurrentDepth != 1) continue;
                switch (property)
                {
                    case "seq": seq = reader.GetInt64(); found++; break;
                    case "conn": conn = reader.GetString(); found++; break;
                    case "dir": dir = reader.GetString(); found++; break;
                    case "type": type = reader.GetString(); found++; break;
                    case "requestId": requestId = reader.TokenType == JsonTokenType.Null ? null : reader.GetString(); found++; break;
                }
                property = null;
            }
        }
        catch (JsonException)
        {
            return null;
        }
        return seq == 0 || conn is null || dir is null || type is null
            ? null
            : new RecordedEvent(seq, conn, dir, type, requestId, line);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static string BuildLine(long seq, string ts, string conn, string dir, string type, string? requestId, Action<Utf8JsonWriter> body)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = DataJsonOptions.Encoder }))
        {
            w.WriteStartObject();
            w.WriteNumber("seq", seq);
            w.WriteString("ts", ts);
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
    public static string PayloadName(IMessage frame)
    {
        var oneof = frame.Descriptor.Oneofs.FirstOrDefault(o => o.Name == "payload");
        return oneof?.Accessor.GetCaseFieldDescriptor(frame)?.Name ?? "unknown";
    }

    /// <summary>True when the frame's payload has <c>is_snapshot</c> and it is false.</summary>
    private static bool IsDelta(IMessage frame)
    {
        var oneof = frame.Descriptor.Oneofs.FirstOrDefault(o => o.Name == "payload");
        var field = oneof?.Accessor.GetCaseFieldDescriptor(frame);
        if (field?.Accessor.GetValue(frame) is not IMessage payload) return false;
        var snapshot = payload.Descriptor.FindFieldByName("is_snapshot");
        return snapshot is not null && !(bool)snapshot.Accessor.GetValue(payload);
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
        refresh.Descriptor.FindFieldByName("token").Accessor.SetValue(refresh, RedactedToken);
        return copy;
    }

    // -------------------------------------------------------------------------
    // Background file writer (rotation R-05, index R-04)
    // -------------------------------------------------------------------------

    private sealed class OpenFile(StreamWriter writer, Segment? segment, DateTime openedAt)
    {
        public StreamWriter Writer { get; } = writer;
        public Segment? Segment { get; } = segment;
        public DateTime OpenedAt { get; } = openedAt;
        public long Offset;
        public int LinesSinceIndex;
    }

    private async Task WriterLoopAsync()
    {
        var files = new Dictionary<string, OpenFile>();
        try
        {
            var reader = _writes!.Reader;
            while (await reader.WaitToReadAsync())
            {
                while (reader.TryRead(out var item))
                {
                    if (files.TryGetValue(item.Key, out var file) && file.Segment is not null && ShouldRotate(file))
                    {
                        await file.Writer.DisposeAsync();
                        files.Remove(item.Key);
                        var closed = file.Segment;
                        SegmentClosed?.Invoke(Path.GetFileName(closed.Path));
                        if (_settings.CompressClosedSegments) _ = Task.Run(() => Compress(closed));
                        file = null;
                    }

                    file ??= files[item.Key] = Open(item.Key);
                    await file.Writer.WriteAsync(item.Line);
                    await file.Writer.WriteAsync('\n');

                    if (file.Segment is { } segment)
                    {
                        lock (_indexLock)
                        {
                            if (segment.FirstSeq == long.MaxValue) segment.FirstSeq = item.Seq;
                            segment.LastSeq = item.Seq;
                            if (file.LinesSinceIndex == 0) _index[item.Key].Add(new IndexEntry(item.Seq, segment, file.Offset));
                        }
                        file.LinesSinceIndex = (file.LinesSinceIndex + 1) % Math.Max(1, _settings.IndexInterval);
                        file.Offset += Encoding.UTF8.GetByteCount(item.Line) + 1;
                    }
                }

                // Flush once the queue is drained so readers (tail/grep/disk queries) see complete lines promptly.
                foreach (var f in files.Values) await f.Writer.FlushAsync();
            }
        }
        finally
        {
            foreach (var f in files.Values) await f.Writer.DisposeAsync();
        }
    }

    private bool ShouldRotate(OpenFile file) =>
        _settings.RotateMinutes > 0 && DateTime.UtcNow - file.OpenedAt >= TimeSpan.FromMinutes(_settings.RotateMinutes);

    private OpenFile Open(string key)
    {
        Segment? segment = null;
        string name;
        if (key == "console")
        {
            name = "console.log";
        }
        else
        {
            lock (_indexLock)
            {
                if (!_segments.TryGetValue(key, out var list)) _segments[key] = list = [];
                _index.TryAdd(key, []);
                var number = list.Count + 1;
                name = _settings.RotateMinutes > 0 ? $"{key}-{number:0000}.ndjson" : $"{key}.ndjson";
                segment = new Segment(key, number, Path.Combine(SessionDirectory!, name));
                list.Add(segment);
            }
        }

        var path = Path.Combine(SessionDirectory!, name);
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var file = new OpenFile(new StreamWriter(stream, new UTF8Encoding(false)), segment, DateTime.UtcNow)
        {
            Offset = stream.Length,
        };
        return file;
    }

    /// <summary>Gzips a closed segment, then switches readers to the .gz and deletes the original.</summary>
    private void Compress(Segment segment)
    {
        try
        {
            var source = segment.Path;
            var target = source + ".gz";
            using (var input = File.OpenRead(source))
            using (var output = File.Create(target))
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
                input.CopyTo(gzip);

            lock (_indexLock)
            {
                segment.Path = target;
                segment.Compressed = true;
            }
            File.Delete(source);
        }
        catch (Exception ex)
        {
            ConsoleIO.WriteError($"[REC] Could not compress {segment.Path}: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _writes?.Writer.TryComplete();
        await _writerTask;
    }
}
