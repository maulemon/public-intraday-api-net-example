using NPS.ID.PublicApi.BinaryApiClient.Pmd;
using NPS.ID.PublicApi.BinaryApiClient.Stomp;
using NPS.ID.PublicApi.BinaryApiClient.Trading;

namespace NPS.ID.PublicApi.BinaryApiClient.Connection;

/// <summary>
/// All connections of the client: the always-on PMD and TRD, plus the optional second PMD connection with the same
/// user (PMD2, R-10) and the STOMP market-data recorder (R-11), which are opened and stopped at runtime.
/// </summary>
public sealed class Connections(PmdClient pmd, TradingClient? trading, PmdClient pmd2, StompPmdClient stomp, CancellationToken appCt,
    LoginCounter? logins = null, OrderGuard? guard = null)
{
    /// <summary>Order guard (R-42); disabled unless <c>Trading:Guard:Enabled</c>.</summary>
    public OrderGuard? Guard { get; } = guard;

    /// <summary>Logins over the last 20 s / 20 min across all connections (R-32); null when not wired.</summary>
    public LoginCounter? Logins { get; } = logins;

    public PmdClient Pmd { get; } = pmd;
    /// <summary>Null when <c>Trading:Enabled</c> is false.</summary>
    public TradingClient? Trading { get; } = trading;
    public PmdClient Pmd2 { get; } = pmd2;
    public StompPmdClient Stomp { get; } = stomp;

    /// <summary>Application lifetime; optional connections stop with it.</summary>
    public CancellationToken AppToken { get; } = appCt;

    public const string Names = "pmd|trd|pmd2|stomp";

    public WebSocketConnection? Find(string name) => name.ToLowerInvariant() switch
    {
        "pmd" => Pmd,
        "trd" => Trading,
        "pmd2" => Pmd2,
        "stomp" => Stomp,
        _ => null,
    };

    /// <summary>Why <see cref="Find"/> returned null: "Trading is disabled" for <c>trd</c> with trading off, else unknown.</summary>
    public string NotFoundMessage(string name) =>
        name.Equals("trd", StringComparison.OrdinalIgnoreCase) && Trading is null
            ? Cli.TradingCommands.DisabledMessage
            : $"Unknown connection '{name}'. Use {Names}.";

    /// <summary>True for connections that can be opened and stopped at runtime.</summary>
    public bool IsOptional(WebSocketConnection c) => ReferenceEquals(c, Pmd2) || ReferenceEquals(c, Stomp);

    public IEnumerable<PmdClient> PmdClients => [Pmd, Pmd2];

    /// <summary>Silence episodes per connection (R-33): this WebSocket session and since start.</summary>
    public IReadOnlyDictionary<string, object> SilenceCounters() =>
        new WebSocketConnection?[] { Pmd, Trading, Pmd2, Stomp }.OfType<WebSocketConnection>().ToDictionary(c => c.LogPrefix,
            c => (object)new { session = c.SilenceEpisodes.Session, total = c.SilenceEpisodes.Total });
}
