using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Pmd;
using NPS.ID.PublicApi.BinaryApiClient.Recording;
using NPS.Intraday.Edge.Trading.V2;
using PmdContract = NPS.Intraday.Edge.PMD.V2.Contract;
using PmdContractState = NPS.Intraday.Edge.PMD.V2.ContractState;
using PmdMarketType = NPS.Intraday.Edge.PMD.V2.MarketType;

namespace NPS.ID.PublicApi.BinaryApiClient.Trading;

/// <summary>
/// Order guard for unattended trading (R-42, D-S5-1). Checks every <c>order</c> and <c>modify</c> before it is sent,
/// tracks which orders this process entered (never other users' orders, NPQ22), cleans them up, and trips on a fill.
/// Off by default; when off nothing here changes the client's behaviour.
/// <list type="bullet">
/// <item><c>guard.order-allowed</c> / <c>guard.order-refused</c>: every check (conn ALL)</item>
/// <item><c>guard.tripped</c> <c>{reason}</c>: a private trade or fill on one of our orders, <c>trading trip</c>, or <c>control/STOP</c></item>
/// <item><c>guard.cleanup</c> <c>{deactivated, stillActive}</c>: our active orders deactivated</item>
/// </list>
/// </summary>
public sealed class OrderGuard
{
    private readonly TradingGuardSettings _settings;
    private readonly string _tradingHost;
    private readonly TradingClient _trading;
    private readonly PmdClient _pmd;
    private readonly FrameRecorder _recorder;

    private readonly Lock _lock = new();
    private readonly HashSet<string> _ourClientOrderIds = [];
    private readonly HashSet<(MarketType, long)> _ourOrderIds = [];
    private readonly Dictionary<string, PendingEntry> _pending = new();
    private readonly SemaphoreSlim _cleanupGate = new(1, 1);
    private int _entries, _modifies;
    private volatile string? _trippedReason;

    private sealed record PendingEntry(MarketType Market, string Portfolio, DateTime SentAt);

    public OrderGuard(TradingGuardSettings settings, string tradingHost, TradingClient trading, PmdClient pmd, FrameRecorder recorder)
    {
        _settings = settings;
        _tradingHost = tradingHost;
        _trading = trading;
        _pmd = pmd;
        _recorder = recorder;
        if (!settings.Enabled) return;
        trading.ExecutionReportsReceived += OnExecutionReports;
        trading.PrivateTradesReceived += OnPrivateTrades;
        trading.TradingAckReceived += OnTradingAck;
    }

    public bool Enabled => _settings.Enabled;
    public bool Tripped => _trippedReason is not null;

    /// <summary>Order entries sent by this process (the scenario runner cleans up when a scenario sent one).</summary>
    public int Entries => Volatile.Read(ref _entries);

    /// <summary>For <c>status</c>.</summary>
    public object Status()
    {
        var active = ActiveCount();
        return new
        {
            enabled = Enabled,
            tripped = Tripped,
            trippedReason = _trippedReason,
            active,
            entries = Entries,
            modifies = Volatile.Read(ref _modifies),
            limits = Enabled ? new { _settings.MaxActiveOrders, _settings.MaxEntriesPerRun, _settings.MaxModifiesPerRun } : null,
        };
    }

    // -------------------------------------------------------------------------
    // Checks
    // -------------------------------------------------------------------------

    /// <summary>Checks an order entry; throws <see cref="CommandException"/> when refused. No-op when disabled.</summary>
    public void CheckEntry(OrderEntry entry)
    {
        if (!Enabled) return;
        var o = entry.Orders.Count == 1 ? entry.Orders[0] : throw Refuse("order", "quantity", "exactly one order per entry");
        var request = new GuardRequest("order", entry.MarketType, o.DeliveryAreaId, o.ContractIds.FirstOrDefault(), o.Side,
            o.UnitPrice, o.Quantity, o.TimeInForce, o.HasExpireTimeMs ? o.ExpireTimeMs : null, o.PortfolioId);
        Check(request, ours: true);
    }

    /// <summary>Checks a modify of a cached order (the new price/quantity); throws when refused. No-op when disabled.</summary>
    public void CheckModify(OrderModification modification)
    {
        if (!Enabled) return;
        foreach (var item in modification.Modify.Items)
        {
            var oer = _trading.Orders.All.FirstOrDefault(x => x.OrderId == item.Ref.OrderId && x.MarketType == modification.MarketType);
            var p = item.Payload;
            var request = new GuardRequest("modify", modification.MarketType, oer?.DeliveryAreaId ?? 0, p.HasContractId ? p.ContractId : oer?.ContractId ?? 0,
                oer?.Side ?? OrderSide.Unspecified, p.UnitPrice, p.Quantity, p.TimeInForce, p.HasExpireTimeMs ? p.ExpireTimeMs : null,
                item.Ref.PortfolioId, item.Ref.OrderId);
            Check(request, ours: oer is not null && IsOurs(oer));
        }
    }

