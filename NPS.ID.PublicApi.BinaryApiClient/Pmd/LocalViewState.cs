using NPS.ID.PublicApi.BinaryApiClient.Recording;
using NPS.Intraday.Edge.PMD.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Pmd;

/// <summary>
/// Rebuilds local view order books (per delivery area / market / contract) from snapshot + delta frames and
/// reports anything that does not fit a straightforward reading of the protocol. The rules being checked are
/// assumptions to verify against the real market, not facts:
/// <list type="bullet">
/// <item>a delta for an area arrives only after a snapshot for that area (per subscription)</item>
/// <item><c>revision_no</c> per book increases by exactly 1 with every delta</item>
/// <item>a snapshot replaces the whole book of each contract it lists (a repeat with the same revision within the same
/// snapshot burst is treated as the same book continuing in another frame, and reported)</item>
/// <item><c>quantity = 0</c> deletes a known order; snapshots never contain deleted orders</item>
/// <item>an order id lives on one side only; a predefined product's book is not crossed (best bid &lt; best ask).
/// Crossed custom blocks are expected and only counted</item>
/// <item>every contract in local view is known on the contract stream (when subscribed). A book that arrives shortly
/// before its contract is reported as <c>check.cross</c> <c>book-before-contract</c> instead</item>
/// </list>
/// Order replacement in place (same order id, new price/quantity) is counted, not reported — it is behaviour to observe.
/// Delta frames that are identical across areas are counted per area pair (cross-area duplication).
/// </summary>
public sealed class LocalViewState(ContractCache contracts, CheckReporter checks)
{
    private const string Area = "localview";
    private const string CrossArea = "cross";

    /// <summary>How long a book may wait for its contract before it is reported as unknown.</summary>
    private static readonly TimeSpan UnknownContractGrace = TimeSpan.FromSeconds(10);

