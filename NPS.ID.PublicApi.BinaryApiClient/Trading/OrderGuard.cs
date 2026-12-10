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
/// <item><c>guard.order-allowed</c> / <c>guard.order-refused</c>: every check (conn ALL); <c>guard.order-forced</c> instead of allowed for a <c>force</c> command (<c>bypassed</c> = the rule that would have refused, or <c>none</c>; <c>guard: "off"</c> when the guard is off)</item>
/// <item><c>guard.foreign-action</c> (<c>cmd</c> deac / modify / cross) and <c>guard.cross-fill</c> (a fill of a <c>cross</c> order, which does not trip)</item>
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
    private readonly OwnedOrders _owned = new();
    private readonly SemaphoreSlim _cleanupGate = new(1, 1);
    private int _entries, _modifies;
    private volatile string? _trippedReason;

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

    /// <summary>Orders sent by this process, every order of a batch counted (the scenario runner cleans up when a scenario sent one).</summary>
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
    public void CheckEntry(OrderEntry entry, bool force = false)
    {
        if (!Enabled) { RecordForceOff("order", force); return; }
        if (entry.Orders.Count == 0) throw Refuse("order", "quantity", "entry has no orders");
        // Each order is checked as an `order`; the limits count the orders of the batch before it (extra), so one refusal refuses all.
        for (var i = 0; i < entry.Orders.Count; i++)
        {
            var o = entry.Orders[i];
            var request = new GuardRequest("order", entry.MarketType, o.DeliveryAreaId, o.ContractIds.FirstOrDefault(), o.Side,
                o.UnitPrice, o.Quantity, o.TimeInForce, o.HasExpireTimeMs ? o.ExpireTimeMs : null, o.PortfolioId, ClientOrderId: o.ClientOrderId);
            Check(request, ours: true, force, extra: i);
        }
    }

    /// <summary>The configured <c>Guard:Portfolios</c> (the default portfolio of <c>cross</c>).</summary>
    public IReadOnlyList<string> Portfolios => _settings.Portfolios;

    /// <summary>
    /// Checks a <c>cross</c> entry (R5, P2, P4, P6) for <paramref name="target"/>; throws when refused. The test host is checked
    /// even when the guard is off or RequireTestHost is false. Records <c>guard.foreign-action</c> (<c>cmd: "cross"</c>) when allowed.
    /// </summary>
    public void CheckCross(OrderEntry entry, CrossTarget target, bool force = false)
    {
        var o = entry.Orders[0];
        var ours = target.FromCache ? _trading.Orders.All.FirstOrDefault(x => x.OrderId == target.OrderId && x.MarketType == target.Market) is { } oer && IsOurs(oer)
            : _owned.IsOurLeg(target.Market, target.OrderId, null);
        var data = new Dictionary<string, object?>
        {
            ["cmd"] = "cross", ["orderId"] = target.OrderId, ["portfolio"] = target.Portfolio, ["market"] = GuardRules.MarketName(entry.MarketType),
            ["cached"] = target.FromCache, ["ours"] = ours,
        };
        if (!Enabled)
        {
            if (!_tradingHost.Contains(".test.", StringComparison.OrdinalIgnoreCase))
                throw Refuse("cross", "test-host", "the Trading host does not contain '.test.' (cross runs on the test host only, also with the guard off)");
            RecordForceOff("cross", force);
            data["guard"] = "off";
            _recorder.RecordControl(FrameRecorder.AllConnections, "guard.foreign-action", null, data);
            return;
        }
        var request = new GuardRequest("cross", entry.MarketType, o.DeliveryAreaId, o.ContractIds.FirstOrDefault(), o.Side, o.UnitPrice, o.Quantity,
            o.TimeInForce, null, o.PortfolioId, target.OrderId, target.Portfolio);
        Check(request, ours, force, foreign: data);
    }

    /// <summary>Checks a modify of a cached order (the new price/quantity); throws when refused. No-op when disabled.</summary>
    public void CheckModify(OrderModification modification, bool force = false, bool foreign = false, int? typedArea = null, OrderSide? typedSide = null)
    {
        if (!Enabled) { RecordForceOff("modify", force); RecordForeignOff("modify", modification, foreign); return; }
        foreach (var item in modification.Modify.Items)
        {
            var oer = FindOer(item.Ref, modification.MarketType);
            var p = item.Payload;
            var request = new GuardRequest("modify", modification.MarketType, oer?.DeliveryAreaId ?? typedArea ?? 0, p.HasContractId ? p.ContractId : oer?.ContractId ?? 0,
                oer?.Side ?? typedSide ?? OrderSide.Unspecified, p.UnitPrice, p.Quantity, p.TimeInForce, p.HasExpireTimeMs ? p.ExpireTimeMs : null,
                item.Ref.PortfolioId, item.Ref.IdCase == OrderRef.IdOneofCase.OrderId ? item.Ref.OrderId : null);
            Check(request, ours: oer is not null && IsOurs(oer), force, foreign: foreign ? ForeignData("modify", modification.MarketType, item.Ref, oer) : null);
        }
    }

    /// <summary>
    /// Checks a <c>deac</c> (R4). Our own orders are not checked (as before); another order is refused with <c>not-ours</c>
    /// unless <paramref name="foreign"/> (then <c>foreign-not-allowed</c>, <c>test-host</c>, <c>portfolio</c>). No-op when disabled.
    /// </summary>
    public void CheckDeactivate(OrderModification modification, bool foreign = false)
    {
        if (!Enabled) { RecordForeignOff("deac", modification, foreign); return; }
        foreach (var r in modification.Deactivate.Refs)
        {
            var oer = FindOer(r, modification.MarketType);
            var ours = oer is not null ? IsOurs(oer)
                : _owned.IsOurLeg(modification.MarketType, r.IdCase == OrderRef.IdOneofCase.OrderId ? r.OrderId : null,
                    r.IdCase == OrderRef.IdOneofCase.ClientOrderId ? r.ClientOrderId : null, r.PortfolioId);
            if (ours && !foreign) continue;
            var request = new GuardRequest("deac", modification.MarketType, oer?.DeliveryAreaId ?? 0, oer?.ContractId ?? 0,
                oer?.Side ?? OrderSide.Unspecified, 0, 0, OrderTimeInForce.Unspecified, null, r.PortfolioId,
                r.IdCase == OrderRef.IdOneofCase.OrderId ? r.OrderId : null);
            Check(request, ours, force: false, foreign: foreign ? ForeignData("deac", modification.MarketType, r, oer) : null);
        }
    }

    private OrderExecutionReport? FindOer(OrderRef r, MarketType market) => r.IdCase switch
    {
        OrderRef.IdOneofCase.OrderId => _trading.Orders.All.FirstOrDefault(x => x.OrderId == r.OrderId && x.MarketType == market),
        OrderRef.IdOneofCase.ClientOrderId => _trading.Orders.All.FirstOrDefault(x => x.ClientOrderId == r.ClientOrderId && x.MarketType == market),
        _ => null,
    };

    private static Dictionary<string, object?> ForeignData(string cmd, MarketType market, OrderRef r, OrderExecutionReport? oer, bool guardOff = false)
    {
        var data = new Dictionary<string, object?>
        {
            ["cmd"] = cmd,
            ["orderId"] = r.IdCase == OrderRef.IdOneofCase.OrderId ? r.OrderId : null,
            ["clientOrderId"] = r.IdCase == OrderRef.IdOneofCase.ClientOrderId ? r.ClientOrderId : null,
            ["portfolio"] = r.PortfolioId,
            ["market"] = GuardRules.MarketName(market),
            ["cached"] = oer is not null,
        };
        if (guardOff) data["guard"] = "off";
        return data;
    }

    /// <summary>Guard off: <c>foreign=yes</c> is recorded and changes nothing.</summary>
    private void RecordForeignOff(string cmd, OrderModification m, bool foreign)
    {
        if (!foreign) return;
        var refs = m.OpCase == OrderModification.OpOneofCase.Deactivate ? m.Deactivate.Refs.ToList() : m.Modify.Items.Select(i => i.Ref).ToList();
        foreach (var r in refs)
            _recorder.RecordControl(FrameRecorder.AllConnections, "guard.foreign-action", null,
                ForeignData(cmd, m.MarketType, r, FindOer(r, m.MarketType), guardOff: true));
    }

    /// <summary><c>badorder</c> / <c>badmodify</c> are refused while the guard is on.</summary>
    public void CheckBadRequest(string cmd)
    {
        if (!Enabled) return;
        throw Refuse(cmd, "bad-request", "deliberately invalid requests are refused while the guard is on");
    }

    /// <summary>Guard off: <c>force</c> is recorded and changes nothing.</summary>
    private void RecordForceOff(string cmd, bool force)
    {
        if (force) _recorder.RecordControl(FrameRecorder.AllConnections, "guard.order-forced", null, new { cmd, guard = "off" });
    }

    private void Check(GuardRequest r, bool ours, bool force, int extra = 0, Dictionary<string, object?>? foreign = null)
    {
        var (known, bid, ask) = _pmd.LocalView.Best(r.Area, ToPmd(r.Market), r.ContractId);
        var context = new GuardContext(_tradingHost, DateTimeOffset.UtcNow, _pmd.Contracts.Get(r.ContractId), known, bid, ask,
            OwnOppositePrices(r), ActiveCount() + extra, Entries + extra, Volatile.Read(ref _modifies), Tripped, ours);
        var verdict = GuardRules.Evaluate(r, _settings, context, force, foreign is not null);
        var data = EventData(r, context, verdict);
        if (verdict.Allowed && foreign is not null)
            _recorder.RecordControl(FrameRecorder.AllConnections, "guard.foreign-action", null, foreign);
        if (verdict.Allowed && r.Cmd == "deac") return; // a deac has no order values to record as allowed
        if (verdict.Allowed && force)
        {
            data["bypassed"] = verdict.Bypassed;
            _recorder.RecordControl(FrameRecorder.AllConnections, "guard.order-forced", null, data);
            return;
        }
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

    /// <summary>Called just before an order entry goes out: its request is ours from now on (an ack may arrive at once).</summary>
    public void EntrySending(OrderEntry entry, string requestId, bool cross = false, IReadOnlyList<string?>? markers = null)
    {
        if (!Enabled) return;
        Interlocked.Add(ref _entries, entry.Orders.Count); // the entry limit counts orders
        _owned.Add(requestId, entry.MarketType, entry.Orders.Select((o, i) => new OwnedOrders.SlotOrder(o.PortfolioId, o.ClientOrderId, markers?[i], OwnedOrders.OrderFields.Of(o), o.Text)).ToList(), DateTime.UtcNow, cross);
    }

    /// <summary>The send did not happen (the send returned false): forget the request.</summary>
    public void EntryNotSent(string requestId)
    {
        if (!Enabled) return;
        var n = _owned.Remove(requestId);
        if (n > 0) Interlocked.Add(ref _entries, -n);
    }

    public void ModifySent()
    {
        if (Enabled) Interlocked.Increment(ref _modifies);
    }

    private bool IsOurs(OrderExecutionReport r) => _owned.IsOurs(r);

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
        return OurActive().Count + _owned.PendingCount;
    }

    private void OnExecutionReports(OrderExecutionReportPayload payload)
    {
        foreach (var r in payload.OrderExecutionReports)
        {
            if (!IsOurs(r)) continue;
            _owned.ReportSeen(r);
            var fill = r.Action is OrderAction.PartialExecution or OrderAction.FullExecution
                       || (r.HasRemainingQuantity && r.RemainingQuantity < r.Quantity);
            if (!fill) continue;
            // P6: a fill of an order entered by `cross` is the point of the command, so it does not trip.
            if (_owned.IsCross(r)) _recorder.RecordControl(FrameRecorder.AllConnections, "guard.cross-fill", null, new { orderId = r.OrderId, action = r.Action.ToString() });
            else Trip($"fill on our order {r.OrderId} ({r.Action})");
        }
    }

    private void OnPrivateTrades(PrivateTradePayload payload)
    {
        foreach (var t in payload.PrivateTrades)
        foreach (var leg in t.Legs)
        {
            long? refId = leg.HasRefOrderId ? leg.RefOrderId : null;
            var clientId = leg.HasClientOrderId ? leg.ClientOrderId : null;
            var portfolio = leg.HasPortfolioId ? leg.PortfolioId : null;
            if (!_owned.IsOurLeg(t.MarketType, refId, clientId, portfolio)) continue;
            if (_owned.IsCrossLeg(t.MarketType, refId, clientId, portfolio)) _recorder.RecordControl(FrameRecorder.AllConnections, "guard.cross-fill", null, new { tradeId = t.TradeId, orderId = refId });
            else Trip($"private trade {t.TradeId} on our order {leg.RefOrderId}");
        }
    }

    private void OnTradingAck(string? requestId, TradingAckPayload ack) => _owned.OnAck(requestId, ack);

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
    /// Deactivates all our active orders (and entries not yet reported: by order id once acked, by a unique non-empty client_order_id before that, else listed as <c>no-ack</c>), waits up to 10 s for
    /// them to become inactive, records <c>guard.cleanup</c>. Never touches other users' orders.
    /// </summary>
    public async Task<object> CleanupAsync(string trigger)
    {
        if (!Enabled) return new { skipped = "guard disabled" };
        await _cleanupGate.WaitAsync();
        try
        {
            var active = OurActive();
            var pending = _owned.CleanupPlan(active.Select(o => o.OrderId).ToList());

            var deactivated = new List<string>();
            var skipped = new List<string>();
            foreach (var o in active)
            {
                // Safety net: never deactivate outside Guard:Portfolios, whatever made the order look ours.
                if (_settings.Portfolios.Count > 0 && !_settings.Portfolios.Contains(o.PortfolioId))
                {
                    skipped.Add($"{o.OrderId}:portfolio-not-in-guard-list");
                    continue;
                }
                var m = new OrderModification
                {
                    MarketType = o.MarketType,
                    Deactivate = new Deactivate { Refs = { new OrderRef { OrderId = o.OrderId, PortfolioId = o.PortfolioId } } },
                };
                if (await _trading.SendModificationAsync(m, CancellationToken.None)) deactivated.Add(o.OrderId.ToString());
            }
            foreach (var (p, kind) in pending)
            {
                if (kind == OwnedOrders.CleanupKind.NoAck) continue;
                var reference = kind == OwnedOrders.CleanupKind.ByOrderId
                    ? new OrderRef { OrderId = p.OrderId!.Value, PortfolioId = p.Portfolio }
                    : new OrderRef { ClientOrderId = p.ClientOrderId, PortfolioId = p.Portfolio };
                var m = new OrderModification { MarketType = p.Market, Deactivate = new Deactivate { Refs = { reference } } };
                if (await _trading.SendModificationAsync(m, CancellationToken.None)) deactivated.Add(PendingLabel(p));
            }

            var deadline = DateTime.UtcNow.AddSeconds(10);
            List<string> stillActive;
            while (true)
            {
                stillActive = OurActive().Select(o => o.OrderId.ToString()).ToList();
                stillActive.AddRange(_owned.PendingSnapshot().Select(PendingLabel));
                if (stillActive.Count == 0 || DateTime.UtcNow >= deadline) break;
                await Task.Delay(200);
            }

            var noAck = _owned.PendingSnapshot().Where(p => p.OrderId is null && !_owned.CanDeactivateByClientId(p))
                .Select(p => new { reason = "no-ack", requestId = p.RequestId, index = p.Index, clientOrderId = p.ClientOrderId }).ToList();
            var result = new { trigger, deactivated, stillActive, noAck, skipped };
            _recorder.RecordControl(FrameRecorder.AllConnections, "guard.cleanup", null, result);
            ConsoleIO.Write($"[GUARD] cleanup ({trigger}): deactivated [{string.Join(", ", deactivated)}], still active [{string.Join(", ", stillActive)}]");
            return result;
        }
        finally
        {
            _cleanupGate.Release();
        }
    }

    /// <summary>Order id once acked, else the unique client order id, else <c>no-ack:&lt;requestId&gt;</c> (never guessed).</summary>
    private string PendingLabel(OwnedOrders.Pending p) =>
        p.OrderId?.ToString() ?? (_owned.CanDeactivateByClientId(p) ? p.ClientOrderId : $"no-ack:{p.Key}");

    private static PmdMarketType ToPmd(MarketType m) => m switch
    {
        MarketType.Local => PmdMarketType.Local,
        MarketType.Xbid => PmdMarketType.Xbid,
        _ => PmdMarketType.None,
    };
}
