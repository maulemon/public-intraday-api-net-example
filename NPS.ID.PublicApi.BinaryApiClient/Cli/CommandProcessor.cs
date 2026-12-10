using NPS.ID.PublicApi.BinaryApiClient.Connection;
using NPS.ID.PublicApi.BinaryApiClient.Pmd;
using NPS.ID.PublicApi.BinaryApiClient.Recording;
using NPS.ID.PublicApi.BinaryApiClient.Trading;
using CapacityFlow = NPS.Intraday.Edge.PMD.V2.CapacityFlow;

namespace NPS.ID.PublicApi.BinaryApiClient.Cli;

/// <summary>Outcome of one command line.</summary>
/// <param name="Ok">False when the command was rejected or threw.</param>
/// <param name="Quit">True when the command asked the application to exit.</param>
/// <param name="Output">Console lines produced while the command ran (not including later server responses).</param>
/// <param name="Sent">Frames sent by the command; use their requestId / seq to find the server's responses.</param>
public sealed record CommandResult(bool Ok, bool Quit, string? Error, IReadOnlyList<string> Output, IReadOnlyList<SentFrame> Sent)
{
    /// <summary>Internal, not part of any reply: the command skipped part of its work (e.g. a <c>stomp sub</c> topic while not connected).</summary>
    public bool Incomplete { get; init; }
}

