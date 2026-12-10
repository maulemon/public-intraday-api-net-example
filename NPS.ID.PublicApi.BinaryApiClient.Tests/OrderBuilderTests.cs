using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Pmd;
using NPS.ID.PublicApi.BinaryApiClient.Trading;
using NPS.Intraday.Edge.Trading.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

/// <summary>Label marker (F7) and unknown keys (F9) of <c>order</c>, <c>batch</c>, <c>modify</c>.</summary>
public class OrderBuilderTests
{
    private static OrderBuilder Builder() => new(new ContractCache(), new ConfigurationCache(), new OrderCache());

    private const string Full = "contract=5 market=local portfolio=PF area=8";

    private static OrderEntry Entry(string line) => Builder().BuildOrderEntry(CommandLine.ParseOverrides(CommandLine.Split(line)), out _);

    [Fact]
    public void MarkerIsStampedPerOrderWithoutText()
    {
        var entry = Builder().BuildBatch(BatchBuilder.Parse(CommandLine.Split($"{Full} ; qty=1 ; qty=2 text=mine")), out _);
        var markers = OrderBuilder.StampMarkers(entry, "1970c457-aaaa-bbbb");
        Assert.Equal("[bapi 1970c457.0]", entry.Orders[0].Text);
        Assert.Equal("[bapi 1970c457.0]", markers[0]);
        Assert.Equal("mine", entry.Orders[1].Text);
        Assert.Null(markers[1]);
    }

    [Fact]
    public void UnstampedPlaceholderIsNeverSent()
    {
        var entry = Entry(Full);
        var ex = Assert.Throws<CommandException>(() => OrderBuilder.RejectUnstamped(entry));
        Assert.Contains("unstamped label", ex.Message);
        OrderBuilder.StampMarkers(entry, "1970c457-aaaa");
        OrderBuilder.RejectUnstamped(entry);
        OrderBuilder.RejectUnstamped(Entry($"{Full} text=hello"));
    }

    [Theory]
    [InlineData("text=")]
    [InlineData("text=hello")]
    public void MarkerIsNotAddedWhenTextIsGiven(string text)
    {
        var entry = Entry($"{Full} {text}");
        Assert.Null(OrderBuilder.StampMarkers(entry, "1970c457-aaaa")[0]);
        Assert.Equal(text[5..], entry.Orders[0].Text);
    }

    [Fact]
    public void EveryOrderKeyIsAccepted()
    {
        var o = Entry("side=buy qty=1 price=2 contract=5 portfolio=PF area=8 market=local tif=gtd expire=30 expireAt=1 state=acti text=t clientOrderId=c");
        Assert.Equal("c", o.Orders[0].ClientOrderId);
    }

    [Theory]
    [InlineData("qtty=50")]
    [InlineData("foreign=yes")]
    public void OrderRefusesUnknownKeys(string typo)
    {
        var ex = Assert.Throws<CommandException>(() => Entry($"{Full} {typo}"));
        Assert.Contains(typo.Split('=')[0] + "=", ex.Message);
        Assert.Contains("clientOrderId=", ex.Message); // lists the allowed keys
    }

    [Fact]
    public void BatchRefusesUnknownKeysInGroupsAndGenerator()
    {
        Assert.Throws<CommandException>(() => Builder().BuildBatch(BatchBuilder.Parse(CommandLine.Split($"{Full} ; qtty=1")), out _));
        Assert.Throws<CommandException>(() => Builder().BuildBatch(BatchBuilder.Parse(CommandLine.Split($"{Full} ; rejectPartially=true")), out _)); // common group only
        Assert.Throws<CommandException>(() => BatchBuilder.Parse(CommandLine.Split($"n=3 {Full} qtty=1")));
        Assert.Throws<CommandException>(() => BatchBuilder.Parse(CommandLine.Split($"n=3 invalid=0 invalid.qtty=0 {Full}")));
    }

    [Fact]
    public void DefaultAndGeneratedClientIdsAreNeverEmpty()
    {
        Assert.NotEmpty(Entry(Full).Orders[0].ClientOrderId);
        Builder().BuildBatch(BatchBuilder.Parse(CommandLine.Split($"n=3 {Full}")), out var noPrefix);
        Builder().BuildBatch(BatchBuilder.Parse(CommandLine.Split($"n=3 clientOrderId=T {Full}")), out var prefixed);
        Assert.All(noPrefix.Concat(prefixed), id => Assert.NotEmpty(id));
        var c = CrossBuilder.Overrides(CrossBuilder.FromBook(1, 8, NPS.Intraday.Edge.PMD.V2.MarketType.Local, 5, true, 10, 1), new Dictionary<string, string> { ["portfolio"] = "PF" }, new ConfigurationCache(), []);
        Assert.False(c.ContainsKey("clientOrderId")); // so BuildOrderEntry gives a GUID
    }

    [Fact]
    public void BatchAcceptsGeneratorAndCommonKeys()
    {
        var g = Builder().BuildBatch(BatchBuilder.Parse(CommandLine.Split($"n=4 invalid=25% invalid.qty=0 rejectPartially=false clientOrderId=T {Full} qty=5")), out var ids);
        Assert.Equal(4, g.Orders.Count);
        Assert.Equal("T-000", ids[0]);
        var e = Builder().BuildBatch(BatchBuilder.Parse(CommandLine.Split($"rejectPartially=true {Full} ; qty=1")), out _);
        Assert.True(e.RejectPartially);
    }

    [Fact]
    public void ModifyRefusesUnknownKeyAndAcceptsEveryAllowedOne()
    {
        var b = Builder();
        var ex = Assert.Throws<CommandException>(() => b.BuildModify("5", new Dictionary<string, string> { ["qtty"] = "1" }));
        Assert.Contains("qtty=", ex.Message);
        // every allowed key passes the key check (the next error is the empty order cache, not a key error)
        var all = OrderBuilder.ModifyKeys.ToDictionary(k => k, _ => "1");
        var ex2 = Assert.Throws<CommandException>(() => b.BuildModify("5", all));
        Assert.DoesNotContain("unknown key", ex2.Message);
    }
}
