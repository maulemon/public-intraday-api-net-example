using NPS.Intraday.Edge.Trading.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Recording;

/// <summary>
/// Removes personal data before it reaches disk or a control API reply (R-02, R-21):
/// <list type="bullet">
/// <item>the configuration frame's <c>companyUsers</c> map (names and e-mails of every company user) becomes a single
///   <c>"&lt;redacted&gt;": "N entries"</c> entry;</item>
/// <item>the configured username is replaced with <c>&lt;username&gt;</c> in any text (error messages, STOMP
///   destinations, JWT claims, console lines).</item>
/// </list>
/// </summary>
public sealed class Redactor(bool enabled, string? username)
{
    public const string UsernamePlaceholder = "<username>";

    private readonly string? _username = string.IsNullOrWhiteSpace(username) ? null : username;

    public bool Enabled { get; } = enabled;

    /// <summary>True when <paramref name="text"/> contains the username (case-insensitive).</summary>
    public bool ContainsUsername(string text) =>
        Enabled && _username is not null && text.Contains(_username, StringComparison.OrdinalIgnoreCase);

    public string Scrub(string text) =>
        ContainsUsername(text) ? text.Replace(_username!, UsernamePlaceholder, StringComparison.OrdinalIgnoreCase) : text;

    /// <summary>Returns a redacted copy of a trading configuration row (or the row itself when redaction is off).</summary>
    public ConfigurationRow Configuration(ConfigurationRow row)
    {
        if (!Enabled || row.CompanyUsers.Count == 0) return row;
        var copy = row.Clone();
        var n = copy.CompanyUsers.Count;
        copy.CompanyUsers.Clear();
        copy.CompanyUsers["<redacted>"] = $"{n} entries";
        return copy;
    }

    /// <summary>
    /// Returns a redacted copy of a trading server frame carrying configuration, or null when nothing was redacted.
    /// </summary>
    public ServerFrame? ConfigurationFrame(ServerFrame frame)
    {
        if (!Enabled || frame.PayloadCase != ServerFrame.PayloadOneofCase.Configuration) return null;
        if (frame.Configuration.Configurations.All(c => c.CompanyUsers.Count == 0)) return null;

        var copy = frame.Clone();
        for (var i = 0; i < copy.Configuration.Configurations.Count; i++)
            copy.Configuration.Configurations[i] = Configuration(copy.Configuration.Configurations[i]);
        return copy;
    }
}
