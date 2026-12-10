using NPS.Intraday.Edge.Trading.V2;
using PmdContract = NPS.Intraday.Edge.PMD.V2.Contract;
using PmdContractState = NPS.Intraday.Edge.PMD.V2.ContractState;
using PmdMarketType = NPS.Intraday.Edge.PMD.V2.MarketType;

namespace NPS.ID.PublicApi.BinaryApiClient.Trading;

/// <summary>An order or modify as the guard sees it (the values after the command). <c>TargetPortfolio</c>: the portfolio of a <c>cross</c> target, when known. <c>ClientOrderId</c>: set for <c>order</c> only (null = not checked).</summary>
public sealed record GuardRequest(
    string Cmd, MarketType Market, int Area, long ContractId, OrderSide Side, long Price, long Quantity,
    OrderTimeInForce Tif, long? ExpireTimeMs, string Portfolio, long? OrderId = null, string? TargetPortfolio = null, string? ClientOrderId = null);

/// <summary>Everything the rules look at besides the request.</summary>
public sealed record GuardContext(
    string TradingHost, DateTimeOffset Now, PmdContract? Contract, bool AreaKnown, long? BestBid, long? BestAsk,
    IReadOnlyList<long> OwnOppositePrices, int ActiveOrders, int Entries, int Modifies, bool Tripped, bool Ours = true);

/// <summary>Outcome of the rules: <c>Rule</c> is <c>ok</c> or the name of the first rule that refused.</summary>
public sealed record GuardVerdict(string Rule, string? Detail, string? Bypassed = null)
{
    public bool Allowed => Rule == "ok";
}

/// <summary>The order guard's rules (R-42), as a pure function so every rule can be unit-tested.</summary>
public static class GuardRules
{
    /// <summary>
    /// With <paramref name="force"/>: refuses only <c>tripped</c>, <c>force-not-allowed</c> (AllowForce off) and <c>test-host</c>
    /// (checked even when RequireTestHost is false); otherwise the rules still run and the first refusal is returned as <c>Bypassed</c>.
    /// </summary>
    public static GuardVerdict Evaluate(GuardRequest r, TradingGuardSettings s, GuardContext c, bool force = false, bool foreign = false)
    {
        if (r.Cmd == "cross") return EvaluateCross(r, s, c, force);
        if (foreign)
        {
            // foreign=yes (R4, P2-P4): not-ours is waived; AllowForeign, test host (even when RequireTestHost is off) and portfolio are required.
            if (c.Tripped) return new("tripped", "the guard tripped; no orders until restart");
            if (!s.AllowForeign) return new("foreign-not-allowed", "Trading:Guard:AllowForeign is false");
            if (!c.TradingHost.Contains(".test.", StringComparison.OrdinalIgnoreCase))
                return new("test-host", "the Trading host does not contain '.test.'");
            if (!s.Portfolios.Contains(r.Portfolio, StringComparer.Ordinal))
                return new("portfolio", "portfolio is not in Portfolios");
            if (r.Cmd == "deac") return new("ok", null);
            c = c with { Ours = true };
        }
        if (!force) return EvaluateRules(r, s, c);
        if (c.Tripped) return new("tripped", "the guard tripped; no orders until restart");
        if (!s.AllowForce) return new("force-not-allowed", "Trading:Guard:AllowForce is false");
        if (!c.TradingHost.Contains(".test.", StringComparison.OrdinalIgnoreCase))
            return new("test-host", "the Trading host does not contain '.test.'");
        var normal = EvaluateRules(r, s, c);
        return new("ok", null, normal.Allowed ? "none" : normal.Rule);
    }

