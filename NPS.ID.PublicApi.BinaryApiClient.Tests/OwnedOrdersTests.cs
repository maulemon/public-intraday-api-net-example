using NPS.ID.PublicApi.BinaryApiClient.Trading;
using NPS.Intraday.Edge.Trading.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

/// <summary>Guard ownership keyed by request id (S2/P5).</summary>
public class OwnedOrdersTests
{
    private static TradingAckPayload Ack(OrderAckState state, long? orderId = null)
    {
        var a = new OrderAck { State = state };
        if (orderId is { } id) a.OrderId = id;
        return new TradingAckPayload { Acks = { a } };
    }

    private static OrderExecutionReport Report(long orderId, string clientOrderId = "", long? original = null, string portfolio = "PF") =>
        new() { MarketType = MarketType.Local, OrderId = orderId, ClientOrderId = clientOrderId, OriginalOrderId = original ?? orderId, PortfolioId = portfolio };

    private static OwnedOrders One(string requestId, string clientId)
    {
        var o = new OwnedOrders();
        o.Add(requestId, MarketType.Local, "PF", clientId, DateTime.UtcNow);
        return o;
    }

    [Fact]
    public void PendingAckMakesOrderOurs()
    {
        var o = One("r1", "c1");
        o.OnAck("r1", Ack(OrderAckState.Pending, 100));
        Assert.True(o.IsOurs(Report(100, "other")));
        Assert.Equal(100, o.PendingSnapshot().Single().OrderId);
    }

    [Fact]
    public void AckRightAfterRegistrationMakesOrderOurs()
    {
        var o = new OwnedOrders();
        o.Add("r1", MarketType.Local, "PF", "", DateTime.UtcNow);
        o.OnAck("r1", Ack(OrderAckState.Pending, 55));
        Assert.True(o.IsOurs(Report(55)));
    }

    [Fact]
    public void RemovedPendingNeverMatches()
    {
        var o = One("r1", "c1");
        Assert.Equal(1, o.Remove("r1"));
        Assert.Equal(0, o.Remove("r1"));
        o.OnAck("r1", Ack(OrderAckState.Pending, 55));
        Assert.False(o.IsOurs(Report(55)));
        Assert.False(o.IsOurs(Report(56, "c1")));
        Assert.Equal(0, o.PendingCount);
    }

    [Fact]
    public void RejectedAckAndRequestErrorsClearPending()
    {
        var o = One("r1", "c1");
        o.OnAck("r1", Ack(OrderAckState.Rejected));
        Assert.Equal(0, o.PendingCount);
        o = One("r2", "c2");
        o.OnAck("r2", new TradingAckPayload { RequestErrors = { new Error() } });
        Assert.Equal(0, o.PendingCount);
    }

    [Fact]
    public void AckOfAnotherRequestIsIgnored()
    {
        var o = One("r1", "c1");
        o.OnAck("zzz", Ack(OrderAckState.Pending, 100));
        o.OnAck(null, Ack(OrderAckState.Pending, 100));
        Assert.False(o.IsOurs(Report(100)));
    }

    [Fact]
    public void EmptyClientIdNeverMatchesForeignReport()
    {
        var o = One("r1", "");
        Assert.False(o.IsOurs(Report(5, "")));
        Assert.False(o.CanDeactivateByClientId(o.PendingSnapshot().Single()));
    }

    [Fact]
    public void DuplicatedClientIdNeverMatchesForeignReport()
    {
        var o = One("r1", "dup");
        o.Add("r2", MarketType.Local, "PF", "dup", DateTime.UtcNow);
        Assert.False(o.IsOurs(Report(5, "dup")));
        Assert.All(o.PendingSnapshot(), p => Assert.False(o.CanDeactivateByClientId(p)));
        o.OnAck("r2", Ack(OrderAckState.Pending, 7));
        Assert.True(o.IsOurs(Report(7, "dup")));
    }

    [Fact]
    public void UniqueClientIdIsSecondaryMatch()
    {
        var o = One("r1", "mine");
        Assert.True(o.IsOurs(Report(9, "mine")));
        Assert.True(o.CanDeactivateByClientId(o.PendingSnapshot().Single()));
    }

