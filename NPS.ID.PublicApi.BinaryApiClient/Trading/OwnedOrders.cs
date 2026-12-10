using NPS.Intraday.Edge.Trading.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Trading;

/// <summary>
/// Which orders this process entered (order guard, S2/P5). Ownership is keyed by the entry's <c>requestId</c>: the
/// TradingAck for that request carries the order id, which becomes ours. A client order id is only a secondary key,
/// and only when it is non-empty and used by exactly one of our entries (custom, empty or repeated ids never match
/// a foreign report). NP answers an entry with a PENDING ack without an order id, so a report is also matched to an unacked slot of
/// ours by the label marker (<c>Text</c>), else by all sent fields (see <see cref="FindSlot"/>). Thread-safe; no connection dependencies.
/// </summary>
public sealed class OwnedOrders
{
    /// <summary>
    /// One order of a sent entry (slot <c>Index</c> of its request), not yet seen as an execution report.
    /// <c>OrderId</c> is set once its PENDING ack arrived.
    /// </summary>
    public sealed record Pending(string RequestId, int Index, MarketType Market, string Portfolio, string ClientOrderId, DateTime SentAt, long? OrderId,
        string? Marker = null, OrderFields? Fields = null, string? SentText = null)
    {
        /// <summary>Request id for the first order, <c>requestId#index</c> for the others (labels, plan keys).</summary>
        public string Key => Index == 0 ? RequestId : $"{RequestId}#{Index}";
    }

    /// <summary>The sent fields an unacked slot is matched on when the client order id and the label do not decide.</summary>
    public sealed record OrderFields(long ContractId, int Area, OrderSide Side, long Price, long Quantity, OrderTimeInForce Tif)
    {
        public static OrderFields Of(Order o) => new(o.ContractIds.FirstOrDefault(), o.DeliveryAreaId, o.Side, o.UnitPrice, o.Quantity, o.TimeInForce);
        public bool Matches(OrderExecutionReport r) =>
            ContractId == r.ContractId && Area == r.DeliveryAreaId && Side == r.Side && Price == r.UnitPrice && Quantity == r.Quantity && Tif == r.TimeInForce;
    }

    /// <summary>One order of an entry to register: <c>Marker</c> = the label we put in <c>Text</c> (null when the user typed <c>text=</c>); <c>Text</c> = the text as sent.</summary>
    public sealed record SlotOrder(string Portfolio, string ClientOrderId, string? Marker = null, OrderFields? Fields = null, string? Text = null);

    /// <summary>Rule (c) only looks at slots sent this recently: a slot whose ack was lost would otherwise match foreign orders for the whole run.</summary>
    public static readonly TimeSpan FieldMatchWindow = TimeSpan.FromSeconds(60);

    private readonly Func<DateTime> _utcNow;
    public OwnedOrders(Func<DateTime>? utcNow = null) => _utcNow = utcNow ?? (() => DateTime.UtcNow);

    private readonly Lock _lock = new();
    // Slots claimed by IsOurs through label/fields for one order id; keeps two reports from claiming one slot before ReportSeen consumes it.
    private readonly Dictionary<(string, int), long> _reserved = new();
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
    public void Add(string requestId, MarketType market, IReadOnlyList<(string Portfolio, string ClientOrderId)> orders, DateTime sentAt, bool cross = false) =>
        Add(requestId, market, orders.Select(o => new SlotOrder(o.Portfolio, o.ClientOrderId)).ToList(), sentAt, cross);

