using NPS.ID.PublicApi.BinaryApiClient.Trading;

namespace NPS.ID.PublicApi.BinaryApiClient.Cli;

/// <summary>Splits a console / <c>exec</c> / <c>.scn</c> command line into tokens and parses <c>key=value</c> tokens.</summary>
public static class CommandLine
{
    /// <summary>Keys whose value may be empty (<c>clientOrderId=""</c>, <c>text=""</c>); every other key needs a value.</summary>
    private static readonly string[] EmptyAllowed = ["clientOrderId", "text"];

    /// <summary>
    /// Rules: whitespace separates tokens. A <c>"</c> starts a quoted part that ends at the next unescaped <c>"</c>;
    /// inside quotes <c>\"</c> is a quote and <c>\\</c> a backslash, any other <c>\</c> is literal (<c>abc\1</c> stays
    /// <c>abc\1</c>). Quotes can sit inside a token: <c>clientOrderId="  "</c> gives <c>clientOrderId=  </c> and
    /// <c>clientOrderId=""</c> gives <c>clientOrderId=</c>; a lone <c>""</c> is an empty token. An unterminated quote
    /// throws <see cref="CommandException"/>. A line without <c>"</c> splits exactly on whitespace.
    /// </summary>
    public static IReadOnlyList<string> Split(string line)
    {
        var tokens = new List<string>();
        var sb = new System.Text.StringBuilder();
        var inToken = false;
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '\\' && i + 1 < line.Length && line[i + 1] is '"' or '\\') sb.Append(line[++i]);
                else if (c == '"') quoted = false;
                else sb.Append(c);
            }
            else if (c == '"') { quoted = true; inToken = true; }
            else if (char.IsWhiteSpace(c))
            {
                if (inToken) tokens.Add(sb.ToString());
                sb.Clear();
                inToken = false;
            }
            else { sb.Append(c); inToken = true; }
        }
        if (quoted) throw new CommandException("Unterminated quote in command line.");
        if (inToken) tokens.Add(sb.ToString());
        return tokens;
    }

    /// <summary>True for <c>send</c> and <c>mark</c>, whose argument is raw text (JSON, free text) and is not unquoted.</summary>
    public static bool IsRawTextCommand(string line) =>
        line.AsSpan().TrimStart().StartsWith("send ", StringComparison.OrdinalIgnoreCase)
        || line.AsSpan().TrimStart().StartsWith("mark ", StringComparison.OrdinalIgnoreCase);

    /// <summary><c>key=value</c> tokens into a case-insensitive map; an empty value only for <c>clientOrderId</c> and <c>text</c>.</summary>
    public static Dictionary<string, string> ParseOverrides(IEnumerable<string> args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var arg in args)
        {
            var idx = arg.IndexOf('=');
            if (idx <= 0 || (idx == arg.Length - 1 && !EmptyAllowed.Contains(arg[..idx], StringComparer.OrdinalIgnoreCase)))
                throw new CommandException($"Expected key=value but got '{arg}'.");
            result[arg[..idx]] = arg[(idx + 1)..];
        }
        return result;
    }
}
