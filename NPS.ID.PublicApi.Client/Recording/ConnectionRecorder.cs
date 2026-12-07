using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NPS.ID.PublicApi.Client.Connection.Enums;

namespace NPS.ID.PublicApi.Client.Recording;

/// <summary>
/// Records the events of one connection to its NDJSON file. All methods are safe to call from any thread and
/// do nothing when recording is disabled or not started.
/// </summary>
public sealed class ConnectionRecorder : IDisposable
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(10);

    private readonly SessionRecorder _session;
    private readonly WebSocketClientTarget _target;
    private readonly string _fileName;

    private readonly object _lock = new();
    private StreamWriter _writer;
    private Timer _heartbeatTimer;
    private long _heartbeatsIn;
    private long _heartbeatsOut;

    internal ConnectionRecorder(SessionRecorder session, WebSocketClientTarget target, string fileName)
    {
        _session = session;
        _target = target;
        _fileName = fileName;
    }

    /// <summary>Registers a token that must never appear in the recording.</summary>
    public void AddSecret(string secret) => _session.AddSecret(secret);

    /// <summary>A lifecycle event (<c>dir</c> = ctl).</summary>
    public void Ctl(string type, object data = null)
    {
        Write("ctl", type, new JsonObject { ["data"] = data is null ? null : JsonSerializer.SerializeToNode(data) });
    }

    /// <summary>Starts the periodic <c>sockjs.heartbeats</c> line (every 10 minutes).</summary>
    public void StartHeartbeatReport()
    {
        if (!_session.Active)
        {
            return;
        }

        _heartbeatTimer ??= new Timer(_ => WriteHeartbeats(), null, HeartbeatInterval, HeartbeatInterval);
    }

    /// <summary>Stops the periodic report and writes a last count if there was any heartbeat.</summary>
    public void StopHeartbeatReport()
    {
        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;
        if (Interlocked.Read(ref _heartbeatsIn) + Interlocked.Read(ref _heartbeatsOut) > 0)
        {
            WriteHeartbeats();
        }
    }

    private void WriteHeartbeats()
    {
        Ctl("sockjs.heartbeats", new { @in = Interlocked.Read(ref _heartbeatsIn), @out = Interlocked.Read(ref _heartbeatsOut) });
    }

    /// <summary>Records one received WebSocket text message (SockJS framing included).</summary>
    public void In(string text)
    {
        if (!_session.Active || text is null)
        {
            return;
        }

        if (text == "h")
        {
            Interlocked.Increment(ref _heartbeatsIn);
        }
        else if (text == "o")
        {
            Write("in", "sockjs.open", new JsonObject());
        }
        else if (text.StartsWith('c'))
        {
            Write("in", "sockjs.close", new JsonObject { ["text"] = text });
        }
        else if (text.StartsWith("a[") && TryParseFrames(text[1..], out var frames))
        {
            foreach (var frame in frames)
            {
                WriteFrame("in", frame);
            }
        }
        else
        {
            Write("in", "ws.text-frame", new JsonObject { ["text"] = text });
        }
    }

    /// <summary>Records one sent WebSocket text message (a SockJS JSON array of STOMP frames).</summary>
    public void Out(string text)
    {
        if (!_session.Active || text is null)
        {
            return;
        }

        if (TryParseFrames(text, out var frames))
        {
            foreach (var frame in frames)
            {
                if (frame == "\n")
                {
                    Interlocked.Increment(ref _heartbeatsOut);
                }
                else
                {
                    WriteFrame("out", frame);
                }
            }
        }
        else
        {
            Write("out", "ws.text-frame", new JsonObject { ["text"] = text });
        }
    }

    private static bool TryParseFrames(string json, out string[] frames)
    {
        try
        {
            frames = JsonSerializer.Deserialize<string[]>(json) ?? [];
            return true;
        }
        catch (JsonException)
        {
            frames = [];
            return false;
        }
    }

    private void WriteFrame(string dir, string frameText)
    {
        var nul = frameText.IndexOf('\0');
        if (nul >= 0)
        {
            frameText = frameText[..nul];
        }

        var split = frameText.IndexOf("\n\n", StringComparison.Ordinal);
        var head = split >= 0 ? frameText[..split] : frameText;
        var body = split >= 0 ? frameText[(split + 2)..] : string.Empty;
        var lines = head.Split('\n');

        var headers = new JsonObject();
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var name = line[..colon];
            if (headers.ContainsKey(name))
            {
                continue; // STOMP: the first occurrence of a header wins
            }
            headers[name] = _session.IsTokenHeader(name) ? "<token>" : line[(colon + 1)..];
        }

        var record = new JsonObject
        {
            ["command"] = lines[0],
            ["headers"] = headers,
            ["body"] = ParseBody(body),
        };
        Write(dir, lines[0].ToLowerInvariant(), record);
    }

    private JsonNode ParseBody(string body)
    {
        var trimmed = body.TrimStart();
        if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
        {
            try
            {
                var node = JsonNode.Parse(body);
                if (node is not null)
                {
                    _session.ProcessBody(node);
                    return node;
                }
            }
            catch (JsonException)
            {
                // not JSON after all: record as text
            }
        }

        return body;
    }

    private void Write(string dir, string type, JsonObject payload)
    {
        if (!_session.Active)
        {
            return;
        }

        var line = new JsonObject
        {
            ["seq"] = _session.NextSeq(),
            ["ts"] = SessionRecorder.Timestamp(),
            ["conn"] = _target.ToString(),
            ["dir"] = dir,
            ["type"] = type,
        };
        foreach (var (key, value) in payload.ToList())
        {
            payload.Remove(key);
            line[key] = value;
        }

        var text = _session.Sanitize(line.ToJsonString(SessionRecorder.LineOptions));
        lock (_lock)
        {
            _writer ??= new StreamWriter(
                new FileStream(_session.FilePath(_fileName), FileMode.Append, FileAccess.Write, FileShare.Read),
                new UTF8Encoding(false)) { AutoFlush = true };
            _writer.WriteLine(text);
        }
    }

    public void Dispose()
    {
        _heartbeatTimer?.Dispose();
        lock (_lock)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}