    [Fact]
    public void SuccessorIdsStillMatchAndReportClearsPending()
    {
        var o = One("r1", "c1");
        o.OnAck("r1", Ack(OrderAckState.Pending, 100));
        Assert.True(o.IsOurs(Report(101, "x", original: 100)));
        o.ReportSeen(Report(100, "x"));
        Assert.Equal(0, o.PendingCount);
        Assert.True(o.IsOurs(new OrderExecutionReport { MarketType = MarketType.Local, OrderId = 102, OriginalOrderId = 100, PreviousOrderId = 101 }));
    }

    [Fact]
    public void LegMatchesByOrderIdOrUniqueClientId()
    {
        var o = One("r1", "c1");
        o.OnAck("r1", Ack(OrderAckState.Pending, 100));
        Assert.True(o.IsOurLeg(MarketType.Local, 100, null));
        Assert.False(o.IsOurLeg(MarketType.Local, null, "c1")); // acked: a client id alone no longer matches
        Assert.False(o.IsOurLeg(MarketType.Local, 5, ""));
    }

    [Fact]
    public void CleanupPlanSplitsAckedUniqueAndNoAck()
    {
        var o = new OwnedOrders();
        o.Add("acked", MarketType.Local, "PF", "a", DateTime.UtcNow);
        o.Add("unique", MarketType.Local, "PF", "u", DateTime.UtcNow);
        o.Add("empty", MarketType.Local, "PF", "", DateTime.UtcNow);
        o.Add("rep1", MarketType.Local, "PF", "dup", DateTime.UtcNow);
        o.Add("rep2", MarketType.Local, "PF", "dup", DateTime.UtcNow);
        o.OnAck("acked", Ack(OrderAckState.Pending, 10));
        var plan = o.CleanupPlan([]).ToDictionary(x => x.Entry.RequestId, x => x.Kind);
        Assert.Equal(OwnedOrders.CleanupKind.ByOrderId, plan["acked"]);
        Assert.Equal(OwnedOrders.CleanupKind.ByClientId, plan["unique"]);
        Assert.Equal(OwnedOrders.CleanupKind.NoAck, plan["empty"]);
        Assert.Equal(OwnedOrders.CleanupKind.NoAck, plan["rep1"]);
        Assert.Equal(OwnedOrders.CleanupKind.NoAck, plan["rep2"]);
        Assert.DoesNotContain("acked", o.CleanupPlan([10]).Select(x => x.Entry.RequestId));
    }

    [Fact]
    public void RejectedAckKeepsRequestWhileAnotherAckIsPending()
    {
        var o = One("r1", "c1");
        o.OnAck("r1", new TradingAckPayload { Acks = { new OrderAck { State = OrderAckState.Rejected }, new OrderAck { State = OrderAckState.Pending, OrderId = 8 } } });
        Assert.Equal(1, o.PendingCount);
        Assert.True(o.IsOurs(Report(8)));
    }

    private static OwnedOrders Batch(string requestId, params string[] clientIds)
    {
        var o = new OwnedOrders();
        o.Add(requestId, MarketType.Local, clientIds.Select(c => ("PF", c)).ToList(), DateTime.UtcNow);
        return o;
    }

    [Fact]
    public void TwoPendingAcksInOneRequestAreBothOwned()
    {
        var o = Batch("r1", "a", "b");
        o.OnAck("r1", new TradingAckPayload { Acks = { new OrderAck { ClientOrderId = "b", State = OrderAckState.Pending, OrderId = 2 }, new OrderAck { ClientOrderId = "a", State = OrderAckState.Pending, OrderId = 1 } } });
        Assert.True(o.IsOurs(Report(1)));
        Assert.True(o.IsOurs(Report(2)));
        var slots = o.PendingSnapshot().OrderBy(p => p.Index).ToList();
        Assert.Equal([1L, 2L], slots.Select(p => p.OrderId!.Value));   // matched by client id, not by position
    }

