using Microsoft.Extensions.Configuration;
using NPS.ID.PublicApi.BinaryApiClient;
using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Connection;
using NPS.ID.PublicApi.BinaryApiClient.Control;
using NPS.ID.PublicApi.BinaryApiClient.Stomp;
using NPS.ID.PublicApi.BinaryApiClient.Pmd;
using NPS.ID.PublicApi.BinaryApiClient.Recording;
using NPS.ID.PublicApi.BinaryApiClient.Trading;

var config = AppConfig.Build(AppContext.BaseDirectory);

var settings = config.GetSection("BinaryApi").Get<BinaryApiSettings>()
    ?? throw new InvalidOperationException("Missing 'BinaryApi' section in appsettings.json");
// The runners set this so a Windows path in appsettings.local.json is not used as a relative folder on Linux.
if (Environment.GetEnvironmentVariable("BINARY_API_RECORDING_DIR") is { Length: > 0 } recordingDir)
    settings.Recording.Directory = recordingDir;

// A refused startup line is quoted in the error; a full /user/<name>/… destination must not print the name.
if (settings.Validate() is { Count: > 0 } errors)
    throw new InvalidOperationException(new Redactor(settings.Recording.Redact, settings.Username, settings.StompUsername)
        .Scrub(string.Join(Environment.NewLine, errors)));

using var cts = new CancellationTokenSource();
OrderGuard? orderGuard = null;
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // prevent immediate termination
    if (orderGuard is { Enabled: true } guard) _ = CleanupThenStop(guard, "ctrl-c"); // R-42
    else cts.Cancel();
};

var redactor = new Redactor(settings.Recording.Redact, settings.Username, settings.StompUsername);
await using var recorder = new FrameRecorder(settings.Recording, redactor);
ConsoleIO.Tee = recorder.RecordConsole;
SessionManifest.Write(recorder, settings);

UploadService? upload = null;
if (settings.Recording.Upload.Enabled && recorder.SessionDirectory is { } sessionDir)
{
    var u = settings.Recording.Upload;
    upload = new UploadService(u, sessionDir, new BoundedTarget(new AzureAppendTarget(u.AccountUrl, u.Container), TimeSpan.FromSeconds(40)),
        (type, data) => recorder.RecordControl(FrameRecorder.AllConnections, type, null, data));
    recorder.SegmentClosed += upload.QueueSegment;
    upload.Start(cts.Token);
}

Console.WriteLine("Binary API Test Client");
Console.WriteLine($"PMD host:     {settings.Pmd.Host}");
Console.WriteLine($"Environment:  {settings.Environment}");
Console.WriteLine(settings.Trading.Enabled
    ? $"Trading host: {settings.Trading.Host}  (autoHibe={settings.Trading.AutoHibe}, abortExisting={settings.Trading.AbortExisting})"
    : "Trading:      disabled (Trading:Enabled=false)");
Console.WriteLine($"Recording:    {recorder.SessionDirectory ?? "disabled"}  (redact={settings.Recording.Redact}, rotate={settings.Recording.RotateMinutes} min)");
Console.WriteLine("Press Ctrl+C or type 'quit' to exit.");
Console.WriteLine();

var ssoClient = new SsoClient(settings);
var logins = new LoginCounter(recorder, settings.Reconnect.LoginWarn20s ?? 8, settings.Reconnect.LoginWarn20m ?? 18);
var pmd = new PmdClient(settings, ssoClient, recorder, logins: logins);
var trading = settings.Trading.Enabled ? new TradingClient(settings, ssoClient, recorder, logins) : null;
var pmd2 = new PmdClient(settings, ssoClient, recorder, conn: "PMD2", logins: logins) { PrintFrames = false };
var stomp = new StompPmdClient(settings, new SsoClient(settings, settings.Stomp.SsoUrl, settings.StompUsername, settings.StompPassword), recorder, logins);
orderGuard = trading is null ? null : new OrderGuard(settings.Trading.Guard, settings.Trading.Host, trading, pmd, recorder);
var connections = new Connections(pmd, trading, pmd2, stomp, cts.Token, logins, orderGuard);
foreach (var c in new WebSocketConnection?[] { pmd, trading, pmd2, stomp }.OfType<WebSocketConnection>()) c.Blackhole = settings.Blackhole; // R-44

