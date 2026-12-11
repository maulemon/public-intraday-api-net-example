using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Extend;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nordpool.ID.PublicApi.v1;
using Nordpool.ID.PublicApi.v1.Contract;
using Nordpool.ID.PublicApi.v1.Order;
using Nordpool.ID.PublicApi.v1.Order.Request;
using Nordpool.ID.PublicApi.v1.Statistic;
using Nordpool.ID.PublicApi.v1.Throttling;
using NPS.ID.PublicApi.Client.Connection.Clients;
using NPS.ID.PublicApi.Client.Connection.Enums;
using NPS.ID.PublicApi.Client.Connection.Options;
using NPS.ID.PublicApi.Client.Connection.Storage;
using NPS.ID.PublicApi.Client.Connection.Subscriptions;
using NPS.ID.PublicApi.Client.Connection.Subscriptions.Helpers;
using NPS.ID.PublicApi.Client.Connection.Subscriptions.Requests;
using NPS.ID.PublicApi.Client.Recording;
using NPS.ID.PublicApi.Client.Security.Options;

namespace NPS.ID.PublicApi.Client;

public class ApplicationWorker
{
    private readonly ILogger<ApplicationWorker> _logger;
    private readonly DemoOptions _demoOptions;
    private readonly EndpointsOptions _endpointsOptions;
    private readonly SessionRecorder _recorder;

    private IClient _marketDataClient;
    private IClient _tradingClient;
    private readonly object _stopLock = new();
    private Task _stopTask;

    private readonly JsonSerializerOptions _settings = new()
    {
        Converters =
        {
            new JsonStringEnumConverter()
        }
    };

    private const string Version = "v1";
    private const int DemoArea = 3; // 3 = Finland
    private static readonly IEnumerable<int> AdditionalAreas = [5, 6, 7, 10, 15];
    
    private readonly string _clientId = $"{Guid.NewGuid()}-dotnet-demo-client";

    private readonly StompClientFactory _clientFactory;
    private readonly SubscribeRequestBuilder _subscribeRequestBuilder;

    private readonly CancellationTokenSource _cancellationTokenSource;

    private readonly MemoryCacheProxy _memoryCacheProxy = new();

    public ApplicationWorker(
        ILogger<ApplicationWorker> logger,
        IOptions<CredentialsOptions> credentialsOptions,
        IOptions<DemoOptions> demoOptions,
        IOptions<EndpointsOptions> endpointsOptions,
        SessionRecorder recorder,
        StompClientFactory clientFactory)
    {
        _logger = logger;
        _demoOptions = demoOptions.Value;
        _endpointsOptions = endpointsOptions.Value;
        _recorder = recorder;
        _cancellationTokenSource = new CancellationTokenSource();
        _clientFactory = clientFactory;
        _subscribeRequestBuilder = SubscribeRequestBuilder.CreateBuilder(credentialsOptions.Value.UserName, Version);

        // Ctrl+C: disconnect cleanly first (STOMP DISCONNECT with receipt), only then cancel and exit
        Console.CancelKeyPress += (_, eArgs) =>
        {
            eArgs.Cancel = true;
            StopBlocking();
            _cancellationTokenSource.Cancel();
            Environment.Exit(0);
        };

        // Process termination (SIGTERM, console close, Environment.Exit): same clean disconnect, once
        AppDomain.CurrentDomain.ProcessExit += (_, _) => StopBlocking();
    }