    /// <summary>Records a sent entry with the label marker and sent fields of each order.</summary>
    public void Add(string requestId, MarketType market, IReadOnlyList<SlotOrder> orders, DateTime sentAt, bool cross = false)
    {
        lock (_lock)
        {
            if (cross) _crossRequests.Add(requestId);
            for (var i = 0; i < orders.Count; i++)
            {
                _clientIdUses[orders[i].ClientOrderId] = _clientIdUses.GetValueOrDefault(orders[i].ClientOrderId) + 1;
                _pending[(requestId, i)] = new Pending(requestId, i, market, orders[i].Portfolio, orders[i].ClientOrderId, sentAt, null, orders[i].Marker, orders[i].Fields, orders[i].Text);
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
        _reserved.Remove((p.RequestId, p.Index));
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

    /// <summary>Ours = known order id, a successor (original/previous id) of one, or an unacked slot of ours (see <see cref="FindSlot"/>).</summary>
    public bool IsOurs(OrderExecutionReport r)
    {
        lock (_lock)
        {
            if (_orderIds.Contains((r.MarketType, r.OrderId))) return true;
            var slot = FindSlot(r, false, false);
            if (slot is not null) _reserved[(slot.RequestId, slot.Index)] = r.OrderId;
            var ours = slot is not null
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
            return (refOrderId is { } id && _orderIds.Contains((market, id))) || SlotByClientId(clientOrderId, market, portfolio);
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
                   || FindSlot(r, true, false) is not null;
    }

    /// <summary>A private-trade leg of an order entered by <c>cross</c> (same rules as <see cref="IsCross"/>).</summary>
    public bool IsCrossLeg(MarketType market, long? refOrderId, string? clientOrderId, string? portfolio = null)
    {
        lock (_lock)
            return (refOrderId is { } id && _crossOrderIds.Contains((market, id))) || SlotByClientId(clientOrderId, market, portfolio, cross: true);
    }

    /// <summary>
    /// A client order id alone is not ownership (a foreign order may carry the same id): it counts only while one of our slots has
    /// no order id yet, the same client order id, market and portfolio (<paramref name="portfolio"/> null = not compared), and the id is unique among our entries.
    /// Private-trade legs use this only (no label or field matching: they name the order id, which is ours once its report was matched).
    /// </summary>
    private bool SlotByClientId(string? id, MarketType market, string? portfolio, bool cross = false) =>
        UniqueClientId(id) && _pending.Values.Any(p => SlotMatches(p, id!, market, portfolio) && (!cross || _crossRequests.Contains(p.RequestId)));

    private static bool SlotMatches(Pending p, string id, MarketType market, string? portfolio) =>
        p.OrderId is null && p.ClientOrderId == id && p.Market == market && (portfolio is null || p.Portfolio == portfolio);

    /// <summary>
    /// The unacked slot of ours (no order id, same market) that report <paramref name="r"/> belongs to: (a) the unique client order id (+ portfolio);
    /// (b) its <c>Text</c> equals the slot's label marker; (c) all sent fields equal (market, portfolio, client order id, contract, area, side, price, quantity, tif),
    /// the oldest slot first, only for a slot sent within <see cref="FieldMatchWindow"/> and when the report's text is empty or equals the text we sent
    /// (a different non-empty text is a foreign order). (b) and (c) skip slots reserved for another order id; with <paramref name="consume"/> (ReportSeen) they need the slot reserved for this one.
    /// </summary>
    private Pending? FindSlot(OrderExecutionReport r, bool cross, bool consume)
    {
        var slots = _pending.Values.Where(p => p.OrderId is null && p.Market == r.MarketType && (!cross || _crossRequests.Contains(p.RequestId))).ToList();
        if (UniqueClientId(r.ClientOrderId) && slots.FirstOrDefault(p => p.ClientOrderId == r.ClientOrderId && p.Portfolio == r.PortfolioId) is { } byClient)
            return byClient;
        bool Free(Pending p) => _reserved.TryGetValue((p.RequestId, p.Index), out var id) ? id == r.OrderId : !consume;
        var free = slots.Where(Free).OrderBy(p => p.SentAt).ThenBy(p => p.Index).ToList();
        if (r.HasText && r.Text.Length > 0 && free.FirstOrDefault(p => p.Marker == r.Text) is { } byLabel) return byLabel;
        var recent = _utcNow() - FieldMatchWindow;
        var text = r.HasText ? r.Text : "";
        return free.FirstOrDefault(p => p.Fields is { } f && p.SentAt >= recent && p.Portfolio == r.PortfolioId && string.Equals(p.ClientOrderId, r.ClientOrderId, StringComparison.Ordinal) && f.Matches(r) && (text.Length == 0 || text == p.SentText));
    }

    /// <summary>An execution report of one of our orders arrived: its entry is no longer pending.</summary>
    public void ReportSeen(OrderExecutionReport r)
    {
        lock (_lock)
        {
            var slot = FindSlot(r, false, true);
            // A report that arrives before the ack of a cross entry fixes its order id as cross, since the entry is dropped just below.
            if (slot is not null && _crossRequests.Contains(slot.RequestId))
                _crossOrderIds.Add((r.MarketType, r.OrderId));
            foreach (var p in _pending.Values.ToList())
                if (p.OrderId == r.OrderId || p.OrderId == r.OriginalOrderId || (slot is not null && p.Key == slot.Key))
                    Drop(p);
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
