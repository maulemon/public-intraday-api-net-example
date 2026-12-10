using Microsoft.Extensions.Configuration;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

/// <summary>R8: the shipped <c>appsettings.pdtest.example.json</c> loads over appsettings.json and validates.</summary>
[Collection("EnvVars")]
public sealed class PdtestProfileTests : IDisposable
{
    private static readonly string[] Vars = ["BINARY_API_SETTINGS", "BinaryApi__Username", "BinaryApi__Password"];

    private readonly string _dir = Directory.CreateTempSubdirectory("pdtest-").FullName;
    private readonly Dictionary<string, string?> _saved = Vars.ToDictionary(v => v, Environment.GetEnvironmentVariable);

    public void Dispose()
    {
        foreach (var (k, v) in _saved) Environment.SetEnvironmentVariable(k, v);
        Directory.Delete(_dir, true);
    }

    [Fact]
    public void Example_profile_loads_and_validates_with_fake_credentials()
    {
        // Stand-in for the shipped appsettings.json: the hosts, which the profile deliberately leaves out.
        File.WriteAllText(Path.Combine(_dir, "appsettings.json"),
            """{"BinaryApi":{"Pmd":{"Host":"wss://fake/{0}"},"Trading":{"Host":"wss://fake.test.example/{0}"}}}""");
        Environment.SetEnvironmentVariable("BINARY_API_SETTINGS", Path.Combine(AppContext.BaseDirectory, "appsettings.pdtest.example.json"));
        Environment.SetEnvironmentVariable("BinaryApi__Username", "fake-user");
        Environment.SetEnvironmentVariable("BinaryApi__Password", "pw");

        var s = AppConfig.Build(_dir).GetSection("BinaryApi").Get<BinaryApiSettings>()!;

        Assert.Empty(s.Validate());
        Assert.Equal("MemberTest", s.Environment);
        Assert.True(s.Trading.Enabled);
        Assert.False(s.Stomp.Enabled);
        Assert.False(s.Pmd.SecondConnection);
        Assert.False(s.Pmd.PrintFrames);
        Assert.True(s.Pmd.AutoResubscribe);
        var g = s.Trading.Guard;
        Assert.True(g.Enabled);
        Assert.True(g.RequireTestHost);
        Assert.True(g.AllowForce);
        Assert.True(g.AllowForeign);
        Assert.Equal([("XBID", 8), ("XBID", 9)], g.Allowed.Select(a => (a.Market, a.Area)));
        Assert.Equal(["N03263-16", "N03263-24", "N03263-25"], g.Portfolios);
        Assert.Equal(1, g.MinLeadHours["XBID"]);
        Assert.Equal(["GTD", "IOC"], g.AllowedTif);
        Assert.Equal(60, g.MaxExpireMinutes);
        Assert.True(g.MaxQuantity > 0);
        Assert.True(g.MaxEntriesPerRun >= 200);
        Assert.True(g.MaxActiveOrders >= 60);
        Assert.True(g.MaxModifiesPerRun > 0);
    }
}