    /// <summary><c>badorder</c> / <c>badmodify</c> are refused while the guard is on.</summary>
    public void CheckBadRequest(string cmd)
    {
        if (!Enabled) return;
        throw Refuse(cmd, "bad-request", "deliberately invalid requests are refused while the guard is on");
    }

    private void Check(GuardRequest r, bool ours)
    {
        var (known, bid, ask) = _pmd.LocalView.Best(r.Area, ToPmd(r.Market), r.ContractId);
        var context = new GuardContext(_tradingHost, DateTimeOffset.UtcNow, _pmd.Contracts.Get(r.ContractId), known, bid, ask,
            OwnOppositePrices(r), ActiveCount(), Entries, Volatile.Read(ref _modifies), Tripped, ours);
        var verdict = GuardRules.Evaluate(r, _settings, context);
        var data = EventData(r, context, verdict);
        if (verdict.Allowed)
        {
            _recorder.RecordControl(FrameRecorder.AllConnections, "guard.order-allowed", null, data);
            return;
        }
        _recorder.RecordControl(FrameRecorder.AllConnections, "guard.order-refused", null, data);
        throw new CommandException($"guard refused {r.Cmd}: {verdict.Rule} ({verdict.Detail})");
    }

    private CommandException Refuse(string cmd, string rule, string detail)
    {
        _recorder.RecordControl(FrameRecorder.AllConnections, "guard.order-refused", null, new { cmd, rule, detail });
        return new CommandException($"guard refused {cmd}: {rule} ({detail})");
    }

    private static Dictionary<string, object?> EventData(GuardRequest r, GuardContext c, GuardVerdict v)
    {
        var data = new Dictionary<string, object?>
        {
            ["cmd"] = r.Cmd,
            ["market"] = GuardRules.MarketName(r.Market),
            ["area"] = r.Area,
            ["contract"] = r.ContractId,
            ["side"] = r.Side == OrderSide.Buy ? "BUY" : r.Side == OrderSide.Sell ? "SELL" : "UNSPECIFIED",
            ["price"] = r.Price,
            ["qty"] = r.Quantity,
            ["expireMin"] = r.ExpireTimeMs is { } e ? Math.Round((DateTimeOffset.FromUnixTimeMilliseconds(e) - c.Now).TotalMinutes, 1) : null,
            ["bestBid"] = c.BestBid,
            ["bestAsk"] = c.BestAsk,
            ["rule"] = v.Rule,
        };
        if (r.OrderId is { } id) data["orderId"] = id;
        if (!v.Allowed) data["detail"] = v.Detail;
        return data;
    }

    private IReadOnlyList<long> OwnOppositePrices(GuardRequest r) =>
        OurActive().Where(o => o.ContractId == r.ContractId && o.OrderId != r.OrderId && o.Side != r.Side && o.Side != OrderSide.Unspecified)
            .Select(o => o.UnitPrice).ToList();

    // -------------------------------------------------------------------------
    // Ownership and counters
    // -------------------------------------------------------------------------

    /// <summary>An order entry was sent: its client_order_id is ours from now on.</summary>
    public void EntrySent(OrderEntry entry, string clientOrderId)
    {
        if (!Enabled) return;
        Interlocked.Increment(ref _entries);
        lock (_lock)
        {
            _ourClientOrderIds.Add(clientOrderId);
            _pending[clientOrderId] = new PendingEntry(entry.MarketType, entry.Orders[0].PortfolioId, DateTime.UtcNow);
        }
    }

    public void ModifySent()
    {
        if (Enabled) Interlocked.Increment(ref _modifies);
    }

    /// <summary>Ours = our client_order_id, or a successor (original/previous order id) of one of our orders.</summary>
    private bool IsOurs(OrderExecutionReport r)
    {
        lock (_lock)
        {
            if (_ourOrderIds.Contains((r.MarketType, r.OrderId))) return true;
            var ours = (!string.IsNullOrEmpty(r.ClientOrderId) && _ourClientOrderIds.Contains(r.ClientOrderId))
                       || _ourOrderIds.Contains((r.MarketType, r.OriginalOrderId))
                       || (r.HasPreviousOrderId && _ourOrderIds.Contains((r.MarketType, r.PreviousOrderId)));
            if (ours) _ourOrderIds.Add((r.MarketType, r.OrderId));
            return ours;
        }
    }

    private List<OrderExecutionReport> OurActive()
    {
        var result = new List<OrderExecutionReport>();
        foreach (var o in _trading.Orders.All)
            if (o.State == OrderState.Acti && IsOurs(o)) result.Add(o);
        return result;
    }

