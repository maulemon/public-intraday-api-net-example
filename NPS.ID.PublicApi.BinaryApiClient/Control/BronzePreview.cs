using NPS.ID.PublicApi.BinaryApiClient.Pmd;
using NPS.Intraday.Edge.PMD.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Control;

/// <summary>
/// Translation preview (R-17): the bronze rows the PowerDesk connector would write for BPMD data, with the stateless
/// B24 filters evaluated. Mapping per BPMD-impact-analysis Appendix A; filters per Appendix C:
/// <list type="bullet">
/// <item>S-C1 contract has no state in a PD area; S-C2 market other than N_1/N_2; S-C4 delivery ended more than 14 days
///   ago; S-C3 unmapped product type → failed document (not filtered, B24a)</item>
/// <item>S-L1 empty delta book; S-L2 book whose contract is unknown or filtered</item>
/// <item>S-C5 (unchanged contract delta) and S-L3 (tombstone never sent) need the connector's stream state and are
///   not evaluated here</item>
/// </list>
/// Property names follow Appendix A; check them against PowerDesk-Models before relying on exact names.
/// </summary>
public static class BronzePreview
{
    private static readonly Dictionary<ProductType, string> ProductMap = new()
    {
        [ProductType.P15Min] = "P15MIN",
        [ProductType.P30Min] = "P30MIN",
        [ProductType.P60Min] = "P60MIN",
        [ProductType.Block2H] = "BLOCK_2H",
        [ProductType.Block4H] = "BLOCK_4H",
        [ProductType.Don] = "DON",
        [ProductType.Db34] = "DB34",
        [ProductType.Dp] = "DP",
        [ProductType.Dep] = "DEP",
        [ProductType.Db] = "DB",
        [ProductType.CustomBlock] = "CUSTOM_BLOCK",
    };

    public static readonly int[] DefaultPdAreas = [8, 9, 10, 11];

    private static string ContractId(MarketType market, long id) => market == MarketType.Xbid ? $"NX_{id}" : $"NI_{id}";
    private static string OrderId(MarketType market, long id) => market == MarketType.Xbid ? $"X{id}" : $"I{id}";
    private static DateTimeOffset? Time(long ms) => ms == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(ms);

    // -------------------------------------------------------------------------
    // Contracts
    // -------------------------------------------------------------------------

    public static object Contract(Contract c, IReadOnlySet<int> pdAreas, DateTimeOffset now)
    {
        var filters = ContractFilters(c, pdAreas, now);
        var product = ProductMap.GetValueOrDefault(c.ProductType);
        return new
        {
            row = new
            {
                ContractId = ContractId(c.MarketType, c.ContractId),
                c.ContractName,
                c.DurationSeconds,
                c.ResolutionSeconds,
                c.Predefined,
                Deleted = false,
                DlvryStart = Time(c.DeliveryStartMs),
                DlvryEnd = Time(c.DeliveryEndMs),
                DlvryAreaState = c.DeliveryAreaStates
                    .Where(s => pdAreas.Contains(s.DeliveryAreaId))
                    .Select(s => new
                    {
                        DlvryAreaId = s.DeliveryAreaId,
                        State = s.State.ToString().ToUpperInvariant(),
                        OpenAt = Time(s.OpenAtMs),
                        ClosedAt = Time(s.ClosedAtMs),
                    }),
                c.MarketId,
                ShortDisplayName = c.ContractName,
                MediumDisplayName = c.ContractName,
                ProductType = product ?? $"(unmapped {c.ProductType})",
                ProductId = (string?)null,
                UpdatedAt = Time(c.UpdatedAtMs),
            },
            written = filters.Filtered is null,
            filters.Filtered,
            filters.FailedDocument,
            filters.Warnings,
        };
    }

