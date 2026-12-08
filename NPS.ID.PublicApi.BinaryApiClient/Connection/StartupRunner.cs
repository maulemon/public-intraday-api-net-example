namespace NPS.ID.PublicApi.BinaryApiClient.Connection;

/// <summary>What one startup line did: <paramref name="Sent"/> = frames it put on the wire.</summary>
public sealed record StartupLineResult(bool Ok, string? Error, int Sent);

/// <summary>One line's outcome as recorded in <c>startup.commands</c>.</summary>
public sealed record StartupLineOutcome(string Line, bool Ok, string? Error);

/// <summary>
/// Runs a connection's startup lines (P4), driven by <see cref="StartupGate"/>. Everything outside is injected (the
/// executor, the recorder, the current session), so it is tested without sockets. A line fails when the executor
/// reports not-ok, or (PMD) when nothing was sent; a STOMP line may send nothing when every topic is already active.
/// </summary>
public sealed class StartupRunner(string[] lines, bool stomp,
    Func<string, CancellationToken, Task<StartupLineResult>> execute,
    Action<string?, int, bool, IReadOnlyList<StartupLineOutcome>> record,
    Func<string?> currentSession)
{
    private readonly StartupGate _gate = new();
    private readonly object _lock = new();
    private CancellationToken _ct;

    public bool Done => _gate.Done;

    /// <summary>Call on every <c>connected</c>; returns when this call's work (possibly none) is finished. Run it off the receive loop.</summary>
    public async Task OnConnectedAsync(string? wsSession, CancellationToken ct)
    {
        lock (_lock) _ct = ct; // a re-run for a newer socket must not use the dead socket's token
        if (!_gate.TryBegin(wsSession, out var attempt)) return;
        var session = wsSession;
        try
        {
            while (true)
            {
                CancellationToken token;
                lock (_lock) token = _ct;
                var outcomes = new List<StartupLineOutcome>();
                foreach (var line in lines)
                    outcomes.Add(await RunLineAsync(line, token));
                var current = currentSession();
                var done = outcomes.All(o => o.Ok) && current is not null && current == session;
                record(session, attempt, done, outcomes);
                if (!_gate.End(done, current, out attempt, out var next)) return;
                session = next;
            }
        }
        catch
        {
            _gate.End(false, null, out _, out _); // never leave the gate "running"
            throw;
        }
    }

    private async Task<StartupLineOutcome> RunLineAsync(string line, CancellationToken ct)
    {
        StartupLineResult r;
        try { r = await execute(line, ct); }
        catch (Exception ex) { r = new StartupLineResult(false, ex.Message, 0); }
        if (r.Ok && !stomp && r.Sent == 0) r = r with { Ok = false, Error = "nothing was sent" };
        return new StartupLineOutcome(line, r.Ok, r.Ok ? null : r.Error ?? "failed");
    }
}