    private int ActiveCount()
    {
        if (!Enabled) return 0;
        int pending;
        lock (_lock) pending = _pending.Count;
        return OurActive().Count + pending;
    }

    private void OnExecutionReports(OrderExecutionReportPayload payload)
    {
        foreach (var r in payload.OrderExecutionReports)
        {
            if (!IsOurs(r)) continue;
            lock (_lock) _pending.Remove(r.ClientOrderId);
            var fill = r.Action is OrderAction.PartialExecution or OrderAction.FullExecution
                       || (r.HasRemainingQuantity && r.RemainingQuantity < r.Quantity);
            if (fill) Trip($"fill on our order {r.OrderId} ({r.Action})");
        }
    }

    private void OnPrivateTrades(PrivateTradePayload payload)
    {
        foreach (var t in payload.PrivateTrades)
        foreach (var leg in t.Legs)
        {
            bool ours;
            lock (_lock)
                ours = (leg.HasRefOrderId && _ourOrderIds.Contains((t.MarketType, leg.RefOrderId)))
                       || (leg.HasClientOrderId && _ourClientOrderIds.Contains(leg.ClientOrderId));
            if (ours) Trip($"private trade {t.TradeId} on our order {leg.RefOrderId}");
        }
    }

    private void OnTradingAck(TradingAckPayload ack)
    {
        foreach (var a in ack.Acks.Where(a => a.State == OrderAckState.Rejected && a.HasClientOrderId))
            lock (_lock) _pending.Remove(a.ClientOrderId);
    }

    // -------------------------------------------------------------------------
    // Trip and cleanup
    // -------------------------------------------------------------------------

    /// <summary>Trips once: records <c>guard.tripped</c>, refuses all further orders, runs a cleanup in the background.</summary>
    public bool Trip(string reason)
    {
        if (!Enabled) return false;
        lock (_lock)
        {
            if (_trippedReason is not null) return false;
            _trippedReason = reason;
        }
        _recorder.RecordControl(FrameRecorder.AllConnections, "guard.tripped", null, new { reason });
        ConsoleIO.WriteError($"[GUARD] tripped: {reason} — cleaning up; no further orders until restart");
        _ = Task.Run(() => CleanupAsync("trip"));
        return true;
    }

    /// <summary>
    /// Deactivates all our active orders (and entries not yet reported, by client_order_id), waits up to 10 s for
    /// them to become inactive, records <c>guard.cleanup</c>. Never touches other users' orders.
    /// </summary>
    public async Task<object> CleanupAsync(string trigger)
    {
        if (!Enabled) return new { skipped = "guard disabled" };
        await _cleanupGate.WaitAsync();
        try
        {
            var active = OurActive();
            List<(string ClientOrderId, PendingEntry Entry)> pending;
            lock (_lock) pending = _pending.Select(p => (p.Key, p.Value)).ToList();

            var deactivated = new List<string>();
            foreach (var o in active)
            {
                var m = new OrderModification
                {
                    MarketType = o.MarketType,
                    Deactivate = new Deactivate { Refs = { new OrderRef { OrderId = o.OrderId, PortfolioId = o.PortfolioId } } },
                };
                if (await _trading.SendModificationAsync(m, CancellationToken.None)) deactivated.Add(o.OrderId.ToString());
            }
            foreach (var (clientOrderId, entry) in pending)
            {
                var m = new OrderModification
                {
                    MarketType = entry.Market,
                    Deactivate = new Deactivate { Refs = { new OrderRef { ClientOrderId = clientOrderId, PortfolioId = entry.Portfolio } } },
                };
                if (await _trading.SendModificationAsync(m, CancellationToken.None)) deactivated.Add(clientOrderId);
            }

            var deadline = DateTime.UtcNow.AddSeconds(10);
            List<string> stillActive;
            while (true)
            {
                stillActive = OurActive().Select(o => o.OrderId.ToString()).ToList();
                lock (_lock) stillActive.AddRange(_pending.Keys);
                if (stillActive.Count == 0 || DateTime.UtcNow >= deadline) break;
                await Task.Delay(200);
            }

            var result = new { trigger, deactivated, stillActive };
            _recorder.RecordControl(FrameRecorder.AllConnections, "guard.cleanup", null, result);
            ConsoleIO.Write($"[GUARD] cleanup ({trigger}): deactivated [{string.Join(", ", deactivated)}], still active [{string.Join(", ", stillActive)}]");
            return result;
        }
        finally
        {
            _cleanupGate.Release();
        }
    }

    private static PmdMarketType ToPmd(MarketType m) => m switch
    {
        MarketType.Local => PmdMarketType.Local,
        MarketType.Xbid => PmdMarketType.Xbid,
        _ => PmdMarketType.None,
    };
}
