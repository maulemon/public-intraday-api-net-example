namespace NPS.ID.PublicApi.BinaryApiClient.Cli;

/// <summary>The console commands that need the TRD connection; refused when <c>Trading:Enabled</c> is false.</summary>
public static class TradingCommands
{
    public const string DisabledMessage = "Trading is disabled";

    /// <summary>Commands that are trading commands by name alone (<c>trading …</c> included).</summary>
    public static readonly IReadOnlySet<string> Names = new HashSet<string>
    {
        "order", "batch", "cross", "modify", "deac", "badorder", "badmodify",
        "oersub", "oerunsub", "ptsub", "ptunsub", "cfgsub", "cfgunsub", "tlsub", "tlunsub",
        "trading",
    };

    /// <summary>Commands that are trading commands when their first argument is <c>trd</c>.</summary>
    public static readonly IReadOnlySet<string> TrdTargetNames = new HashSet<string> { "hb", "conn", "send" };

    /// <summary><paramref name="command"/> must be lower case, as <c>CommandProcessor</c> passes it.</summary>
    public static bool IsTradingCommand(string command, string[] args) =>
        Names.Contains(command)
        || (TrdTargetNames.Contains(command) && args.Length > 0 && args[0].Equals("trd", StringComparison.OrdinalIgnoreCase));
}