// R-42: with the order guard on, SIGTERM deactivates our orders before the client stops. With the upload on it must
// also stop through the normal path so the final upload runs (otherwise the default applies).
using var sigterm = orderGuard is { Enabled: true } || upload is not null
    ? System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, ctx =>
    {
        ctx.Cancel = true;
        if (orderGuard is { Enabled: true } sigtermGuard) _ = CleanupThenStop(sigtermGuard, "sigterm");
        else cts.Cancel();
    })
    : null;
if (orderGuard is { Enabled: true })
    Console.WriteLine($"Order guard:  ON (Trading:Guard) — portfolios {settings.Trading.Guard.Portfolios.Count}, allowed {string.Join(", ", settings.Trading.Guard.Allowed.Select(a => $"{a.Market}/{a.Area}"))}");
var processor = new CommandProcessor(connections, recorder);
if (settings.Pmd.StartupCommands.Length > 0) pmd.Startup = NewStartup(pmd, settings.Pmd.StartupCommands, stomp: false); // P4: PMD2 and TRD never
if (settings.Stomp.StartupCommands.Length > 0) stomp.Startup = NewStartup(stomp, settings.Stomp.StartupCommands, stomp: true);
var commands = new CommandLoop(processor, keepAliveWithoutInput: settings.Control.Enabled);

// PMD and TRD reconnect independently; the console loop (and optionally the control API) drives them.
// Whichever finishes first (normally the console loop on 'quit') shuts the rest down.
var tasks = new List<Task>
{
    pmd.RunAsync(cts.Token),
    commands.RunAsync(cts.Token),
};
if (trading is not null) tasks.Add(trading.RunAsync(cts.Token));

// Optional connections run in the background; they can be opened/stopped later with 'conn pmd2|stomp open|stop'.
if (settings.Pmd.SecondConnection) pmd2.Start(cts.Token);
if (settings.Stomp.Enabled) stomp.Start(cts.Token);

if (settings.Control.Enabled)
{
    var control = new ControlServer(settings.Control, processor, recorder, connections, requestShutdown: cts.Cancel, environment: settings.Environment, stompSeparateUser: settings.StompSeparateUser, upload: upload, tradingHost: settings.Trading.Host, guardEnabled: settings.Trading.Guard.Enabled);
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
if (upload is not null)
{
    await recorder.DisposeAsync(); // flush the writer so the final pass sees every line (the later await using is a no-op)
    await upload.StopAsync();      // capped at 10 s: with the guard's 10 s cleanup SIGTERM-to-exit stays under the 30 s grace period
}
Console.WriteLine("Bye.");

// P4: each startup line goes through the same path as 'exec'. RecordControl scrubs the whole payload (lines and errors).
StartupRunner NewStartup(WebSocketConnection c, string[] lines, bool stomp) => new(lines, stomp,
    async (line, ct) =>
    {
        var r = await processor.ExecuteAsync(line, ct);
        return new StartupLineResult(r.Ok && !r.Incomplete, r.Incomplete ? "not every topic was subscribed" : r.Error, r.Sent.Count);
    },
    (wsSession, attempt, done, outcomes) =>
    {
        recorder.RecordControl(c.LogPrefix, "startup.commands", wsSession, new { conn = c.LogPrefix, wsSession, attempt, lines = outcomes, done });
        Console.WriteLine($"[{c.LogPrefix}] startup commands attempt {attempt}: {(done ? "all ok" : "not done, again at the next connected")}");
    },
    () => c.IsConnected ? c.WsSession : null);

async Task CleanupThenStop(OrderGuard guard, string trigger)
{
    try { await guard.CleanupAsync(trigger); }
    catch (Exception ex) { ConsoleIO.WriteError($"[GUARD] cleanup on {trigger} failed: {ex.Message}"); }
    finally { await cts.CancelAsync(); }
}
