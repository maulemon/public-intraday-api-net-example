using Microsoft.Extensions.Configuration;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

/// <summary>Marker: tests that change process environment variables must not run in parallel.</summary>
[CollectionDefinition("EnvVars", DisableParallelization = true)]
public class EnvVarsCollection;

/// <summary>P1: <see cref="AppConfig.Build"/> source order, with environment variables last.</summary>
[Collection("EnvVars")]
public sealed class AppConfigTests : IDisposable
{
    private static readonly string[] Vars =
        ["BINARY_API_SETTINGS", "BinaryApi__Username", "BinaryApi__Stomp__Host", "BinaryApi__Pmd__StartupCommands__0"];

    private readonly string _dir = Directory.CreateTempSubdirectory("appconfig-").FullName;
    private readonly Dictionary<string, string?> _saved = Vars.ToDictionary(v => v, Environment.GetEnvironmentVariable);

    public AppConfigTests()
    {
        foreach (var v in Vars) Environment.SetEnvironmentVariable(v, null);
        File.WriteAllText(Path.Combine(_dir, "appsettings.json"),
            """{"BinaryApi":{"Username":"fake-user","Stomp":{"Host":"json-host"},"Pmd":{"StartupCommands":["csub"]}}}""");
        File.WriteAllText(Path.Combine(_dir, "extra.json"),
            """{"BinaryApi":{"Username":"extra-user","Stomp":{"Host":"extra-host"}}}""");
    }

    public void Dispose()
    {
        foreach (var (k, v) in _saved) Environment.SetEnvironmentVariable(k, v);
        Directory.Delete(_dir, true);
    }

    [Fact]
    public void NoEnvironmentVariables_JsonValues()
    {
        var c = AppConfig.Build(_dir);
        Assert.Equal("fake-user", c["BinaryApi:Username"]);
        Assert.Equal("json-host", c["BinaryApi:Stomp:Host"]);
    }

    [Fact]
    public void NoEnvironmentVariables_ExtraFileWinsOverAppsettings()
    {
        Environment.SetEnvironmentVariable("BINARY_API_SETTINGS", Path.Combine(_dir, "extra.json"));
        var c = AppConfig.Build(_dir);
        Assert.Equal("extra-user", c["BinaryApi:Username"]);
        Assert.Equal("extra-host", c["BinaryApi:Stomp:Host"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnvironmentVariables_WinOverEveryFile(bool withExtraFile)
    {
        if (withExtraFile) Environment.SetEnvironmentVariable("BINARY_API_SETTINGS", Path.Combine(_dir, "extra.json"));
        Environment.SetEnvironmentVariable("BinaryApi__Username", "env-user");
        Environment.SetEnvironmentVariable("BinaryApi__Stomp__Host", "env-host");
        var c = AppConfig.Build(_dir);
        Assert.Equal("env-user", c["BinaryApi:Username"]);
        Assert.Equal("env-host", c["BinaryApi:Stomp:Host"]);
    }

    [Fact]
    public void EnvironmentVariable_BindsAsArrayEntry()
    {
        Environment.SetEnvironmentVariable("BinaryApi__Pmd__StartupCommands__0", "lvsub 8");
        var cmds = AppConfig.Build(_dir).GetSection("BinaryApi:Pmd:StartupCommands").Get<string[]>();
        Assert.NotNull(cmds);
        Assert.Equal(["lvsub 8"], cmds);
    }
}