    private static (string? Filtered, string? FailedDocument, List<string> Warnings) ContractFilters(
        Contract c, IReadOnlySet<int> pdAreas, DateTimeOffset now)
    {
        var warnings = new List<string>();
        string? filtered = null;
        if (!c.DeliveryAreaStates.Any(s => pdAreas.Contains(s.DeliveryAreaId))) filtered = "S-C1 no state in a PD area";
        else if (c.MarketId is not ("N_1" or "N_2")) filtered = $"S-C2 market {c.MarketId}";
        else if (c.DeliveryEndMs < now.AddDays(-14).ToUnixTimeMilliseconds()) filtered = "S-C4 delivery ended more than 14 days ago";

        string? failed = null;
        if (!ProductMap.ContainsKey(c.ProductType)) failed = $"S-C3/B24a unmapped product {c.ProductType}";
        else if (c.DeliveryAreaStates.Any(s => pdAreas.Contains(s.DeliveryAreaId) && (s.OpenAtMs == 0 || s.ClosedAtMs == 0)))
            failed = "B30 open_at_ms or closed_at_ms is 0 in a PD area";
        if (c.UpdatedAtMs == 0) warnings.Add("B23 updated_at_ms = 0: logged and dropped");
        return (filtered, failed, warnings);
    }

    // -------------------------------------------------------------------------
    // Local view
    // -------------------------------------------------------------------------

    /// <summary>One <c>LocalViewRow</c> for a book (from a frame, or the current rebuilt state as a snapshot).</summary>
    public static object Book(int area, MarketType market, long contractId, long revision, bool isSnapshot,
        IEnumerable<Order> buy, IEnumerable<Order> sell, DateTimeOffset receivedAt, ContractCache contracts,
        IReadOnlySet<int> pdAreas, DateTimeOffset now)
    {
        var orders = buy.Select(o => (o, "BUY")).Concat(sell.Select(o => (o, "SELL"))).ToList();
        var contract = contracts.Get(contractId);

        string? filtered = null;
        if (!pdAreas.Contains(area)) filtered = $"area {area} is not a PD area";
        else if (!isSnapshot && orders.Count == 0) filtered = "S-L1 empty delta book";
        else if (contract is null) filtered = "S-L2 contract unknown (csub first, or the book arrived before its contract)";
        else if (ContractFilters(contract, pdAreas, now).Filtered is { } why) filtered = $"S-L2 contract filtered: {why}";

        return new
        {
            row = new
            {
                ContractId = ContractId(market, contractId),
                DeliveryAreaId = area,
                RevisionNo = revision,
                UpdatedAt = receivedAt,
                IsSnapshot = isSnapshot,
                Orders = orders.Select(x => new
                {
                    OrderId = OrderId(market, x.o.OrderId),
                    Side = x.Item2,
                    Price = x.o.Price,
                    Qty = x.o.Quantity,
                    CreatedAt = Time(x.o.CreatedAtMs),
                    UpdatedAt = receivedAt,
                    Deleted = x.o.Quantity == 0,
                    DeliveryAreaId = area,
                }),
            },
            written = filtered is null,
            filtered,
            warnings = orders.Any(x => x.o.CreatedAtMs == 0) ? new[] { "NPQ10 created_at_ms = 0 on some orders (TTL risk)" } : [],
            notEvaluated = "S-L3 (tombstone for an order never sent) needs the connector's stream state",
        };
    }

    /// <summary>Rows for a whole recorded frame (contract or local_view).</summary>
    public static object Frame(ServerFrame frame, DateTimeOffset receivedAt, ContractCache contracts, IReadOnlySet<int> pdAreas)
    {
        var now = receivedAt;
        switch (frame.PayloadCase)
        {
            case ServerFrame.PayloadOneofCase.Contract:
                var rows = frame.Contract.Contracts.Select(c => Contract(c, pdAreas, now)).ToList();
                return new
                {
                    type = "contract",
                    isSnapshot = frame.Contract.IsSnapshot,
                    received = rows.Count,
                    notEvaluated = "S-C5 (unchanged delta) needs the connector's stream state",
                    rows,
                };
            case ServerFrame.PayloadOneofCase.LocalView:
                var lv = frame.LocalView;
                var books = lv.LocalViews.Select(b => Book(lv.DeliveryAreaId, b.MarketType, b.ContractId, b.RevisionNo, lv.IsSnapshot,
                    b.BuyOrders, b.SellOrders, receivedAt, contracts, pdAreas, now)).ToList();
                return new { type = "local_view", area = lv.DeliveryAreaId, isSnapshot = lv.IsSnapshot, received = books.Count, rows = books };
            default:
                throw new ArgumentException($"Frame type {frame.PayloadCase} has no bronze mapping (contract and local_view only).");
        }
    }
}
