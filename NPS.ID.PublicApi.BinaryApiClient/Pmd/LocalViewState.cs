using NPS.ID.PublicApi.BinaryApiClient.Recording;
using NPS.Intraday.Edge.PMD.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Pmd;

/// <summary>
/// Rebuilds local view order books (per delivery area / market / contract) from snapshot + delta frames and
/// reports anything that does not fit a straightforward reading of the protocol. The rules being checked are
/// assumptions to verify against the real market, not facts:
/// <list type="bullet">
/// <item>a delta for an area arrives only after a snapshot for that area (per WebSocket session)</item>
/// <item><c>revision_no</c> per book increases by exactly 1 with every delta</item>
/// <item>a snapshot replaces the whole book of each contract it lists (a repeat with the same revision right after a
/// snapshot is treated as the same book continuing in another frame, and reported)</item>
/// <item><c>quantity = 0</c> deletes a known order; snapshots never contain deleted orders</item>
/// <item>an order id lives on one side only; a book is not crossed (best bid &lt; best ask)</item>
/// <item>every contract in local view is known on the contract stream (when subscribed)</item>
/// </list>
/// Order replacement in place (same order id, new price/quantity) is counted, not reported — it is behaviour to observe.
/// </summary>
public sealed class LocalViewState(ContractCache contracts, CheckReporter checks)
{
    private const string Area = "localview";

    private sealed class BookState(int area, MarketType market, long contractId)
    {
        public int AreaId { get; } = area;
        public MarketType Market { get; } = market;
        public long ContractId { get; } = contractId;
        public long Revision;
        public readonly Dictionary<long, Order> Buy = new();
        public readonly Dictionary<long, Order> Sell = new();
        public long Snapshots, Deltas, Adds, Updates, Deletes;
        public DateTime LastUpdate;
        public bool LastWasSnapshot;
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<(int Area, MarketType Market, long Contract), BookState> _books = new();
    private readonly HashSet<int> _areasWithSnapshot = [];
    private readonly Dictionary<int, (long Snapshot, long Delta)> _framesPerArea = new();
    private string? _wsSession;

    /// <summary>Server-side subscriptions do not survive a new WebSocket session, so state starts empty.</summary>
    public void NewSession(string wsSession)
    {
        lock (_lock)
        {
            _wsSession = wsSession;
            _books.Clear();
            _areasWithSnapshot.Clear();
            _framesPerArea.Clear();
        }
    }

    public void Apply(LocalViewPayload payload)
    {
        lock (_lock)
        {
            var area = payload.DeliveryAreaId;
            var frames = _framesPerArea.GetValueOrDefault(area);
            _framesPerArea[area] = payload.IsSnapshot ? (frames.Snapshot + 1, frames.Delta) : (frames.Snapshot, frames.Delta + 1);

            if (payload.IsSnapshot)
                _areasWithSnapshot.Add(area);
            else if (!_areasWithSnapshot.Contains(area))
                Report("delta-before-snapshot", new { area, contracts = payload.LocalViews.Select(l => l.ContractId) });

            foreach (var lv in payload.LocalViews)
                ApplyBook(area, payload.IsSnapshot, lv);
        }
    }

    private void ApplyBook(int area, bool isSnapshot, LocalView lv)
    {
        var key = (area, lv.MarketType, lv.ContractId);
        if (!_books.TryGetValue(key, out var book))
        {
            _books[key] = book = new BookState(area, lv.MarketType, lv.ContractId);
            if (contracts.Count > 0 && contracts.Get(lv.ContractId) is null)
                Report("unknown-contract", new { area, market = lv.MarketType.ToString(), contractId = lv.ContractId });
        }

        var where = new { area, market = lv.MarketType.ToString(), contractId = lv.ContractId, revision = lv.RevisionNo, previousRevision = book.Revision, isSnapshot };

        if (isSnapshot)
        {
            if (book.Revision != 0 && lv.RevisionNo < book.Revision) Report("snapshot-revision-regressed", where);
            book.Snapshots++;

            // Same revision right after a snapshot = the book continues in another frame; keep what we have.
            if (book.LastWasSnapshot && lv.RevisionNo == book.Revision)
            {
                Report("snapshot-split-across-frames", where);
            }
            else
            {
                book.Buy.Clear();
                book.Sell.Clear();
            }
            book.LastWasSnapshot = true;
        }
        else
        {
            book.LastWasSnapshot = false;
            book.Deltas++;
            if (book.Revision != 0)
            {
                if (lv.RevisionNo <= book.Revision) Report("revision-not-increasing", where);
                else if (lv.RevisionNo != book.Revision + 1) Report("revision-gap", new { where, gap = lv.RevisionNo - book.Revision - 1 });
            }
        }

        book.Revision = lv.RevisionNo;
        book.LastUpdate = DateTime.UtcNow;

        ApplySide(book, book.Buy, book.Sell, lv.BuyOrders, "buy", isSnapshot, where);
        ApplySide(book, book.Sell, book.Buy, lv.SellOrders, "sell", isSnapshot, where);

        if (book.Buy.Count > 0 && book.Sell.Count > 0)
        {
            var bestBid = book.Buy.Values.Max(o => o.Price);
            var bestAsk = book.Sell.Values.Min(o => o.Price);
            if (bestBid >= bestAsk) Report("crossed-book", new { where, bestBid, bestAsk });
        }
    }

