using System.Text.Json;
using Google.Protobuf;
using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Control;
using NPS.Intraday.Edge.Trading.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

/// <summary>R6: id extraction from protobuf JSON written by the real JsonFormatter, the events filter and the SentFrame JSON.</summary>
public class TradingIdsTests
{
    private static readonly JsonFormatter Formatter = new(JsonFormatter.Settings.Default.WithFormatDefaultValues(true));

    private static string Json(IMessage m) => Formatter.Format(m);

    private static string Line(string conn, IMessage frame) =>
        $"{{\"seq\":1,\"conn\":\"{conn}\",\"frame\":{Json(frame)}}}";

    private static ClientFrame Request(TradingRequest r) => new() { RequestId = "r1", TradingRequest = r };

    private static OrderRef ById(long id) => new() { OrderId = id };
    private static OrderRef ByClient(string id) => new() { ClientOrderId = id };

    [Fact]
    public void Entry_gives_every_client_id_including_the_empty_one()
    {
        var entry = new OrderEntry();
        entry.Orders.Add(new Order { ClientOrderId = "a" });
        entry.Orders.Add(new Order { ClientOrderId = "" });
        entry.Orders.Add(new Order()); // unset: no id
        var ids = TradingIds.Extract(Json(Request(new TradingRequest { Entry = entry })));
        Assert.Equal(["a", ""], ids.ClientOrderIds);
        Assert.Empty(ids.OrderIds);
    }

    [Fact]
    public void Entry_keeps_repeated_client_ids_one_per_order_in_order()
    {
        var entry = new OrderEntry();
        foreach (var id in new[] { "dup", "dup", "" }) entry.Orders.Add(new Order { ClientOrderId = id });
        Assert.Equal(["dup", "dup", ""], TradingIds.Extract(Json(Request(new TradingRequest { Entry = entry }))).ClientOrderIds);
    }

    [Fact]
    public void Deactivate_gives_one_order_id_per_ref_in_order()
    {
        var deac = new Deactivate();
        deac.Refs.Add(ById(30));
        deac.Refs.Add(ById(20));
        var ids = TradingIds.Extract(Json(Request(new TradingRequest { Modification = new OrderModification { Deactivate = deac } })));
        Assert.Equal([30L, 20L], ids.OrderIds);
    }

    [Fact]
    public void Modify_and_deactivate_refs_give_order_ids_and_client_ids()
    {
        var modify = new Modify();
        modify.Items.Add(new ModifyItem { Ref = ById(11), Payload = new ModifyOrder { Quantity = 5 } });
        var m = TradingIds.Extract(Json(Request(new TradingRequest { Modification = new OrderModification { Modify = modify } })));
        Assert.Equal([11L], m.OrderIds);

        var deac = new Deactivate();
        deac.Refs.Add(ById(12));
        deac.Refs.Add(ByClient(""));
        deac.Refs.Add(ByClient("x"));
        var d = TradingIds.Extract(Json(Request(new TradingRequest { Modification = new OrderModification { Deactivate = deac } })));
        Assert.Equal([12L], d.OrderIds);
        Assert.Equal(["", "x"], d.ClientOrderIds);
    }

    [Fact]
    public void Ack_gives_both_ids()
    {
        var ack = new TradingAckPayload();
        ack.Acks.Add(new OrderAck { ClientOrderId = "c", OrderId = 7 });
        ack.Acks.Add(new OrderAck { ClientOrderId = "d" }); // rejected: no order id
        var ids = TradingIds.Extract(Json(new ServerFrame { RequestId = "r1", TradingAck = ack }));
        Assert.Equal(["c", "d"], ids.ClientOrderIds);
        Assert.Equal([7L], ids.OrderIds);
    }

    [Fact]
    public void Oer_gives_all_four_ids_and_excludes_zero()
    {
        var oer = new OrderExecutionReportPayload();
        oer.OrderExecutionReports.Add(new OrderExecutionReport { OrderId = 5, PreviousOrderId = 4, OriginalOrderId = 3, ClientOrderId = "c" });
        oer.OrderExecutionReports.Add(new OrderExecutionReport { OrderId = 6 }); // originalOrderId written as "0"
        var json = Json(new ServerFrame { OrderExecutionReport = oer });
        Assert.Contains("\"originalOrderId\": \"0\"", json);
        var ids = TradingIds.Extract(json);
        Assert.Equal([5L, 4L, 3L, 6L], ids.OrderIds);
        Assert.Equal(["c", ""], ids.ClientOrderIds);
        Assert.DoesNotContain(0L, ids.OrderIds);
    }

