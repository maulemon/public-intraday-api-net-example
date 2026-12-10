using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Pmd;
using NPS.ID.PublicApi.BinaryApiClient.Trading;
using NPS.Intraday.Edge.Trading.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

/// <summary>The <c>batch</c> parser, generator and entry builder (S4/R2).</summary>
public class BatchTests
{
    private static BatchSpec P(string line) => BatchBuilder.Parse(CommandLine.Split(line));

    private static OrderBuilder Builder() => new(new ContractCache(), new ConfigurationCache(), new OrderCache());

    private const string Full = "contract=5 market=local portfolio=PF area=8";

    [Fact]
    public void ExplicitCommonAndPerOrderGroups()
    {
        var s = P($"rejectPartially=true {Full} price=10 ; qty=1 ; qty=2 price=20 ; side=buy;");
        Assert.True(s.RejectPartially);
        Assert.Equal(3, s.Orders.Count);
        Assert.Equal("10", s.Orders[0].Overrides["price"]);
        Assert.Equal("1", s.Orders[0].Overrides["qty"]);
        Assert.Equal("20", s.Orders[1].Overrides["price"]);
        Assert.Equal("buy", s.Orders[2].Overrides["side"]);
        Assert.False(s.Orders[0].Overrides.ContainsKey("rejectPartially"));
    }

    [Fact]
    public void SeparatorAsSuffixOrToken()
    {
        Assert.Equal(2, P("price=1; qty=1 ; qty=2").Orders.Count);
        Assert.Equal(2, P("price=1 ; qty=1; qty=2").Orders.Count);
    }

    [Theory]
    [InlineData("price=1")]
    [InlineData("price=1 ;")]
    [InlineData("price=1 ; ; qty=1")]
    [InlineData("n=3 ; qty=1")]
    [InlineData("n=0")]
    [InlineData("n=501")]
    [InlineData("n=3 invalid=4")]
    [InlineData("n=3 invalid=101%")]
    [InlineData("n=3 rejectPartially=maybe")]
    public void ParseErrors(string line) => Assert.Throws<CommandException>(() => P(line));

    [Theory]
    [InlineData("100", "50%", 50)]
    [InlineData("3", "1", 1)]
    [InlineData("10", "0%", 0)]
    [InlineData("10", "100%", 10)]
    [InlineData("7", "3", 3)]
    [InlineData("10", "33.3%", 3)]
    public void GeneratorInvalidCounts(string n, string invalid, int expected)
    {
        var s = P($"n={n} invalid={invalid}");
        Assert.Equal(int.Parse(n), s.Orders.Count);
        Assert.Equal(expected, s.Orders.Count(o => o.Invalid));
        Assert.All(s.Orders.Where(o => o.Invalid), o => Assert.Equal("0", o.Overrides["qty"]));
        Assert.All(s.Orders.Where(o => !o.Invalid), o => Assert.False(o.Overrides.ContainsKey("qty")));
    }

    private static int[] InvalidIndexes(BatchSpec s) => s.Orders.Select((o, i) => (o, i)).Where(x => x.o.Invalid).Select(x => x.i).ToArray();

    [Fact]
    public void InvalidOrdersAreEvenlySpread()
    {
        Assert.Equal([4, 9], InvalidIndexes(P("n=10 invalid=20%")));
        Assert.Equal([2], InvalidIndexes(P("n=3 invalid=1")));
    }

    [Fact]
    public void GeneratorOverrideAndPrefix()
    {
        var s = P("n=4 invalid=50% invalid.price=-1 clientOrderId=T1 qty=5");
        Assert.Equal(["T1-000", "T1-001", "T1-002", "T1-003"], s.Orders.Select(o => o.Overrides["clientOrderId"]));
        Assert.Equal([1, 3], InvalidIndexes(s));
        Assert.Equal("-1", s.Orders[1].Overrides["price"]);
        Assert.Equal("5", s.Orders[1].Overrides["qty"]);   // an explicit invalid.* replaces the qty=0 default
        Assert.False(s.Orders[0].Overrides.ContainsKey("price"));
    }

    [Fact]
    public void GeneratorWithoutPrefixLeavesClientIdToTheBuilder()
    {
        Assert.All(P("n=3").Orders, o => Assert.False(o.Overrides.ContainsKey("clientOrderId")));
    }

    [Theory]
    [InlineData("", false, false)]
    [InlineData("rejectPartially=false", true, false)]
    [InlineData("rejectPartially=true", true, true)]
    public void RejectPartiallyAbsentFalseTrue(string typed, bool has, bool value)
    {
        var entry = Builder().BuildBatch(P($"{typed} {Full} ; qty=1 ; qty=2"), out var ids);
        Assert.Equal(has, entry.HasRejectPartially);
        Assert.Equal(value, entry.RejectPartially);
        Assert.Equal(2, entry.Orders.Count);
        Assert.Equal(ids, entry.Orders.Select(o => o.ClientOrderId));
        Assert.Equal(2, ids.Distinct().Count());
        Assert.Equal(MarketType.Local, entry.MarketType);
    }

    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(20, 20, 0)]
    [InlineData(21, 21, 1)]
    [InlineData(500, 21, 480)]
    public void ConsoleLinesCapAtTwentyPlusMore(int count, int lines, int more)
    {
        var all = Enumerable.Range(0, count).Select(i => $"#{i}").ToList();
        var shown = BatchBuilder.ConsoleLines(all);
        Assert.Equal(lines, shown.Count);
        Assert.Equal(more > 0 ? $"... {more} more" : all[^1], shown[^1]);
        Assert.Equal(all.Take(Math.Min(count, 20)), shown.Take(Math.Min(count, 20)));
    }

    [Fact]
    public void MixedMarketsAreRefused() =>
        Assert.Throws<CommandException>(() => Builder().BuildBatch(P("contract=5 portfolio=PF area=8 ; market=local ; market=xbid"), out _));
}
