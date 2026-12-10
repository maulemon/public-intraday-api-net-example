using NPS.ID.PublicApi.BinaryApiClient.Cli;

namespace NPS.ID.PublicApi.BinaryApiClient.Trading;

/// <summary>One order of a batch: the merged <c>key=value</c> overrides, and whether the generator made it invalid.</summary>
public sealed record BatchOrder(Dictionary<string, string> Overrides, bool Invalid);

/// <summary>A parsed <c>batch</c> command: <see cref="RejectPartially"/> is null when not typed (the server default shows).</summary>
public sealed record BatchSpec(bool? RejectPartially, IReadOnlyList<BatchOrder> Orders, bool Generated);

/// <summary>
/// Pure parser/generator for <c>batch</c> (R2). Explicit: <c>[common k=v …] ; k=v … ; k=v …</c> (tokens before the first <c>;</c> are
/// common, each later group is one order). Generator: <c>n=&lt;1..500&gt; [invalid=&lt;pct&gt;%|&lt;count&gt;] [invalid.&lt;key&gt;=&lt;v&gt;] [clientOrderId=&lt;prefix&gt;] …</c>.
/// </summary>
public static class BatchBuilder
{
    public const int MaxOrders = 500;
    public const int ConsoleCap = 20;

    /// <summary>The per-order lines the console and console.log get: the first <see cref="ConsoleCap"/>, then "... N more".</summary>
    public static IReadOnlyList<string> ConsoleLines(IReadOnlyList<string> lines) =>
        lines.Count <= ConsoleCap ? lines : [.. lines.Take(ConsoleCap), $"... {lines.Count - ConsoleCap} more"];

    /// <summary>Parses the tokens after <c>batch</c> (the bare <c>force</c> flag is already taken out).</summary>
    public static BatchSpec Parse(IEnumerable<string> tokens)
    {
        // shortcut: a value ending in ';' (text=a;) is read as a separator and cannot be escaped; upgrade if a text ever needs it.
        var groups = new List<List<string>> { new() };
        foreach (var t in tokens)
        {
            if (t == ";") { groups.Add([]); continue; }
            var sep = t.EndsWith(';');
            groups[^1].Add(sep ? t[..^1] : t);
            if (sep) groups.Add([]);
        }
        var common = CommandLine.ParseOverrides(groups[0]);
        var rp = TakeRejectPartially(common);
        if (groups.Count == 1)
            return common.ContainsKey("n") ? Generate(common, rp) : throw new CommandException("Usage: batch [rejectPartially=..] [force] [common k=v …] ; <k=v …> ; <k=v …>  |  batch n=<1..500> [invalid=<pct>%|<count>] [clientOrderId=<prefix>] [k=v …]");
        if (common.ContainsKey("n")) throw new CommandException("batch: n= (generator) cannot be combined with ';' groups.");
        if (groups[^1].Count == 0) groups.RemoveAt(groups.Count - 1); // trailing ';'
        var orders = new List<BatchOrder>();
        for (var i = 1; i < groups.Count; i++)
        {
            if (groups[i].Count == 0) throw new CommandException($"batch: order group {i} is empty.");
            var merged = new Dictionary<string, string>(common, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in CommandLine.ParseOverrides(groups[i])) merged[k] = v;
            orders.Add(new BatchOrder(merged, false));
        }
        if (orders.Count == 0) throw new CommandException("batch: no order groups after ';'.");
        if (orders.Count > MaxOrders) throw new CommandException($"batch: at most {MaxOrders} orders.");
        return new BatchSpec(rp, orders, false);
    }

    private static bool? TakeRejectPartially(Dictionary<string, string> d)
    {
        if (!d.Remove("rejectPartially", out var v)) return null;
        return bool.TryParse(v, out var b) ? b : throw new CommandException($"Invalid rejectPartially '{v}' (true|false).");
    }

    private static BatchSpec Generate(Dictionary<string, string> d, bool? rp)
    {
        if (!int.TryParse(d["n"], out var n) || n < 1 || n > MaxOrders) throw new CommandException($"batch: n must be 1..{MaxOrders}.");
        d.Remove("n");
        OrderBuilder.RejectUnknownKeys(d.Keys.Select(k => k.StartsWith("invalid.", StringComparison.OrdinalIgnoreCase) ? k["invalid.".Length..] : k)
            , [.. OrderBuilder.OrderKeys, "invalid"], "batch generator");
        var invalidOverrides = d.Where(kv => kv.Key.StartsWith("invalid.", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(kv => kv.Key["invalid.".Length..], kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var k in d.Keys.Where(k => k.StartsWith("invalid.", StringComparison.OrdinalIgnoreCase)).ToList()) d.Remove(k);
        if (invalidOverrides.Count == 0) invalidOverrides["qty"] = "0";
        decimal num = 0, den = 1;
        if (d.Remove("invalid", out var inv))
        {
            if (inv.EndsWith('%'))
            {
                if (!decimal.TryParse(inv[..^1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out num) || num < 0 || num > 100)
                    throw new CommandException($"batch: invalid '{inv}' (0%..100% or a count).");
                den = 100;
            }
            else
            {
                if (!int.TryParse(inv, out var count) || count < 0 || count > n) throw new CommandException($"batch: invalid '{inv}' (0%..100% or a count 0..{n}).");
                num = count; den = n;
            }
        }
        var prefix = d.Remove("clientOrderId", out var p) ? p : null;
        var orders = new List<BatchOrder>(n);
        for (var i = 0; i < n; i++)
        {
            // evenly spread (P8): order i is invalid when floor((i+1)*p) > floor(i*p); multiply before dividing so 1 of 3 stays exact.
            var invalid = Math.Floor((i + 1) * num / den) > Math.Floor(i * num / den);
            var o = new Dictionary<string, string>(d, StringComparer.OrdinalIgnoreCase);
            if (prefix is not null) o["clientOrderId"] = $"{prefix}-{i:000}";
            if (invalid) foreach (var (k, v) in invalidOverrides) o[k] = v;
            orders.Add(new BatchOrder(o, invalid));
        }
        return new BatchSpec(rp, orders, true);
    }
}
