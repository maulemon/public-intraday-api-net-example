using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Connection;
using NPS.ID.PublicApi.BinaryApiClient.Recording;

namespace NPS.ID.PublicApi.BinaryApiClient.Control;

/// <summary>
/// Runs a scenario script (R-12): a line-based <c>.scn</c> file, one step per line, bracketed automatically with
/// <c>mark &lt;id&gt; start: &lt;title&gt;</c> and <c>mark &lt;id&gt; end</c>. <c>${name}</c> is replaced by the
/// <c>run</c> request's parameter of that name.
/// <code>
/// # comment
/// id: L1
/// title: local view burst for ${area}
/// exec print off
/// exec lvsub ${area}
/// wait-for type=local_view conn=PMD count=1 timeout=15
/// sleep 30
/// assert check localview.revision-gap == 0
/// assert events type=local_view conn=PMD >= 1
/// assert connected pmd
/// </code>
/// Steps: <c>exec &lt;line&gt;</c> (fails when the command fails or a frame was dropped),
/// <c>wait-for &lt;filter&gt; [count=N] timeout=S [optional=true]</c> (events after the last exec),
/// <c>sleep S</c>, <c>mark &lt;text&gt;</c>,
/// <c>assert check &lt;area.kind&gt; &lt;op&gt; N</c> (count in the current wsSession),
/// <c>assert events &lt;filter&gt; &lt;op&gt; N</c> (events since the scenario start, in memory),
/// <c>assert connected &lt;conn&gt;</c>. Operators: == != &lt; &lt;= &gt; &gt;=.
/// Filters use the <c>events</c> keys: type, conn, dir, requestId, clientOrderId, orderId (<c>clientOrderId=""</c> is the empty id).
/// </summary>
public sealed partial class ScenarioRunner(CommandProcessor processor, FrameRecorder recorder, Connections connections)
{
    private sealed record Step(int Line, string Text, bool Ok, long Ms, object? Detail);

    public async Task<(bool Ok, object Result)> RunAsync(string script, IReadOnlyDictionary<string, string> vars,
        bool keepGoing, CancellationToken ct)
    {
        var lines = script.Replace("\r", "").Split('\n')
            .Select((text, i) => (Line: i + 1, Text: Substitute(text.Trim(), vars)))
            .Where(l => l.Text.Length > 0 && !l.Text.StartsWith('#'))
            .ToList();

        var id = Header(lines, "id") ?? throw new ArgumentException("Scenario needs an 'id: <ID>' line.");
        var title = Header(lines, "title") ?? "";
        var steps = new List<Step>();
        var total = Stopwatch.StartNew();

        await ExecAsync($"mark {id} start: {title}".TrimEnd(' ', ':'), ct);
        var guard = connections.Guard;
        var entriesAtStart = guard?.Entries ?? 0;
        var startSeq = recorder.LastSeq;
        var cursor = recorder.LastSeq;
        var ok = true;

        foreach (var (lineNo, text) in lines.Where(l => !IsHeader(l.Text)))
        {
            if (ct.IsCancellationRequested) break;
            var sw = Stopwatch.StartNew();
            bool stepOk;
            object? detail;
            try
            {
                (stepOk, detail, cursor) = await RunStepAsync(text, cursor, startSeq, ct);
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException)
            {
                (stepOk, detail) = (false, new { error = ex.Message });
            }

            steps.Add(new Step(lineNo, text, stepOk, sw.ElapsedMilliseconds, detail));
            if (!stepOk)
            {
                ok = false;
                if (!keepGoing) break;
            }
        }

        // R-42: a scenario that sent an order ends with a cleanup of our orders (before the end mark).
        object? cleanup = null;
        if (guard is { Enabled: true } && guard.Entries > entriesAtStart)
            cleanup = await guard.CleanupAsync($"scenario {id}");

        var end = await ExecAsync($"mark {id} end{(ok ? "" : " (failed)")}", CancellationToken.None);
        var endSeq = recorder.LastSeq;

        return (ok, new
        {
            id,
            title,
            ok,
            startSeq,
            endSeq,
            wsSessions = new { pmd = connections.Pmd.WsSession, trd = connections.Trading?.WsSession },
            durationMs = total.ElapsedMilliseconds,
            steps = steps.Select(s => new { line = s.Line, step = s.Text, ok = s.Ok, ms = s.Ms, detail = s.Detail }),
            markEndOk = end.Ok,
            cleanup,
        });
    }

