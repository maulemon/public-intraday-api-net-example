namespace NPS.ID.PublicApi.BinaryApiClient.Recording;

/// <summary>
/// Records consistency findings (e.g. local view revision gaps) as <c>dir=ctl</c> events of type
/// <c>check.&lt;area&gt;</c> with <c>data.kind</c>. Only the first <see cref="EmitLimit"/> findings per kind and
/// WebSocket session are written, so a systematic deviation does not flood the recording; all are counted.
/// </summary>
public sealed class CheckReporter(FrameRecorder recorder, string conn)
{
    public const int EmitLimit = 50;

    private readonly Lock _lock = new();
    private readonly Dictionary<(string Area, string Kind), long> _session = new();
    private readonly Dictionary<(string Area, string Kind), long> _total = new();

    public void NewSession()
    {
        lock (_lock) _session.Clear();
    }

    /// <param name="area">Check area, e.g. "localview" → event type <c>check.localview</c>.</param>
    /// <param name="kind">Finding kind, e.g. "revision-gap".</param>
    /// <param name="details">Anonymous object with the specifics; serialised into <c>data</c>.</param>
    public void Report(string area, string kind, string? wsSession, object details) =>
        Report(area, kind, wsSession, details, emit: true);

    /// <summary>Counts a finding without recording it as an event (expected noise, e.g. crossed custom blocks).</summary>
    public void Count(string area, string kind) => Report(area, kind, null, null!, emit: false);

    private void Report(string area, string kind, string? wsSession, object details, bool emit)
    {
        long n;
        lock (_lock)
        {
            var key = (area, kind);
            n = _session[key] = _session.GetValueOrDefault(key) + 1;
            _total[key] = _total.GetValueOrDefault(key) + 1;
        }

        if (emit && n <= EmitLimit)
            recorder.RecordControl(conn, $"check.{area}", wsSession,
                new { kind, occurrence = n, suppressedAfter = EmitLimit, details });
    }

    /// <summary>Count of a check (<c>area.kind</c>) in the current WebSocket session.</summary>
    public long SessionCount(string check)
    {
        var dot = check.IndexOf('.');
        if (dot <= 0) return 0;
        lock (_lock) return _session.GetValueOrDefault((check[..dot], check[(dot + 1)..]));
    }

    /// <summary>Counts per check, for the current WebSocket session and since start.</summary>
    public object Snapshot()
    {
        lock (_lock)
        {
            return _total.Keys.OrderBy(k => k.Area).ThenBy(k => k.Kind).Select(k => new
            {
                check = $"{k.Area}.{k.Kind}",
                session = _session.GetValueOrDefault(k),
                total = _total[k],
            }).ToList();
        }
    }
}
