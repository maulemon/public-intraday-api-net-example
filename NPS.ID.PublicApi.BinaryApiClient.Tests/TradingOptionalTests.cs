using NPS.ID.PublicApi.BinaryApiClient;
using NPS.ID.PublicApi.BinaryApiClient.Cli;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

/// <summary>P2: <c>Trading:Enabled</c>, <c>Environment</c> and the startup rules in <see cref="BinaryApiSettings.Validate"/>.</summary>
public class TradingOptionalTests
{
    private static BinaryApiSettings Valid() => new()
    {
        Username = "fake-user",
        Password = "x",
        Pmd = { Host = "wss://fake/pmd" },
        Trading = { Host = "wss://fake/trd/{0}" },
    };

    [Fact]
    public void Defaults_are_unchanged()
    {
        var s = new BinaryApiSettings();
        Assert.True(s.Trading.Enabled);
        Assert.Equal("MemberTest", s.Environment);
        Assert.Empty(Valid().Validate());
    }

    [Fact]
    public void Production_with_trading_is_refused()
    {
        var s = Valid();
        s.Environment = "Production";
        Assert.Contains("Trading must be disabled in Production", Assert.Single(s.Validate()));
    }

    [Fact]
    public void Production_without_trading_needs_no_trading_host()
    {
        var s = Valid();
        s.Environment = "Production";
        s.Trading.Enabled = false;
        s.Trading.Host = "";
        Assert.Empty(s.Validate());
    }

    [Fact]
    public void Trading_host_is_required_only_when_enabled()
    {
        var s = Valid();
        s.Trading.Host = "";
        Assert.Contains("Trading:Host", Assert.Single(s.Validate()));
        s.Trading.Enabled = false;
        Assert.Empty(s.Validate());
    }

    [Theory]
    [InlineData("Prod")]
    [InlineData("")]
    public void Unknown_environment_is_refused(string environment)
    {
        var s = Valid();
        s.Environment = environment;
        Assert.Contains("BinaryApi:Environment", Assert.Single(s.Validate()));
    }

    [Fact]
    public void Pmd_host_and_credentials_are_still_required()
    {
        var s = Valid();
        s.Pmd.Host = "";
        s.Username = "";
        Assert.Equal(2, s.Validate().Count);
    }

    public static TheoryData<string, string[]> TradingLines => new()
    {
        { "order", [] }, { "batch", ["n=3"] }, { "cross", ["1"] }, { "modify", ["last"] }, { "deac", ["last"] }, { "badorder", [] }, { "badmodify", [] },
        { "oersub", [] }, { "oerunsub", [] }, { "ptsub", [] }, { "ptunsub", [] },
        { "cfgsub", [] }, { "cfgunsub", [] }, { "tlsub", [] }, { "tlunsub", [] },
        { "trading", ["cleanup"] }, { "trading", ["trip"] },
        { "hb", ["trd"] }, { "conn", ["trd", "close"] }, { "send", ["TRD", "text", "x"] },
    };

    [Theory]
    [MemberData(nameof(TradingLines))]
    public void Every_trading_command_is_in_the_refused_set(string command, string[] args) =>
        Assert.True(TradingCommands.IsTradingCommand(command, args));

    [Fact]
    public void Plain_names_in_the_set_are_all_covered_by_the_lines()
    {
        var covered = TradingLines.Select(l => (string)l[0]).Except(TradingCommands.TrdTargetNames).ToHashSet();
        Assert.True(TradingCommands.Names.SetEquals(covered));
    }

    [Theory]
    [InlineData("csub")]
    [InlineData("lvsub")]
    [InlineData("quit")]
    [InlineData("mark")]
    public void Other_commands_are_not_trading_commands(string command) =>
        Assert.False(TradingCommands.IsTradingCommand(command, ["8"]));

    [Theory]
    [InlineData("hb", "pmd")]
    [InlineData("hb")]
    [InlineData("conn", "pmd", "close")]
    [InlineData("send", "pmd", "text", "x")]
    public void Non_trd_targets_stay_allowed(string command, params string[] args) =>
        Assert.False(TradingCommands.IsTradingCommand(command, args));
}
