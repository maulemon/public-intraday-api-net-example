using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Pmd;
using NPS.ID.PublicApi.BinaryApiClient.Trading;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

/// <summary>S1: command-line tokenizer with quotes and the verbatim <c>clientOrderId</c>.</summary>
public class CommandLineTests
{
    [Theory]
    [InlineData("order clientOrderId=\"\"", "order", "clientOrderId=")]
    [InlineData("order clientOrderId=\"  \"", "order", "clientOrderId=  ")]
    [InlineData("order clientOrderId=abc/1#x", "order", "clientOrderId=abc/1#x")]
    [InlineData("order clientOrderId=a\\b?c", "order", "clientOrderId=a\\b?c")]
    [InlineData("order clientOrderId=\"a\\\"b\"", "order", "clientOrderId=a\"b")]
    [InlineData("order clientOrderId=\"a\\\\b\"", "order", "clientOrderId=a\\b")]
    [InlineData("order clientOrderId=\"abc\\1\"", "order", "clientOrderId=abc\\1")]
    [InlineData("order text=\"two words\"", "order", "text=two words")]
    public void Quotes_are_resolved(string line, params string[] expected) =>
        Assert.Equal(expected, CommandLine.Split(line));

    [Fact]
    public void Empty_quoted_token_stays_a_token() => Assert.Equal([""], CommandLine.Split("\"\""));

    [Theory]
    [InlineData(40)]
    [InlineData(41)]
    public void Long_ids_are_not_cut(int length)
    {
        var id = new string('x', length);
        Assert.Equal(["order", $"clientOrderId={id}"], CommandLine.Split($"order clientOrderId=\"{id}\""));
    }

    [Theory]
    [InlineData("order clientOrderId=\"abc")]
    [InlineData("order \"")]
    public void Unterminated_quote_throws(string line) =>
        Assert.Contains("unterminated quote", Assert.Throws<CommandException>(() => CommandLine.Split(line)).Message, StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void Lines_without_quotes_split_as_before()
    {
        var lines = new List<string>
        {
            "lvsub 8 3 33", "conn pmd rcvbuf 65536", "conn pmd refresh burst 10 1000 same", "  csub  ",
            "order side=buy qty=1 price=10 tif=gtd expire=30", "stomp sub streaming/localview/8 conflated/contracts",
            "h2hsub 8:9,10 3", "net cut pmd,trd on", "conn pmd backoff max=300000 attempts=0", "modify last qty=5",
            "mark S1 start: first look", "oersub 100", "trading cleanup",
        };
        var tools = Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "NPS.ID.PublicApi.BinaryApiClient", "tools");
        foreach (var scn in Directory.GetFiles(tools, "*.scn", SearchOption.AllDirectories))
            lines.AddRange(File.ReadAllLines(scn).Where(l => l.StartsWith("exec ")).Select(l => l[5..]));
        Assert.True(lines.Count > 30, "expected the .scn exec lines to be found");
        foreach (var line in lines)
            Assert.Equal(line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), CommandLine.Split(line));
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string p = "") => p;

    [Fact]
    public void Send_and_mark_keep_raw_text() =>
        Assert.True(CommandLine.IsRawTextCommand("send pmd json {\"subscribe\":{}}") && CommandLine.IsRawTextCommand("mark a \"b\"")
                    && !CommandLine.IsRawTextCommand("order clientOrderId=\"\""));

    [Fact]
    public void Empty_value_only_for_clientOrderId_and_text()
    {
        var o = CommandLine.ParseOverrides(["clientOrderId=", "TEXT=", "qty=1"]);
        Assert.Equal("", o["clientorderid"]);
        Assert.Equal("", o["text"]);
        Assert.Throws<CommandException>(() => CommandLine.ParseOverrides(["qty="]));
        Assert.Throws<CommandException>(() => CommandLine.ParseOverrides(["=x"]));
    }

    private static OrderBuilder Builder() => new(new ContractCache(), new ConfigurationCache(), new OrderCache());

    private static readonly string[] Base = ["contract=1", "market=xbid", "portfolio=P", "area=8"];

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("abc/1#x")]
    [InlineData("a\\b?c")]
    [InlineData(" lead and trail ")]
    public void ClientOrderId_is_sent_verbatim(string id)
    {
        var entry = Builder().BuildOrderEntry(CommandLine.ParseOverrides([.. Base, "CLIENTORDERID=" + id]), out var returned);
        Assert.Equal(id, returned);
        Assert.Equal(id, entry.Orders[0].ClientOrderId);
        Assert.True(entry.Orders[0].HasClientOrderId);
    }

    [Fact]
    public void ClientOrderId_absent_is_a_guid()
    {
        var entry = Builder().BuildOrderEntry(CommandLine.ParseOverrides(Base), out var returned);
        Assert.True(Guid.TryParse(returned, out _));
        Assert.Equal(returned, entry.Orders[0].ClientOrderId);
    }

    [Fact]
    public void ExpireAt_is_sent_unrounded_and_implies_gtd()
    {
        var entry = Builder().BuildOrderEntry(CommandLine.ParseOverrides([.. Base, "expireAt=1700000000123"]), out _);
        Assert.Equal(NPS.Intraday.Edge.Trading.V2.OrderTimeInForce.Gtd, entry.Orders[0].TimeInForce);
        Assert.Equal(1700000000123, entry.Orders[0].ExpireTimeMs);
    }

    [Fact]
    public void ExpireAt_iso_utc_and_past_values_pass_through()
    {
        var entry = Builder().BuildOrderEntry(CommandLine.ParseOverrides([.. Base, "expireAt=2020-01-02T03:04:05.678Z", "tif=gtd"]), out _);
        Assert.Equal(new DateTimeOffset(2020, 1, 2, 3, 4, 5, 678, TimeSpan.Zero).ToUnixTimeMilliseconds(), entry.Orders[0].ExpireTimeMs);
        Assert.Throws<CommandException>(() => Builder().BuildOrderEntry(CommandLine.ParseOverrides([.. Base, "expireAt=soon"]), out _));
    }

    [Fact]
    public void Expire_stays_rounded_and_nonpositive_needs_force()
    {
        var entry = Builder().BuildOrderEntry(CommandLine.ParseOverrides([.. Base, "expire=7"]), out _);
        Assert.Equal(0, entry.Orders[0].ExpireTimeMs % 300000);
        Assert.Throws<CommandException>(() => Builder().BuildOrderEntry(CommandLine.ParseOverrides([.. Base, "expire=0"]), out _));
        Assert.Throws<CommandException>(() => Builder().BuildOrderEntry(CommandLine.ParseOverrides([.. Base, "expire=-5"]), out _));
        var forced = Builder().BuildOrderEntry(CommandLine.ParseOverrides([.. Base, "expire=-5"]), out _, force: true);
        Assert.True(forced.Orders[0].ExpireTimeMs < DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }
}