    /// <summary>
    /// <c>cross</c> (R5, P2, P4): <c>tripped</c> and the test host (even when RequireTestHost is off) always; a target that is not ours
    /// (<c>c.Ours</c> false) needs AllowForeign and a known, listed portfolio (<see cref="GuardRequest.TargetPortfolio"/>; unknown is refused, also with force). Then the
    /// normal rules except <c>tif</c>, <c>expire</c>, <c>distance</c> and <c>self-cross</c>; with <paramref name="force"/> (AllowForce) the first refusal is only reported as <c>Bypassed</c>.
    /// </summary>
    private static GuardVerdict EvaluateCross(GuardRequest r, TradingGuardSettings s, GuardContext c, bool force)
    {
        if (c.Tripped) return new("tripped", "the guard tripped; no orders until restart");
        if (!c.TradingHost.Contains(".test.", StringComparison.OrdinalIgnoreCase))
            return new("test-host", "the Trading host does not contain '.test.'");
        if (!c.Ours)
        {
            if (!s.AllowForeign) return new("foreign-not-allowed", "Trading:Guard:AllowForeign is false");
            // F1/QM3: an unknown portfolio (local-view-only target) is refused, and force does not bypass it.
            if (r.TargetPortfolio is not { } tp)
                return new("portfolio", "cross target portfolio unknown (not in the order cache): subscribe oersub, or the order is not the company's");
            if (!s.Portfolios.Contains(tp, StringComparer.Ordinal))
                return new("portfolio", "the target's portfolio is not in Portfolios");
        }
        if (force && !s.AllowForce) return new("force-not-allowed", "Trading:Guard:AllowForce is false");
        var normal = EvaluateRules(r, s, c with { Ours = true });
        return force ? new("ok", null, normal.Allowed ? "none" : normal.Rule) : normal;
    }