    private async Task<(bool Ok, object? Detail, long Cursor)> RunStepAsync(string text, long cursor, long startSeq, CancellationToken ct)
    {
        var (verb, rest) = Split(text);
        switch (verb)
        {
            case "exec":
            {
                var before = recorder.LastSeq;
                var r = await ExecAsync(rest, ct);
                var dropped = r.Output.Any(o => o.Contains("frame dropped", StringComparison.OrdinalIgnoreCase));
                return (r.Ok && !dropped, new { cursor = before, sent = r.Sent, output = r.Output, error = r.Error }, before);
            }

            case "mark":
            {
                var r = await ExecAsync($"mark {rest}", ct);
                return (r.Ok, new { output = r.Output }, cursor);
            }

            case "sleep":
                await Task.Delay(TimeSpan.FromSeconds(ParseDouble(rest)), ct);
                return (true, null, cursor);

            case "wait-for":
            {
                var kv = FilterArgs.Parse(rest, [.. FilterArgs.FilterKeys, "count", "timeout", "optional"]);
                var count = kv.TryGetValue("count", out var c) ? int.Parse(c) : 1;
                var timeout = TimeSpan.FromSeconds(kv.TryGetValue("timeout", out var t) ? ParseDouble(t) : 10);
                var optional = kv.GetValueOrDefault("optional") is "true" or "1";
                var filter = Filter(kv);

                var deadline = DateTime.UtcNow + timeout;
                var found = new List<RecordedEvent>();
                var after = cursor;
                while (found.Count < count)
                {
                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero) break;
                    var (events, _) = await recorder.QueryAsync(after, filter, count - found.Count, remaining, ct);
                    if (events.Count == 0) break;
                    found.AddRange(events);
                    after = events[^1].Seq;
                }

                var detail = new
                {
                    matched = found.Count,
                    wanted = count,
                    seqs = found.Select(e => e.Seq).Take(20),
                    firstTs = found.Count > 0 ? TsOf(found[0]) : null,
                };
                return (found.Count >= count || optional, detail, cursor);
            }

            case "assert":
                return (Assert(rest, startSeq, out var assertDetail), assertDetail, cursor);

            default:
                throw new ArgumentException($"Unknown step '{verb}'. Use exec, wait-for, sleep, mark, assert.");
        }
    }

    private bool Assert(string text, long startSeq, out object detail)
    {
        var (what, rest) = Split(text);
        switch (what)
        {
            case "connected":
            {
                var c = connections.Find(rest) ?? throw new ArgumentException(connections.NotFoundMessage(rest));
                detail = new { connected = c.IsConnected, wsSession = c.WsSession };
                return c.IsConnected;
            }

            case "check":
            {
                var m = Comparison().Match(rest);
                if (!m.Success) throw new ArgumentException("Usage: assert check <area.kind> <op> <n>");
                var name = m.Groups["lhs"].Value.Trim();
                var actual = connections.PmdClients.Sum(p => p.Checks.SessionCount(name));
                detail = new { check = name, actual };
                return Compare(actual, m.Groups["op"].Value, long.Parse(m.Groups["n"].Value));
            }

            case "events":
            {
                var m = Comparison().Match(rest);
                if (!m.Success) throw new ArgumentException("Usage: assert events <key=value …> <op> <n>");
                var filter = Filter(FilterArgs.Parse(m.Groups["lhs"].Value, FilterArgs.FilterKeys));
                var actual = recorder.Recent(filter, startSeq).Count;
                detail = new { actual, inMemoryFrom = recorder.OldestSeqInMemory, scenarioStart = startSeq };
                return Compare(actual, m.Groups["op"].Value, long.Parse(m.Groups["n"].Value));
            }

            default:
                throw new ArgumentException($"Unknown assertion '{what}'. Use check, events, connected.");
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private Task<CommandResult> ExecAsync(string line, CancellationToken ct) => processor.ExecuteAsync(line, ct);

    [GeneratedRegex(@"^(?<lhs>.*?)\s*(?<op>==|!=|<=|>=|<|>)\s*(?<n>-?\d+)\s*$")]
    private static partial Regex Comparison();

    [GeneratedRegex(@"\$\{(?<name>[A-Za-z0-9_]+)\}")]
    private static partial Regex Variable();

    private static string Substitute(string text, IReadOnlyDictionary<string, string> vars) =>
        Variable().Replace(text, m => vars.TryGetValue(m.Groups["name"].Value, out var v)
            ? v
            : throw new ArgumentException($"Scenario variable '${{{m.Groups["name"].Value}}}' not given (pass {m.Groups["name"].Value}=… to run)."));

    private static bool IsHeader(string text) =>
        text.StartsWith("id:", StringComparison.OrdinalIgnoreCase) || text.StartsWith("title:", StringComparison.OrdinalIgnoreCase);

    private static string? Header(List<(int Line, string Text)> lines, string name) =>
        lines.Select(l => l.Text).FirstOrDefault(t => t.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))?[(name.Length + 1)..].Trim();

    private static (string Verb, string Args) Split(string text)
    {
        var i = text.IndexOf(' ');
        return i < 0 ? (text.ToLowerInvariant(), "") : (text[..i].ToLowerInvariant(), text[(i + 1)..].Trim());
    }


    private static Func<RecordedEvent, bool> Filter(IReadOnlyDictionary<string, string> kv)
    {
        HashSet<string>? Set(string key) => kv.TryGetValue(key, out var v)
            ? v.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var types = Set("type");
        var conns = Set("conn");
        var dir = kv.GetValueOrDefault("dir");
        var requestId = kv.GetValueOrDefault("requestId");
        var clientOrderId = kv.GetValueOrDefault("clientOrderId");
        var orderId = TradingIds.ParseOrderId(kv.GetValueOrDefault("orderId"));
        return e => (types is null ? e.Type != "heartbeat" : types.Contains(e.Type)) &&
                    (conns is null || conns.Contains(e.Conn)) &&
                    (dir is null || e.Dir == dir) &&
                    (requestId is null || e.RequestId == requestId) &&
                    TradingIds.Matches(e.Conn, e.Json, clientOrderId, orderId);
    }

    private static bool Compare(long actual, string op, long expected) => op switch
    {
        "==" => actual == expected,
        "!=" => actual != expected,
        "<" => actual < expected,
        "<=" => actual <= expected,
        ">" => actual > expected,
        ">=" => actual >= expected,
        _ => false,
    };

    private static double ParseDouble(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static string? TsOf(RecordedEvent e)
    {
        var i = e.Json.IndexOf("\"ts\":\"", StringComparison.Ordinal);
        return i < 0 ? null : e.Json.Substring(i + 6, 28).TrimEnd('"', ',');
    }
}