    public async Task RunAsync()
    {
        var useMarketData = _endpointsOptions.MarketData?.Enabled == true;
        var useTrading = _endpointsOptions.Trading?.Enabled == true;
        if (!useMarketData && !useTrading)
        {
            _logger.LogError("Both Endpoints:MarketData:Enabled and Endpoints:Trading:Enabled are false. Enable at least one.");
            return;
        }

        var tradingSubscriptions = ResolveTradingSubscriptions();
        if (tradingSubscriptions is null)
        {
            return;
        }

        StartRecording(useMarketData, useTrading, tradingSubscriptions);

        _marketDataClient = useMarketData
            ? await _clientFactory.CreateAsync(WebSocketClientTarget.MARKET_DATA, _clientId, _cancellationTokenSource.Token)
            : null;
        _tradingClient = useTrading
            ? await _clientFactory.CreateAsync(WebSocketClientTarget.TRADING, _clientId, _cancellationTokenSource.Token)
            : null;

        var marketDataClient = _marketDataClient;
        var tradingClient = _tradingClient;

        // Delivery areas
        if (marketDataClient is not null)
            await SubscribeDeliveryAreasAsync(marketDataClient, _cancellationTokenSource.Token);

        // Configurations
        if (tradingClient is not null && tradingSubscriptions.Contains(DemoOptions.ConfigurationSubscription))
            await SubscribeConfigurationsAsync(tradingClient, _cancellationTokenSource.Token);

        // Order execution report
        if (tradingClient is not null && tradingSubscriptions.Contains(DemoOptions.OrderExecutionReportSubscription))
            await SubscribeOrderExecutionReportAsync(tradingClient,
                PublishingMode.STREAMING,
                _cancellationTokenSource.Token);

        if (marketDataClient is not null)
        {
            // Contracts
            await SubscribeContractsAsync(marketDataClient, PublishingMode.CONFLATED,
                _cancellationTokenSource.Token);

            // Local views 
            await SubscribeLocalViewsAsync(marketDataClient, PublishingMode.STREAMING,
                _cancellationTokenSource.Token);
        }

        // Private trades
        if (tradingClient is not null && tradingSubscriptions.Contains(DemoOptions.PrivateTradeSubscription))
            await SubscribePrivateTradesAsync(tradingClient, PublishingMode.STREAMING,
                _cancellationTokenSource.Token);

        if (marketDataClient is not null)
        {
            // Tickers 
            await SubscribeTickersAsync(marketDataClient, PublishingMode.CONFLATED,
                _cancellationTokenSource.Token);

            // MyTickers 
            await SubscribeMyTickersAsync(marketDataClient, PublishingMode.CONFLATED,
                _cancellationTokenSource.Token);

            // Public statistics 
            await SubscribePublicStatisticsAsync(marketDataClient, PublishingMode.CONFLATED,
                _cancellationTokenSource.Token);
        }

        // Company throttling limits
        if (tradingClient is not null && tradingSubscriptions.Contains(DemoOptions.ThrottlingLimitsSubscription))
            await SubscribeCompanyThrottlingLimitsAsync(tradingClient,
                PublishingMode.CONFLATED,
                _cancellationTokenSource.Token);

        if (marketDataClient is not null)
        {
            // Capacities 
            await SubscribeCapacitiesAsync(marketDataClient, PublishingMode.CONFLATED,
                _cancellationTokenSource.Token);
            // AtcCapacities 
            await SubscribeAtcCapacitiesAsync(marketDataClient, PublishingMode.CONFLATED,
                _cancellationTokenSource.Token);
        }

        if (!_demoOptions.SendOrders)
        {
            _logger.LogInformation("Demo orders disabled (Demo:SendOrders=false)");
        }
        else if (_demoOptions.InvalidOnly)
        {
            if (tradingClient is null)
            {
                _logger.LogWarning("Demo:InvalidOnly=true but trading is disabled. Nothing sent.");
            }
            else
            {
                // Wait for the configuration snapshot / login to settle
                Thread.Sleep(5000);
                await SendInvalidOnlyOrdersAsync(tradingClient, _cancellationTokenSource.Token);
            }
        }
        else if (tradingClient is null || marketDataClient is null)
        {
            // Example orders need contracts (market data) and configuration (trading)
            _logger.LogWarning("Demo:SendOrders=true but market data or trading is disabled. Demo orders skipped.");
        }
        else
        {
            // Order 
            // We wait some time in hope to get some example contracts and configurations that are needed for preparing example order request
            Thread.Sleep(5000);
            await SendOrderEntryRequestAsync(tradingClient, 
                _cancellationTokenSource.Token);
            // Wait before order modification
            Thread.Sleep(5000);
            await SendOrderModificationRequestAsync(tradingClient,
                _cancellationTokenSource.Token);
            
            // Wait before invalid order request
            Thread.Sleep(5000);
            await SendInvalidOrderEntryRequestAsync(tradingClient,
                _cancellationTokenSource.Token);
            // Wait before invalid order modification request
            Thread.Sleep(5000);
            await SendInvalidOrderModificationRequestAsync(tradingClient,
                _cancellationTokenSource.Token);
        }

        _cancellationTokenSource.Token.WaitHandle.WaitOne();
    }

