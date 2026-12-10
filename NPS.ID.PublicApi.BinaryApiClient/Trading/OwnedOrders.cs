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
    /// <summary>An entry sent and not yet seen as an execution report. <c>OrderId</c> is set once its PENDING ack arrived.</summary>
    public sealed record Pending(string RequestId, MarketType Market, string Portfolio, string ClientOrderId, DateTime SentAt, long? OrderId);

    private readonly Lock _lock = new();
    private readonly HashSet<(MarketType, long)> _orderIds = [];
    private readonly Dictionary<string, int> _clientIdUses = new();
    private readonly Dictionary<string, Pending> _pending = new();

    /// <summary>Records a sent entry (before its ack).</summary>
    public void Add(string requestId, MarketType market, string portfolio, string clientOrderId, DateTime sentAt)
    {
        lock (_lock)
        {
            _clientIdUses[clientOrderId] = _clientIdUses.GetValueOrDefault(clientOrderId) + 1;
            _pending[requestId] = new Pending(requestId, market, portfolio, clientOrderId, sentAt, null);
        }
    }

    /// <summary>Forgets a request whose send failed. False when it was not registered.</summary>
    public bool Remove(string requestId)
    {
        lock (_lock)
        {
            if (!_pending.Remove(requestId, out var p)) return false;
            if (_clientIdUses.GetValueOrDefault(p.ClientOrderId) <= 1) _clientIdUses.Remove(p.ClientOrderId);
            else _clientIdUses[p.ClientOrderId]--;
            if (p.OrderId is { } id) _orderIds.Remove((p.Market, id));
            return true;
        }
    }

    /// <summary>Applies the ack of <paramref name="requestId"/>: PENDING with order id makes it ours, REJECTED or request errors clear it.</summary>
    public void OnAck(string? requestId, TradingAckPayload ack)
    {
        if (requestId is null) return;
        lock (_lock)
        {
            if (!_pending.TryGetValue(requestId, out var p)) return;
            if (ack.RequestErrors.Count > 0 || (ack.Acks.Count > 0 && ack.Acks.All(a => a.State == OrderAckState.Rejected)))
            {
                _pending.Remove(requestId);
                return;
            }
            foreach (var a in ack.Acks)
            {
                if (a.State != OrderAckState.Pending || !a.HasOrderId) continue;
                _orderIds.Add((p.Market, a.OrderId));
                _pending[requestId] = p with { OrderId = a.OrderId };
                return;
            }
        }
    }

    /// <summary>Ours = known order id, a successor (original/previous id) of one, or a unique non-empty client order id.</summary>
    public bool IsOurs(OrderExecutionReport r)
    {
        lock (_lock)
        {
            if (_orderIds.Contains((r.MarketType, r.OrderId))) return true;
            var ours = UniqueClientId(r.ClientOrderId)
                       || _orderIds.Contains((r.MarketType, r.OriginalOrderId))
                       || (r.HasPreviousOrderId && _orderIds.Contains((r.MarketType, r.PreviousOrderId)));
            if (ours) _orderIds.Add((r.MarketType, r.OrderId));
            return ours;
        }
    }

    /// <summary>A private-trade leg is ours by order id or by a unique non-empty client order id.</summary>
    public bool IsOurLeg(MarketType market, long? refOrderId, string? clientOrderId)
    {
        lock (_lock)
            return (refOrderId is { } id && _orderIds.Contains((market, id))) || UniqueClientId(clientOrderId);
    }

    /// <summary>An execution report of one of our orders arrived: its entry is no longer pending.</summary>
    public void ReportSeen(OrderExecutionReport r)
    {
        lock (_lock)
        {
            var unique = UniqueClientId(r.ClientOrderId);
            foreach (var p in _pending.Values.ToList())
                if (p.OrderId == r.OrderId || p.OrderId == r.OriginalOrderId || (p.OrderId is null && unique && p.ClientOrderId == r.ClientOrderId))
                    _pending.Remove(p.RequestId);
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
