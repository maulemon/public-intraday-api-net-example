namespace NPS.ID.PublicApi.Client;

public record DemoOptions
{
    public const string SectionName = "Demo";

    public const string ConfigurationSubscription = "configuration";
    public const string OrderExecutionReportSubscription = "orderExecutionReport";
    public const string PrivateTradeSubscription = "privateTrade";
    public const string ThrottlingLimitsSubscription = "throttlingLimits";

    public static readonly IReadOnlyList<string> AllTradingSubscriptions =
    [
        ConfigurationSubscription,
        OrderExecutionReportSubscription,
        PrivateTradeSubscription,
        ThrottlingLimitsSubscription
    ];

    /// <summary>
    /// When true the worker enters, modifies and sends invalid demo orders. They are real orders on the configured
    /// environment. Default false.
    /// </summary>
    public bool SendOrders { get; set; }

    /// <summary>
    /// Trading subscriptions to make: configuration, orderExecutionReport, privateTrade, throttlingLimits.
    /// Not set (null) = all four. Deliberately no default list here and none in appsettings.json: configuration
    /// binding adds array items to an existing list instead of replacing it.
    /// </summary>
    public List<string> TradingSubscriptions { get; set; }

    /// <summary>
    /// QA mode: with SendOrders=true, send ONLY invalid order entries (quantity below the lot size) to the fixed
    /// portfolio / area / contract below, never the real demo order, modify or the random-portfolio requests.
    /// All of InvalidPortfolioId, InvalidAreaId, InvalidContractId and InvalidClientOrderIdPrefix are required.
    /// </summary>
    public bool InvalidOnly { get; set; }

    public string InvalidPortfolioId { get; set; }
    public long? InvalidAreaId { get; set; }
    public string InvalidContractId { get; set; }

    /// <summary>Client order ids are "&lt;prefix&gt;-&lt;n&gt;" (n = 1..InvalidCount). Must be unique per run.</summary>
    public string InvalidClientOrderIdPrefix { get; set; }

    /// <summary>Quantity (kW in the JSON API) below the lot size. Default 10.</summary>
    public long InvalidQuantity { get; set; } = 10;

    /// <summary>Unit price (cents). Default 100 = 1.00 EUR/MWh, far below the market.</summary>
    public long InvalidUnitPrice { get; set; } = 100;

    /// <summary>Number of invalid orders, one request each, 3 s apart. Default 1, max 5.</summary>
    public int InvalidCount { get; set; } = 1;
}
