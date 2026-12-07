// See https://aka.ms/new-console-template for more information

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NPS.ID.PublicApi.Client;

var builder = Host.CreateApplicationBuilder(args);

// Git-ignored overrides (credentials etc.)
builder.Configuration.AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: false);
// The command line still wins over the local file (e.g. Recording:Directory or Demo:SendOrders=false from a runner).
builder.Configuration.AddCommandLine(args);

builder.Logging.AddConsole();

builder.Services
    .AddEndpointsOptions()
    .AddDemoOptions()
    .AddRecording()
    .AddCredentialsOptions()
    .AddSsoClientOptions();

builder.Services
    .AddSsoClient()
    .AddStompClient();

builder.Services
    .AddWebSocketConnector()
    .AddApplicationWorker();

builder.Services.AddMemoryCache();

using var host = builder.Build();
using var scope = host.Services.CreateScope();

var services = scope.ServiceProvider;

try
{
    await services
        .GetRequiredService<ApplicationWorker>()
        .RunAsync();
}
catch (Exception e)
{
    Console.WriteLine(e);
    throw;
}
