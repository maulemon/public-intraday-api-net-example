using System.Text.RegularExpressions;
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
public sealed class Redactor(bool enabled, params string?[] usernames)
{
    public const string UsernamePlaceholder = "<username>";
    public const string CompanyUserPlaceholder = "<company-user>";

    // Every distinct configured name (BPMD and STOMP user), longest first so a name containing another is replaced whole.
    private readonly string[] _names = (usernames ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!)
        .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(n => n.Length).ToArray();

    // One pass over the text: a replaced "<username>" is never scanned again (a name like "user" can't corrupt it).
    private Regex? _pattern;
    private Regex Pattern => _pattern ??= new Regex(string.Join('|', _names.Select(Regex.Escape)),
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public bool Enabled { get; } = enabled;

    /// <summary>True when <paramref name="text"/> contains a configured username (case-insensitive).</summary>
    public bool ContainsUsername(string text) =>
        Enabled && _names.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase));

    public string Scrub(string text) =>
        !ContainsUsername(text) ? text : Pattern.Replace(text, UsernamePlaceholder);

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

    private bool IsOther(string? userId) =>
        !string.IsNullOrEmpty(userId) && !_names.Contains(userId, StringComparer.OrdinalIgnoreCase);

    private bool RedactInPlace(OrderExecutionReport r)
    {
        if (!IsOther(r.UserId)) return false;
        r.UserId = CompanyUserPlaceholder;
        if (r.HasText) r.Text = "<redacted>";
        return true;
    }

    /// <summary>Redacted copy of a cached execution report for control API replies (R-30).</summary>
    public OrderExecutionReport Order(OrderExecutionReport r)
    {
        if (!Enabled) return r;
        var copy = r.Clone();
        return RedactInPlace(copy) ? copy : r;
    }

    /// <summary>
    /// R-30: execution reports and private trades cover every user of the company. Another user's id becomes
    /// <c>&lt;company-user&gt;</c> and their free text (may hold an e-mail) <c>&lt;redacted&gt;</c>. Null when nothing changed.
    /// </summary>
    private ServerFrame? OtherUsers(ServerFrame frame)
    {
        var copy = frame.Clone();
        var changed = false;
        foreach (var r in copy.OrderExecutionReport?.OrderExecutionReports ?? [])
            changed |= RedactInPlace(r);
        foreach (var leg in (copy.PrivateTrade?.PrivateTrades ?? []).SelectMany(t => t.Legs))
        {
            if (!leg.HasUserId || !IsOther(leg.UserId)) continue;
            leg.UserId = CompanyUserPlaceholder;
            if (leg.HasText) leg.Text = "<redacted>";
            changed = true;
        }
        return changed ? copy : null;
    }

    /// <summary>
    /// Returns a redacted copy of a trading server frame carrying configuration, or null when nothing was redacted.
    /// </summary>
    public ServerFrame? ConfigurationFrame(ServerFrame frame)
    {
        if (Enabled && frame.PayloadCase is ServerFrame.PayloadOneofCase.OrderExecutionReport or ServerFrame.PayloadOneofCase.PrivateTrade)
            return OtherUsers(frame);
        if (!Enabled || frame.PayloadCase != ServerFrame.PayloadOneofCase.Configuration) return null;
        if (frame.Configuration.Configurations.All(c => c.CompanyUsers.Count == 0)) return null;

        var copy = frame.Clone();
        for (var i = 0; i < copy.Configuration.Configurations.Count; i++)
            copy.Configuration.Configurations[i] = Configuration(copy.Configuration.Configurations[i]);
        return copy;
    }
}