    [Fact]
    public void Private_trade_legs_give_ref_order_ids_and_client_ids()
    {
        var row = new PrivateTradeRow();
        row.Legs.Add(new PrivateTradeLeg { RefOrderId = 9, ClientOrderId = "leg" });
        var pt = new PrivateTradePayload();
        pt.PrivateTrades.Add(row);
        var ids = TradingIds.Extract(Json(new ServerFrame { PrivateTrade = pt }));
        Assert.Equal([9L], ids.OrderIds);
        Assert.Equal(["leg"], ids.ClientOrderIds);
    }

    [Fact]
    public void Other_frames_have_no_ids()
    {
        Assert.Same(TradingIds.None, TradingIds.Extract(Json(new ServerFrame { Heartbeat = new Heartbeat() })));
    }

    [Fact]
    public void Filter_matches_exactly_and_combines_ids()
    {
        var oer = new OrderExecutionReportPayload();
        oer.OrderExecutionReports.Add(new OrderExecutionReport { OrderId = 5, ClientOrderId = "abc" });
        var line = Line("TRD", new ServerFrame { RequestId = "r1", OrderExecutionReport = oer });

        Assert.True(TradingIds.Matches("TRD", line, "abc", null));
        Assert.False(TradingIds.Matches("TRD", line, "ab", null));
        Assert.False(TradingIds.Matches("TRD", line, "", null));
        Assert.True(TradingIds.Matches("TRD", line, "abc", 5));
        Assert.False(TradingIds.Matches("TRD", line, "abc", 6));
        Assert.True(TradingIds.Matches("TRD", line, null, 5));
        Assert.False(TradingIds.Matches("TRD", line, null, 0));
        Assert.False(TradingIds.Matches("PMD", line, "abc", null));
        Assert.True(TradingIds.Matches("PMD", line, null, null));
    }

    [Fact]
    public void Empty_filter_matches_only_an_event_carrying_the_empty_id()
    {
        var entry = new OrderEntry();
        entry.Orders.Add(new Order { ClientOrderId = "" });
        var empty = Line("TRD", Request(new TradingRequest { Entry = entry }));
        var other = new OrderEntry();
        other.Orders.Add(new Order { ClientOrderId = "z" });
        var named = Line("TRD", Request(new TradingRequest { Entry = other }));
        var unset = new OrderEntry();
        unset.Orders.Add(new Order());

        Assert.True(TradingIds.Matches("TRD", empty, "", null));
        Assert.False(TradingIds.Matches("TRD", named, "", null));
        Assert.False(TradingIds.Matches("TRD", Line("TRD", Request(new TradingRequest { Entry = unset })), "", null));
    }

    [Fact]
    public void Compact_line_without_frame_does_not_match()
    {
        // Documentation: a compact (PMD delta) line has no frame, hence no trading ids.
        Assert.False(TradingIds.Matches("TRD", "{\"seq\":1,\"conn\":\"TRD\",\"compact\":true}", "a", null));
    }

    [Fact]
    public void CompactDeltas_never_compacts_trd_frames()
    {
        var oer = new ServerFrame { OrderExecutionReport = new OrderExecutionReportPayload { IsSnapshot = false } };
        var pt = new ServerFrame { PrivateTrade = new PrivateTradePayload { IsSnapshot = false } };
        Assert.False(NPS.ID.PublicApi.BinaryApiClient.Recording.CompactRule.Applies("TRD", "in", oer));
        Assert.False(NPS.ID.PublicApi.BinaryApiClient.Recording.CompactRule.Applies("TRD", "in", pt));
        Assert.False(NPS.ID.PublicApi.BinaryApiClient.Recording.CompactRule.Applies("TRD", "out", oer));
    }

