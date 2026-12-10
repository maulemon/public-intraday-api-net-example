using NPS.Intraday.Edge.Trading.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Trading;

/// <summary>
/// Which orders this process entered (order guard, S2/P5). Ownership is keyed by the entry's <c>requestId</c>: the
/// TradingAck for that request carries the order id, which becomes ours. A client order id is only a secondary key,
/// and only when it is non-empty and used by exactly one of our entries (custom, empty or repeated ids never match
/// a foreign report). Thread-safe; no connection dependencies.
/// </summary>
public sealed class OwnedOrders
{
    /// <summary>
    /// One order of a sent entry (slot <c>Index</c> of its request), not yet seen as an execution report.
    /// <c>OrderId</c> is set once its PENDING ack arrived.
    /// </summary>
    public sealed record Pending(string RequestId, int Index, MarketType Market, string Portfolio, string ClientOrderId, DateTime SentAt, long? OrderId)
    {
        /// <summary>Request id for the first order, <c>requestId#index</c> for the others (labels, plan keys).</summary>
        public string Key => Index == 0 ? RequestId : $"{RequestId}#{Index}";
    }

    private readonly Lock _lock = new();
    private readonly HashSet<(MarketType, long)> _orderIds = [];
    private readonly Dictionary<string, int> _clientIdUses = new();
    private readonly Dictionary<(string, int), Pending> _pending = new();
    // Orders entered by `cross` (P6): the requests, and their order ids once known (ack, or a report matched before the ack).
    private readonly HashSet<string> _crossRequests = [];
    private readonly HashSet<(MarketType, long)> _crossOrderIds = [];

    /// <summary>Records a sent one-order entry (before its ack).</summary>
    public void Add(string requestId, MarketType market, string portfolio, string clientOrderId, DateTime sentAt) =>
        Add(requestId, market, [(portfolio, clientOrderId)], sentAt);

    /// <summary>Records a sent entry: one slot per order (portfolio, client order id), in order.</summary>
    public void Add(string requestId, MarketType market, IReadOnlyList<(string Portfolio, string ClientOrderId)> orders, DateTime sentAt, bool cross = false)
    {
        lock (_lock)
        {
            if (cross) _crossRequests.Add(requestId);
            for (var i = 0; i < orders.Count; i++)
            {
                _clientIdUses[orders[i].ClientOrderId] = _clientIdUses.GetValueOrDefault(orders[i].ClientOrderId) + 1;
                _pending[(requestId, i)] = new Pending(requestId, i, market, orders[i].Portfolio, orders[i].ClientOrderId, sentAt, null);
            }
        }
    }

    /// <summary>Forgets every order of a request whose send failed. Returns how many there were (0 = not registered).</summary>
    public int Remove(string requestId)
    {
        lock (_lock)
        {
            var slots = _pending.Values.Where(p => p.RequestId == requestId).ToList();
            _crossRequests.Remove(requestId);
            foreach (var p in slots)
            {
                Drop(p);
                if (p.OrderId is { } id) _orderIds.Remove((p.Market, id));
            }
            return slots.Count;
        }
    }

    private void Drop(Pending p)
    {
        _pending.Remove((p.RequestId, p.Index));
        if (_clientIdUses.GetValueOrDefault(p.ClientOrderId) <= 1) _clientIdUses.Remove(p.ClientOrderId);
        else _clientIdUses[p.ClientOrderId]--;
    }

    /// <summary>
    /// Applies the ack of <paramref name="requestId"/> per order. An ack belongs to the slot with its client order id when that id is
    /// non-empty and unique within the request; otherwise to the slot at its position in <c>acks</c> when the counts are equal
    /// (the proto does not promise this order; the fake keeps it); otherwise a PENDING ack takes the first slot without an order id
    /// and a REJECTED one clears nothing. PENDING with an order id makes that order ours whatever the slot. Request errors clear all slots.
    /// </summary>
    public void OnAck(string? requestId, TradingAckPayload ack)
    {
        if (requestId is null) return;
        lock (_lock)
        {
            var slots = _pending.Values.Where(p => p.RequestId == requestId).OrderBy(p => p.Index).ToList();
            if (slots.Count == 0) return;
            if (ack.RequestErrors.Count > 0)
            {
                foreach (var p in slots) Drop(p);
                return;
            }
            var claimed = new HashSet<int>();
            for (var i = 0; i < ack.Acks.Count; i++)
            {
                var a = ack.Acks[i];
                var byClient = a.HasClientOrderId && a.ClientOrderId.Length > 0 ? slots.Where(p => p.ClientOrderId == a.ClientOrderId).ToList() : [];
                var slot = byClient.Count == 1 ? byClient[0]
                    : ack.Acks.Count == slots.Count ? slots[i]
                    : a.State == OrderAckState.Pending ? slots.FirstOrDefault(p => p.OrderId is null && !claimed.Contains(p.Index)) : null;
                if (slot is not null) claimed.Add(slot.Index);
                if (a.State == OrderAckState.Rejected)
                {
                    if (slot is not null && _pending.ContainsKey((slot.RequestId, slot.Index))) Drop(slot);
                    continue;
                }
                if (a.State != OrderAckState.Pending || !a.HasOrderId) continue;
                _orderIds.Add((slots[0].Market, a.OrderId));
                if (_crossRequests.Contains(requestId)) _crossOrderIds.Add((slots[0].Market, a.OrderId));
                if (slot is not null && _pending.ContainsKey((slot.RequestId, slot.Index)))
                    _pending[(slot.RequestId, slot.Index)] = slot with { OrderId = a.OrderId };
            }
        }
    }

