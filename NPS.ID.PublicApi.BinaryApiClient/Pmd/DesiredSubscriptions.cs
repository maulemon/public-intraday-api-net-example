using NPS.Intraday.Edge.PMD.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Pmd;

/// <summary>
/// The subscriptions the operator has made on one PMD connection (R-31), kept in memory whether or not automatic
/// resubscribe is on. Updated only by successful operator subscribe/unsubscribe commands; never by <c>send</c>
/// injection, server errors or anything the client sends by itself.
/// </summary>
public sealed class DesiredSubscriptions
{
    private readonly Lock _lock = new();
    private bool _contracts;
    private bool _deliveryAreas;
    private bool _ticker;
    private readonly List<int> _localView = [];
    private readonly List<int> _publicStatistic = [];
    private readonly List<CapacityFlow> _h2h = [];
    private readonly List<CapacityFlow> _atc = [];

    /// <summary>Kinds of the "other" subscriptions (ticker, public statistic, H2H, ATC) in the order first made.</summary>
    private readonly List<string> _others = [];

    public void SetContracts(bool on) { lock (_lock) _contracts = on; }

    public void SetDeliveryAreas(bool on) { lock (_lock) _deliveryAreas = on; }

    public void SetTicker(bool on) { lock (_lock) { _ticker = on; Track("ticker", on); } }

    /// <summary>Ordered, without duplicates, in the order first subscribed.</summary>
    public void AddLocalView(IEnumerable<int> areas)
    {
        lock (_lock)
            foreach (var a in areas)
                if (!_localView.Contains(a)) _localView.Add(a);
    }

    /// <summary>No areas = all (clears the list).</summary>
    public void RemoveLocalView(IReadOnlyCollection<int> areas)
    {
        lock (_lock)
        {
            if (areas.Count == 0) _localView.Clear();
            else _localView.RemoveAll(areas.Contains);
        }
    }

    public void AddPublicStatistic(IEnumerable<int> areas)
    {
        lock (_lock)
        {
            foreach (var a in areas)
                if (!_publicStatistic.Contains(a)) _publicStatistic.Add(a);
            Track("publicStatistic", _publicStatistic.Count > 0);
        }
    }

    public void RemovePublicStatistic(IReadOnlyCollection<int> areas)
    {
        lock (_lock)
        {
            if (areas.Count == 0) _publicStatistic.Clear();
            else _publicStatistic.RemoveAll(areas.Contains);
            Track("publicStatistic", _publicStatistic.Count > 0);
        }
    }

    public void AddCapacity(bool atc, IEnumerable<CapacityFlow> flows)
    {
        lock (_lock)
        {
            var target = atc ? _atc : _h2h;
            foreach (var flow in flows)
            {
                var existing = target.Find(f => f.DeliveryArea == flow.DeliveryArea);
                if (existing is null) target.Add(flow.Clone());
                else if (flow.ConnectedDeliveryAreas.Count == 0 || existing.ConnectedDeliveryAreas.Count == 0)
                    existing.ConnectedDeliveryAreas.Clear(); // empty = all connected areas
                else
                    foreach (var c in flow.ConnectedDeliveryAreas)
                        if (!existing.ConnectedDeliveryAreas.Contains(c)) existing.ConnectedDeliveryAreas.Add(c);
            }
            Track(atc ? "atc" : "h2h", target.Count > 0);
        }
    }

    public void RemoveCapacity(bool atc, IEnumerable<CapacityFlow> flows)
    {
        lock (_lock)
        {
            var target = atc ? _atc : _h2h;
            foreach (var flow in flows)
            {
                var existing = target.Find(f => f.DeliveryArea == flow.DeliveryArea);
                if (existing is null) continue;
                if (flow.ConnectedDeliveryAreas.Count == 0)
                {
                    target.Remove(existing);
                    continue;
                }
                if (existing.ConnectedDeliveryAreas.Count == 0) continue; // "all" cannot be reduced to a subset
                foreach (var c in flow.ConnectedDeliveryAreas) existing.ConnectedDeliveryAreas.Remove(c);
                if (existing.ConnectedDeliveryAreas.Count == 0) target.Remove(existing);
            }
            Track(atc ? "atc" : "h2h", target.Count > 0);
        }
    }

    private void Track(string kind, bool present)
    {
        if (present && !_others.Contains(kind)) _others.Add(kind);
        else if (!present) _others.Remove(kind);
    }

    /// <summary>Human-readable items in send order, e.g. <c>["contracts","localView:[8,3]"]</c>.</summary>
    public IReadOnlyList<string> Items()
    {
        lock (_lock) return Build().Select(b => b.Label).ToList();
    }

    /// <summary>The subscribe frames in send order: contracts, delivery areas, one local view frame, then the others.</summary>
    public IReadOnlyList<(ClientFrame Frame, IReadOnlyList<int>? LocalViewAreas)> Frames()
    {
        lock (_lock) return Build().Select(b => (b.Frame, b.Areas)).ToList();
    }

    private List<(string Label, ClientFrame Frame, IReadOnlyList<int>? Areas)> Build()
    {
        var list = new List<(string, ClientFrame, IReadOnlyList<int>?)>();
        if (_contracts)
            list.Add(("contracts", new ClientFrame { Subscribe = new Subscribe { Contract = new ContractSubscription() } }, null));
        if (_deliveryAreas)
            list.Add(("deliveryAreas", new ClientFrame { Subscribe = new Subscribe { DeliveryArea = new DeliveryAreaSubscription() } }, null));
        if (_localView.Count > 0)
        {
            var areas = _localView.ToList();
            list.Add(($"localView:[{string.Join(",", areas)}]",
                new ClientFrame { Subscribe = new Subscribe { LocalView = new LocalViewSubscription { DeliveryAreas = { areas } } } }, areas));
        }
        foreach (var kind in _others)
        {
            switch (kind)
            {
                case "ticker":
                    list.Add(("ticker", new ClientFrame { Subscribe = new Subscribe { Ticker = new TickerSubscription() } }, null));
                    break;
                case "publicStatistic":
                    list.Add(($"publicStatistic:[{string.Join(",", _publicStatistic)}]",
                        new ClientFrame { Subscribe = new Subscribe { PublicStatistic = new PublicStatisticSubscription { DeliveryAreas = { _publicStatistic.ToList() } } } }, null));
                    break;
                case "h2h":
                    list.Add(($"h2h:{FormatFlows(_h2h)}",
                        new ClientFrame { Subscribe = new Subscribe { H2HCapacity = new H2HCapacitySubscription { Flows = { _h2h.Select(f => f.Clone()) } } } }, null));
                    break;
                case "atc":
                    list.Add(($"atc:{FormatFlows(_atc)}",
                        new ClientFrame { Subscribe = new Subscribe { AtcCapacity = new AtcCapacitiesSubscription { Flows = { _atc.Select(f => f.Clone()) } } } }, null));
                    break;
            }
        }
        return list;
    }

    private static string FormatFlows(List<CapacityFlow> flows) =>
        string.Join(";", flows.Select(f => $"{f.DeliveryArea}->[{string.Join(",", f.ConnectedDeliveryAreas)}]"));
}
