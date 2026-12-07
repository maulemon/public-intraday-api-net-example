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
}