    /// <summary>Ours = known order id, a successor (original/previous id) of one, or an unacked slot of ours (see <see cref="UnackedSlot"/>).</summary>
    public bool IsOurs(OrderExecutionReport r)
    {
        lock (_lock)
        {
            if (_orderIds.Contains((r.MarketType, r.OrderId))) return true;
            var ours = UnackedSlot(r.ClientOrderId, r.MarketType, r.PortfolioId)
                       || _orderIds.Contains((r.MarketType, r.OriginalOrderId))
                       || (r.HasPreviousOrderId && _orderIds.Contains((r.MarketType, r.PreviousOrderId)));
            if (ours) _orderIds.Add((r.MarketType, r.OrderId));
            return ours;
        }
    }

    /// <summary>A private-trade leg is ours by order id or by an unacked slot of ours (<paramref name="portfolio"/> null = the leg names none: not compared).</summary>
    public bool IsOurLeg(MarketType market, long? refOrderId, string? clientOrderId, string? portfolio = null)
    {
        lock (_lock)
            return (refOrderId is { } id && _orderIds.Contains((market, id))) || UnackedSlot(clientOrderId, market, portfolio);
    }

    /// <summary>
    /// The report is of an order entered by <c>cross</c>, by order id from its own ack (<c>OrderId</c>, <c>OriginalOrderId</c>,
    /// <c>PreviousOrderId</c>: a modified, resting cross keeps its exemption through its predecessors). Only before the ack:
    /// by a client order id that is non-empty, unique among our entries and that of an unacked cross entry. Never by a client id alone afterwards.
    /// </summary>
    public bool IsCross(OrderExecutionReport r)
    {
        lock (_lock)
            return _crossOrderIds.Contains((r.MarketType, r.OrderId)) || _crossOrderIds.Contains((r.MarketType, r.OriginalOrderId))
                   || (r.HasPreviousOrderId && _crossOrderIds.Contains((r.MarketType, r.PreviousOrderId)))
                   || UnackedSlot(r.ClientOrderId, r.MarketType, r.PortfolioId, cross: true);
    }

    /// <summary>A private-trade leg of an order entered by <c>cross</c> (same rules as <see cref="IsCross"/>).</summary>
    public bool IsCrossLeg(MarketType market, long? refOrderId, string? clientOrderId, string? portfolio = null)
    {
        lock (_lock)
            return (refOrderId is { } id && _crossOrderIds.Contains((market, id))) || UnackedSlot(clientOrderId, market, portfolio, cross: true);
    }

    /// <summary>
    /// A client order id alone is not ownership (a foreign order may carry the same id): it counts only while one of our slots has
    /// no order id yet, the same client order id, market and portfolio (<paramref name="portfolio"/> null = not compared), and the id is unique among our entries.
    /// </summary>
    private bool UnackedSlot(string? id, MarketType market, string? portfolio, bool cross = false) =>
        UniqueClientId(id) && _pending.Values.Any(p => SlotMatches(p, id!, market, portfolio) && (!cross || _crossRequests.Contains(p.RequestId)));

    private static bool SlotMatches(Pending p, string id, MarketType market, string? portfolio) =>
        p.OrderId is null && p.ClientOrderId == id && p.Market == market && (portfolio is null || p.Portfolio == portfolio);

    /// <summary>An execution report of one of our orders arrived: its entry is no longer pending.</summary>
    public void ReportSeen(OrderExecutionReport r)
    {
        lock (_lock)
        {
            var unique = UniqueClientId(r.ClientOrderId);
            bool ByClient(Pending p) => unique && SlotMatches(p, r.ClientOrderId, r.MarketType, r.PortfolioId);
            foreach (var p in _pending.Values.ToList())
            {
                // A report that arrives before the ack of a cross entry fixes its order id as cross, since the entry is dropped just below.
                if (ByClient(p) && _crossRequests.Contains(p.RequestId))
                    _crossOrderIds.Add((r.MarketType, r.OrderId));
                if (p.OrderId == r.OrderId || p.OrderId == r.OriginalOrderId || ByClient(p))
                    Drop(p);
            }
        }
    }

    public int PendingCount { get { lock (_lock) return _pending.Count; } }

    public List<Pending> PendingSnapshot() { lock (_lock) return [.. _pending.Values]; }

    public enum CleanupKind { ByOrderId, ByClientId, NoAck }

    /// <summary>
    /// What cleanup does with each pending entry: acked and not already in <paramref name="activeOrderIds"/> → by order id;
    /// no ack and a non-empty unique client id → by client id; otherwise <see cref="CleanupKind.NoAck"/> (never guessed).
    /// Acked entries that are already in the active list are left out (they are deactivated as active orders).
    /// </summary>
    public List<(Pending Entry, CleanupKind Kind)> CleanupPlan(IReadOnlyCollection<long> activeOrderIds)
    {
        lock (_lock)
            return _pending.Values
                .Where(p => p.OrderId is null || !activeOrderIds.Contains(p.OrderId.Value))
                .Select(p => (p, p.OrderId is not null ? CleanupKind.ByOrderId : UniqueClientId(p.ClientOrderId) ? CleanupKind.ByClientId : CleanupKind.NoAck))
                .ToList();
    }

    /// <summary>A no-ack entry can be deactivated by client order id only when it is non-empty and unique among our entries.</summary>
    public bool CanDeactivateByClientId(Pending p) { lock (_lock) return UniqueClientId(p.ClientOrderId); }

    private bool UniqueClientId(string? id) => !string.IsNullOrEmpty(id) && _clientIdUses.GetValueOrDefault(id) == 1;
}
