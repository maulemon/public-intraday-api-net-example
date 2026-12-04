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
public sealed record CommandResult(bool Ok, bool Quit, string? Error, IReadOnlyList<string> Output, IReadOnlyList<SentFrame> Sent);

/// <summary>
/// Parses and executes command lines against the PMD and Trading connections. Shared by the interactive
/// console and the HTTP control API; commands are executed one at a time.
/// </summary>
public sealed class CommandProcessor(PmdClient pmd, TradingClient trading, FrameRecorder recorder)
{
    private readonly OrderBuilder _orders = new(pmd.Contracts, trading.Configuration, trading.Orders);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<CommandResult> ExecuteAsync(string line, CancellationToken ct)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return new CommandResult(false, false, "Empty command.", [], []);

        var command = parts[0].ToLowerInvariant();
        var args = parts[1..];

        await _gate.WaitAsync(ct);
        using var capture = new CommandCapture();
        try
        {
            var quit = !await DispatchAsync(command, args, ct);
            return new CommandResult(true, quit, null, capture.Lines, capture.Sent);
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
        switch (command)
        {
            // ---------------- PMD subscriptions ----------------
            case "lvsub":   await pmd.SubscribeLocalViewAsync(RequireAreas(args, command), ct); break;
            case "lvunsub": await pmd.UnsubscribeLocalViewAsync(OptionalAreas(args), ct); break;
            case "dasub":   await pmd.SubscribeDeliveryAreaAsync(ct); break;
            case "daunsub": await pmd.UnsubscribeDeliveryAreaAsync(ct); break;
            case "csub":    await pmd.SubscribeContractAsync(ct); break;
            case "cunsub":  await pmd.UnsubscribeContractAsync(ct); break;
            case "tsub":    await pmd.SubscribeTickerAsync(ct); break;
            case "tunsub":  await pmd.UnsubscribeTickerAsync(ct); break;
            case "pssub":   await pmd.SubscribePublicStatisticAsync(RequireAreas(args, command), ct); break;
            case "psunsub": await pmd.UnsubscribePublicStatisticAsync(OptionalAreas(args), ct); break;
            case "h2hsub":   await pmd.SubscribeH2HCapacityAsync(RequireCapacityFlows(args, command), ct); break;
            case "h2hunsub": await pmd.UnsubscribeH2HCapacityAsync(RequireCapacityFlows(args, command), ct); break;
            case "atcsub":   await pmd.SubscribeAtcCapacityAsync(RequireCapacityFlows(args, command), ct); break;
            case "atcunsub": await pmd.UnsubscribeAtcCapacityAsync(RequireCapacityFlows(args, command), ct); break;

            // ---------------- Trading subscriptions ----------------
            case "oersub":   await trading.SubscribeOrderExecutionReportAsync(OptionalInt(args, command), ct); break;
            case "oerunsub": await trading.UnsubscribeOrderExecutionReportAsync(ct); break;
            case "ptsub":    await trading.SubscribePrivateTradeAsync(OptionalInt(args, command), ct); break;
            case "ptunsub":  await trading.UnsubscribePrivateTradeAsync(ct); break;
            case "tlsub":    await trading.SubscribeThrottlingLimitAsync(ct); break;
            case "tlunsub":  await trading.UnsubscribeThrottlingLimitAsync(ct); break;
            case "cfgsub":   await trading.SubscribeConfigurationAsync(ct); break;
            case "cfgunsub": await trading.UnsubscribeConfigurationAsync(ct); break;

            // ---------------- Trading requests ----------------
            case "order":
            {
                var entry = _orders.BuildOrderEntry(ParseOverrides(args), out var clientOrderId);
                await trading.SendOrderEntryAsync(entry, clientOrderId, ct);
                break;
            }
            case "modify":
            {
                if (args.Length == 0) throw new CommandException("Usage: modify <orderId|clientOrderId|last> [qty=..] [price=..] [tif=..] [expire=<min>] [text=..]");
                await trading.SendModificationAsync(_orders.BuildModify(args[0], ParseOverrides(args[1..])), ct);
                break;
            }
            case "deac":
            {
                if (args.Length == 0) throw new CommandException("Usage: deac <orderId|clientOrderId|last>");
                await trading.SendModificationAsync(_orders.BuildDeactivate(args[0]), ct);
                break;
            }
            case "badorder":
            {
                var entry = _orders.BuildInvalidOrderEntry(out var clientOrderId);
                await trading.SendOrderEntryAsync(entry, clientOrderId, ct);
                break;
            }
            case "badmodify":
                await trading.SendModificationAsync(_orders.BuildInvalidModify(), ct);
                break;

            // ---------------- Connection flows & recording ----------------
            case "conn":
            {
                if (args.Length != 2) throw new CommandException("Usage: conn <pmd|trd> <close|abort|hold|resume|refresh>");
                WebSocketConnection target = args[0].ToLowerInvariant() switch
                {
                    "pmd" => pmd,
                    "trd" => trading,
                    _ => throw new CommandException("Usage: conn <pmd|trd> <close|abort|hold|resume|refresh>"),
                };
                try
                {
                    ConsoleIO.Write($"[{target.LogPrefix}] [CONN       ] {await target.ControlAsync(args[1].ToLowerInvariant(), ct)}");
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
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
                pmd.PrintFrames = args.Length == 0 ? !pmd.PrintFrames : args[0].ToLowerInvariant() switch
                {
                    "on" => true,
                    "off" => false,
                    _ => throw new CommandException("Usage: print [on|off]"),
                };
                ConsoleIO.Write($"[PMD] market data printing {(pmd.PrintFrames ? "on" : "off")} (recording is unaffected)");
                break;
            }

            // ---------------- Misc ----------------
            case "hb":
            {
                var target = args.Length > 0 ? args[0].ToLowerInvariant() : "all";
                if (target is "pmd" or "all") await pmd.SendHeartbeatAsync(ct);
                if (target is "trd" or "all") await trading.SendHeartbeatAsync(ct);
                if (target is not ("pmd" or "trd" or "all")) throw new CommandException("Usage: hb [pmd|trd]");
                break;
            }
            case "help":
            case "?":
                PrintHelp();
                break;
            case "quit":
            case "exit":
            case "q":
                await Task.WhenAll(
                    pmd.CloseAsync("User quit", CancellationToken.None),
                    trading.CloseAsync("User quit", CancellationToken.None));
                return false;

            default:
                throw new CommandException($"Unknown command '{command}'. Type 'help' for a list of commands.");
        }

        return true;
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

    private static Dictionary<string, string> ParseOverrides(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var arg in args)
        {
            var idx = arg.IndexOf('=');
            if (idx <= 0 || idx == arg.Length - 1)
                throw new CommandException($"Expected key=value but got '{arg}'.");
            result[arg[..idx]] = arg[(idx + 1)..];
        }
        return result;
    }

    // -------------------------------------------------------------------------
    // Help
    // -------------------------------------------------------------------------

    public static void PrintHelp() => ConsoleIO.Write(HelpText);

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

            Trading commands:
              oersub [n]             Subscribe to order execution reports (optional snapshot size)
              oerunsub               Unsubscribe order execution reports
              ptsub [n]              Subscribe to private trades (optional snapshot size)
              ptunsub                Unsubscribe private trades
              tlsub | tlunsub        Throttling limits
              cfgsub | cfgunsub      Configuration / user profile (required before 'order' can auto-pick a portfolio)
              order [k=v ...]        Enter an order. Defaults: random tradable contract & portfolio, SELL LIMIT GFS qty=3000 price=2500.
                                     Keys: side=buy|sell qty= price= contract= portfolio= area= market=local|xbid
                                           tif=ioc|fok|gtd|gfs expire=<minutes, GTD only> state=acti|hibe text=
              modify <id> [k=v ...]  Modify a cached order (<id> = order_id, client_order_id or 'last'). Keys: qty price tif expire text
              deac <id>              Deactivate a cached order
              badorder               Send an intentionally invalid order entry (demonstrates TradingAck errors)
              badmodify              Send a modify for a non-existent order (demonstrates ITEM_NOT_FOUND)

            Connection flows & recording:
              conn <pmd|trd> close   Graceful close (1000); reconnects immediately with a new session
              conn <pmd|trd> abort   Drop the socket without close handshake (network failure); reconnects after back-off
              conn <pmd|trd> hold    Close and stay disconnected ...
              conn <pmd|trd> resume  ... until resumed
              conn <pmd|trd> refresh Fetch a new token and send a token refresh now
              mark <text>            Write a scenario marker into the recording
              print [on|off]         Toggle printing of market data frames (always recorded)

            General:
              hb [pmd|trd]           Send a heartbeat (both connections by default)
              help | ?               Show this help
              quit | exit | q        Close both connections and exit

            """;
}
