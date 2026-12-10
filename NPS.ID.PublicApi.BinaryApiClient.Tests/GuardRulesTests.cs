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

    [Fact] public void Expire_missing() => Assert.Equal("expire", Rule(Buy() with { ExpireTimeMs = null }, Context()));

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

    [Fact] public void Limit_entries() => Assert.Equal("limit-entries", Rule(Buy(), Context() with { Entries = 20 }));

    [Fact] public void Limit_modifies() =>
        Assert.Equal("limit-modifies", Rule(Buy() with { Cmd = "modify", OrderId = 9000001 }, Context() with { Modifies = 20 }));

    [Fact] public void Defaults_refuse_everything()
    {
        // A guard switched on without any other setting refuses (empty lists, MaxQuantity 0).
        var verdict = GuardRules.Evaluate(Buy(), new TradingGuardSettings { Enabled = true }, Context());
        Assert.False(verdict.Allowed);
    }
}