    [Fact]
    public void CompactDeltas_still_compacts_pmd_deltas_only()
    {
        var delta = new NPS.Intraday.Edge.PMD.V2.ServerFrame { LocalView = new NPS.Intraday.Edge.PMD.V2.LocalViewPayload { IsSnapshot = false } };
        var snapshot = new NPS.Intraday.Edge.PMD.V2.ServerFrame { LocalView = new NPS.Intraday.Edge.PMD.V2.LocalViewPayload { IsSnapshot = true } };
        Assert.True(NPS.ID.PublicApi.BinaryApiClient.Recording.CompactRule.Applies("PMD", "in", delta));
        Assert.True(NPS.ID.PublicApi.BinaryApiClient.Recording.CompactRule.Applies("PMD2", "in", delta));
        Assert.False(NPS.ID.PublicApi.BinaryApiClient.Recording.CompactRule.Applies("PMD", "in", snapshot));
        Assert.False(NPS.ID.PublicApi.BinaryApiClient.Recording.CompactRule.Applies("PMD", "out", delta));
    }

    [Fact]
    public void Order_id_filter_value_must_be_a_number()
    {
        Assert.Null(TradingIds.ParseOrderId(null));
        Assert.Equal(42L, TradingIds.ParseOrderId("42"));
        Assert.Throws<ArgumentException>(() => TradingIds.ParseOrderId("x"));
    }

    [Fact]
    public void Scenario_filter_accepts_the_empty_client_id_and_quotes()
    {
        var kv = FilterArgs.Parse("conn=TRD clientOrderId=\"\" type=trading_request requestId=\"a b\"");
        Assert.Equal("", kv["clientOrderId"]);
        Assert.Equal("a b", kv["requestId"]);
        Assert.Equal("", FilterArgs.Parse("requestId=")["requestId"]); // empty value: any key, as before
    }

    [Fact]
    public void Unknown_filter_key_fails_naming_it_and_known_keys_pass()
    {
        var ex = Assert.Throws<ArgumentException>(() => FilterArgs.Parse("badkey=1", FilterArgs.FilterKeys));
        Assert.Contains("badkey", ex.Message);
        Assert.Contains("clientOrderId", ex.Message);
        Assert.Equal(6, FilterArgs.Parse("type=a conn=b dir=in requestId=r clientOrderId= orderId=1", FilterArgs.FilterKeys).Count);
        Assert.Throws<ArgumentException>(() => FilterArgs.Parse("count=1", FilterArgs.FilterKeys)); // assert events takes no count
        Assert.Throws<ArgumentException>(() => FilterArgs.CheckKeys(["after", "bogus"], ["after"]));
        FilterArgs.CheckKeys(["after", "TYPE"], ["after", "type"]);
    }

    [Theory]
    [InlineData("clientOrderId=\"abc")]   // unterminated quote
    [InlineData("type=a nokey")]            // no '='
    [InlineData("type=a TYPE=b")]           // duplicate key
    public void Malformed_scenario_filter_throws_ArgumentException_so_the_step_fails(string text) =>
        Assert.Throws<ArgumentException>(() => FilterArgs.Parse(text));

    [Fact]
    public void SentFrame_json_omits_empty_new_fields_and_keeps_the_empty_client_id()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.Equal("{\"seq\":1,\"conn\":\"PMD\",\"type\":\"subscribe\",\"requestId\":null}",
            JsonSerializer.Serialize(new SentFrame(1, "PMD", "subscribe", null), web));
        Assert.Equal("{\"seq\":2,\"conn\":\"TRD\",\"type\":\"trading_request\",\"requestId\":\"r\",\"clientOrderIds\":[\"\"],\"orderIds\":[7],\"sentAt\":\"t\"}",
            JsonSerializer.Serialize(new SentFrame(2, "TRD", "trading_request", "r", [""], [7], "t"), web));
    }

    [Fact]
    public void Capture_adds_the_cross_target_to_the_last_trading_request()
    {
        using var capture = new CommandCapture();
        capture.AddSent(new SentFrame(1, "TRD", "trading_request", "r", ["c"], null, "t"));
        capture.AddTargetOrderId(99);
        Assert.Equal([99L], capture.Sent[0].OrderIds);
        Assert.Equal(["c"], capture.Sent[0].ClientOrderIds);
    }
}
