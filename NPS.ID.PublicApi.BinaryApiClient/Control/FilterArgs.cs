using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Trading;

namespace NPS.ID.PublicApi.BinaryApiClient.Control;

/// <summary>Parses the <c>key=value</c> filter of a <c>.scn</c> <c>wait-for</c> / <c>assert events</c> line.</summary>
public static class FilterArgs
{
    /// <summary>
    /// Tokens as <see cref="CommandLine.Split"/> (so <c>clientOrderId=""</c> and quoted values work), each split at the
    /// first <c>=</c>; an empty value is fine for any key. A token without <c>=</c>, a duplicate key or an unterminated
    /// quote throws <see cref="ArgumentException"/> (a failed step, as before).
    /// </summary>
    public static Dictionary<string, string> Parse(string text)
    {
        IReadOnlyList<string> tokens;
        try { tokens = CommandLine.Split(text); }
        catch (CommandException ex) { throw new ArgumentException(ex.Message); }
        return tokens
            .Select(kv => kv.Split('=', 2))
            .Select(p => p.Length == 2 ? (p[0], p[1]) : throw new ArgumentException($"Expected key=value, got '{p[0]}'."))
            .ToDictionary(p => p.Item1, p => p.Item2, StringComparer.OrdinalIgnoreCase);
    }
}
