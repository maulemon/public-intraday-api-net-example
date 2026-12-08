using Microsoft.Extensions.Configuration;

namespace NPS.ID.PublicApi.BinaryApiClient;

/// <summary>Configuration sources of the client. Environment variables (<c>BinaryApi__Pmd__Host</c>, …) win over every file.</summary>
public static class AppConfig
{
    /// <summary>appsettings.json, appsettings.local.json, the file named by BINARY_API_SETTINGS (R-45), then environment variables.</summary>
    public static IConfigurationRoot Build(string basePath)
    {
        var builder = new ConfigurationBuilder()
            .SetBasePath(basePath)
            .AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile("appsettings.local.json", optional: true);
        var extraSettings = Environment.GetEnvironmentVariable("BINARY_API_SETTINGS");
        if (!string.IsNullOrWhiteSpace(extraSettings))
            builder.AddJsonFile(Path.GetFullPath(extraSettings), optional: false);
        return builder.AddEnvironmentVariables().Build();
    }
}
