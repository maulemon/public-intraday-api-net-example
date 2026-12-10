namespace NPS.ID.PublicApi.BinaryApiClient.Control;

/// <summary><c>status.warnings</c> (R9): a pure function of its inputs; empty when everything is fine.</summary>
public static class StatusWarnings
{
    public static List<string> Build(
        IEnumerable<(string Conn, DateTime? LoginRefusedAt)> connections,
        bool tradingEnabled, bool guardEnabled, string tradingHost)
    {
        var list = new List<string>();
        foreach (var (conn, at) in connections)
            if (at is { } t)
                list.Add($"{conn} refused: can login only once at {t:yyyy-MM-ddTHH:mm:ss.fffZ} (same user active elsewhere?)");
        if (tradingEnabled)
        {
            if (!guardEnabled) list.Add("trading guard off");
            if (!tradingHost.Contains(".test.", StringComparison.OrdinalIgnoreCase)) list.Add("not a test host");
        }
        return list;
    }
}