/// <summary>
/// Parses and executes command lines against the connections. Shared by the interactive console, the file-based
/// control API and the scenario runner; commands are executed one at a time.
/// </summary>
public sealed class CommandProcessor(Connections connections, FrameRecorder recorder)
{
    private readonly PmdClient _pmd = connections.Pmd;
    // Null when Trading:Enabled is false; DispatchAsync refuses every trading command first, Trd / Orders guard the rest.
    private readonly TradingClient? _trading = connections.Trading;
    private readonly OrderBuilder? _orders = connections.Trading is { } t ? new(connections.Pmd.Contracts, t.Configuration, t.Orders) : null;
    private TradingClient Trd => _trading ?? throw new CommandException(TradingCommands.DisabledMessage);
    private OrderBuilder Orders => _orders ?? throw new CommandException(TradingCommands.DisabledMessage);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<CommandResult> ExecuteAsync(string line, CancellationToken ct)
    {
        IReadOnlyList<string> parts;
        // send / mark take raw text (JSON has quotes): they keep the plain whitespace split.
        try { parts = CommandLine.IsRawTextCommand(line) ? line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : CommandLine.Split(line); }
        catch (CommandException ex) { return new CommandResult(false, false, ex.Message, [], []); }
        if (parts.Count == 0) return new CommandResult(false, false, "Empty command.", [], []);

        var command = parts[0].ToLowerInvariant();
        var args = parts.Skip(1).ToArray();

        await _gate.WaitAsync(ct);
        using var capture = new CommandCapture();
        try
        {
            var quit = !await DispatchAsync(command, args, ct);
            return new CommandResult(true, quit, null, capture.Lines, capture.Sent) { Incomplete = capture.Incomplete };
        }
        catch (CommandException ex)
        {
            ConsoleIO.WriteError($"[CMD] {ex.Message}");
            return new CommandResult(false, false, ex.Message, capture.Lines, capture.Sent);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            ConsoleIO.WriteError($"[CMD] {command} failed: {ex.Message}");
            return new CommandResult(false, false, $"{command} failed: {ex.Message}", capture.Lines, capture.Sent);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Returns false when the loop should terminate.</summary>
    private async Task<bool> DispatchAsync(string command, string[] args, CancellationToken ct)
    {
        if (_trading is null && TradingCommands.IsTradingCommand(command, args))
            throw new CommandException(TradingCommands.DisabledMessage);
        if (await TryPmdCommandAsync(_pmd, command, args, ct)) return true;

        switch (command)
        {
            // ---------------- Second PMD connection (same user) ----------------
            case "pmd2":
                if (args.Length == 0 || !await TryPmdCommandAsync(connections.Pmd2, args[0].ToLowerInvariant(), args[1..], ct))
                    throw new CommandException("Usage: pmd2 <PMD command…>, e.g. pmd2 csub | pmd2 lvsub 8 (open it first: conn pmd2 open)");
                break;

            // ---------------- STOMP market data recorder ----------------
            case "stomp":
                await StompAsync(args, ct);
                break;

            // ---------------- Trading subscriptions ----------------
            case "oersub":   await Trd.SubscribeOrderExecutionReportAsync(OptionalInt(args, command), ct); break;
            case "oerunsub": await Trd.UnsubscribeOrderExecutionReportAsync(ct); break;
            case "ptsub":    await Trd.SubscribePrivateTradeAsync(OptionalInt(args, command), ct); break;
            case "ptunsub":  await Trd.UnsubscribePrivateTradeAsync(ct); break;
            case "tlsub":    await Trd.SubscribeThrottlingLimitAsync(ct); break;
            case "tlunsub":  await Trd.UnsubscribeThrottlingLimitAsync(ct); break;
            case "cfgsub":   await Trd.SubscribeConfigurationAsync(ct); break;
            case "cfgunsub": await Trd.UnsubscribeConfigurationAsync(ct); break;

            // ---------------- Trading requests ----------------
            case "order":
            {
                var (force, rest) = TakeForce(args);
                var entry = Orders.BuildOrderEntry(CommandLine.ParseOverrides(rest), out var clientOrderId, force);
                await GuardAndSendEntryAsync(entry, clientOrderId, force, ct);
                break;
            }
            case "batch":
            {
                var (force, rest) = TakeForce(args);
                var spec = BatchBuilder.Parse(rest);
                var entry = Orders.BuildBatch(spec, out var clientOrderIds, force);
                for (var i = 0; i < entry.Orders.Count; i++)
                {
                    var o = entry.Orders[i];
                    CommandCapture.Current?.AddLine($"[BATCH] #{i} client_order_id=[{clientOrderIds[i]}]{(spec.Generated ? (spec.Orders[i].Invalid ? " invalid" : " valid") : "")} side={o.Side} price={o.UnitPrice} qty={o.Quantity}");
                }
                await GuardAndSendEntryAsync(entry, clientOrderIds[^1], force, ct, batch: true);
                break;
            }
            case "cross":
            {
                if (args.Length == 0) throw new CommandException("Usage: cross <orderId> [qty=..] [tif=..] [portfolio=..] [area=..] [force]");
                var (force, rest) = TakeForce(args[1..]);
                var target = CrossBuilder.Find(args[0], Trd.Orders, id => _pmd.LocalView.FindOrder(id) is { } b
                    ? CrossBuilder.FromBook(id, b.Area, b.Market, b.ContractId, b.IsBuy, b.Price, b.Quantity) : null);
                var overrides = CrossBuilder.Overrides(target, CommandLine.ParseOverrides(rest), Trd.Configuration, Guard?.Portfolios ?? []);
                var entry = Orders.BuildOrderEntry(overrides, out var clientOrderId, force);
                CommandCapture.Current?.AddLine($"[CROSS] order {target.OrderId} ({(target.FromCache ? "order cache" : $"local view area {target.Area}")}) {target.Side} {target.Quantity} @ {target.Price} -> {entry.Orders[0].Side} {entry.Orders[0].Quantity} {entry.Orders[0].TimeInForce}");
                await GuardAndSendEntryAsync(entry, clientOrderId, force, ct, check: () => Guard?.CheckCross(entry, target, force), cross: true);
                CommandCapture.Current?.AddTargetOrderId(target.OrderId);
                break;
            }
            case "modify":
            {
                if (args.Length == 0) throw new CommandException("Usage: modify <orderId|clientOrderId|last> [qty=..] [price=..] [tif=..] [expire=<min>] [text=..]");
                var (force, rest) = TakeForce(args[1..]);
                var overrides = CommandLine.ParseOverrides(rest);
                var foreign = OrderBuilder.ParseForeign(overrides);
                var modification = Orders.BuildModify(args[0], overrides, force, foreign);
                var (typedArea, typedSide) = OrderBuilder.TypedTarget(overrides);
                Guard?.CheckModify(modification, force, foreign, typedArea, typedSide);
                if (await Trd.SendModificationAsync(modification, ct)) Guard?.ModifySent();
                break;
            }
            case "deac":
            {
                if (args.Length == 0) throw new CommandException("Usage: deac <orderId|clientOrderId|last> | deac clientOrderId=<id> portfolio=<id> market=<local|xbid> foreign=yes");
                // `deac clientOrderId=<id> …` has no positional id (so an empty id is expressible); otherwise args[0] is the id.
                var keyed = DeacKeys.Any(k => args[0].StartsWith(k + "=", StringComparison.OrdinalIgnoreCase));
                var overrides = CommandLine.ParseOverrides(keyed ? args : args[1..]);
                var foreign = OrderBuilder.ParseForeign(overrides);
                var modification = Orders.BuildDeactivate(keyed ? null : args[0], overrides, foreign);
                Guard?.CheckDeactivate(modification, foreign);
                await Trd.SendModificationAsync(modification, ct);
                break;
            }
            case "badorder":
            {
                Guard?.CheckBadRequest(command);
                var entry = Orders.BuildInvalidOrderEntry(out var clientOrderId);
                await Trd.SendOrderEntryAsync(entry, clientOrderId, ct);
                break;
            }
            case "badmodify":
                Guard?.CheckBadRequest(command);
                await Trd.SendModificationAsync(Orders.BuildInvalidModify(), ct);
                break;
            case "trading":
                await TradingGuardAsync(args);
                break;

            // ---------------- Connection flows, injection & recording ----------------
            case "conn":
                await ConnAsync(args, ct);
                break;
            case "net":
                await NetAsync(args, ct);
                break;
            case "send":
            {
                if (args.Length < 2) throw new CommandException($"Usage: send <{Connections.Names}> <json|b64|text|size> <argument…>");
                var target = connections.Find(args[0]) ?? throw new CommandException(connections.NotFoundMessage(args[0]));
                var mode = args[1].ToLowerInvariant();
                // No argument, "" or '' = empty (R-24): b64/text send an empty frame; json/size reject it in InjectAsync.
                var argument = string.Join(' ', args[2..]);
                if (argument is "\"\"" or "''") argument = "";
                try
                {
                    var result = await target.InjectAsync(mode, argument, ct);
                    ConsoleIO.Write($"[{target.LogPrefix}] [SEND       ] {result}");
                }
                catch (Exception ex) when (ex is ArgumentException or FormatException or Google.Protobuf.InvalidJsonException or Google.Protobuf.InvalidProtocolBufferException)
                {
                    throw new CommandException(ex.Message);
                }
                break;
            }
            case "mark":
            {
                if (args.Length == 0) throw new CommandException("Usage: mark <text>");
                var text = string.Join(' ', args);
                var evt = recorder.RecordMarker(text);
                ConsoleIO.Write($"[MARK] seq={evt.Seq} {text}");
                break;
            }
            case "print":
            {
                _pmd.PrintFrames = args.Length == 0 ? !_pmd.PrintFrames : args[0].ToLowerInvariant() switch
                {
                    "on" => true,
                    "off" => false,
                    _ => throw new CommandException("Usage: print [on|off]"),
                };
                ConsoleIO.Write($"[PMD] market data printing {(_pmd.PrintFrames ? "on" : "off")} (recording is unaffected)");
                break;
            }

            // ---------------- Misc ----------------
            case "hb":
            {
                var target = args.Length > 0 ? args[0].ToLowerInvariant() : "all";
                if (target is "pmd" or "all") await _pmd.SendHeartbeatAsync(ct);
                if (target is "trd" or "all" && _trading is not null) await _trading.SendHeartbeatAsync(ct);
                if (target is "pmd2") await connections.Pmd2.SendHeartbeatAsync(ct);
                if (target is not ("pmd" or "trd" or "pmd2" or "all")) throw new CommandException("Usage: hb [pmd|trd|pmd2]");
                break;
            }
            case "help":
            case "?":
                PrintHelp();
                break;
            case "quit":
            case "exit":
            case "q":
                if (Guard is { Enabled: true } guard) await guard.CleanupAsync("quit"); // R-42
                // Best effort: a failed close handshake must not cancel the quit (session 6 S6END: PMD's close threw,
                // quit failed and both connections reconnected).
                // STOMP and PMD2 first: PMD's RunAsync ends with its socket and starts the app shutdown, which would
                // abort STOMP before the DISCONNECT receipt and close handshake.
                await Task.WhenAll(
                    QuitStep("PMD2", connections.Pmd2.StopAsync()),
                    QuitStep("STOMP", connections.Stomp.StopAsync()));
                await Task.WhenAll(
                    QuitStep("PMD", _pmd.QuitAsync("User quit")),
                    QuitStep("TRD", _trading?.QuitAsync("User quit") ?? Task.CompletedTask));
                return false;

            default:
                throw new CommandException($"Unknown command '{command}'. Type 'help' for a list of commands.");
        }

        return true;
    }

    /// <summary>PMD subscription commands, for the main PMD connection or PMD2.</summary>
    private static async Task<bool> TryPmdCommandAsync(PmdClient pmd, string command, string[] args, CancellationToken ct)
    {
        switch (command)
        {
            case "lvsub":   await pmd.SubscribeLocalViewAsync(RequireAreas(args, command), ct); return true;
            case "lvunsub": await pmd.UnsubscribeLocalViewAsync(OptionalAreas(args), ct); return true;
            case "dasub":   await pmd.SubscribeDeliveryAreaAsync(ct); return true;
            case "daunsub": await pmd.UnsubscribeDeliveryAreaAsync(ct); return true;
            case "csub":    await pmd.SubscribeContractAsync(ct); return true;
            case "cunsub":  await pmd.UnsubscribeContractAsync(ct); return true;
            case "tsub":    await pmd.SubscribeTickerAsync(ct); return true;
            case "tunsub":  await pmd.UnsubscribeTickerAsync(ct); return true;
            case "pssub":   await pmd.SubscribePublicStatisticAsync(RequireAreas(args, command), ct); return true;
            case "psunsub": await pmd.UnsubscribePublicStatisticAsync(OptionalAreas(args), ct); return true;
            case "h2hsub":   await pmd.SubscribeH2HCapacityAsync(RequireCapacityFlows(args, command), ct); return true;
            case "h2hunsub": await pmd.UnsubscribeH2HCapacityAsync(RequireCapacityFlows(args, command), ct); return true;
            case "atcsub":   await pmd.SubscribeAtcCapacityAsync(RequireCapacityFlows(args, command), ct); return true;
            case "atcunsub": await pmd.UnsubscribeAtcCapacityAsync(RequireCapacityFlows(args, command), ct); return true;
            default: return false;
        }
    }

    private async Task ConnAsync(string[] args, CancellationToken ct)
    {
        const string usage = $"Usage: conn <{Connections.Names}> <close|abort|hold|resume|refresh [bad|skip|same|burst <n> <ms> [same]]|slow <ms>|pause <s>|rcvbuf <bytes>|deflate on|off|backoff [k=v …]|resub on|off|now|show|silence [reconnect] on|off|session keep|new|show|abortexisting on|off|once|show|cut on|off|drop> " +
                             "(pmd2 and stomp also: open|stop)";
        if (args.Length < 2) throw new CommandException(usage);
        var target = connections.Find(args[0]) ?? throw new CommandException(usage);
        var action = args[1].ToLowerInvariant();

        string result;
        if (action is "open" or "stop")
        {
            if (!connections.IsOptional(target)) throw new CommandException($"'{action}' is only for pmd2 and stomp; use close/hold for {args[0]}.");
            recorder.RecordControl(target.LogPrefix, "client.action", target.WsSession, new { action, args = Array.Empty<string>() });
            result = action == "open"
                ? target.Start(connections.AppToken) ? "starting" : "already running"
                : await target.StopAsync() ? "stopped" : "not running";
        }
        else
        {
            try
            {
                result = await target.ControlAsync(action, args[2..], ct);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                throw new CommandException(ex.Message);
            }
        }
        ConsoleIO.Write($"[{target.LogPrefix}] [CONN       ] {result}");
    }

    /// <summary>
    /// <c>net cut &lt;conn,conn,…&gt; on|off</c>: cuts the TCP flows of several connections with ONE
    /// <c>blackhole.sh on-many</c> call, so they go silent together (R-53). <c>net outage &lt;seconds&gt;</c>: drops all
    /// non-loopback traffic for that long (<c>blackhole.sh outage on --auto-off</c>); the client leaves its sockets alone,
    /// so they end only by its own silence check or a send failure, as in a real outage.
    /// </summary>
    private async Task NetAsync(string[] args, CancellationToken ct)
    {
        const string usage = "Usage: net cut <conn,conn,…> on|off  (e.g. net cut pmd,trd on) | net outage <seconds> (1-120)";
        var settings = _pmd.Blackhole ?? new BlackholeSettings();
        switch (args.FirstOrDefault()?.ToLowerInvariant())
        {
            case "cut" when args.Length == 3 && args[2].ToLowerInvariant() is "on" or "off":
            {
                var state = args[2].ToLowerInvariant();
                BlackholeRunner.RequireScript(settings, "net cut");
                var targets = args[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(n => connections.Find(n) ?? throw new CommandException(connections.NotFoundMessage(n)))
                    .Distinct().ToList();
                if (targets.Count == 0) throw new CommandException(usage);

                var flows = new List<(WebSocketConnection Conn, string Local, string Remote, string? Session)>();
                foreach (var c in targets)
                {
                    if (state == "off" && c.CutFlow is { } cut) flows.Add((c, cut.Local, cut.Remote, cut.WsSession));
                    else if (state == "on" && !c.IsConnected) throw new CommandException($"{c.LogPrefix} is not connected.");
                    else if (c.LocalEndPoint is { } l && c.RemoteEndPoint is { } r) flows.Add((c, l, r, c.WsSession));
                    else throw new CommandException($"{c.LogPrefix}: no socket endpoints known.");
                }

                var (exit, output) = await BlackholeRunner.RunAsync(settings,
                    [state == "on" ? "on-many" : "off-many", .. flows.Select(f => $"{f.Local}={f.Remote}")],
                    l => ConsoleIO.Write($"[NET] [CUT        ] {l}"), ct);
                recorder.RecordControl(FrameRecorder.AllConnections, "net.cut", null, new
                {
                    conns = flows.Select(f => f.Conn.LogPrefix).ToArray(),
                    flows = flows.Select(f => new { conn = f.Conn.LogPrefix, wsSession = f.Session, local = f.Local, remote = f.Remote }).ToArray(),
                    state,
                    exit,
                    output,
                });
                if (exit != 0) throw new CommandException($"blackhole.sh {state}-many failed (exit {exit}): {output}");
                foreach (var f in flows) f.Conn.NoteCut(f.Local, f.Remote, f.Session, state == "on");
                ConsoleIO.Write($"[NET] cut {state}: {string.Join(", ", flows.Select(f => $"{f.Conn.LogPrefix} {f.Local} <-> {f.Remote}"))}" +
                                (settings.DryRun ? " [dry-run]" : ""));
                break;
            }
            case "outage" when args.Length == 2:
            {
                if (!int.TryParse(args[1], out var seconds) || seconds is < 1 or > 120)
                    throw new CommandException("Usage: net outage <seconds> (1-120; blackhole.sh restores the network by itself after that)");
                BlackholeRunner.RequireScript(settings, "net outage");
                var until = DateTime.UtcNow.AddSeconds(seconds);
                var (exit, output) = await BlackholeRunner.RunAsync(settings, ["outage", "on", "--auto-off", seconds.ToString()],
                    l => ConsoleIO.Write($"[NET] [OUTAGE     ] {l}"), ct);
                recorder.RecordControl(FrameRecorder.AllConnections, "net.outage", null,
                    new { state = "on", seconds, until, exit, output });
                if (exit != 0) throw new CommandException($"blackhole.sh outage on failed (exit {exit}): {output}");
                ConsoleIO.Write($"[NET] outage on for {seconds} s, until {until:HH:mm:ss}Z (restored by blackhole.sh's timer)" +
                                (settings.DryRun ? " [dry-run]" : ""));
                break;
            }
            default:
                throw new CommandException(usage);
        }
    }

    private async Task GuardAndSendEntryAsync(NPS.Intraday.Edge.Trading.V2.OrderEntry entry, string lastClientOrderId, bool force, CancellationToken ct, bool batch = false, Action? check = null, bool cross = false)
    {
        if (check is not null) check(); else Guard?.CheckEntry(entry, force); // R-42: throws when refused
        string? requestId = null;
        // Registered before the frame goes out (the ack may follow at once). Undone only when the send returns
        // false (not connected, nothing written); an exception may come after the write, so the entry stays pending.
        bool sent;
        try
        {
            sent = await Trd.SendOrderEntryAsync(entry, lastClientOrderId, ct, id =>
            {
                requestId = id;
                Guard?.EntrySending(entry, id, cross, OrderBuilder.StampMarkers(entry, id));
            }, batch);
        }
        catch (CommandException) when (requestId is not null)
        {
            Guard?.EntryNotSent(requestId); // refused before the write (unstamped label): not pending
            throw;
        }
        if (!sent && requestId is not null) Guard?.EntryNotSent(requestId);
    }

    private static readonly string[] DeacKeys = ["clientOrderId", "portfolio", "market", "foreign"];

    private OrderGuard? Guard => connections.Guard;

    /// <summary>Takes the bare <c>force</c> flag (R3) out of the arguments.</summary>
    private static (bool Force, string[] Args) TakeForce(string[] args)
    {
        var rest = args.Where(a => !a.Equals("force", StringComparison.OrdinalIgnoreCase)).ToArray();
        return (rest.Length != args.Length, rest);
    }

    /// <summary><c>trading cleanup</c> | <c>trading trip</c> (R-42; only with the order guard on).</summary>
    private async Task TradingGuardAsync(string[] args)
    {
        if (Guard is not { Enabled: true } guard)
            throw new CommandException("The order guard is off (BinaryApi:Trading:Guard:Enabled).");
        switch (args.FirstOrDefault()?.ToLowerInvariant())
        {
            case "cleanup":
                await guard.CleanupAsync("command");
                break;
            case "trip":
                ConsoleIO.Write(guard.Trip("command") ? "[GUARD] tripped" : "[GUARD] already tripped");
                break;
            default:
                throw new CommandException("Usage: trading cleanup|trip");
        }
    }

    private async Task StompAsync(string[] args, CancellationToken ct)
    {
        const string usage = "Usage: stomp sub <topic> | stomp unsub <id|topic> | stomp subs   " +
                             "(topic e.g. streaming/localview/8, conflated/contracts, streaming/deliveryAreas; open first: conn stomp open)";
        var stomp = connections.Stomp;
        switch (args.FirstOrDefault()?.ToLowerInvariant())
        {
            case "sub" when args.Length >= 2:
            {
                foreach (var topic in args[1..])
                {
                    var (ok, text) = await stomp.SubscribeAsync(topic, ct);
                    ConsoleIO.Write($"[STOMP] [SUB        ] {topic} -> {text}");
                    // Per topic, internal only: the reply stays as before; a startup run fails the line.
                    if (!ok && CommandCapture.Current is { } capture) capture.Incomplete = true;
                }
                break;
            }
            case "unsub" when args.Length == 2:
                ConsoleIO.Write($"[STOMP] [UNSUB      ] {await stomp.UnsubscribeAsync(args[1], ct)}");
                break;
            case "subs":
                var subs = stomp.Subscriptions;
                ConsoleIO.Write(subs.Count == 0
                    ? "[STOMP] no subscriptions"
                    : string.Join(Environment.NewLine, subs.Select(s => $"[STOMP] {s.Key} {recorder.Redactor.Scrub(s.Value)}")));
                break;
            default:
                throw new CommandException(usage);
        }
    }

    // -------------------------------------------------------------------------
    // Argument parsing
    // -------------------------------------------------------------------------

    /// <summary>No areas = all areas (used by unsubscribe).</summary>
    private static int[] OptionalAreas(string[] args) => args.Length == 0 ? [] : RequireAreas(args, "unsubscribe");

    private static int[] RequireAreas(string[] args, string command)
    {
        if (args.Length == 0)
            throw new CommandException($"Usage: {command} <areaId> [areaId ...]");

        return args.Select(a => int.TryParse(a, out var id)
            ? id
            : throw new CommandException($"Invalid delivery area id '{a}'.")).ToArray();
    }

    /// <summary>Token format: <c>area</c> or <c>area:connected1,connected2</c>.</summary>
    private static List<CapacityFlow> RequireCapacityFlows(string[] args, string command)
    {
        if (args.Length == 0)
            throw new CommandException($"Usage: {command} <area[:connected,...]> [area[:connected,...] ...]");

        var flows = new List<CapacityFlow>();
        foreach (var token in args)
        {
            var split = token.Split(':', 2);
            if (!int.TryParse(split[0], out var area))
                throw new CommandException($"Invalid delivery area id '{split[0]}'.");

            var flow = new CapacityFlow { DeliveryArea = area };
            if (split.Length == 2 && split[1].Length > 0)
            {
                foreach (var c in split[1].Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!int.TryParse(c, out var connected))
                        throw new CommandException($"Invalid connected delivery area id '{c}'.");
                    flow.ConnectedDeliveryAreas.Add(connected);
                }
            }
            flows.Add(flow);
        }

        return flows;
    }

    private static int? OptionalInt(string[] args, string command)
    {
        if (args.Length == 0) return null;
        return int.TryParse(args[0], out var v) && v >= 0
            ? v
            : throw new CommandException($"Usage: {command} [snapshotSize]");
    }

    // -------------------------------------------------------------------------
    // Help
    // -------------------------------------------------------------------------

    public static void PrintHelp() => ConsoleIO.Write(HelpText);

    private static async Task QuitStep(string conn, Task step)
    {
        try { await step; }
        catch (Exception ex) { ConsoleIO.WriteError($"[{conn}] close on quit failed (quitting anyway): {ex.Message}"); }
    }

    public const string HelpText = """

            Public market data (PMD) commands:
              lvsub <areas>          Subscribe to local view order books for delivery areas (e.g. lvsub 10 11)
              lvunsub [areas]        Unsubscribe local view (no areas = all)
              dasub | daunsub        Delivery areas
              csub | cunsub          Contracts (required before 'order' can auto-pick a contract)
              tsub | tunsub          Ticker (public trades)
              pssub <areas> | psunsub [areas]  Public statistics for delivery areas
              h2hsub | h2hunsub <area[:conn,...]>  Hub-to-hub capacities
              atcsub | atcunsub <area[:conn,...]>  ATC capacities
              pmd2 <PMD command>     Same commands on the second PMD connection (conn pmd2 open first)

            STOMP market data (legacy API, recorded as conn STOMP; conn stomp open first):
              stomp sub <topic…>     e.g. stomp sub streaming/localview/8 conflated/contracts streaming/deliveryAreas
              stomp unsub <id|topic> | stomp subs

            Trading commands:
              oersub [n]             Subscribe to order execution reports (optional snapshot size)
              oerunsub               Unsubscribe order execution reports
              ptsub [n]              Subscribe to private trades (optional snapshot size)
              ptunsub                Unsubscribe private trades
              tlsub | tlunsub        Throttling limits
              cfgsub | cfgunsub      Configuration / user profile (required before 'order' can auto-pick a portfolio)
              order [k=v ...]        Enter an order. Defaults: random tradable contract & portfolio, SELL LIMIT GFS qty=3000 price=2500.
                                     Keys: side=buy|sell qty= price= contract= portfolio= area= market=local|xbid clientOrderId=<verbatim, "" ok>
                                           tif=ioc|fok|gtd|gfs expire=<minutes, GTD only> expireAt=<ISO-8601 UTC|unix ms, GTD, unrounded>
                                           state=acti|hibe text=  and the bare flag 'force' (Guard:AllowForce)
              batch ...              Several orders in one entry. Explicit: batch [rejectPartially=true|false] [force] [common k=v ...] ; k=v ... ; k=v ...
                                     Generator: batch n=<1..500> [invalid=<pct>%|<count>] [invalid.<key>=<v> ...] [clientOrderId=<prefix>] [rejectPartially=] [force] [k=v ...]
              cross <orderId> [qty=] [tif=] [portfolio=] [area=] [force]
                                     Opposite order at the target's price (default IOC, qty = remaining); target from the order cache
                                     or the local view. Test host only, also with the guard off
              modify <id> [k=v ...]  Modify a cached order (<id> = order_id, client_order_id or 'last'). Keys: qty price tif expire expireAt text
                                     foreign=yes: any company order (needs Trading:Guard:AllowForeign); not in the cache also needs
                                     contract= qty= price= tif= (expire=/expireAt= for GTD) portfolio= market= area= side=
              deac <id>              Deactivate a cached order. foreign=yes: any company order; not in the cache:
                                     deac <orderId> | deac clientOrderId=<id>, with portfolio= market= foreign=yes
              badorder               Send an intentionally invalid order entry (demonstrates TradingAck errors)
              badmodify              Send a modify for a non-existent order (demonstrates ITEM_NOT_FOUND)
              trading cleanup        Order guard on: deactivate all orders this process entered, wait up to 10 s (guard.cleanup)
              trading trip           Order guard on: trip it (cleanup, then every order is refused until restart)
                                     With Trading:Guard:Enabled every order/modify is checked first (guard.order-allowed /
                                     guard.order-refused); badorder and badmodify are refused

            Connection flows (<c> = pmd | trd | pmd2 | stomp):
              conn <c> close         Graceful close (1000); reconnects immediately with a new session
              conn <c> abort         Drop the socket without close handshake (network failure); reconnects after back-off
              conn <c> hold          Close and stay disconnected ...
              conn <c> resume        ... until resumed
              conn <c> refresh       Fetch a new token and send a token refresh now
              conn <c> refresh bad   Send an invalid token in a token refresh
              conn <c> refresh skip  Skip the next automatic refresh (token.expired is recorded at validTo)
              conn <c> refresh same  Send a token refresh with the current token (no SSO request)
              conn <c> refresh burst <n> <intervalMs> [same]
                                     n refreshes (1-50) in the background, intervalMs apart (0-60000); 'same' = current token
              conn <c> slow <ms>     Read at most one frame per <ms> (0 = off): slow-consumer test
              conn <c> pause <s>     Stop reading for <s> seconds once
              conn <c> rcvbuf <bytes>  Fixed TCP receive buffer from the next connection (0 = OS default)
              conn <c> deflate on|off  permessage-deflate from the next connection
              conn <c> backoff [max=<ms> attempts=<n> initial=<ms> reset=<ms> jitter=<pct> throttled=<ms> loginonce=<ms>]
                                     Show / change the reconnect back-off (attempts=0: never give up)
              conn <c> resub on|off|now|show
                                     Automatic resubscribe after a reconnect (pmd, pmd2, stomp; default off): switch, send the
                                     desired set now (live session: 'already exists' errors), or print the set
              conn <c> silence on|off | silence reconnect on|off
                                     Silence check (record-only) / abort and reconnect on a detected silence
              conn <c> session keep|new|show
                                     Reuse the current session id on the next connect, once (pmd, pmd2, trd); show
                                     prints the id, the next-connect mode and the socket endpoints
              conn <c> abortexisting on|off|once|show
                                     abortExisting=true in the URL (pmd, pmd2, trd): on = every reconnect (overrides
                                     Pmd:/Trading:AbortExisting), once = the next connect only (session.abort-existing)
              conn <c> cut on|off    Silently drop this connection's TCP flow (tools/blackhole.sh via sudo, Linux;
                                     needs Blackhole:Script). 'off' removes the cut of the flow 'on' was applied to
              conn <c> drop          Abandon the socket without a close handshake (like abort); reconnects on a new flow
              conn pmd2|stomp open|stop  Start / stop the optional connections

            Network (tools/blackhole.sh via sudo, Linux; needs Blackhole:Script):
              net cut <c,c,…> on|off Cut the flows of several connections at once (one iptables-restore), e.g. net cut pmd,trd on
              net outage <seconds>   Drop ALL non-loopback traffic (DNS too) for 1-120 s; blackhole.sh restores it by itself.
                                     The client keeps its sockets: its silence check or a send error ends them

            Injection & recording:
              send <c> json <ClientFrame JSON>   Send a hand-built frame, e.g. send pmd json {"subscribe":{}}
              send <c> b64 <base64>              Send raw bytes as a binary frame (no argument or "" = empty frame)
              send <c> text <text>               Send a text frame
              send <c> size <bytes>              Send a heartbeat padded with an unknown field to <bytes>
              mark <text>            Write a scenario marker into the recording
              print [on|off]         Toggle printing of market data frames (always recorded)

            General:
              hb [pmd|trd|pmd2]      Send a heartbeat (pmd and trd by default)
              help | ?               Show this help
              quit | exit | q        Close all connections and exit

            """;
}