    /// <summary>Two delta frames from different areas count as duplicates when identical within this window.</summary>
    private static readonly TimeSpan DuplicateWindow = TimeSpan.FromSeconds(5);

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
        public long SnapshotBurst;
    }

    private sealed class AreaState
    {
        public long SnapshotFrames, DeltaFrames;
        public bool HasSnapshot;
        /// <summary>Incremented when a snapshot follows a delta or a new subscribe; split detection stays within one burst.</summary>
        public long Burst;
        public bool LastWasDelta = true;
        /// <summary>When our last unsubscribe was sent; deltas already on the wire are not findings (R-26).</summary>
        public DateTime? UnsubscribedAt;
        public readonly Dictionary<int, long> DuplicateWith = new();
    }

    private sealed record PendingContract(long ContractId, long Seq, DateTime At, HashSet<int> Areas);

    private sealed class Signature(int area, DateTime at)
    {
        public int Area { get; } = area;
        public DateTime At { get; } = at;
        public readonly HashSet<int> MatchedBy = [];
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<(int Area, MarketType Market, long Contract), BookState> _books = new();
    private readonly Dictionary<int, AreaState> _areas = new();
    private readonly Dictionary<long, PendingContract> _pending = new();
    private readonly Dictionary<int, List<Signature>> _signatures = new();
    private readonly Queue<(int Hash, Signature Signature)> _signatureOrder = new();
    private DateTime _lastSweep;
    private string? _wsSession;

    /// <summary>Server-side subscriptions do not survive a new WebSocket session, so state starts empty.</summary>
    public void NewSession(string wsSession)
    {
        lock (_lock)
        {
            _wsSession = wsSession;
            _books.Clear();
            _areas.Clear();
            _pending.Clear();
            _signatures.Clear();
            _signatureOrder.Clear();
        }
    }

    /// <summary>A local view subscribe was sent: the next snapshot frames for these areas start a new burst.</summary>
    public void Subscribed(IEnumerable<int> areas)
    {
        lock (_lock)
            foreach (var area in areas)
            {
                var state = AreaOf(area);
                state.LastWasDelta = true;
                state.UnsubscribedAt = null;
            }
    }

    /// <summary>
    /// A local view unsubscribe was sent (empty = all areas): forget those books, so a later re-subscribe starts from
    /// its snapshot instead of continuing the old book (R-01). Frame counters are kept.
    /// </summary>
    public void Unsubscribed(IReadOnlyCollection<int> areas)
    {
        lock (_lock)
        {
            bool Match(int a) => areas.Count == 0 || areas.Contains(a);
            foreach (var key in _books.Keys.Where(k => Match(k.Area)).ToList()) _books.Remove(key);
            foreach (var (id, state) in _areas.Where(a => Match(a.Key)))
            {
                state.HasSnapshot = false;
                state.LastWasDelta = true;
                state.UnsubscribedAt = DateTime.UtcNow;
            }
            foreach (var p in _pending.Values) p.Areas.RemoveWhere(Match);
            foreach (var id in _pending.Where(p => p.Value.Areas.Count == 0).Select(p => p.Key).ToList()) _pending.Remove(id);
        }
    }

    public void Apply(LocalViewPayload payload, long seq)
    {
        lock (_lock)
        {
            var areaId = payload.DeliveryAreaId;
            var area = AreaOf(areaId);

            if (payload.IsSnapshot)
            {
                area.SnapshotFrames++;
                if (area.LastWasDelta) area.Burst++;
                area.LastWasDelta = false;
                area.HasSnapshot = true;
            }
            else
            {
                area.DeltaFrames++;
                area.LastWasDelta = true;
                // R-26: deltas already on the wire within 2 s of our unsubscribe are counted, not applied.
                if (!area.HasSnapshot && area.UnsubscribedAt is { } at && DateTime.UtcNow - at < TimeSpan.FromSeconds(2))
                {
                    checks.Count(Area, "delta-after-unsubscribe");
                    return;
                }
                if (!area.HasSnapshot)
                    Report("delta-before-snapshot", new { area = areaId, contracts = payload.LocalViews.Select(l => l.ContractId) });
                TrackDuplicate(areaId, area, payload);
            }

            foreach (var lv in payload.LocalViews)
                ApplyBook(areaId, area, payload.IsSnapshot, lv, seq);

            SweepPending();
        }
    }

    /// <summary>Contracts arrived on the contract stream: resolves books that were waiting for them (R-15).</summary>
    public void ContractsSeen(ContractPayload payload, long seq)
    {
        lock (_lock)
        {
            if (_pending.Count == 0) return;
            foreach (var c in payload.Contracts)
            {
                if (!_pending.Remove(c.ContractId, out var p)) continue;
                checks.Report(CrossArea, "book-before-contract", _wsSession, new
                {
                    contractId = c.ContractId,
                    name = c.ContractName,
                    gapMs = Math.Round((DateTime.UtcNow - p.At).TotalMilliseconds, 3),
                    bookSeq = p.Seq,
                    contractSeq = seq,
                    areas = p.Areas.Order(),
                    contractIsSnapshot = payload.IsSnapshot,
                });
            }
        }
    }

    private AreaState AreaOf(int area)
    {
        if (!_areas.TryGetValue(area, out var state)) _areas[area] = state = new AreaState();
        return state;
    }

    private void ApplyBook(int areaId, AreaState area, bool isSnapshot, LocalView lv, long seq)
    {
        var key = (areaId, lv.MarketType, lv.ContractId);
        if (!_books.TryGetValue(key, out var book))
        {
            _books[key] = book = new BookState(areaId, lv.MarketType, lv.ContractId);
            if (contracts.Count > 0 && contracts.Get(lv.ContractId) is null)
            {
                if (_pending.TryGetValue(lv.ContractId, out var pending)) pending.Areas.Add(areaId);
                else _pending[lv.ContractId] = new PendingContract(lv.ContractId, seq, DateTime.UtcNow, [areaId]);
            }
        }

        var where = new { area = areaId, market = lv.MarketType.ToString(), contractId = lv.ContractId, revision = lv.RevisionNo, previousRevision = book.Revision, isSnapshot };

        if (isSnapshot)
        {
            if (book.Revision != 0 && lv.RevisionNo < book.Revision) Report("snapshot-revision-regressed", where);
            book.Snapshots++;

            // Same revision again within the same snapshot burst = the book continues in another frame; keep what we have.
            if (book.LastWasSnapshot && book.SnapshotBurst == area.Burst && lv.RevisionNo == book.Revision)
            {
                Report("snapshot-split-across-frames", where);
            }
            else
            {
                book.Buy.Clear();
                book.Sell.Clear();
            }
            book.LastWasSnapshot = true;
            book.SnapshotBurst = area.Burst;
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
            if (bestBid >= bestAsk)
            {
                // R-03: custom blocks cross by design (different shapes share a contract id); count only.
                var contract = contracts.Get(lv.ContractId);
                if (contract is not null && (contract.ProductType == ProductType.CustomBlock || !contract.Predefined))
                    checks.Count(Area, "crossed-book-custom-block");
                else
                    Report("crossed-book", new { where, bestBid, bestAsk, product = contract?.ProductType.ToString() ?? "(unknown contract)" });
            }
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

    /// <summary>Books still waiting for their contract after the grace period become <c>unknown-contract</c>.</summary>
    private void SweepPending()
    {
        var now = DateTime.UtcNow;
        if (_pending.Count == 0 || now - _lastSweep < TimeSpan.FromSeconds(1)) return;
        _lastSweep = now;

        foreach (var p in _pending.Values.Where(p => now - p.At > UnknownContractGrace).ToList())
        {
            _pending.Remove(p.ContractId);
            Report("unknown-contract", new { contractId = p.ContractId, firstBookSeq = p.Seq, areas = p.Areas.Order(), waitedMs = (long)(now - p.At).TotalMilliseconds });
        }
    }

    // -------------------------------------------------------------------------
    // Cross-area duplication (R-16)
    // -------------------------------------------------------------------------

    private void TrackDuplicate(int areaId, AreaState area, LocalViewPayload payload)
    {
        var now = DateTime.UtcNow;
        while (_signatureOrder.Count > 0 && now - _signatureOrder.Peek().Signature.At > DuplicateWindow)
        {
            var (oldHash, oldSig) = _signatureOrder.Dequeue();
            if (_signatures.TryGetValue(oldHash, out var list) && list.Remove(oldSig) && list.Count == 0) _signatures.Remove(oldHash);
        }

        var hash = new HashCode();
        foreach (var lv in payload.LocalViews)
        {
            hash.Add(lv.MarketType);
            hash.Add(lv.ContractId);
            foreach (var o in lv.BuyOrders) { hash.Add('b'); hash.Add(o.OrderId); hash.Add(o.Price); hash.Add(o.Quantity); hash.Add(o.CreatedAtMs); }
            foreach (var o in lv.SellOrders) { hash.Add('s'); hash.Add(o.OrderId); hash.Add(o.Price); hash.Add(o.Quantity); hash.Add(o.CreatedAtMs); }
        }
        var h = hash.ToHashCode();

        if (!_signatures.TryGetValue(h, out var same)) _signatures[h] = same = [];
        foreach (var other in same)
        {
            if (other.Area == areaId || !other.MatchedBy.Add(areaId)) continue;
            area.DuplicateWith[other.Area] = area.DuplicateWith.GetValueOrDefault(other.Area) + 1;
            var otherState = AreaOf(other.Area);
            otherState.DuplicateWith[areaId] = otherState.DuplicateWith.GetValueOrDefault(areaId) + 1;
        }

        var sig = new Signature(areaId, now);
        same.Add(sig);
        _signatureOrder.Enqueue((h, sig));
    }

    private void Report(string kind, object details) => checks.Report(Area, kind, _wsSession, details);

    // -------------------------------------------------------------------------
    // Queries (control API)
    // -------------------------------------------------------------------------

    public object Summary(int? area, object? rates = null)
    {
        lock (_lock)
        {
            return new
            {
                wsSession = _wsSession,
                areas = _areas.OrderBy(a => a.Key).Select(a => new
                {
                    area = a.Key,
                    snapshotFrames = a.Value.SnapshotFrames,
                    deltaFrames = a.Value.DeltaFrames,
                    books = _books.Values.Count(b => b.AreaId == a.Key),
                    // Share of this area's delta frames that had an identical delta frame in another area (±5 s).
                    sameAs = a.Value.DuplicateWith.OrderByDescending(d => d.Value).Take(3).Select(d => new
                    {
                        area = d.Key,
                        frames = d.Value,
                        ratio = a.Value.DeltaFrames == 0 ? 0 : Math.Round((double)d.Value / a.Value.DeltaFrames, 3),
                    }),
                }),
                pendingContracts = _pending.Count,
                rates,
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

    /// <summary>
    /// Best prices of one book for the order guard (R-42). <c>AreaKnown</c> = the area's snapshot arrived in this
    /// session (subscribed); a known area without a book for the contract is an empty book.
    /// </summary>
    public (bool AreaKnown, long? BestBid, long? BestAsk) Best(int area, MarketType market, long contractId)
    {
        lock (_lock)
        {
            var known = _areas.TryGetValue(area, out var state) && state.HasSnapshot;
            if (!known || !_books.TryGetValue((area, market, contractId), out var book)) return (known, null, null);
            return (true,
                book.Buy.Count > 0 ? book.Buy.Values.Max(o => o.Price) : null,
                book.Sell.Count > 0 ? book.Sell.Values.Min(o => o.Price) : null);
        }
    }

    /// <summary>
    /// Finds a resting order by id in the books of every subscribed area (<c>cross</c>, R5). The order with the most recent
    /// book update wins if an id sits in several books (cross-area copies); <c>IsBuy</c> tells the side.
    /// </summary>
    public (int Area, MarketType Market, long ContractId, bool IsBuy, long Price, int Quantity)? FindOrder(long orderId)
    {
        lock (_lock)
            foreach (var b in _books.Values.OrderByDescending(x => x.LastUpdate))
            {
                if (b.Buy.TryGetValue(orderId, out var buy)) return (b.AreaId, b.Market, b.ContractId, true, buy.Price, buy.Quantity);
                if (b.Sell.TryGetValue(orderId, out var sell)) return (b.AreaId, b.Market, b.ContractId, false, sell.Price, sell.Quantity);
            }
        return null;
    }

    /// <summary>Current rebuilt books for an area and contract (one per market type), or empty.</summary>
    public IReadOnlyList<(MarketType Market, long Revision, IReadOnlyList<Order> Buy, IReadOnlyList<Order> Sell, DateTime LastUpdate)> Books(int area, long contractId)
    {
        lock (_lock)
        {
            return _books.Values.Where(b => b.AreaId == area && b.ContractId == contractId)
                .Select(b => (b.Market, b.Revision,
                    (IReadOnlyList<Order>)b.Buy.Values.OrderByDescending(o => o.Price).ThenBy(o => o.CreatedAtMs).ToList(),
                    (IReadOnlyList<Order>)b.Sell.Values.OrderBy(o => o.Price).ThenBy(o => o.CreatedAtMs).ToList(),
                    b.LastUpdate))
                .ToList();
        }
    }

    public object? Book(int area, long contractId)
    {
        var books = Books(area, contractId);
        if (books.Count == 0) return null;

        return books.Select(b => new
        {
            area,
            market = b.Market.ToString(),
            contractId,
            contractName = contracts.Get(contractId)?.ContractName,
            revision = b.Revision,
            buy = b.Buy.Select(o => new { orderId = o.OrderId, price = o.Price, quantity = o.Quantity, createdAt = Format.Time(o.CreatedAtMs) }),
            sell = b.Sell.Select(o => new { orderId = o.OrderId, price = o.Price, quantity = o.Quantity, createdAt = Format.Time(o.CreatedAtMs) }),
        }).ToList();
    }
}