    [Fact]
    public void OneRejectedOnePendingClearsOnlyTheRejectedSlot()
    {
        var o = Batch("r1", "", "");   // empty client ids: matched by position (counts equal)
        o.OnAck("r1", new TradingAckPayload { Acks = { new OrderAck { State = OrderAckState.Rejected }, new OrderAck { State = OrderAckState.Pending, OrderId = 9 } } });
        var left = o.PendingSnapshot().Single();
        Assert.Equal(1, left.Index);
        Assert.Equal(9, left.OrderId);
        Assert.True(o.IsOurs(Report(9)));
        Assert.Equal(1, o.Remove("r1"));
    }

    [Fact]
    public void ThreeOrderBatchWithoutAcksAndDuplicateIdsCleansUpAsNoAck()
    {
        var o = Batch("r1", "dup", "dup", "");
        var plan = o.CleanupPlan([]);
        Assert.Equal(3, plan.Count);
        Assert.All(plan, x => Assert.Equal(OwnedOrders.CleanupKind.NoAck, x.Kind));
        Assert.Equal(["r1", "r1#1", "r1#2"], plan.Select(x => x.Entry.Key).OrderBy(k => k));
    }

    [Fact]
    public void ThreeOrderBatchWithoutAcksUniqueIdsCleansUpByClientId()
    {
        var plan = Batch("r1", "a", "b", "c").CleanupPlan([]);
        Assert.All(plan, x => Assert.Equal(OwnedOrders.CleanupKind.ByClientId, x.Kind));
    }

    [Fact]
    public void RemoveForgetsAllOrdersOfARequest()
    {
        var o = Batch("r1", "a", "b", "c");
        Assert.Equal(3, o.Remove("r1"));
        Assert.Equal(0, o.PendingCount);
        Assert.False(o.IsOurs(Report(5, "a")));
    }

    [Fact]
    public void OutOfOrderAcksWithoutClientIdsOwnTheirOrderIdsByPosition()
    {
        var o = Batch("r1", "", "", "");
        o.OnAck("r1", new TradingAckPayload { Acks = {
            new OrderAck { State = OrderAckState.Pending, OrderId = 30 },
            new OrderAck { State = OrderAckState.Rejected },
            new OrderAck { State = OrderAckState.Pending, OrderId = 10 } } });
        Assert.True(o.IsOurs(Report(30)));
        Assert.True(o.IsOurs(Report(10)));
        Assert.False(o.IsOurs(Report(20)));          // the rejected slot's neighbour id is not ours
        Assert.False(o.IsOurs(Report(31, "")));      // nothing foreign with an empty client id
        Assert.Equal([0, 2], o.PendingSnapshot().OrderBy(p => p.Index).Select(p => p.Index));
    }

    [Fact]
    public void AckCountDifferentFromOrderCountStillOwnsOrderIdsButClearsNothing()
    {
        var o = Batch("r1", "", "");
        o.OnAck("r1", new TradingAckPayload { Acks = { new OrderAck { State = OrderAckState.Rejected }, new OrderAck { State = OrderAckState.Pending, OrderId = 5 }, new OrderAck { State = OrderAckState.Pending, OrderId = 6 } } });
        Assert.True(o.IsOurs(Report(5)));
        Assert.True(o.IsOurs(Report(6)));
        Assert.Equal(2, o.PendingCount);
    }

    [Fact]
    public void ForeignReportWithOurClientIdInAnotherPortfolioIsNeverOurs()
    {
        var o = One("r1", "PD-1");
        Assert.False(o.IsOurs(Report(900, "PD-1", portfolio: "OTHER")));
        Assert.False(o.IsOurLeg(MarketType.Local, null, "PD-1", "OTHER"));
        o.OnAck("r1", Ack(OrderAckState.Pending, 100));
        Assert.False(o.IsOurs(Report(900, "PD-1", portfolio: "OTHER")));
        Assert.True(o.IsOurs(Report(100, "PD-1")));
    }

    [Fact]
    public void ForeignReportWithOurClientIdAndPortfolioAfterOurAckIsNotOurs()
    {
        var o = One("r1", "PD-1");
        o.OnAck("r1", Ack(OrderAckState.Pending, 100));
        Assert.False(o.IsOurs(Report(900, "PD-1")));
        Assert.False(o.IsOurLeg(MarketType.Local, 900, "PD-1", "PF"));
    }

