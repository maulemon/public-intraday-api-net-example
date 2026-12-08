using Microsoft.Extensions.Configuration;
using NPS.ID.PublicApi.BinaryApiClient;
using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Connection;
using NPS.ID.PublicApi.BinaryApiClient.Control;
using NPS.ID.PublicApi.BinaryApiClient.Stomp;
using NPS.ID.PublicApi.BinaryApiClient.Pmd;
using NPS.ID.PublicApi.BinaryApiClient.Recording;
using NPS.ID.PublicApi.BinaryApiClient.Trading;

var configBuilder = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: false)
    .AddJsonFile("appsettings.local.json", optional: true);
// R-45: an extra settings file (e.g. appsettings.session5.json), read last; unset = as before.
var extraSettings = Environment.GetEnvironmentVariable("BINARY_API_SETTINGS");
if (!string.IsNullOrWhiteSpace(extraSettings))
    configBuilder.AddJsonFile(Path.GetFullPath(extraSettings), optional: false);
var config = configBuilder.Build();

var settings = config.GetSection("BinaryApi").Get<BinaryApiSettings>()
    ?? throw new InvalidOperationException("Missing 'BinaryApi' section in appsettings.json");
// The runners set this so a Windows path in appsettings.local.json is not used as a relative folder on Linux.
if (Environment.GetEnvironmentVariable("BINARY_API_RECORDING_DIR") is { Length: > 0 } recordingDir)
    settings.Recording.Directory = recordingDir;

if (string.IsNullOrWhiteSpace(settings.Pmd.Host))
    throw new InvalidOperationException("BinaryApi:Pmd:Host must be set in appsettings.json");

if (string.IsNullOrWhiteSpace(settings.Trading.Host))
    throw new InvalidOperationException("BinaryApi:Trading:Host must be set in appsettings.json");

if (string.IsNullOrWhiteSpace(settings.Username) || string.IsNullOrWhiteSpace(settings.Password))
    throw new InvalidOperationException("BinaryApi:Username and BinaryApi:Password must be set in appsettings.json or appsettings.local.json");

using var cts = new CancellationTokenSource();
OrderGuard? orderGuard = null;
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // prevent immediate termination
    if (orderGuard is { Enabled: true } guard) _ = CleanupThenStop(guard, "ctrl-c"); // R-42
    else cts.Cancel();
};

var redactor = new Redactor(settings.Recording.Redact, settings.Username);
await using var recorder = new FrameRecorder(settings.Recording, redactor);
ConsoleIO.Tee = recorder.RecordConsole;
SessionManifest.Write(recorder, settings);

Console.WriteLine("Binary API Test Client");
Console.WriteLine($"PMD host:     {settings.Pmd.Host}");
Console.WriteLine($"Trading host: {settings.Trading.Host}  (autoHibe={settings.Trading.AutoHibe}, abortExisting={settings.Trading.AbortExisting})");
Console.WriteLine($"Recording:    {recorder.SessionDirectory ?? "disabled"}  (redact={settings.Recording.Redact}, rotate={settings.Recording.RotateMinutes} min)");
Console.WriteLine("Press Ctrl+C or type 'quit' to exit.");
Console.WriteLine();

var ssoClient = new SsoClient(settings);
var logins = new LoginCounter(recorder, settings.Reconnect.LoginWarn20s ?? 8, settings.Reconnect.LoginWarn20m ?? 18);
var pmd = new PmdClient(settings, ssoClient, recorder, logins: logins);
var trading = new TradingClient(settings, ssoClient, recorder, logins);
var pmd2 = new PmdClient(settings, ssoClient, recorder, conn: "PMD2", logins: logins) { PrintFrames = false };
var stomp = new StompPmdClient(settings, new SsoClient(settings, settings.Stomp.SsoUrl), recorder, logins);
orderGuard = new OrderGuard(settings.Trading.Guard, settings.Trading.Host, trading, pmd, recorder);
var connections = new Connections(pmd, trading, pmd2, stomp, cts.Token, logins, orderGuard);
foreach (var c in new WebSocketConnection[] { pmd, trading, pmd2, stomp }) c.Blackhole = settings.Blackhole; // R-44

// R-42: with the order guard on, SIGTERM deactivates our orders before the client stops (otherwise the default applies).
using var sigterm = orderGuard.Enabled
    ? System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, ctx =>
    {
        ctx.Cancel = true;
        _ = CleanupThenStop(orderGuard, "sigterm");
    })
    : null;
if (orderGuard.Enabled)
    Console.WriteLine($"Order guard:  ON (Trading:Guard) — portfolios {settings.Trading.Guard.Portfolios.Count}, allowed {string.Join(", ", settings.Trading.Guard.Allowed.Select(a => $"{a.Market}/{a.Area}"))}");
var processor = new CommandProcessor(connections, recorder);
var commands = new CommandLoop(processor, keepAliveWithoutInput: settings.Control.Enabled);

// PMD and TRD reconnect independently; the console loop (and optionally the control API) drives them.
// Whichever finishes first (normally the console loop on 'quit') shuts the rest down.
var tasks = new List<Task>
{
    pmd.RunAsync(cts.Token),
    trading.RunAsync(cts.Token),
    commands.RunAsync(cts.Token),
};

// Optional connections run in the background; they can be opened/stopped later with 'conn pmd2|stomp open|stop'.
if (settings.Pmd.SecondConnection) pmd2.Start(cts.Token);
if (settings.Stomp.Enabled) stomp.Start(cts.Token);

if (settings.Control.Enabled)
{
    var control = new ControlServer(settings.Control, processor, recorder, connections, requestShutdown: cts.Cancel);
    tasks.Add(control.RunAsync(cts.Token));
}

// Background protections; they do not keep the application alive.
var guards = new Guards(settings.Guards, recorder, connections,
    settings.Control.Enabled ? ControlServer.ResolveRoot(settings.Control) : null).RunAsync(cts.Token);

await Task.WhenAny(tasks);
await cts.CancelAsync();
await Task.WhenAll(pmd2.StopAsync(), stomp.StopAsync());

try
{
    await Task.WhenAll(tasks.Append(guards));
}
catch (OperationCanceledException)
{
    // expected on shutdown
}

ConsoleIO.Tee = null;
Console.WriteLine("Bye.");

async Task CleanupThenStop(OrderGuard guard, string trigger)
{
    try { await guard.CleanupAsync(trigger); }
    catch (Exception ex) { ConsoleIO.WriteError($"[GUARD] cleanup on {trigger} failed: {ex.Message}"); }
    finally { await cts.CancelAsync(); }
}