    /// <summary>
    /// Disconnects every open connection once (STOMP DISCONNECT with receipt, up to 2 s each, then WebSocket close).
    /// Further calls return the same task. Records client.stopping and client.stopped.
    /// </summary>
    private Task StopAsync()
    {
        lock (_stopLock)
        {
            return _stopTask ??= StopCoreAsync();
        }
    }

    // CancelKeyPress and ProcessExit handlers are synchronous: they must wait for the disconnect to finish.
#pragma warning disable VSTHRD002
    private void StopBlocking() => StopAsync().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002

    private async Task StopCoreAsync()
    {
        var clients = new[] { _marketDataClient, _tradingClient }.Where(client => client is not null).ToList();
        _recorder.CtlAll("client.stopping", new { connections = clients.Select(c => c.ClientTarget.ToString()).ToArray() });

        var disconnections = clients.Select(async client =>
        {
            try
            {
                await client.DisconnectAsync(CancellationToken.None);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "[{ClientTarget}] Disconnect failed", client.ClientTarget);
            }
        }).ToArray();
        await Task.WhenAny(Task.WhenAll(disconnections), Task.Delay(TimeSpan.FromSeconds(6)));

        _recorder.CtlAll("client.stopped", new
        {
            receipts = clients.ToDictionary(c => c.ClientTarget.ToString(), c => c.DisconnectReceiptReceived)
        });
        _logger.LogInformation("Client stopped. DISCONNECT receipts: {Receipts}",
            string.Join(", ", clients.Select(c => $"{c.ClientTarget}={c.DisconnectReceiptReceived?.ToString() ?? "n/a"}")));
    }

    private static readonly string[] MarketDataSubscriptions =
    [
        "deliveryAreas", "contracts", $"localView:{DemoArea}", "ticker", "myTicker", $"publicStatistics:{DemoArea}",
        $"capacities:{DemoArea}", $"atcCapacities:{DemoArea}"
    ];

    private void StartRecording(bool useMarketData, bool useTrading, HashSet<string> tradingSubscriptions)
    {
        JsonObject Endpoint(WebSocketOptions options, bool enabled) => new()
        {
            ["enabled"] = enabled,
            ["host"] = options?.Host,
            ["port"] = options?.SslPort,
            ["tls"] = options?.UseTls
        };

        _recorder.Start(new JsonObject
        {
            ["endpoints"] = new JsonObject
            {
                ["trading"] = Endpoint(_endpointsOptions.Trading, useTrading),
                ["marketData"] = Endpoint(_endpointsOptions.MarketData, useMarketData)
            },
            ["tradingSubscriptions"] = useTrading ? new JsonArray(tradingSubscriptions.Select(s => (JsonNode)s).ToArray()) : new JsonArray(),
            ["marketDataSubscriptions"] = useMarketData ? new JsonArray(MarketDataSubscriptions.Select(s => (JsonNode)s).ToArray()) : new JsonArray(),
            ["demoSendOrders"] = _demoOptions.SendOrders
        });
    }

    /// <summary>The trading subscriptions to make, or null (after logging an error) when a configured name is unknown.</summary>
    private HashSet<string> ResolveTradingSubscriptions()
    {
        var configured = _demoOptions.TradingSubscriptions;
        if (configured is null)
        {
            return [.. DemoOptions.AllTradingSubscriptions];
        }

        var resolved = new HashSet<string>();
        var unknown = new List<string>();
        foreach (var name in configured)
        {
            var known = DemoOptions.AllTradingSubscriptions
                .FirstOrDefault(s => string.Equals(s, name, StringComparison.OrdinalIgnoreCase));
            if (known is null)
            {
                unknown.Add(name);
            }
            else
            {
                resolved.Add(known);
            }
        }

        if (unknown.Count > 0)
        {
            _logger.LogError("Unknown Demo:TradingSubscriptions value(s): {Unknown}. Allowed: {Allowed}",
                string.Join(", ", unknown), string.Join(", ", DemoOptions.AllTradingSubscriptions));
            return null;
        }

        return resolved;
    }

    private async Task SubscribeDeliveryAreasAsync(IClient client,
        CancellationToken cancellationToken)
    {
        var deliveryAreasRequest = _subscribeRequestBuilder.CreateDeliveryAreas();
        var subscription = await client.SubscribeAsync<DeliveryAreaRow>(deliveryAreasRequest, cancellationToken);
        ReadSubscriptionChannel(client.ClientTarget, subscription, cancellationToken);
    }

    private async Task SubscribeConfigurationsAsync(IClient client, CancellationToken cancellationToken)
    {
        var configurationsSubscription = _subscribeRequestBuilder.CreateConfiguration();
        var subscription = await client.SubscribeAsync<ConfigurationRow>(configurationsSubscription, cancellationToken);
        ReadSubscriptionChannel(client.ClientTarget, subscription, cancellationToken,
            configurations => LogMarketConfiguration(client.ClientTarget, configurations));
    }

    private void LogMarketConfiguration(WebSocketClientTarget clientTarget,
        IEnumerable<ConfigurationRow> configurations)
    {
        foreach (var configuration in configurations)
        {
            if (configuration.MarketConfiguration is null || configuration.MarketConfiguration.Count == 0)
            {
                _logger.LogInformation("[{clientTarget}] No market configuration received.", clientTarget);
                continue;
            }

            foreach (var (marketType, marketConfiguration) in configuration.MarketConfiguration)
            {
                _logger.LogInformation(
                    "[{clientTarget}] Market configuration for {MarketType}: tick size {TickSize}, lot size {LotSize}.",
                    clientTarget, marketType, marketConfiguration?.TickSize, marketConfiguration?.LotSize);
            }
        }
    }

    private async Task SubscribeOrderExecutionReportAsync(IClient client, PublishingMode publishingMode,
        CancellationToken cancellationToken)
    {
        var orderExecutionReportSubscription = _subscribeRequestBuilder.CreateOrderExecutionReport(publishingMode);
        var subscription =
            await client.SubscribeAsync<OrderExecutionReport>(orderExecutionReportSubscription, cancellationToken);
        ReadSubscriptionChannel(client.ClientTarget, subscription, cancellationToken);
    }

    private async Task SubscribeContractsAsync(IClient client, PublishingMode publishingMode,
        CancellationToken cancellationToken)
    {
        var contractsSubscription = _subscribeRequestBuilder.CreateContracts(publishingMode);
        var subscription = await client.SubscribeAsync<ContractRow>(contractsSubscription, cancellationToken);
        ReadSubscriptionChannel(client.ClientTarget, subscription, cancellationToken);
    }

    private async Task SubscribeLocalViewsAsync(IClient client, PublishingMode publishingMode,
        CancellationToken cancellationToken)
    {
        var localViewsSubscription = _subscribeRequestBuilder.CreateLocalViews(publishingMode, DemoArea);
        var subscription = await client.SubscribeAsync<LocalViewRow>(localViewsSubscription, cancellationToken);
        ReadSubscriptionChannel(client.ClientTarget, subscription, cancellationToken);
    }

    private async Task SubscribePrivateTradesAsync(IClient client, PublishingMode publishingMode,
        CancellationToken cancellationToken)
    {
        var privateTradesSubscription = _subscribeRequestBuilder.CreatePrivateTrades(publishingMode);
        var subscription = await client.SubscribeAsync<PrivateTradeRow>(privateTradesSubscription, cancellationToken);
        ReadSubscriptionChannel(client.ClientTarget, subscription, cancellationToken);
    }

    private async Task SubscribeTickersAsync(IClient client, PublishingMode publishingMode,
        CancellationToken cancellationToken)
    {
        var tickersSubscription = _subscribeRequestBuilder.CreateTicker(publishingMode);
        var subscription = await client.SubscribeAsync<PublicTradeRow>(tickersSubscription, cancellationToken);
        ReadSubscriptionChannel(client.ClientTarget, subscription, cancellationToken);
    }

    private async Task SubscribeMyTickersAsync(IClient client, PublishingMode publishingMode,
        CancellationToken cancellationToken)
    {
        var myTickersSubscription = _subscribeRequestBuilder.CreateMyTicker(publishingMode);
        var subscription = await client.SubscribeAsync<PublicTradeRow>(myTickersSubscription, cancellationToken);
        ReadSubscriptionChannel(client.ClientTarget, subscription, cancellationToken);
    }

    private async Task SubscribePublicStatisticsAsync(IClient client, PublishingMode publishingMode,
        CancellationToken cancellationToken)
    {
        var publicStatisticsSubscription = _subscribeRequestBuilder.CreatePublicStatistics(publishingMode, DemoArea);
        var subscription =
            await client.SubscribeAsync<PublicStatisticRow>(publicStatisticsSubscription, cancellationToken);
        ReadSubscriptionChannel(client.ClientTarget, subscription, cancellationToken);
    }

    private async Task SubscribeCompanyThrottlingLimitsAsync(IClient client, PublishingMode publishingMode,
        CancellationToken cancellationToken)
    {
        var companyThrottlingLimitsSubscription = _subscribeRequestBuilder.CreateCompanyThrottlingLimits(publishingMode);
        var subscription =
            await client.SubscribeAsync<CompanyThrottlingLimitMessage>(companyThrottlingLimitsSubscription, cancellationToken);
        ReadSubscriptionChannel(client.ClientTarget, subscription, cancellationToken);
        
        // Set automatic unsubscription of throttling limit topic after 10s
        _ = Task.Run(async () =>
        {
            await Task.Delay(10000, cancellationToken);
            await client.UnsubscribeAsync(subscription.Id, cancellationToken);
        }, cancellationToken);
    }

    private async Task SubscribeCapacitiesAsync(IClient client, PublishingMode publishingMode,
        CancellationToken cancellationToken)
    {
        var contractsSubscription = _subscribeRequestBuilder.CreateCapacities(publishingMode, DemoArea);
        var subscription = await client.SubscribeAsync<CapacityRow>(contractsSubscription, cancellationToken);
        ReadSubscriptionChannel(client.ClientTarget, subscription, cancellationToken);
    }
    
    private async Task SubscribeAtcCapacitiesAsync(IClient client, PublishingMode publishingMode,
        CancellationToken cancellationToken)
    {
        var contractsSubscription = _subscribeRequestBuilder.CreateAtcCapacities(publishingMode, DemoArea, AdditionalAreas);
        var subscription = await client.SubscribeAsync<AtcCapacityRow>(contractsSubscription, cancellationToken);
        ReadSubscriptionChannel(client.ClientTarget, subscription, cancellationToken);
    }

    private async Task SendOrderEntryRequestAsync(IClient client, CancellationToken cancellationToken)
    {
        var exampleData = GetExampleContractPortfolioAndArea(client);
        if (exampleData is null)
        {
            return;
        }

        var orderRequest = new OrderEntryRequest
        {
            RequestId = Guid.NewGuid().ToString(),
            RejectPartially = false,
            Orders =
            [
                new OrderEntry
                {
                    Text = "New order",
                    ClientOrderId = Guid.NewGuid().ToString(),
                    PortfolioId = exampleData.Value.PortfolioId,
                    Side = OrderSide.SELL,
                    ContractIds = [exampleData.Value.ContractId],
                    OrderType = OrderType.LIMIT,
                    Quantity = 3000,
                    State = OrderState.ACTI,
                    UnitPrice = 2500,
                    TimeInForce = TimeInForce.GFS,
                    DeliveryAreaId = exampleData.Value.AreaId,
                    ExecutionRestriction = ExecutionRestriction.NON,
                    ExpireTime = DateTimeOffset.Now.AddHours(6)
                }
            ]
        };

        // Store created order in simple cache storage for order modification request
        _memoryCacheProxy.SetCache([orderRequest]);

        _logger.LogInformation("[{clientTarget}] Attempting to send correct order request.", client.ClientTarget);
        await client.SendAsync(orderRequest, DestinationHelper.ComposeDestination(Version,"orderEntryRequest"), cancellationToken);
    }

    private async Task SendOrderModificationRequestAsync(IClient client, CancellationToken cancellationToken)
    {
        // Get last created order for update purpose
        var lastOrder = _memoryCacheProxy.GetFromCache<OrderEntryRequest>()
            .LastOrDefault();
        if (lastOrder is null)
        {
            _logger.LogInformation("[{clientTarget}] No valid order to be used for order modification has been found!",
                client.ClientTarget);
            return;
        }
        var lastOrderEntry = lastOrder!.Orders.Single();

        // Get last order execution report response for above order request (OrderId required for order modification request)
        var lastOrderExecutionReport = _memoryCacheProxy.GetFromCache<OrderExecutionReport>()
            .LastOrDefault(oer => oer.Orders.Count == 1 && oer.Orders.Single().ClientOrderId == lastOrder.Orders.Single().ClientOrderId);
        if (lastOrderExecutionReport is null || lastOrderExecutionReport.Orders.IsNullOrEmpty())
        {
            _logger.LogInformation("[{clientTarget}] No valid order execution report to be used for order modification has been found!",
                client.ClientTarget);
            return;
        }

        var lastOrderExecutionReportOrderEntry = lastOrderExecutionReport!.Orders.Single();

        var orderModificationRequest = new OrderModificationRequest
        {
            RequestId = Guid.NewGuid().ToString(),
            OrderModificationType = OrderModificationType.DEAC,
            Orders =
            [
                new OrderModification
                {
                    RevisionNo = 0L,
                    OrderId = lastOrderExecutionReportOrderEntry.OrderId,
                    Text = "Modified order",
                    ClientOrderId = lastOrderEntry.ClientOrderId,
                    PortfolioId = lastOrderEntry.PortfolioId,
                    ContractIds = lastOrderEntry.ContractIds,
                    OrderType = lastOrderEntry.OrderType,
                    Quantity = lastOrderEntry.Quantity,
                    UnitPrice = lastOrderEntry.UnitPrice,
                    TimeInForce = lastOrderEntry.TimeInForce,
                    ExecutionRestriction = lastOrderEntry.ExecutionRestriction,
                    ExpireTime = lastOrderEntry.ExpireTime,
                    ClipSize = lastOrderEntry.ClipSize,
                    ClipPriceChange = lastOrderEntry.ClipPriceChange
                }
            ]
        };

        _logger.LogInformation("[{clientTarget}] Attempting to send an correct order modification request.",
            client.ClientTarget);
        await client.SendAsync(orderModificationRequest, DestinationHelper.ComposeDestination(Version,"orderModificationRequest"), cancellationToken);
    }

    private async Task SendInvalidOrderEntryRequestAsync(IClient client,
        CancellationToken cancellationToken)
    {
        var exampleData = GetExampleContractPortfolioAndArea(client);
        if (exampleData is null)
        {
            return;
        }
        
        // Invalid order request - missing order details, detailed error will be logged as a part of order execution report response
        var invalidOrderRequest = new OrderEntryRequest
        {
            RequestId = Guid.NewGuid().ToString(),
            RejectPartially = false,
            Orders =
            [
                new OrderEntry
                {
                    ClientOrderId = Guid.NewGuid().ToString(),
                    PortfolioId = exampleData.Value.PortfolioId
                }
            ]
        };

        _logger.LogInformation("[{clientTarget}] Attempting to send incorrect order request.", client.ClientTarget);
        await client.SendAsync(invalidOrderRequest, DestinationHelper.ComposeDestination(Version,"orderEntryRequest"), cancellationToken);
    }

    /// <summary>
    /// QA mode (Demo:InvalidOnly): order entries with a quantity below the lot size on a fixed portfolio, area and
    /// contract. NP rejects them; nothing can trade. Refuses to send if any fixed value is missing.
    /// </summary>
    private async Task SendInvalidOnlyOrdersAsync(IClient client, CancellationToken cancellationToken)
    {
        var o = _demoOptions;
        if (string.IsNullOrWhiteSpace(o.InvalidPortfolioId) || o.InvalidAreaId is null ||
            string.IsNullOrWhiteSpace(o.InvalidContractId) || string.IsNullOrWhiteSpace(o.InvalidClientOrderIdPrefix))
        {
            _logger.LogError("Demo:InvalidOnly needs InvalidPortfolioId, InvalidAreaId, InvalidContractId and InvalidClientOrderIdPrefix. Nothing sent.");
            return;
        }
        if (o.InvalidQuantity >= 100)
        {
            _logger.LogError("Demo:InvalidQuantity {q} is not below the lot size (100). Nothing sent.", o.InvalidQuantity);
            return;
        }

        var count = Math.Clamp(o.InvalidCount, 1, 5);
        for (var n = 1; n <= count; n++)
        {
            var request = new OrderEntryRequest
            {
                RequestId = Guid.NewGuid().ToString(),
                RejectPartially = false,
                Orders =
                [
                    new OrderEntry
                    {
                        Text = "QA invalid-only",
                        ClientOrderId = $"{o.InvalidClientOrderIdPrefix}-{n}",
                        PortfolioId = o.InvalidPortfolioId,
                        Side = OrderSide.BUY,
                        ContractIds = [o.InvalidContractId],
                        OrderType = OrderType.LIMIT,
                        Quantity = o.InvalidQuantity,
                        State = OrderState.ACTI,
                        UnitPrice = o.InvalidUnitPrice,
                        TimeInForce = TimeInForce.GFS,
                        DeliveryAreaId = o.InvalidAreaId.Value,
                        ExecutionRestriction = ExecutionRestriction.NON
                    }
                ]
            };
            _logger.LogInformation("[{clientTarget}] QA invalid-only order {n}/{count}: clientOrderId {id}, requestId {rid}",
                client.ClientTarget, n, count, request.Orders[0].ClientOrderId, request.RequestId);
            await client.SendAsync(request, DestinationHelper.ComposeDestination(Version, "orderEntryRequest"), cancellationToken);
            if (n < count)
            {
                Thread.Sleep(3000);
            }
        }
    }

    private async Task SendInvalidOrderModificationRequestAsync(IClient client,
        CancellationToken cancellationToken)
    {
        var invalidOrderModificationRequest = new OrderModificationRequest
        {
            RequestId = Guid.NewGuid().ToString(),
            OrderModificationType = OrderModificationType.DEAC,
            Orders =
            [
                new OrderModification
                {
                    ClientOrderId = Guid.NewGuid().ToString()
                }
            ]
        };

        _logger.LogInformation("[{clientTarget}] Attempting to send an incorrect order modification request.",
            client.ClientTarget);
        await client.SendAsync(invalidOrderModificationRequest, DestinationHelper.ComposeDestination(Version,"orderModificationRequest"), cancellationToken);
    }

    private (string ContractId, string PortfolioId, long AreaId)? GetExampleContractPortfolioAndArea(IClient client)
    {
        var exampleContracts = _memoryCacheProxy
            .GetFromCache<ContractRow>()
            .Where(c => c.ProductType != ProductType.CUSTOM_BLOCK && c.DlvryAreaState.Any(s => s.State == ContractState.ACTI))
            .ToList();
        if (exampleContracts.IsNullOrEmpty())
        {
            _logger.LogWarning(
                "[{clientTarget}] No valid contract to be used for order creation has been found in cache!",
                client.ClientTarget);
            return default;
        }

        var exampleRandomContract =  exampleContracts
            .ElementAtOrDefault(Random.Shared.Next(0, exampleContracts.Count));

        var exampleAreas = exampleRandomContract!
            .DlvryAreaState
            .Where(s => s.State == ContractState.ACTI);
        
        var examplePortfolios = _memoryCacheProxy.GetFromCache<ConfigurationRow>()
            .SelectMany(c => c.Portfolios)
            .Where(p => p.Areas.Any(a => exampleAreas.Any(s => s.DlvryAreaId == a.AreaId)))
            .ToList();
        
        var exampleRandomPortfolioForContract = examplePortfolios
            .ElementAtOrDefault(Random.Shared.Next(0, examplePortfolios.Count));
        if (exampleRandomPortfolioForContract is null)
        {
            _logger.LogWarning(
                "[{clientTarget}] No valid portfolio to be used for order creation has been found in cache!.",
                client.ClientTarget);
            return default;
        }

        var deliveryAreaPortfolio = exampleRandomPortfolioForContract.Areas
            .First(a => exampleAreas.Any(s => s.DlvryAreaId == a.AreaId));

        return (exampleRandomContract.ContractId, exampleRandomPortfolioForContract.Id, deliveryAreaPortfolio.AreaId);
    }
    
    private void ReadSubscriptionChannel<TValue>(WebSocketClientTarget clientTarget,
        ISubscription<TValue> subscription, CancellationToken cancellationToken,
        Action<IReadOnlyCollection<TValue>> onMessage = null)
    {
        _ = Task.Run(async () =>
        {
            var channelReader = subscription.OutputChannel;
            while (await channelReader.WaitToReadAsync(cancellationToken))
            {
                if (!channelReader.TryRead(out var message))
                {
                    continue;
                }

                _memoryCacheProxy.SetCache(message.Data.ToList());
                var responseString = JsonSerializer.Serialize(message, _settings);

                // Trimming response content
                responseString = responseString.Length > 250
                    ? responseString[..250] + "..."
                    : responseString;

                _logger.LogInformation(
                    "[{clientTarget}][Frame({SubscriptionId}):Response] {ResponseString}", clientTarget,
                    subscription.Id, responseString);

                onMessage?.Invoke(message.Data);
            }
        }, cancellationToken);
    }
}