    [Fact]
    public void OwnReportBeforeTheAckInTheSamePortfolioIsStillOurs()
    {
        var o = One("r1", "PD-1");
        var r = Report(100, "PD-1");
        Assert.True(o.IsOurs(r));
        o.ReportSeen(r);
        Assert.Equal(0, o.PendingCount);
        Assert.True(o.IsOurs(Report(100, "PD-1")));
    }

    [Fact]
    public void ForeignReportDoesNotDropOurPendingSlot()
    {
        var o = One("r1", "PD-1");
        o.ReportSeen(Report(900, "PD-1", portfolio: "OTHER"));
        Assert.Equal(1, o.PendingCount);
    }

    // ---- NP: PENDING ack without an order id; the id first appears in the report (F7) ----

    private static readonly OwnedOrders.OrderFields Fields = new(500, 8, OrderSide.Buy, 4200, 10, OrderTimeInForce.Gtd);

    private static OrderExecutionReport Np(long orderId, string text = "", string client = "", string portfolio = "PF", long price = 4200) => new()
    {
        MarketType = MarketType.Local, OrderId = orderId, OriginalOrderId = orderId, ClientOrderId = client, PortfolioId = portfolio, Text = text,
        ContractId = 500, DeliveryAreaId = 8, Side = OrderSide.Buy, UnitPrice = price, Quantity = 10, TimeInForce = OrderTimeInForce.Gtd,
    };

    private static OwnedOrders Slots(params (string RequestId, string? Marker)[] slots) => SlotsWithText(null, slots);

    // text = what the entry sent: the marker, or the typed text when the slot has no marker
    private static OwnedOrders SlotsWithText(string? typedText, params (string RequestId, string? Marker)[] slots)
    {
        var o = new OwnedOrders();
        foreach (var (rid, marker) in slots)
            o.Add(rid, MarketType.Local, [new OwnedOrders.SlotOrder("PF", "", marker, Fields, marker ?? typedText)], DateTime.UtcNow);
        return o;
    }

    [Fact]
    public void MarkerTextMakesReportOursWithEmptyClientIdAndCleanupHasIt()
    {
        var o = Slots(("r1", "[bapi 1970c457.0]"));
        o.OnAck("r1", Ack(OrderAckState.Pending)); // NP: no order id
        var r = Np(700, "[bapi 1970c457.0]", price: 1); // fields differ: only the label decides
        Assert.True(o.IsOurs(r));
        o.ReportSeen(r);
        Assert.Equal(0, o.PendingCount);
        Assert.Empty(o.CleanupPlan([]));          // not a no-ack entry any more
        Assert.True(o.IsOurs(Np(700)));           // known by order id: CleanupAsync lists it through OurActive and deactivates it by id
        Assert.True(o.IsOurLeg(MarketType.Local, 700, null, "PF"));
    }

    [Fact]
    public void FieldsMatchWhenTextWasGivenAndClientIdIsEmpty()
    {
        var o = SlotsWithText("my text", ("r1", null));
        Assert.True(o.IsOurs(Np(701, "my text")));
        o.ReportSeen(Np(701, "my text"));
        Assert.Equal(0, o.PendingCount);
    }

    [Fact]
    public void TwoIdenticalSlotsAreClaimedOncePerReport()
    {
        var o = Slots(("r1", null), ("r2", null));
        Assert.True(o.IsOurs(Np(1)));
        Assert.True(o.IsOurs(Np(2)));            // claimed before the first ReportSeen: must take the other slot
        Assert.False(o.IsOurs(Np(3)));           // no third slot
        o.ReportSeen(Np(2));
        o.ReportSeen(Np(1));
        Assert.Equal(0, o.PendingCount);
        o.ReportSeen(Np(1));                     // a later report of order 1 consumes nothing more
        Assert.True(o.IsOurs(Np(1)));
    }

