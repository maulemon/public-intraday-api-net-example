namespace NPS.ID.PublicApi.BinaryApiClient.Connection;

/// <summary>
/// "Should the startup commands run now?" for one connection (P4). Fed only by the server's <c>connected</c> frame, so a
/// refused login (socket open, no <c>connected</c>) never uses the trigger. After the first run that succeeded for its
/// own session the gate stays shut: later reconnects are <c>AutoResubscribe</c>'s job. Never two runs at a time: a
/// <c>connected</c> that arrives during a run is remembered and served when that run ends not-done.
/// </summary>
public sealed class StartupGate
{
    private readonly object _lock = new();
    private bool _running, _done;
    private int _attempt;
    private string? _pending;
    private bool _hasPending;

    public bool Done { get { lock (_lock) return _done; } }

    /// <summary>Call on every <c>connected</c>. True = the caller runs the lines now (<paramref name="attempt"/> counts from 1).</summary>
    public bool TryBegin(string? session, out int attempt)
    {
        lock (_lock)
        {
            attempt = _attempt;
            if (_done) return false;
            if (_running)
            {
                (_pending, _hasPending) = (session, true);
                return false;
            }
            _running = true;
            attempt = ++_attempt;
            return true;
        }
    }

    /// <summary>
    /// Call when a run ended. <paramref name="done"/> = every line ok and the session unchanged. When not done and a newer
    /// <c>connected</c> arrived meanwhile for the session that is still current, returns true: run again now for
    /// <paramref name="session"/> as <paramref name="attempt"/>.
    /// </summary>
    public bool End(bool done, string? currentSession, out int attempt, out string? session)
    {
        lock (_lock)
        {
            (attempt, session) = (_attempt, null);
            var again = !done && _hasPending && _pending is not null && _pending == currentSession;
            (_hasPending, _pending) = (false, null);
            if (again)
            {
                (attempt, session) = (++_attempt, currentSession);
                return true;
            }
            (_running, _done) = (false, done);
            return false;
        }
    }
}

/// <summary>Startup-command line rules: only subscribe commands, never a trading or disruptive one.</summary>
public static class StartupLines
{
    /// <summary>PMD verbs; the four with <c>true</c> need at least one argument (areas) or they would fail every run.</summary>
    private static readonly Dictionary<string, bool> PmdVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["csub"] = false, ["dasub"] = false, ["tsub"] = false,
        ["lvsub"] = true, ["pssub"] = true, ["h2hsub"] = true, ["atcsub"] = true,
    };

    /// <summary>Errors for every line that is not allowed. <paramref name="key"/> names the setting.</summary>
    public static IEnumerable<string> Validate(string key, IEnumerable<string>? lines, bool stomp)
    {
        foreach (var line in lines ?? [])
        {
            var w = (line ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var ok = stomp
                ? w.Length >= 3 && w[0].Equals("stomp", StringComparison.OrdinalIgnoreCase) && w[1].Equals("sub", StringComparison.OrdinalIgnoreCase)
                : w.Length >= 1 && PmdVerbs.TryGetValue(w[0], out var needsArgs) && (!needsArgs || w.Length >= 2);
            if (!ok)
                yield return stomp
                    ? $"{key}: '{line}' is not allowed ('stomp sub <topic …>' only)"
                    : $"{key}: '{line}' is not allowed (csub, dasub, tsub, or lvsub, pssub, h2hsub, atcsub with at least one argument)";
        }
    }
}
