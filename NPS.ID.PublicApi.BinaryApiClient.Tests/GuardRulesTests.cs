using NPS.ID.PublicApi.BinaryApiClient;
using NPS.ID.PublicApi.BinaryApiClient.Trading;
using NPS.Intraday.Edge.Trading.V2;
using PmdV2 = NPS.Intraday.Edge.PMD.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

/// <summary>One test per refusal rule of the order guard (R-42), plus the allowed cases. Values = session 5 settings.</summary>
public class GuardRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 6, 0, 0, TimeSpan.Zero);

    private static TradingGuardSettings Settings(Action<TradingGuardSettings>? edit = null)
    {
        var s = new TradingGuardSettings
        {
        Enabled = true,
        RequireTestHost = true,
        Allowed = [new GuardMarketArea { Market = "LOCAL", Area = 33 }, new GuardMarketArea { Market = "XBID", Area = 3 }],
        Portfolios = ["PF-TEST"],
        MinLeadHours = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["LOCAL"] = 12, ["XBID"] = 3 },
        MaxQuantity = 1000,
        MinDistancePercent = 20,
        MinDistanceAbs = 50,
        EmptyBookMaxBuy = 10,
        EmptyBookMinSell = 50000,
        AllowedTif = ["GTD"],
        MaxExpireMinutes = 60,
        MaxActiveOrders = 3,
        MaxEntriesPerRun = 20,
        MaxModifiesPerRun = 20,
        };
        edit?.Invoke(s);
        return s;
    }

    private static PmdV2.Contract Contract(PmdV2.MarketType market = PmdV2.MarketType.Local, double hoursAhead = 13, int area = 33,
        PmdV2.ContractState state = PmdV2.ContractState.Acti) => new()
    {
        ContractId = 1004, MarketType = market, DeliveryStartMs = Now.AddHours(hoursAhead).ToUnixTimeMilliseconds(),
        DeliveryAreaStates = { new PmdV2.ContractDeliveryAreaState { DeliveryAreaId = area, State = state } },
    };

    private static GuardRequest Buy(long price = 10, long qty = 1000) =>
        new("order", MarketType.Local, 33, 1004, OrderSide.Buy, price, qty, OrderTimeInForce.Gtd,
            Now.AddMinutes(55).ToUnixTimeMilliseconds(), "PF-TEST");

    private static GuardContext Context(PmdV2.Contract? contract = null, long? bid = null, long? ask = null, bool areaKnown = true) =>
        new("wss://intraday-trading-api-binary-ws.test.nordpoolgroup.com/api/v2/{0}", Now, contract ?? Contract(),
            areaKnown, bid, ask, [], 0, 0, 0, false);

    private static string Rule(GuardRequest r, GuardContext c, TradingGuardSettings? s = null) =>
        GuardRules.Evaluate(r, s ?? Settings(), c).Rule;

    [Fact] public void Allowed_empty_book_buy() => Assert.Equal("ok", Rule(Buy(), Context()));

    [Fact] public void Allowed_far_from_best_ask() => Assert.Equal("ok", Rule(Buy(price: 8000), Context(ask: 10000)));

    [Fact] public void Allowed_far_sell() =>
        Assert.Equal("ok", Rule(Buy() with { Side = OrderSide.Sell, Price = 12000 }, Context(bid: 10000)));

    [Fact] public void Allowed_xbid_no1() =>
        Assert.Equal("ok", Rule(Buy(price: 100) with { Market = MarketType.Xbid, Area = 3 },
            Context(Contract(PmdV2.MarketType.Xbid, hoursAhead: 4, area: 3), bid: 14373, ask: 41850)));

    [Fact] public void Allowed_modify() =>
        Assert.Equal("ok", Rule(Buy() with { Cmd = "modify", OrderId = 9000001 }, Context() with { ActiveOrders = 3, Entries = 20 }));

    [Fact] public void Tripped() => Assert.Equal("tripped", Rule(Buy(), Context() with { Tripped = true }));

    [Fact] public void Test_host() =>
        Assert.Equal("test-host", Rule(Buy(), Context() with { TradingHost = "wss://intraday-trading-api-binary-ws.nordpoolgroup.com/api/v2/{0}" }));

    [Fact] public void Test_host_not_required() =>
        Assert.Equal("ok", Rule(Buy(), Context() with { TradingHost = "ws://127.0.0.1:5099/trd/api/v2/{0}" }, Settings(s => s.RequireTestHost = false)));

    [Fact] public void Not_ours() => Assert.Equal("not-ours", Rule(Buy() with { Cmd = "modify", OrderId = 1 }, Context() with { Ours = false }));

    [Fact] public void Market_area() => Assert.Equal("market-area", Rule(Buy() with { Area = 8 }, Context()));

    [Fact] public void Market_area_wrong_market() =>
        Assert.Equal("market-area", Rule(Buy() with { Market = MarketType.Xbid }, Context()));

    [Fact] public void Portfolio() => Assert.Equal("portfolio", Rule(Buy() with { Portfolio = "OTHER" }, Context()));

    [Fact] public void Portfolio_empty_list_refuses_all() =>
        Assert.Equal("portfolio", Rule(Buy(), Context(), Settings(s => s.Portfolios = [])));

    [Fact] public void Contract_state_unknown_contract() =>
        Assert.Equal("contract-state", Rule(Buy(), Context() with { Contract = null }));

    [Fact] public void Contract_state_not_acti() =>
        Assert.Equal("contract-state", Rule(Buy(), Context(Contract(state: PmdV2.ContractState.Hibe))));

    [Fact] public void Contract_state_other_area() =>
        Assert.Equal("contract-state", Rule(Buy(), Context(Contract(area: 8))));

    [Fact] public void Lead_time() => Assert.Equal("lead-time", Rule(Buy(), Context(Contract(hoursAhead: 11.5))));

    [Fact] public void Quantity_too_large() => Assert.Equal("quantity", Rule(Buy(qty: 1001), Context()));

    [Fact] public void Quantity_zero() => Assert.Equal("quantity", Rule(Buy(qty: 0), Context()));

    [Theory]
    [InlineData(OrderTimeInForce.Ioc)]
    [InlineData(OrderTimeInForce.Fok)]
    [InlineData(OrderTimeInForce.Gfs)]
    public void Tif(OrderTimeInForce tif) => Assert.Equal("tif", Rule(Buy() with { Tif = tif }, Context()));

    [Theory]
    [InlineData("")]
    [InlineData("   ")] // NP TEST rejects a whitespace-only id as MISSING_REQUIRED_FIELD (PDT4)
    public void Client_order_id_empty(string id) => Assert.Equal("client-order-id", Rule(Buy() with { ClientOrderId = id }, Context()));

    [Theory]
    [InlineData(" a ")]
    [InlineData("abc")]
    public void Client_order_id_populated_passes(string id) => Assert.Equal("ok", Rule(Buy() with { ClientOrderId = id }, Context()));

    [Fact] public void Client_order_id_empty_is_bypassed_by_force()
    {
        var v = GuardRules.Evaluate(Buy() with { ClientOrderId = "" }, Settings(s => s.AllowForce = true), Context(), force: true);
        Assert.Equal("ok", v.Rule);
        Assert.Equal("client-order-id", v.Bypassed);
    }

    [Fact] public void Client_order_id_rule_comes_right_after_portfolio() =>
        Assert.Equal("portfolio", Rule(Buy() with { ClientOrderId = "", Portfolio = "OTHER" }, Context()));

    [Fact] public void Expire_missing() => Assert.Equal("expire", Rule(Buy() with { ExpireTimeMs = null }, Context()));

    [Theory]
    [InlineData(OrderTimeInForce.Ioc)]
    [InlineData(OrderTimeInForce.Fok)]
    public void Ioc_and_fok_need_no_expiry(OrderTimeInForce tif) =>
        Assert.Equal("ok", Rule(Buy() with { Tif = tif, ExpireTimeMs = null }, Context(), Settings(s => s.AllowedTif = ["GTD", "IOC", "FOK"])));

    [Fact] public void Gfs_still_needs_expiry() =>
        Assert.Equal("expire", Rule(Buy() with { Tif = OrderTimeInForce.Gfs, ExpireTimeMs = null }, Context(), Settings(s => s.AllowedTif = ["GFS"])));

    [Fact] public void Expire_too_far() =>
        Assert.Equal("expire", Rule(Buy() with { ExpireTimeMs = Now.AddMinutes(61).ToUnixTimeMilliseconds() }, Context()));

    [Fact] public void Expire_in_the_past() =>
        Assert.Equal("expire", Rule(Buy() with { ExpireTimeMs = Now.AddMinutes(-1).ToUnixTimeMilliseconds() }, Context()));

    [Fact] public void Book_unknown() => Assert.Equal("book-unknown", Rule(Buy(), Context(areaKnown: false)));

    [Fact] public void Distance_buy_too_close_to_ask() =>
        Assert.Equal("distance", Rule(Buy(price: 8001), Context(ask: 10000))); // limit 10000 - 2000 = 8000

    [Fact] public void Distance_absolute_minimum_applies() =>
        Assert.Equal("distance", Rule(Buy(price: 51), Context(ask: 100))); // max(20, 50) = 50 → limit 50

    [Fact] public void Distance_sell_too_close_to_bid() =>
        Assert.Equal("distance", Rule(Buy() with { Side = OrderSide.Sell, Price = 11999 }, Context(bid: 10000)));

    [Fact] public void Distance_empty_book_buy_above_bound() => Assert.Equal("distance", Rule(Buy(price: 11), Context()));

    [Fact] public void Distance_empty_book_sell_below_bound() =>
        Assert.Equal("distance", Rule(Buy() with { Side = OrderSide.Sell, Price = 49999 }, Context()));

    [Fact] public void Self_cross() =>
        Assert.Equal("self-cross", Rule(Buy(price: 10), Context() with { OwnOppositePrices = [9] }));

    [Fact] public void Limit_active() => Assert.Equal("limit-active", Rule(Buy(), Context() with { ActiveOrders = 3 }));

    // OrderGuard.CheckEntry evaluates order i of a batch with ActiveOrders/Entries = current + i; the 4th order of a batch hits max 3 / 3.
    [Theory]
    [InlineData(0, 3, "ok")] [InlineData(0, 4, "limit-active")] [InlineData(2, 1, "ok")] [InlineData(2, 2, "limit-active")]
    public void Batch_limit_active_counts_every_order(int active, int batchSize, string last) =>
        Assert.Equal(last, Rule(Buy(), Context() with { ActiveOrders = active + batchSize - 1 }, Settings(s => s.MaxActiveOrders = 3)));

    [Theory]
    [InlineData(18, 2, "ok")] [InlineData(18, 3, "limit-entries")] [InlineData(0, 21, "limit-entries")]
    public void Batch_limit_entries_counts_every_order(int entries, int batchSize, string last) =>
        Assert.Equal(last, Rule(Buy(), Context() with { Entries = entries + batchSize - 1 }, Settings(s => { s.MaxEntriesPerRun = 20; s.MaxActiveOrders = 100; })));

    [Fact] public void Limit_entries() => Assert.Equal("limit-entries", Rule(Buy(), Context() with { Entries = 20 }));

    [Fact] public void Limit_modifies() =>
        Assert.Equal("limit-modifies", Rule(Buy() with { Cmd = "modify", OrderId = 9000001 }, Context() with { Modifies = 20 }));

    [Fact] public void Defaults_refuse_everything()
    {
        // A guard switched on without any other setting refuses (empty lists, MaxQuantity 0).
        var verdict = GuardRules.Evaluate(Buy(), new TradingGuardSettings { Enabled = true }, Context());
        Assert.False(verdict.Allowed);
    }

    // ---- force (R3, P2, P3) ----

    private static TradingGuardSettings Forcing(Action<TradingGuardSettings>? edit = null) =>
        Settings(s => { s.AllowForce = true; edit?.Invoke(s); });

    private static GuardVerdict Forced(GuardRequest r, GuardContext c, TradingGuardSettings? s = null) =>
        GuardRules.Evaluate(r, s ?? Forcing(), c, force: true);

    [Fact] public void Force_not_allowed_without_AllowForce() =>
        Assert.Equal("force-not-allowed", GuardRules.Evaluate(Buy(), Settings(), Context(), force: true).Rule);

    [Fact] public void Force_ignored_flag_off_is_unchanged() =>
        Assert.Equal(Rule(Buy(qty: 5000), Context()), GuardRules.Evaluate(Buy(qty: 5000), Forcing(), Context(), force: false).Rule);

    [Fact] public void Force_still_refuses_tripped() =>
        Assert.Equal("tripped", Forced(Buy(), Context() with { Tripped = true }).Rule);

    [Fact] public void Force_still_refuses_test_host() =>
        Assert.Equal("test-host", Forced(Buy(), Context() with { TradingHost = "wss://x.nordpoolgroup.com/api/v2/{0}" }).Rule);

    [Fact] public void Force_checks_test_host_even_when_not_required() =>
        Assert.Equal("test-host", Forced(Buy(), Context() with { TradingHost = "ws://127.0.0.1:5099/trd/api/v2/{0}" },
            Forcing(s => s.RequireTestHost = false)).Rule);

    [Fact] public void Force_clean_request_bypasses_none()
    {
        var v = Forced(Buy(), Context());
        Assert.True(v.Allowed);
        Assert.Equal("none", v.Bypassed);
    }

    [Theory]
    [MemberData(nameof(BypassedRules))]
    public void Force_bypasses_every_other_rule(string rule, GuardRequest request, GuardContext context)
    {
        Assert.Equal(rule, Rule(request, context));
        var v = Forced(request, context);
        Assert.True(v.Allowed);
        Assert.Equal(rule, v.Bypassed);
    }

    public static TheoryData<string, GuardRequest, GuardContext> BypassedRules() => new()
    {
        { "not-ours", Buy() with { Cmd = "modify", OrderId = 1 }, Context() with { Ours = false } },
        { "market-area", Buy() with { Area = 8 }, Context() },
        { "portfolio", Buy() with { Portfolio = "OTHER" }, Context() },
        { "contract-state", Buy(), Context(Contract(state: PmdV2.ContractState.Iact)) },
        { "lead-time", Buy(), Context(Contract(hoursAhead: 1)) },
        { "quantity", Buy(qty: 5000), Context() },
        { "tif", Buy() with { Tif = OrderTimeInForce.Gfs }, Context() },
        { "expire", Buy() with { ExpireTimeMs = Now.AddMinutes(-5).ToUnixTimeMilliseconds() }, Context() },
        { "book-unknown", Buy(), Context(areaKnown: false) },
        { "distance", Buy(price: 9990), Context(ask: 10000) },
        { "self-cross", Buy(), Context() with { OwnOppositePrices = [5] } },
        { "limit-active", Buy(), Context() with { ActiveOrders = 3 } },
        { "limit-entries", Buy(), Context() with { Entries = 20 } },
    };
}