    [Fact]
    public void LaterReportOfAKnownOrderDoesNotConsumeAnotherSlot()
    {
        var o = Slots(("r1", null), ("r2", null));
        Assert.True(o.IsOurs(Np(1)));
        o.ReportSeen(Np(1));
        Assert.True(o.IsOurs(Np(1)));
        o.ReportSeen(Np(1));
        Assert.Equal(1, o.PendingCount);
    }

    [Fact]
    public void ForeignReportWithSameFieldsInAnotherPortfolioIsNotOurs()
    {
        var o = Slots(("r1", "[bapi 1970c457.0]"));
        Assert.False(o.IsOurs(Np(900, portfolio: "OTHER")));
        o.ReportSeen(Np(900, portfolio: "OTHER"));
        Assert.Equal(1, o.PendingCount);
    }

    [Fact]
    public void ForeignReportWithSameFieldsIsNotOursWhenOurSlotAlreadyHasItsOrderId()
    {
        var o = Slots(("r1", null));
        o.OnAck("r1", Ack(OrderAckState.Pending, 100));
        Assert.False(o.IsOurs(Np(900)));
    }

    [Fact]
    public void OldestSlotIsTakenFirst()
    {
        var o = new OwnedOrders();
        var t = DateTime.UtcNow;
        o.Add("late", MarketType.Local, [new OwnedOrders.SlotOrder("PF", "", null, Fields)], t.AddSeconds(5));
        o.Add("early", MarketType.Local, [new OwnedOrders.SlotOrder("PF", "", null, Fields)], t);
        Assert.True(o.IsOurs(Np(1)));
        o.ReportSeen(Np(1));
        Assert.Equal("late", o.PendingSnapshot().Single().RequestId);
    }

    [Fact]
    public void ForeignOrderWithSameFieldsButOtherTextDoesNotTakeOurSlotAndOurReportStillMatches()
    {
        var o = SlotsWithText("mine", ("r1", null));
        Assert.False(o.IsOurs(Np(900, "colleague")));
        o.ReportSeen(Np(900, "colleague"));
        Assert.Equal(1, o.PendingCount);
        var mine = Np(701, "mine");
        Assert.True(o.IsOurs(mine));
        o.ReportSeen(mine);
        Assert.Equal(0, o.PendingCount);
    }

    [Fact]
    public void ReportWithoutTextStillFieldMatches()
    {
        var o = SlotsWithText("mine", ("r1", null));
        Assert.True(o.IsOurs(Np(702)));
    }

    [Fact]
    public void StaleSlotDoesNotFieldMatchButKeepsItsMarkerMatchAndStaysPending()
    {
        var now = DateTime.UtcNow;
        var o = new OwnedOrders(() => now);
        o.Add("r1", MarketType.Local, [new OwnedOrders.SlotOrder("PF", "", "[bapi 1970c457.0]", Fields, "[bapi 1970c457.0]")], now);
        o.Add("r2", MarketType.Local, [new OwnedOrders.SlotOrder("PF", "", null, Fields, null)], now);
        now = now.AddSeconds(61);
        Assert.False(o.IsOurs(Np(1)));
        Assert.Equal(2, o.PendingCount);                                  // not dropped: cleanup still lists them
        Assert.True(o.IsOurs(Np(2, "[bapi 1970c457.0]", price: 1)));     // rule (b) has no age limit
    }

    [Fact]
    public void ForeignReportWithOtherClientIdAndSameFieldsDoesNotTakeOurSlot()
    {
        var o = new OwnedOrders();
        o.Add("r1", MarketType.Local, [new OwnedOrders.SlotOrder("PF", "X", null, Fields, "mine")], DateTime.UtcNow);
        Assert.False(o.IsOurs(Np(900, client: "")));
        o.ReportSeen(Np(900, client: ""));
        Assert.Equal(1, o.PendingCount);
        Assert.True(o.IsOurs(Np(701, client: "X")));   // our own report: rule (a)
    }

    [Fact]
    public void EmptyClientIdStillFieldMatchesAnEmptySentId() => Assert.True(Slots(("r1", null)).IsOurs(Np(703, client: "")));
}
