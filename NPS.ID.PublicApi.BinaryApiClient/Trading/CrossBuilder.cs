using NPS.Intraday.Edge.Trading.V2;
using PmdMarketType = NPS.Intraday.Edge.PMD.V2.MarketType;

namespace NPS.ID.PublicApi.BinaryApiClient.Trading;

/// <summary>A resting order that <c>cross</c> (R5) matches: from the OER cache or from a local view book.</summary>
/// <param name="Portfolio">The target's portfolio when known (OER cache); the local view does not carry it.</param>
/// <param name="Quantity">Remaining quantity.</param>
public sealed record CrossTarget(long OrderId, MarketType Market, int Area, long ContractId, OrderSide Side, long Price, long Quantity, string? Portfolio, bool FromCache);

/// <summary>Finds the target of <c>cross</c> and turns it into <c>order</c> overrides, so <see cref="OrderBuilder.BuildOrderEntry"/> builds the order. No connection dependencies.</summary>
public static class CrossBuilder
{
    private static readonly string[] TypedKeys = ["qty", "tif", "portfolio", "area"];

    /// <summary>The OER cache first (a cached target must be ACTI, else a command error), then the local view books of all subscribed areas (<paramref name="localView"/>); not found names both.</summary>
    public static CrossTarget Find(string idText, OrderCache orders, Func<long, CrossTarget?> localView)
    {
        if (!long.TryParse(idText, out var id)) throw new CommandException($"cross needs a numeric order id, got '{idText}'.");
        var matches = orders.All.Where(o => o.OrderId == id).ToList();
        if (matches.Count > 1) throw new CommandException($"cross target {id} is ambiguous (several markets).");
        var oer = matches.FirstOrDefault();
        if (oer is not null && oer.State != OrderState.Acti)
            throw new CommandException($"cross target {id} is not active (state {oer.State.ToString().ToUpperInvariant()}).");
        if (oer is not null)
            return new CrossTarget(id, oer.MarketType, oer.DeliveryAreaId, oer.ContractId, oer.Side, oer.UnitPrice,
                oer.HasRemainingQuantity ? oer.RemainingQuantity : oer.Quantity, oer.PortfolioId, true);
        return localView(id) ?? throw new CommandException(
            $"Order {id} not found in the order cache ({orders.Count} orders; oersub?) nor in the local view books (lvsub <area> and wait for its snapshot).");
    }

    /// <summary>Maps a local view book entry to a target (the book side is the target's side).</summary>
    public static CrossTarget FromBook(long orderId, int area, PmdMarketType market, long contractId, bool isBuy, long price, long quantity) =>
        new(orderId, market == PmdMarketType.Xbid ? MarketType.Xbid : MarketType.Local, area, contractId, isBuy ? OrderSide.Buy : OrderSide.Sell, price, quantity, null, false);

    /// <summary>
    /// The <c>order</c> overrides for the crossing order: opposite side, the target's price, contract, area and market; IOC unless
    /// <c>tif=</c>; quantity = remaining unless <c>qty=</c>; portfolio = <c>portfolio=</c> or the first of <paramref name="preferred"/>
    /// (the guard's list; empty = any) with WRITE on the area.
    /// </summary>
    public static Dictionary<string, string> Overrides(CrossTarget t, IReadOnlyDictionary<string, string> typed, ConfigurationCache configuration, IReadOnlyList<string> preferred)
    {
        foreach (var k in typed.Keys)
            if (!TypedKeys.Contains(k, StringComparer.OrdinalIgnoreCase))
                throw new CommandException($"cross accepts only qty= tif= portfolio= area= and force, not '{k}='.");
        var area = typed.TryGetValue("area", out var a) ? (int.TryParse(a, out var pa) ? pa : throw new CommandException($"Invalid area id '{a}'.")) : t.Area;
        var o = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["side"] = t.Side == OrderSide.Buy ? "sell" : "buy",
            ["price"] = t.Price.ToString(),
            ["contract"] = t.ContractId.ToString(),
            ["area"] = area.ToString(),
            ["market"] = t.Market.ToString(),
            ["tif"] = typed.GetValueOrDefault("tif", "ioc"),
            ["qty"] = typed.GetValueOrDefault("qty", t.Quantity.ToString()),
            ["portfolio"] = typed.TryGetValue("portfolio", out var p) ? p : DefaultPortfolio(area, configuration, preferred),
        };
        return o;
    }

    private static string DefaultPortfolio(int area, ConfigurationCache configuration, IReadOnlyList<string> preferred)
    {
        var writable = configuration.GetTradablePortfolios().Where(p => p.Areas.Any(x => x.AreaId == area)).Select(p => p.Id).ToList();
        var pick = preferred.Count == 0 ? writable.FirstOrDefault() : preferred.FirstOrDefault(writable.Contains);
        return pick ?? throw new CommandException(configuration.HasData
            ? $"No {(preferred.Count == 0 ? "" : "Guard:Portfolios ")}portfolio with WRITE on area {area}: pass portfolio=<id>."
            : "No configuration in cache (cfgsub?): pass portfolio=<id>.");
    }
}