    private void ApplySide(BookState book, Dictionary<long, Order> side, Dictionary<long, Order> otherSide,
        IEnumerable<Order> orders, string sideName, bool isSnapshot, object where)
    {
        foreach (var o in orders)
        {
            if (o.Quantity == 0)
            {
                if (isSnapshot) Report("deleted-order-in-snapshot", new { where, side = sideName, orderId = o.OrderId });
                if (side.Remove(o.OrderId)) book.Deletes++;
                else Report("delete-unknown-order", new { where, side = sideName, orderId = o.OrderId });
                continue;
            }

            if (otherSide.ContainsKey(o.OrderId))
                Report("order-on-both-sides", new { where, side = sideName, orderId = o.OrderId });

            if (side.ContainsKey(o.OrderId)) book.Updates++; else book.Adds++;
            side[o.OrderId] = o;
        }
    }

    private void Report(string kind, object details) => checks.Report(Area, kind, _wsSession, details);

    // -------------------------------------------------------------------------
    // Queries (control API)
    // -------------------------------------------------------------------------

    public object Summary(int? area)
    {
        lock (_lock)
        {
            return new
            {
                wsSession = _wsSession,
                areas = _framesPerArea.OrderBy(a => a.Key).Select(a => new
                {
                    area = a.Key,
                    snapshotFrames = a.Value.Snapshot,
                    deltaFrames = a.Value.Delta,
                    books = _books.Values.Count(b => b.AreaId == a.Key),
                }),
                books = _books.Values
                    .Where(b => area is null || b.AreaId == area)
                    .OrderBy(b => b.AreaId).ThenBy(b => b.ContractId)
                    .Select(b => new
                    {
                        area = b.AreaId,
                        market = b.Market.ToString(),
                        contractId = b.ContractId,
                        contractName = contracts.Get(b.ContractId)?.ContractName,
                        revision = b.Revision,
                        bids = b.Buy.Count,
                        asks = b.Sell.Count,
                        bestBid = b.Buy.Count > 0 ? b.Buy.Values.Max(o => o.Price) : (long?)null,
                        bestAsk = b.Sell.Count > 0 ? b.Sell.Values.Min(o => o.Price) : (long?)null,
                        b.Snapshots, b.Deltas, b.Adds, b.Updates, b.Deletes,
                        lastUpdate = b.LastUpdate,
                    }).ToList(),
            };
        }
    }

    public object? Book(int area, long contractId)
    {
        lock (_lock)
        {
            var matches = _books.Values.Where(b => b.AreaId == area && b.ContractId == contractId).ToList();
            if (matches.Count == 0) return null;

            return matches.Select(b => new
            {
                area = b.AreaId,
                market = b.Market.ToString(),
                contractId = b.ContractId,
                contractName = contracts.Get(b.ContractId)?.ContractName,
                revision = b.Revision,
                buy = b.Buy.Values.OrderByDescending(o => o.Price).ThenBy(o => o.CreatedAtMs)
                    .Select(o => new { orderId = o.OrderId, price = o.Price, quantity = o.Quantity, createdAt = Format.Time(o.CreatedAtMs) }),
                sell = b.Sell.Values.OrderBy(o => o.Price).ThenBy(o => o.CreatedAtMs)
                    .Select(o => new { orderId = o.OrderId, price = o.Price, quantity = o.Quantity, createdAt = Format.Time(o.CreatedAtMs) }),
            }).ToList();
        }
    }
}
