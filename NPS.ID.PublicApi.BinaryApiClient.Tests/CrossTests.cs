using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Pmd;
using NPS.ID.PublicApi.BinaryApiClient.Trading;
using NPS.Intraday.Edge.Trading.V2;
using PmdV2 = NPS.Intraday.Edge.PMD.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

/// <summary><c>cross</c> (R5, P2, P4, P6): target lookup, the built order, the guard rules and the trip exemption marks.</summary>
public class CrossTests
{
    private const string TestHost = "wss://intraday-trading-api-binary-ws.test.nordpoolgroup.com/api/v2/{0}";
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 6, 0, 0, TimeSpan.Zero);

    private static OrderExecutionReport Oer(long id, OrderSide side = OrderSide.Buy, string portfolio = "PF-TEST") => new()
    {
        OrderId = id, MarketType = MarketType.Local, DeliveryAreaId = 8, ContractId = 500, Side = side, UnitPrice = 4200, Quantity = 10, RemainingQuantity = 6,
        PortfolioId = portfolio, State = OrderState.Acti,
    };

    private static OrderCache Cache(params OrderExecutionReport[] reports)
    {
        var c = new OrderCache();
        c.Apply(new OrderExecutionReportPayload { OrderExecutionReports = { reports } });
        return c;
    }

    private static CrossTarget Book(long id, bool isBuy = false) =>
        CrossBuilder.FromBook(id, 9, PmdV2.MarketType.Xbid, 600, isBuy, 3100, 4);

    private static ConfigurationCache Config(params (string Id, int Area, PortfolioPermission Perm)[] pfs)
    {
        var row = new ConfigurationRow();
        foreach (var (id, area, perm) in pfs)
            row.Portfolios.Add(new Portfolio { Id = id, Permission = perm, State = PortfolioState.Acti, Areas = { new DeliveryAreaPortfolio { AreaId = area } } });
        var c = new ConfigurationCache();
        c.Apply(new ConfigurationPayload { Configurations = { row } });
        return c;
    }

    private static Dictionary<string, string> Typed(params string[] kv) => CommandLine.ParseOverrides(kv);

    // ---- target lookup ----

    [Fact] public void Target_from_the_cache_uses_remaining_quantity_and_its_portfolio()
    {
        var t = CrossBuilder.Find("77", Cache(Oer(77)), _ => throw new InvalidOperationException("local view must not be asked"));
        Assert.True(t.FromCache);
        Assert.Equal((6L, 4200L, "PF-TEST", 8, 500L), (t.Quantity, t.Price, t.Portfolio, t.Area, t.ContractId));
    }

    [Theory]
    [InlineData(OrderState.Iact)]
    [InlineData(OrderState.Hibe)]
    [InlineData(OrderState.Unspecified)]
    public void Inactive_cached_target_is_refused_and_active_passes(OrderState state)
    {
        var inactive = Oer(77);
        inactive.State = state;
        var ex = Assert.Throws<CommandException>(() => CrossBuilder.Find("77", Cache(inactive), _ => null));
        Assert.Contains("77", ex.Message);
        Assert.Contains("not active", ex.Message);
        Assert.Contains(state.ToString().ToUpperInvariant(), ex.Message);
        Assert.Equal(77, CrossBuilder.Find("77", Cache(Oer(77)), _ => null).OrderId);
    }

    [Fact] public void Target_id_cached_in_several_markets_is_ambiguous()
    {
        var xbid = Oer(77);
        xbid.MarketType = MarketType.Xbid;
        var ex = Assert.Throws<CommandException>(() => CrossBuilder.Find("77", Cache(Oer(77), xbid), _ => null));
        Assert.Contains("ambiguous", ex.Message);
    }

    [Fact] public void Target_from_the_local_view_when_not_cached()
    {
        var t = CrossBuilder.Find("88", Cache(Oer(77)), id => Book(id));
        Assert.False(t.FromCache);
        Assert.Equal((MarketType.Xbid, 9, 600L, 4L, null), (t.Market, t.Area, t.ContractId, t.Quantity, t.Portfolio));
    }

    [Fact] public void Missing_target_error_names_both_places()
    {
        var ex = Assert.Throws<CommandException>(() => CrossBuilder.Find("99", Cache(), _ => null));
        Assert.Contains("order cache", ex.Message);
        Assert.Contains("local view", ex.Message);
    }

    // ---- the built order ----

    private static Order Build(CrossTarget t, Dictionary<string, string> typed, ConfigurationCache cfg, params string[] preferred)
    {
        var o = CrossBuilder.Overrides(t, typed, cfg, preferred);
        return new OrderBuilder(new ContractCache(), cfg, new OrderCache()).BuildOrderEntry(o, out _).Orders[0];
    }

    [Fact] public void Order_is_opposite_side_at_the_target_price_with_ioc_and_remaining_qty()
    {
        var cfg = Config(("PF-TEST", 8, PortfolioPermission.Write));
        var buy = Build(CrossBuilder.Find("77", Cache(Oer(77)), _ => null), Typed(), cfg);
        Assert.Equal((OrderSide.Sell, 4200L, 6L, OrderTimeInForce.Ioc, 8, 500L), (buy.Side, buy.UnitPrice, buy.Quantity, buy.TimeInForce, buy.DeliveryAreaId, buy.ContractIds[0]));
        var sell = Build(Book(1, isBuy: false), Typed(), Config(("PF-X", 9, PortfolioPermission.Write)));
        Assert.Equal((OrderSide.Buy, 3100L, 4L, "PF-X"), (sell.Side, sell.UnitPrice, sell.Quantity, sell.PortfolioId));
    }

    [Fact] public void Overrides_for_qty_tif_and_portfolio_win()
    {
        var cfg = Config(("PF-A", 8, PortfolioPermission.Write));
        var o = Build(CrossBuilder.Find("77", Cache(Oer(77)), _ => null), Typed("qty=2", "tif=fok", "portfolio=PF-Z"), cfg);
        Assert.Equal((2L, OrderTimeInForce.Fok, "PF-Z"), (o.Quantity, o.TimeInForce, o.PortfolioId));
    }

    [Fact] public void Portfolio_is_the_first_guard_entry_with_write_on_the_area()
    {
        var cfg = Config(("PF-READ", 8, PortfolioPermission.Read), ("PF-B", 8, PortfolioPermission.Write), ("PF-A", 8, PortfolioPermission.Write));
        var t = CrossBuilder.Find("77", Cache(Oer(77)), _ => null);
        Assert.Equal("PF-A", Build(t, Typed(), cfg, "PF-READ", "PF-A", "PF-B").PortfolioId);
    }

    [Fact] public void No_writable_portfolio_is_a_clear_error()
    {
        var t = CrossBuilder.Find("77", Cache(Oer(77)), _ => null);
        var ex = Assert.Throws<CommandException>(() => CrossBuilder.Overrides(t, Typed(), Config(("PF-TEST", 8, PortfolioPermission.Write)), ["OTHER"]));
        Assert.Contains("portfolio=", ex.Message);
        Assert.Throws<CommandException>(() => CrossBuilder.Overrides(t, Typed("side=buy"), Config(), []));
    }

    // ---- guard rules ----

    private static TradingGuardSettings Settings(bool allowForeign = true, bool allowForce = false) => new()
    {
        Enabled = true, AllowForeign = allowForeign, AllowForce = allowForce, RequireTestHost = false, Portfolios = ["PF-TEST"], MaxQuantity = 1000, MaxActiveOrders = 5, MaxEntriesPerRun = 5,
        Allowed = [new GuardMarketArea { Market = "LOCAL", Area = 8 }],
    };

    private static GuardRequest Request(string? targetPortfolio = "PF-TEST", string portfolio = "PF-TEST", OrderTimeInForce tif = OrderTimeInForce.Ioc, long price = 1) =>
        new("cross", MarketType.Local, 8, 500, OrderSide.Sell, price, 6, tif, null, portfolio, 77, targetPortfolio);

    private static GuardContext Context(string host = TestHost, bool ours = false)
    {
        var contract = new PmdV2.Contract
        {
            ContractId = 500, MarketType = PmdV2.MarketType.Local, DeliveryStartMs = Now.AddHours(10).ToUnixTimeMilliseconds(),
            DeliveryAreaStates = { new PmdV2.ContractDeliveryAreaState { DeliveryAreaId = 8, State = PmdV2.ContractState.Acti } },
        };
        return new(host, Now, contract, true, 100, 200, [4200], 0, 0, 0, false, ours);
    }

    [Fact] public void Foreign_target_passes_without_tif_expire_distance_or_self_cross()
    {
        // GFS-less tif, no expiry, price far from the book and equal to our own opposite order: none of those rules applies.
        var v = GuardRules.Evaluate(Request(tif: OrderTimeInForce.Unspecified, price: 4200), Settings(), Context(), false, false);
        Assert.Equal("ok", v.Rule);
    }

    [Fact] public void Foreign_target_needs_AllowForeign_but_our_own_does_not() =>
        Assert.Equal(("foreign-not-allowed", "ok"), (GuardRules.Evaluate(Request(), Settings(allowForeign: false), Context(), false, false).Rule,
            GuardRules.Evaluate(Request(), Settings(allowForeign: false), Context(ours: true), false, false).Rule));

    [Fact] public void Test_host_is_refused_even_when_RequireTestHost_is_false() =>
        Assert.Equal("test-host", GuardRules.Evaluate(Request(), Settings(), Context("ws://127.0.0.1:5099/trd/{0}", ours: true), false, false).Rule);

    [Fact] public void Target_portfolio_outside_the_list_or_unknown_is_refused_also_with_force()
    {
        Assert.Equal("portfolio", GuardRules.Evaluate(Request(targetPortfolio: "OTHER"), Settings(), Context(), false, false).Rule);
        Assert.Equal("ok", GuardRules.Evaluate(Request(targetPortfolio: "PF-TEST"), Settings(), Context(), false, false).Rule);
        Assert.Equal("portfolio", GuardRules.Evaluate(Request(targetPortfolio: null), Settings(), Context(), false, false).Rule);
        Assert.Equal("portfolio", GuardRules.Evaluate(Request(targetPortfolio: null), Settings(allowForce: true), Context(), true, false).Rule);
    }

    [Fact] public void Our_own_target_with_unknown_portfolio_is_not_refused_by_the_portfolio_rule() =>
        Assert.Equal("ok", GuardRules.Evaluate(Request(targetPortfolio: null), Settings(), Context(ours: true), false, false).Rule);

    [Fact] public void Other_rules_still_apply_and_force_needs_AllowForce()
    {
        Assert.Equal("portfolio", GuardRules.Evaluate(Request(portfolio: "OTHER"), Settings(), Context(), false, false).Rule);
        Assert.Equal("force-not-allowed", GuardRules.Evaluate(Request(portfolio: "OTHER"), Settings(), Context(), true, false).Rule);
        var forced = GuardRules.Evaluate(Request(portfolio: "OTHER"), Settings(allowForce: true), Context(), true, false);
        Assert.Equal(("ok", "portfolio"), (forced.Rule, forced.Bypassed));
        Assert.Equal("test-host", GuardRules.Evaluate(Request(), Settings(allowForce: true), Context("ws://x/{0}"), true, false).Rule);
    }

    // ---- trip exemption marks (P6): the guard trips unless OwnedOrders says the order was entered by cross ----

    private static TradingAckPayload Ack(long id) => new() { Acks = { new OrderAck { State = OrderAckState.Pending, OrderId = id } } };

    [Fact] public void Only_orders_entered_by_cross_are_marked_cross()
    {
        var o = new OwnedOrders();
        o.Add("rc", MarketType.Local, [("PF", "cc")], DateTime.UtcNow, cross: true);
        o.Add("rn", MarketType.Local, [("PF", "cn")], DateTime.UtcNow);
        o.OnAck("rc", Ack(1));
        o.OnAck("rn", Ack(2));
        Assert.True(o.IsCross(new OrderExecutionReport { MarketType = MarketType.Local, OrderId = 1, OriginalOrderId = 1 }));
        Assert.False(o.IsCross(new OrderExecutionReport { MarketType = MarketType.Local, OrderId = 2, OriginalOrderId = 2 }));
        Assert.True(o.IsCrossLeg(MarketType.Local, 1, null));
        Assert.False(o.IsCrossLeg(MarketType.Local, 2, "cn"));
        Assert.True(o.IsOurLeg(MarketType.Local, 2, null)); // the normal order is still ours, so its fill trips
    }

    [Fact] public void A_cross_report_before_its_ack_is_matched_by_client_order_id_and_a_failed_send_unmarks()
    {
        var o = new OwnedOrders();
        o.Add("rc", MarketType.Local, [("PF", "cc")], DateTime.UtcNow, cross: true);
        Assert.True(o.IsCross(new OrderExecutionReport { MarketType = MarketType.Local, OrderId = 5, ClientOrderId = "cc", PortfolioId = "PF" }));
        o.Remove("rc");
        Assert.False(o.IsCross(new OrderExecutionReport { MarketType = MarketType.Local, OrderId = 5, ClientOrderId = "cc", PortfolioId = "PF" }));
    }

    private static OrderExecutionReport Rep(long id, string cid = "", long? previous = null)
    {
        var r = new OrderExecutionReport { MarketType = MarketType.Local, OrderId = id, OriginalOrderId = id, ClientOrderId = cid, PortfolioId = "PF" };
        if (previous is { } p) r.PreviousOrderId = p;
        return r;
    }

    [Fact] public void Shared_client_id_never_makes_a_normal_order_cross()
    {
        // Same id before the cross is acked: not unique, so no client-id match; the normal order is acked and not cross.
        var o = new OwnedOrders();
        o.Add("rc", MarketType.Local, [("PF", "g")], DateTime.UtcNow, cross: true);
        o.Add("rn", MarketType.Local, [("PF", "g")], DateTime.UtcNow);
        Assert.False(o.IsCross(Rep(2, "g")));
        o.OnAck("rc", Ack(1));
        o.OnAck("rn", Ack(2));
        Assert.False(o.IsCross(Rep(2, "g")));
        Assert.True(o.IsOurLeg(MarketType.Local, 2, "g") && !o.IsCrossLeg(MarketType.Local, 2, "g"));
        Assert.True(o.IsCross(Rep(1, "g")));
    }

    [Fact] public void Normal_order_with_the_client_id_of_an_acked_cross_is_not_cross()
    {
        var o = new OwnedOrders();
        o.Add("rc", MarketType.Local, [("PF", "g")], DateTime.UtcNow, cross: true);
        o.OnAck("rc", Ack(1));
        o.ReportSeen(Rep(1, "g")); // its entry is gone from pending
        o.Add("rn", MarketType.Local, [("PF", "g")], DateTime.UtcNow);
        o.OnAck("rn", Ack(2));
        Assert.False(o.IsCross(Rep(2, "g")));
        Assert.False(o.IsCrossLeg(MarketType.Local, 2, "g"));
        Assert.True(o.IsCross(Rep(1, "g")));
    }

    [Fact] public void Cross_fill_before_its_ack_is_remembered_by_order_id_and_modified_cross_keeps_it()
    {
        var o = new OwnedOrders();
        o.Add("rc", MarketType.Local, [("PF", "g")], DateTime.UtcNow, cross: true);
        o.ReportSeen(Rep(7, "g")); // report first, ack later
        Assert.True(o.IsCross(Rep(7, "g")));
        Assert.True(o.IsCross(Rep(8, "", previous: 7))); // a modified (resting) cross keeps the exemption
        Assert.False(o.IsCross(Rep(9, "g"))); // the client id alone is no longer enough
    }
}
