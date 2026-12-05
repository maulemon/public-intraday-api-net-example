using NPS.ID.PublicApi.BinaryApiClient.Recording;

namespace NPS.ID.PublicApi.BinaryApiClient.Connection;

/// <summary>
/// Effective reconnect back-off values of one connection (R-32). Built from the global and the per-connection
/// <see cref="ReconnectSettings"/>; changeable at runtime with <c>conn &lt;c&gt; backoff k=v</c>.
/// </summary>
public sealed class BackoffOptions
{
    public const string ThrottledText = "Login Throttling limit reached";
    public const string LoginOnceText = "can login only once";

    public int InitialDelayMs { get; set; } = 1000;
    public int MaxDelayMs { get; set; } = 30000;
    public int ResetAfterMs { get; set; } = 60000;
    public int MaxAttempts { get; set; }
    public int JitterPercent { get; set; }
    public int ThrottledDelayMs { get; set; }
    public int LoginOnceDelayMs { get; set; }

    public static BackoffOptions Resolve(ReconnectSettings? global, ReconnectSettings? local) => new()
    {
        InitialDelayMs = Math.Max(1, local?.InitialDelayMs ?? global?.InitialDelayMs ?? 1000),
        MaxDelayMs = Math.Max(1, local?.MaxDelayMs ?? global?.MaxDelayMs ?? 30000),
        ResetAfterMs = Math.Max(0, local?.ResetAfterMs ?? global?.ResetAfterMs ?? 60000),
        MaxAttempts = Math.Max(0, local?.MaxAttempts ?? global?.MaxAttempts ?? 0),
        JitterPercent = Math.Clamp(local?.JitterPercent ?? global?.JitterPercent ?? 0, 0, 50),
        ThrottledDelayMs = Math.Max(0, local?.ThrottledDelayMs ?? global?.ThrottledDelayMs ?? 0),
        LoginOnceDelayMs = Math.Max(0, local?.LoginOnceDelayMs ?? global?.LoginOnceDelayMs ?? 0),
    };

    /// <summary><c>min(initial × 2^(attempt−1), max)</c> without jitter or text rules.</summary>
    public long BaseDelayMs(int attempt, out bool capped)
    {
        var d = InitialDelayMs * Math.Pow(2, Math.Max(0, attempt - 1));
        capped = d >= MaxDelayMs;
        return capped ? MaxDelayMs : (long)d;
    }

    /// <summary>Applies <c>key=value</c> pairs (max attempts initial reset jitter throttled loginonce); returns the changes.</summary>
    public string Apply(IEnumerable<string> pairs)
    {
        const string usage = "Usage: conn <pmd|trd|pmd2|stomp> backoff [max=<ms> attempts=<n> initial=<ms> reset=<ms> jitter=<0-50> throttled=<ms> loginonce=<ms>]";
        var changes = new List<string>();
        foreach (var pair in pairs)
        {
            var kv = pair.Split('=', 2);
            if (kv.Length != 2 || !int.TryParse(kv[1], out var v) || v < 0) throw new ArgumentException(usage);
            switch (kv[0].ToLowerInvariant())
            {
                case "max": MaxDelayMs = Require(v, 1, kv[0]); break;
                case "attempts": MaxAttempts = v; break;
                case "initial": InitialDelayMs = Require(v, 1, kv[0]); break;
                case "reset": ResetAfterMs = v; break;
                case "jitter": JitterPercent = v <= 50 ? v : throw new ArgumentException("jitter must be 0-50"); break;
                case "throttled": ThrottledDelayMs = v; break;
                case "loginonce": LoginOnceDelayMs = v; break;
                default: throw new ArgumentException(usage);
            }
            changes.Add(pair);
        }
        return string.Join(' ', changes);
    }

    private static int Require(int v, int min, string key) =>
        v >= min ? v : throw new ArgumentException($"{key} must be at least {min}");
}

/// <summary>
/// Counts logins over the last 20 minutes across all connections of the process (same user), record-only (R-32).
/// One login = a WebSocket upgrade answered with HTTP 101 on PMD, PMD2 or TRD, or one STOMP CONNECT frame sent.
/// Never blocks a login. Writes <c>logins.warning</c> once each time a threshold is crossed.
/// </summary>
public sealed class LoginCounter(FrameRecorder recorder, int warn20s = 8, int warn20m = 18)
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(20);

    private readonly Lock _lock = new();
    private readonly List<(DateTime At, string Conn)> _logins = [];
    private bool _warned;

    public void Record(string conn)
    {
        object? warning = null;
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            _logins.Add((now, conn));
            Prune(now);
            var snap = Compute(now);
            var over = snap.Last20s >= warn20s || snap.Last20m >= warn20m;
            if (over && !_warned) warning = snap;
            _warned = over;
        }

        if (warning is not null)
            recorder.RecordControl(FrameRecorder.AllConnections, "logins.warning", null, warning);
    }

    /// <summary>For <c>status</c>.</summary>
    public object Snapshot()
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            Prune(now);
            return Compute(now);
        }
    }

    private void Prune(DateTime now) => _logins.RemoveAll(l => now - l.At > Long);

    private Counts Compute(DateTime now) => new(
        _logins.Count(l => now - l.At <= Short),
        _logins.Count,
        _logins.GroupBy(l => l.Conn).ToDictionary(g => g.Key,
            g => new PerConn(g.Count(l => now - l.At <= Short), g.Count())));

    private sealed record PerConn(int Last20s, int Last20m);

    private sealed record Counts(int Last20s, int Last20m, Dictionary<string, PerConn> ByConn);
}
