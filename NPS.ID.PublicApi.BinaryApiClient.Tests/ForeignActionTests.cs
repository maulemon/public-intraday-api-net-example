using NPS.ID.PublicApi.BinaryApiClient;
using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Pmd;
using NPS.ID.PublicApi.BinaryApiClient.Trading;
using NPS.Intraday.Edge.Trading.V2;
using PmdV2 = NPS.Intraday.Edge.PMD.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

/// <summary>foreign=yes on deac / modify (R4, P2-P4): rule chain and requests built without the order cache.</summary>
public class ForeignActionTests
{
    private const string TestHost = "wss://intraday-trading-api-binary-ws.test.nordpoolgroup.com/api/v2/{0}";
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 6, 0, 0, TimeSpan.Zero);

    private static TradingGuardSettings Settings(bool allow = true, bool requireTestHost = false) => new()
    {
        Enabled = true, AllowForeign = allow, RequireTestHost = requireTestHost, Portfolios = ["PF-TEST"],
    };

    private static GuardRequest Deac(string portfolio = "PF-TEST") =>
        new("deac", MarketType.Local, 0, 0, OrderSide.Unspecified, 0, 0, OrderTimeInForce.Unspecified, null, portfolio, 7);

    private static GuardContext Context(string host = TestHost, bool ours = false) =>
        new(host, Now, null, false, null, null, [], 0, 0, 0, false, ours);

    private static string Rule(GuardRequest r, GuardContext c, TradingGuardSettings s, bool foreign) =>
        GuardRules.Evaluate(r, s, c, foreign: foreign).Rule;

    [Fact] public void Not_ours_without_foreign_is_refused() => Assert.Equal("not-ours", Rule(Deac(), Context(), Settings(), false));

    [Fact] public void Foreign_deac_allowed_with_test_host_and_listed_portfolio() => Assert.Equal("ok", Rule(Deac(), Context(), Settings(), true));

    [Fact] public void Foreign_needs_AllowForeign() => Assert.Equal("foreign-not-allowed", Rule(Deac(), Context(), Settings(allow: false), true));

    [Fact] public void Foreign_checks_test_host_even_when_not_required() =>
        Assert.Equal("test-host", Rule(Deac(), Context("ws://127.0.0.1:5099/trd/{0}"), Settings(requireTestHost: false), true));

    [Fact] public void Foreign_portfolio_must_be_listed() => Assert.Equal("portfolio", Rule(Deac("OTHER"), Context(), Settings(), true));

    [Fact] public void Foreign_still_refused_when_tripped() =>
        Assert.Equal("tripped", Rule(Deac(), Context() with { Tripped = true }, Settings(), true));

    [Fact] public void Foreign_modify_runs_the_normal_rules_except_not_ours() =>
        // Past not-ours, the next refusing rule is market-area (Allowed is empty here).
        Assert.Equal("market-area", Rule(Deac() with { Cmd = "modify" }, Context(), Settings(), true));

    // ---- requests built without the cache ----

    private static OrderBuilder Builder(OrderCache? cache = null) => new(new ContractCache(), new ConfigurationCache(), cache ?? new OrderCache());

    private static Dictionary<string, string> Keys(params string[] kv) => CommandLine.ParseOverrides(kv);

    [Fact] public void Uncached_deac_by_order_id_builds_a_ref_without_revision()
    {
        var m = Builder().BuildDeactivate("42", Keys("portfolio=P", "market=xbid", "foreign=yes"), foreign: true);
        var r = Assert.Single(m.Deactivate.Refs);
        Assert.Equal(MarketType.Xbid, m.MarketType);
        Assert.Equal(42, r.OrderId);
        Assert.Equal("P", r.PortfolioId);
        Assert.False(r.HasRevision);
    }

    [Fact] public void Uncached_deac_by_client_order_id_including_empty()
    {
        foreach (var id in new[] { "abc", "" })
        {
            var m = Builder().BuildDeactivate(null, Keys($"clientOrderId={id}", "portfolio=P", "market=local"), foreign: true);
            var r = Assert.Single(m.Deactivate.Refs);
            Assert.Equal(OrderRef.IdOneofCase.ClientOrderId, r.IdCase);
            Assert.Equal(id, r.ClientOrderId);
        }
    }

    [Fact] public void Uncached_deac_needs_portfolio_and_market()
    {
        Assert.Contains("portfolio=", Assert.Throws<CommandException>(() => Builder().BuildDeactivate("42", Keys("market=local"), foreign: true)).Message);
        Assert.Contains("market=", Assert.Throws<CommandException>(() => Builder().BuildDeactivate("42", Keys("portfolio=P"), foreign: true)).Message);
    }

    [Fact] public void Uncached_deac_without_foreign_keeps_the_cache_error() =>
        Assert.Contains("No orders in cache", Assert.Throws<CommandException>(() => Builder().BuildDeactivate("42")).Message);

    [Fact] public void Cached_target_is_used_even_with_foreign()
    {
        var cache = new OrderCache();
        cache.Apply(new OrderExecutionReportPayload
        {
            OrderExecutionReports = { new OrderExecutionReport { OrderId = 42, MarketType = MarketType.Local, PortfolioId = "CACHED", ClientOrderId = "c" } },
        });
        var r = Assert.Single(Builder(cache).BuildDeactivate("42", Keys("foreign=yes"), foreign: true).Deactivate.Refs);
        Assert.Equal("CACHED", r.PortfolioId);
    }

    [Fact] public void Uncached_modify_is_built_from_typed_values()
    {
        var m = Builder().BuildModify("42", Keys("contract=9", "qty=5", "price=10", "tif=gfs", "portfolio=P", "market=xbid", "area=8", "side=buy"), foreign: true);
        var item = Assert.Single(m.Modify.Items);
        Assert.Equal(42, item.Ref.OrderId);
        Assert.False(item.Ref.HasRevision);
        Assert.Equal((9, 5, 10), (item.Payload.ContractId, item.Payload.Quantity, item.Payload.UnitPrice));
        Assert.Equal(OrderTimeInForce.Gfs, item.Payload.TimeInForce);
    }

    [Fact] public void Uncached_modify_names_the_missing_keys_and_needs_expiry_for_gtd()
    {
        var e = Assert.Throws<CommandException>(() => Builder().BuildModify("42", Keys("qty=5"), foreign: true));
        Assert.Contains("contract= qty= price= tif=", e.Message);
        Assert.Throws<CommandException>(() => Builder().BuildModify("42", Keys("contract=9", "qty=5", "price=10", "tif=gtd", "portfolio=P", "market=local", "area=8", "side=buy"), foreign: true));
        Assert.True(Builder().BuildModify("42", Keys("contract=9", "qty=5", "price=10", "tif=gtd", "portfolio=P", "market=local", "area=8", "side=buy", "expireAt=1700000000123"), foreign: true)
            .Modify.Items[0].Payload.HasExpireTimeMs);
    }

    [Fact] public void Uncached_modify_without_area_errors_with_the_needs_list() =>
        Assert.Contains("area=", Assert.Throws<CommandException>(() =>
            Builder().BuildModify("42", Keys("contract=9", "qty=5", "price=10", "tif=gfs", "portfolio=P", "market=local", "area=8"), foreign: true)).Message);

    [Fact] public void Uncached_modify_without_side_errors_with_the_needs_list() =>
        Assert.Contains("side=", Assert.Throws<CommandException>(() =>
            Builder().BuildModify("42", Keys("contract=9", "qty=5", "price=10", "tif=gfs", "portfolio=P", "market=local", "area=8"), foreign: true)).Message);

    [Fact] public void Foreign_modify_with_typed_area_in_Allowed_passes_market_area()
    {
        var s = Settings();
        s.Allowed = [new GuardMarketArea { Market = "LOCAL", Area = 8 }];
        var r = Deac() with { Cmd = "modify", Area = 8 };
        Assert.Equal("market-area", Rule(r with { Area = 0 }, Context(), s, true));
        Assert.Equal("contract-state", Rule(r, Context(), s, true)); // past market-area and portfolio
    }

    [Fact] public void Foreign_modify_with_typed_area_and_side_reaches_ok()
    {
        var s = Settings(requireTestHost: true);
        s.Allowed = [new GuardMarketArea { Market = "LOCAL", Area = 33 }];
        s.MaxQuantity = 1000; s.AllowedTif = ["GTD"]; s.MaxExpireMinutes = 60; s.MaxModifiesPerRun = 5; s.EmptyBookMaxBuy = 10;
        var contract = new PmdV2.Contract
        {
            ContractId = 1004, MarketType = PmdV2.MarketType.Local, DeliveryStartMs = Now.AddHours(13).ToUnixTimeMilliseconds(),
            DeliveryAreaStates = { new PmdV2.ContractDeliveryAreaState { DeliveryAreaId = 33, State = PmdV2.ContractState.Acti } },
        };
        var c = Context() with { Contract = contract, AreaKnown = true };
        var r = new GuardRequest("modify", MarketType.Local, 33, 1004, OrderSide.Buy, 10, 1000, OrderTimeInForce.Gtd,
            Now.AddMinutes(55).ToUnixTimeMilliseconds(), "PF-TEST", 7);
        Assert.Equal("ok", Rule(r, c, s, true));
        Assert.Equal("distance", Rule(r with { Side = OrderSide.Unspecified }, c, s, true));
    }

    [Fact] public void Keyed_deac_without_foreign_is_a_clean_error_or_uses_the_cache()
    {
        var keys = Keys("clientOrderId=x", "portfolio=P", "market=local");
        Assert.Contains("foreign=yes", Assert.Throws<CommandException>(() => Builder().BuildDeactivate(null, keys)).Message);
        var cache = new OrderCache();
        cache.Apply(new OrderExecutionReportPayload { OrderExecutionReports = { new OrderExecutionReport { OrderId = 5, MarketType = MarketType.Local, PortfolioId = "C", ClientOrderId = "x" } } });
        Assert.Contains("foreign=yes", Assert.Throws<CommandException>(() => Builder(cache).BuildDeactivate(null, Keys("clientOrderId=y"))).Message);
        Assert.Equal(5, Builder(cache).BuildDeactivate(null, Keys("clientOrderId=x")).Deactivate.Refs[0].OrderId);
    }

    [Fact] public void Cached_client_order_id_with_equals_resolves_positionally()
    {
        var cache = new OrderCache();
        cache.Apply(new OrderExecutionReportPayload { OrderExecutionReports = { new OrderExecutionReport { OrderId = 6, MarketType = MarketType.Local, PortfolioId = "C", ClientOrderId = "a=b" } } });
        Assert.Equal(6, Builder(cache).BuildDeactivate("a=b").Deactivate.Refs[0].OrderId);
    }

    [Fact] public void ParseForeign_accepts_yes_no_and_rejects_the_rest()
    {
        Assert.True(OrderBuilder.ParseForeign(Keys("foreign=YES")));
        Assert.False(OrderBuilder.ParseForeign(Keys("foreign=no")));
        Assert.False(OrderBuilder.ParseForeign(Keys()));
        Assert.Throws<CommandException>(() => OrderBuilder.ParseForeign(Keys("foreign=maybe")));
    }
}