    private static GuardVerdict EvaluateRules(GuardRequest r, TradingGuardSettings s, GuardContext c)
    {
        static GuardVerdict No(string rule, string detail) => new(rule, detail);
        var cross = r.Cmd == "cross"; // no tif, expire, distance or self-cross rule for cross (R5)
        var market = MarketName(r.Market);

        if (c.Tripped) return No("tripped", "the guard tripped; no orders until restart");
        if (s.RequireTestHost && !c.TradingHost.Contains(".test.", StringComparison.OrdinalIgnoreCase))
            return No("test-host", "the Trading host does not contain '.test.'");
        if (!c.Ours) return No("not-ours", $"order {r.OrderId} was not entered by this process");
        if (!s.Allowed.Any(a => a.Market.Equals(market, StringComparison.OrdinalIgnoreCase) && a.Area == r.Area))
            return No("market-area", $"{market} area {r.Area} is not in Allowed");
        if (!s.Portfolios.Contains(r.Portfolio, StringComparer.Ordinal))
            return No("portfolio", "portfolio is not in Portfolios");
        if (r.ClientOrderId is not null && string.IsNullOrWhiteSpace(r.ClientOrderId)) // NP rejects "" and whitespace-only ids (MISSING_REQUIRED_FIELD)
            return No("client-order-id", "empty client order id");

        if (c.Contract is null) return No("contract-state", $"contract {r.ContractId} is not in the contract cache (csub?)");
        var areaState = c.Contract.DeliveryAreaStates.FirstOrDefault(a => a.DeliveryAreaId == r.Area);
        if (areaState is null || areaState.State != PmdContractState.Acti)
            return No("contract-state", $"contract {r.ContractId} is {areaState?.State.ToString() ?? "not listed"} in area {r.Area}");
        if (c.Contract.MarketType != ToPmd(r.Market))
            return No("contract-state", $"contract {r.ContractId} is {c.Contract.MarketType}, not {market}");

        var leadHours = s.MinLeadHours.TryGetValue(market, out var h) ? h : 0;
        var start = DateTimeOffset.FromUnixTimeMilliseconds(c.Contract.DeliveryStartMs);
        if (start - c.Now < TimeSpan.FromHours(leadHours))
            return No("lead-time", $"delivery starts in {(start - c.Now).TotalHours:0.##} h, at least {leadHours} h needed");

        if (r.Quantity <= 0 || r.Quantity > s.MaxQuantity)
            return No("quantity", $"quantity {r.Quantity} is not within 1..{s.MaxQuantity}");

        if (!cross)
        {
            var tif = TifName(r.Tif);
            if (!s.AllowedTif.Contains(tif, StringComparer.OrdinalIgnoreCase))
                return No("tif", $"time in force {tif} is not in AllowedTif");

            // IOC and FOK never rest, so they need no expiry; GTD and GFS (rests to the end of the session) do.
            if (r.Tif is not (OrderTimeInForce.Ioc or OrderTimeInForce.Fok))
            {
                if (r.ExpireTimeMs is not { } expire)
                    return No("expire", "no expiry");
                var expireIn = DateTimeOffset.FromUnixTimeMilliseconds(expire) - c.Now;
                if (expireIn <= TimeSpan.Zero || expireIn > TimeSpan.FromMinutes(s.MaxExpireMinutes))
                    return No("expire", $"expiry in {expireIn.TotalMinutes:0.#} min, must be within 0..{s.MaxExpireMinutes} min");
            }
        }

        if (!c.AreaKnown)
            return No("book-unknown", $"local view of area {r.Area} not known (lvsub {r.Area} and wait for its snapshot)");

        if (cross) { /* no distance rule for cross */ }
        else if (r.Side == OrderSide.Buy)
        {
            if (c.BestAsk is { } ask)
            {
                var limit = ask - Distance(ask, s);
                if (r.Price > limit) return No("distance", $"buy {r.Price} > best ask {ask} - distance = {limit}");
            }
            else if (r.Price > s.EmptyBookMaxBuy)
                return No("distance", $"no asks: buy {r.Price} > EmptyBookMaxBuy {s.EmptyBookMaxBuy}");
        }
        else if (r.Side == OrderSide.Sell)
        {
            if (c.BestBid is { } bid)
            {
                var limit = bid + Distance(bid, s);
                if (r.Price < limit) return No("distance", $"sell {r.Price} < best bid {bid} + distance = {limit}");
            }
            else if (r.Price < s.EmptyBookMinSell)
                return No("distance", $"no bids: sell {r.Price} < EmptyBookMinSell {s.EmptyBookMinSell}");
        }
        else
        {
            return No("distance", "side not set");
        }

        // Sees only orders already active or pending, not other orders of the same batch.
        if (!cross)
        {
            foreach (var own in c.OwnOppositePrices)
                if (r.Side == OrderSide.Buy ? r.Price >= own : r.Price <= own)
                    return No("self-cross", $"would cross our own {(r.Side == OrderSide.Buy ? "sell" : "buy")} order at {own}");
        }

        if (r.Cmd is "order" or "cross")
        {
            if (c.ActiveOrders >= s.MaxActiveOrders) return No("limit-active", $"{c.ActiveOrders} active of max {s.MaxActiveOrders}");
            if (c.Entries >= s.MaxEntriesPerRun) return No("limit-entries", $"{c.Entries} entries of max {s.MaxEntriesPerRun}");
        }
        else if (c.Modifies >= s.MaxModifiesPerRun)
        {
            return No("limit-modifies", $"{c.Modifies} modifies of max {s.MaxModifiesPerRun}");
        }

        return new GuardVerdict("ok", null);
    }

    private static long Distance(long price, TradingGuardSettings s) =>
        Math.Max((long)Math.Ceiling(Math.Abs(price) * s.MinDistancePercent / 100.0), s.MinDistanceAbs);

    public static string MarketName(MarketType m) => m switch
    {
        MarketType.Local => "LOCAL",
        MarketType.Xbid => "XBID",
        _ => m.ToString().ToUpperInvariant(),
    };

    public static string TifName(OrderTimeInForce t) => t switch
    {
        OrderTimeInForce.Gtd => "GTD",
        OrderTimeInForce.Gfs => "GFS",
        OrderTimeInForce.Ioc => "IOC",
        OrderTimeInForce.Fok => "FOK",
        _ => "UNSPECIFIED",
    };

    private static PmdMarketType ToPmd(MarketType m) => m switch
    {
        MarketType.Local => PmdMarketType.Local,
        MarketType.Xbid => PmdMarketType.Xbid,
        _ => PmdMarketType.None,
    };
}
