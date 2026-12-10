using Google.Protobuf;
using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Connection;
using NPS.ID.PublicApi.BinaryApiClient.Recording;
using NPS.Intraday.Edge.Trading.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Trading;

/// <summary>
/// Client for the binary Trading v2 API.
/// Subscriptions: order execution reports, private trades, throttling limits, configuration.
/// Requests: order entry, modify, deactivate. Every client frame carries a <c>request_id</c> that the
/// server echoes on the resulting TradingAck / first snapshot / error frames.
/// </summary>
public sealed class TradingClient(BinaryApiSettings settings, SsoClient ssoClient, FrameRecorder recorder, LoginCounter? logins = null)
    : WebSocketConnection("TRD", ssoClient, recorder, settings.Reconnect, settings.Trading.Reconnect, logins, settings.Silence)
{
    private static readonly TimeSpan AutoHibeHeartbeatInterval = TimeSpan.FromSeconds(1);

    /// <summary>Latest order state per order, fed by the OER stream (populated after <c>oersub</c>).</summary>
    public OrderCache Orders { get; } = new();

    /// <summary>Latest trading profile of the user (populated after <c>cfgsub</c>).</summary>
    public ConfigurationCache Configuration { get; } = new();

    /// <summary>Raised for every execution report payload, after the order cache is updated (order guard, R-42).</summary>
    public event Action<OrderExecutionReportPayload>? ExecutionReportsReceived;

    /// <summary>Raised for every private trade payload (order guard, R-42).</summary>
    public event Action<PrivateTradePayload>? PrivateTradesReceived;

    /// <summary>Raised for every trading ack with the frame's request id (order guard, R-42, S2).</summary>
    public event Action<string?, TradingAckPayload>? TradingAckReceived;

    // -------------------------------------------------------------------------
    // Connection hooks
    // -------------------------------------------------------------------------

    protected override Uri BuildUri(string sessionId, bool isReconnect)
    {
        var url = string.Format(settings.Trading.Host, sessionId);
        var query = new List<string>();

        if (settings.Trading.AutoHibe) query.Add("autoHibe=true");
        // abortExisting is a recovery aid for unclean disconnects: Trading:AbortExisting on reconnects only, or
        // 'conn trd abortexisting on|once' (R-54; resolved by the base class).
        if (AbortExistingNow) query.Add("abortExisting=true");

        return new Uri(query.Count == 0 ? url : $"{url}?{string.Join("&", query)}");
    }

    protected override bool SupportsAbortExisting => true;

    protected override bool DefaultAbortExisting => settings.Trading.AbortExisting;

    protected override IMessage BuildTokenRefreshFrame(string token) =>
        new ClientFrame { RequestId = NewRequestId(), TokenRefresh = new TokenRefresh { Token = token } };

    protected override IEnumerable<Task> StartConnectionLoops(CancellationToken ct)
    {
        // With autoHibe the server deactivates all orders after 10 s without a client heartbeat.
        if (settings.Trading.AutoHibe)
            yield return AutoHibeHeartbeatLoopAsync(ct);
    }

    private async Task AutoHibeHeartbeatLoopAsync(CancellationToken ct)
    {
        Log("AUTOHIBE", "Enabled — sending client heartbeat every 1s");
        using var timer = new PeriodicTimer(AutoHibeHeartbeatInterval);

        while (await timer.WaitForNextTickAsync(ct))
        {
            if (!IsConnected) return;
            await SendAsync(new ClientFrame { Heartbeat = new Heartbeat() }, ct);
        }
    }

    protected override MessageParser FrameParser => ServerFrame.Parser;

    protected override Google.Protobuf.Reflection.MessageDescriptor ClientFrameDescriptor => ClientFrame.Descriptor;

    protected override Task OnFrameAsync(IMessage frame, CancellationToken ct)
    {
        var serverFrame = (ServerFrame)frame;
        var requestId = serverFrame.HasRequestId ? serverFrame.RequestId : null;

        switch (serverFrame.PayloadCase)
        {
            case ServerFrame.PayloadOneofCase.Connected:
            {
                var c = serverFrame.Connected;
                Log("CONNECTED",
                    $"heartbeat_interval_ms={c.HeartbeatIntervalMs} auto_hibe={c.AutoHibe} abort_existing={c.AbortExisting}");
                NoteAccepted();
                ArmSilenceFromHeartbeat(c.HeartbeatIntervalMs);
                break;
            }

            case ServerFrame.PayloadOneofCase.Heartbeat:
                Log("HEARTBEAT", $"received {DateTimeOffset.UtcNow:HH:mm:ss}Z");
                break;

            case ServerFrame.PayloadOneofCase.Error:
                // Non-fatal errors keep the connection open; on fatal ones the server closes the socket
                // and the receive loop exits, triggering the reconnect loop.
                TradingPrinters.PrintError(requestId, serverFrame.Error);
                if (serverFrame.Error.HasMessage) NoteServerText(serverFrame.Error.Message);
                // R-54: another session (abortExisting) or the operator ended this one: reconnect at the normal delay,
                // not at the login-once minimum (textRule in reconnect.wait).
                if (serverFrame.Error.HasCode)
                {
                    switch (serverFrame.Error.Code)
                    {
                        case SessionErrorCode.DisconnectedByOtherSession: NoteServerRule("disconnected-by-other-session"); break;
                        case SessionErrorCode.DisconnectedByOperator: NoteServerRule("disconnected-by-operator"); break;
                    }
                }
                break;

            case ServerFrame.PayloadOneofCase.TradingAck:
                TradingPrinters.PrintTradingAck(requestId, serverFrame.TradingAck);
                TradingAckReceived?.Invoke(requestId, serverFrame.TradingAck);
                break;

            case ServerFrame.PayloadOneofCase.OrderExecutionReport:
                Orders.Apply(serverFrame.OrderExecutionReport);
                TradingPrinters.PrintOrderExecutionReport(requestId, serverFrame.OrderExecutionReport);
                ExecutionReportsReceived?.Invoke(serverFrame.OrderExecutionReport);
                break;

            case ServerFrame.PayloadOneofCase.PrivateTrade:
                TradingPrinters.PrintPrivateTrade(requestId, serverFrame.PrivateTrade);
                PrivateTradesReceived?.Invoke(serverFrame.PrivateTrade);
                break;

            case ServerFrame.PayloadOneofCase.ThrottlingLimit:
                TradingPrinters.PrintThrottlingLimit(serverFrame.ThrottlingLimit);
                break;

            case ServerFrame.PayloadOneofCase.Configuration:
                Configuration.Apply(serverFrame.Configuration);
                TradingPrinters.PrintConfiguration(requestId, serverFrame.Configuration);
                break;

            case ServerFrame.PayloadOneofCase.Statistic:
                Log("STATISTIC", $"rows={serverFrame.Statistic.Statistics.Count} (not subscribed by this example)");
                break;
        }

        return Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // Heartbeat
    // -------------------------------------------------------------------------

    public async Task SendHeartbeatAsync(CancellationToken ct)
    {
        if (await SendAsync(new ClientFrame { Heartbeat = new Heartbeat() }, ct))
            Log("HEARTBEAT", "sent");
    }

    // -------------------------------------------------------------------------
    // Subscriptions
    // -------------------------------------------------------------------------

    public Task SubscribeOrderExecutionReportAsync(int? snapshotSize, CancellationToken ct)
    {
        var sub = new OrderExecutionReportSubscription();
        if (snapshotSize.HasValue) sub.SnapshotSize = snapshotSize.Value;
        return SendSubscribeAsync("OER-SUB", new Subscribe { OrderExecutionReport = sub },
            snapshotSize.HasValue ? $"snapshot_size={snapshotSize}" : "full snapshot", ct);
    }

    public Task UnsubscribeOrderExecutionReportAsync(CancellationToken ct) =>
        SendUnsubscribeAsync("OER-UNSUB", new Unsubscribe { OrderExecutionReport = new OrderExecutionReportSubscription() }, ct);

    public Task SubscribePrivateTradeAsync(int? snapshotSize, CancellationToken ct)
    {
        var sub = new PrivateTradeSubscription();
        if (snapshotSize.HasValue) sub.SnapshotSize = snapshotSize.Value;
        return SendSubscribeAsync("PT-SUB", new Subscribe { PrivateTrade = sub },
            snapshotSize.HasValue ? $"snapshot_size={snapshotSize}" : "full snapshot", ct);
    }

    public Task UnsubscribePrivateTradeAsync(CancellationToken ct) =>
        SendUnsubscribeAsync("PT-UNSUB", new Unsubscribe { PrivateTrade = new PrivateTradeSubscription() }, ct);

    public Task SubscribeThrottlingLimitAsync(CancellationToken ct) =>
        SendSubscribeAsync("TL-SUB", new Subscribe { ThrottlingLimit = new ThrottlingLimitsSubscription() }, "company limits", ct);

    public Task UnsubscribeThrottlingLimitAsync(CancellationToken ct) =>
        SendUnsubscribeAsync("TL-UNSUB", new Unsubscribe { ThrottlingLimit = new ThrottlingLimitsSubscription() }, ct);

    public Task SubscribeConfigurationAsync(CancellationToken ct) =>
        SendSubscribeAsync("CFG-SUB", new Subscribe { Configuration = new ConfigurationSubscription() }, "user profile", ct);

    public Task UnsubscribeConfigurationAsync(CancellationToken ct) =>
        SendUnsubscribeAsync("CFG-UNSUB", new Unsubscribe { Configuration = new ConfigurationSubscription() }, ct);

    private async Task SendSubscribeAsync(string tag, Subscribe subscribe, string description, CancellationToken ct)
    {
        var requestId = NewRequestId();
        if (await SendAsync(new ClientFrame { RequestId = requestId, Subscribe = subscribe }, ct))
            Log(tag, $"request_id={requestId} {description}");
    }

    private async Task SendUnsubscribeAsync(string tag, Unsubscribe unsubscribe, CancellationToken ct)
    {
        var requestId = NewRequestId();
        if (await SendAsync(new ClientFrame { RequestId = requestId, Unsubscribe = unsubscribe }, ct))
            Log(tag, $"request_id={requestId}");
    }

    // -------------------------------------------------------------------------
    // Trading requests
    // -------------------------------------------------------------------------

    /// <param name="batch">A <c>batch</c> entry: the summary line only, per-order lines go to the console (capped), the reply lists the orders itself.</param>
    /// <param name="beforeSend">Called with the new request id just before the frame goes out (the guard registers the request there).</param>
    public async Task<bool> SendOrderEntryAsync(OrderEntry entry, string clientOrderId, CancellationToken ct, Action<string>? beforeSend = null, bool batch = false)
    {
        var description = entry.Orders.Count == 1 && !batch
            ? $"ENTRY market={entry.MarketType} {DescribeOrder(entry.Orders[0])}"
            : $"ENTRY market={entry.MarketType} orders={entry.Orders.Count}" + (entry.HasRejectPartially ? $" reject_partially={entry.RejectPartially}" : "");

        if (await SendTradingRequestAsync(new TradingRequest { Entry = entry }, description, ct, beforeSend) is null) return false;
        Orders.LastEnteredClientOrderId = clientOrderId;
        // Console and console.log only, capped at 20 lines; the command reply lists every order itself, the recording has the frame.
        if (batch)
            foreach (var line in BatchBuilder.ConsoleLines(entry.Orders.Select((o, i) => $"#{i} {DescribeOrder(o)}").ToList()))
                ConsoleIO.Write($"[{LogPrefix}] [{"REQUEST",-11}]   {line}", capture: false);
        return true;
    }

    private static string DescribeOrder(Order order) =>
        $"portfolio={order.PortfolioId} area={order.DeliveryAreaId} " +
        $"contract={string.Join(",", order.ContractIds)} side={order.Side} type={order.Type} qty={order.Quantity} " +
        $"price={order.UnitPrice} tif={order.TimeInForce} state={order.State}" +
        (order.HasExpireTimeMs ? $" expire={Format.Time(order.ExpireTimeMs)}" : "") +
        $" client_order_id=[{order.ClientOrderId}]";

    public async Task<bool> SendModificationAsync(OrderModification modification, CancellationToken ct)
    {
        var description = modification.OpCase switch
        {
            OrderModification.OpOneofCase.Modify => "MODIFY " + string.Join("; ", modification.Modify.Items.Select(i =>
                $"{DescribeRef(i.Ref)} -> contract={i.Payload.ContractId} type={i.Payload.Type} qty={i.Payload.Quantity} " +
                $"price={i.Payload.UnitPrice} tif={i.Payload.TimeInForce}" +
                (i.Payload.HasExpireTimeMs ? $" expire={Format.Time(i.Payload.ExpireTimeMs)}" : ""))),
            OrderModification.OpOneofCase.Deactivate => "DEACTIVATE " + string.Join("; ", modification.Deactivate.Refs.Select(DescribeRef)),
            OrderModification.OpOneofCase.Activate => "ACTIVATE " + string.Join("; ", modification.Activate.Refs.Select(DescribeRef)),
            OrderModification.OpOneofCase.Delete => "DELETE " + string.Join("; ", modification.Delete.Refs.Select(DescribeRef)),
            _ => modification.OpCase.ToString()
        };

        return await SendTradingRequestAsync(new TradingRequest { Modification = modification },
            $"{description} market={modification.MarketType}", ct) is not null;
    }

    /// <summary>Sends the request; returns its request id, or null when nothing went over the wire.</summary>
    private async Task<string?> SendTradingRequestAsync(TradingRequest request, string description, CancellationToken ct, Action<string>? beforeSend = null)
    {
        var requestId = NewRequestId();
        beforeSend?.Invoke(requestId);
        if (request.Entry is { } entry) OrderBuilder.RejectUnstamped(entry); // after beforeSend, which stamps the label
        var sent = await SendAsync(new ClientFrame { RequestId = requestId, TradingRequest = request }, ct);
        if (sent) Log("REQUEST", $"request_id={requestId} {description}");
        return sent ? requestId : null;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static string NewRequestId() => Guid.NewGuid().ToString();

    private static string DescribeRef(OrderRef r) =>
        (r.IdCase == OrderRef.IdOneofCase.OrderId ? $"order_id={r.OrderId}" : $"client_order_id={r.ClientOrderId}") +
        $" portfolio={r.PortfolioId}" + (r.HasRevision ? $" rev={r.Revision}" : "");
}
