using Microsoft.Extensions.Configuration;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

/// <summary>P6: the shipped <c>appsettings.unattended.example.json</c> loads through <see cref="AppConfig.Build"/> and validates.</summary>
[Collection("EnvVars")]
public sealed class UnattendedProfileTests : IDisposable
{
    private static readonly string[] Vars =
        ["BINARY_API_SETTINGS", "BinaryApi__Username", "BinaryApi__Password", "BinaryApi__Stomp__Username", "BinaryApi__Stomp__Password"];

    private readonly string _dir = Directory.CreateTempSubdirectory("unattended-").FullName;
    private readonly Dictionary<string, string?> _saved = Vars.ToDictionary(v => v, Environment.GetEnvironmentVariable);

    public void Dispose()
    {
        foreach (var (k, v) in _saved) Environment.SetEnvironmentVariable(k, v);
        Directory.Delete(_dir, true);
    }

    [Fact]
    public void Example_profile_loads_and_validates_with_fake_credentials()
    {
        // appsettings.json stands in for the shipped one: only the Pmd host, which the profile deliberately leaves out.
        File.WriteAllText(Path.Combine(_dir, "appsettings.json"), """{"BinaryApi":{"Pmd":{"Host":"wss://fake/{0}"}}}""");
        Environment.SetEnvironmentVariable("BINARY_API_SETTINGS",
            Path.Combine(AppContext.BaseDirectory, "appsettings.unattended.example.json"));
        Environment.SetEnvironmentVariable("BinaryApi__Username", "fake-user");
        Environment.SetEnvironmentVariable("BinaryApi__Password", "pw");
        Environment.SetEnvironmentVariable("BinaryApi__Stomp__Username", "fake-stomp-user");
        Environment.SetEnvironmentVariable("BinaryApi__Stomp__Password", "pw2");

        var config = AppConfig.Build(_dir);
        var s = config.GetSection("BinaryApi").Get<BinaryApiSettings>()!;

        Assert.Empty(s.Validate());
        Assert.Equal("MemberTest", s.Environment);
        Assert.False(s.Trading.Enabled);
        Assert.True(s.Stomp.Enabled);
        Assert.True(s.Pmd.AutoResubscribe);
        Assert.True(s.Stomp.AutoResubscribe);
        Assert.False(s.Pmd.PrintFrames);
        Assert.Equal(["csub", "lvsub 8 9 10 11"], s.Pmd.StartupCommands);
        Assert.Equal(
            ["stomp sub streaming/contracts streaming/localview/8 streaming/localview/9 streaming/localview/10 streaming/localview/11"],
            s.Stomp.StartupCommands);
        Assert.Equal(300000, s.Reconnect.MaxDelayMs);
        Assert.Equal(1200000, s.Reconnect.ThrottledDelayMs);
        Assert.Equal(60000, s.Reconnect.LoginOnceDelayMs);
        Assert.Equal(10, s.Reconnect.JitterPercent);
        Assert.Equal(10, s.Stomp.Reconnect.MaxAttempts);
        Assert.Equal(300000, s.Stomp.Reconnect.MaxDelayMs);
        Assert.Equal(600000, s.Stomp.Reconnect.LoginOnceDelayMs);
        Assert.True(s.Silence.Enabled);
        Assert.Equal(2.0, s.Silence.Multiplier);

        // D6 values that equal the code default: assert the key is in the file, so a misspelt key fails.
        string[] keys =
        [
            "Environment", "Pmd:AbortExisting", "Pmd:PrintFrames", "Trading:AbortExisting", "Silence:Reconnect",
            "Recording:RotateMinutes", "Recording:IncludeRaw", "Recording:CompactDeltas",
        ];
        foreach (var k in keys)
            Assert.True(config["BinaryApi:" + k] is not null, $"missing key BinaryApi:{k}");
        Assert.False(s.Pmd.AbortExisting);
        Assert.False(s.Trading.AbortExisting);
        Assert.False(s.Silence.Reconnect);
        Assert.Equal(60, s.Recording.RotateMinutes);
        Assert.True(s.Recording.IncludeRaw);
        Assert.False(s.Recording.CompactDeltas);
    }
}
