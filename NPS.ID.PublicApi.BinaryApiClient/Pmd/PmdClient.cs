using Google.Protobuf;
using NPS.ID.PublicApi.BinaryApiClient.Connection;
using NPS.ID.PublicApi.BinaryApiClient.Recording;
using NPS.Intraday.Edge.PMD.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Pmd;

/// <summary>
/// Client for the binary Public Market Data (PMD) v2 API.
/// Subscriptions: local view, delivery areas, contracts, ticker, public statistics, H2H and ATC capacity.
/// </summary>
public sealed class PmdClient(BinaryApiSettings settings, SsoClient ssoClient, FrameRecorder recorder, string conn = "PMD",
    LoginCounter? logins = null)
    : WebSocketConnection(conn, ssoClient, recorder, settings.Reconnect, settings.Pmd.Reconnect, logins, settings.Silence)
{
    /// <summary>Live frame rates per type and delivery area (R-06).</summary>
    public RateMeter Rates { get; } = new();

    /// <summary>Latest contracts seen on the contract stream (populated after <c>csub</c>).</summary>
    public ContractCache Contracts { get; } = new();

    /// <summary>Consistency findings for PMD streams (<c>check.*</c> events).</summary>
    public CheckReporter Checks => _checks ??= new CheckReporter(Recorder, LogPrefix);

    /// <summary>Local view books rebuilt from snapshot + deltas.</summary>
    public LocalViewState LocalView => _localView ??= new LocalViewState(Contracts, Checks);

    /// <summary>When false, market data frames are recorded but not printed (console output is slow at high rates).</summary>
    public bool PrintFrames { get; set; } = settings.Pmd.PrintFrames;

    private readonly DesiredSubscriptions _desired = new();

    private CheckReporter? _checks;
    private LocalViewState? _localView;
    private ContractObserver? _contractObserver;
    private ContractObserver ContractObserver => _contractObserver ??= new ContractObserver(Contracts, Recorder, Checks, LogPrefix);

    protected override void OnSessionStarted(string wsSession)
    {
        Checks.NewSession();
        LocalView.NewSession(wsSession);
        ContractObserver.NewSession(wsSession);
    }

    // -------------------------------------------------------------------------
    // Connection hooks
    // -------------------------------------------------------------------------

    protected override Uri BuildUri(string sessionId, bool isReconnect)
    {
        var url = string.Format(settings.Pmd.Host, sessionId);
        // R-54: Pmd:AbortExisting on reconnects, or 'conn pmd abortexisting on|once' (not documented for BPMD).
        return new Uri(AbortExistingNow ? WithAbortExisting(url) : url);
    }

    protected override bool SupportsAbortExisting => true;

    protected override bool DefaultAbortExisting => settings.Pmd.AbortExisting;

    protected override IMessage BuildTokenRefreshFrame(string token) =>
        new ClientFrame { TokenRefresh = new TokenRefresh { Token = token } };

    protected override int DefaultReceiveBufferBytes => settings.Pmd.ReceiveBufferBytes;

    protected override bool DefaultDeflate => settings.Pmd.Deflate;

    // Automatic resubscribe (R-31): this connection's own desired set; see DesiredSubscriptions.
    protected override bool SupportsResubscribe => true;

    protected override bool DefaultAutoResubscribe => settings.Pmd.AutoResubscribe;

    protected override IReadOnlyList<string> DesiredItems() => _desired.Items();

    protected override async Task SendDesiredAsync(CancellationToken ct)
    {
        foreach (var (frame, lvAreas) in _desired.Frames())
        {
            if (!await SendAsync(frame, ct, auto: true)) return;
            // Handled exactly like an operator 'lvsub': the next snapshot frames start a new burst.
            if (lvAreas is not null) LocalView.Subscribed(lvAreas);
        }
    }

    protected override MessageParser FrameParser => ServerFrame.Parser;

    protected override Google.Protobuf.Reflection.MessageDescriptor ClientFrameDescriptor => ClientFrame.Descriptor;

    protected override async Task OnFrameAsync(IMessage frame, CancellationToken ct)
    {
        var serverFrame = (ServerFrame)frame;
        MeasureRate(serverFrame);

        switch (serverFrame.PayloadCase)
        {
            case ServerFrame.PayloadOneofCase.Connected:
                Log("CONNECTED", $"heartbeat_interval_ms={serverFrame.Connected.HeartbeatIntervalMs}");
                ArmSilenceFromHeartbeat(serverFrame.Connected.HeartbeatIntervalMs);
                await HandleConnectedAsync(ct);
                break;

            case ServerFrame.PayloadOneofCase.Heartbeat:
                Log("HEARTBEAT", $"received {DateTimeOffset.UtcNow:HH:mm:ss}Z");
                break;

            case ServerFrame.PayloadOneofCase.Error:
                // Log error; if the server subsequently closes the socket, the receive loop will exit.
                LogError("ERROR", serverFrame.Error.Message);
                NoteServerText(serverFrame.Error.Message);
                break;

            case ServerFrame.PayloadOneofCase.LocalView:
                LocalView.Apply(serverFrame.LocalView, CurrentFrameSeq);
                if (PrintFrames) PmdPrinters.PrintLocalView(serverFrame.LocalView);
                break;

            case ServerFrame.PayloadOneofCase.DeliveryArea:
                if (PrintFrames) PmdPrinters.PrintDeliveryArea(serverFrame.DeliveryArea);
                break;

            case ServerFrame.PayloadOneofCase.Contract:
                ContractObserver.Observe(serverFrame.Contract); // before Apply: compares with the cached version
                Contracts.Apply(serverFrame.Contract);
                LocalView.ContractsSeen(serverFrame.Contract, CurrentFrameSeq);
                if (PrintFrames) PmdPrinters.PrintContract(serverFrame.Contract);
                break;

            case ServerFrame.PayloadOneofCase.Ticker:
                if (PrintFrames) PmdPrinters.PrintTicker(serverFrame.Ticker);
                break;

            case ServerFrame.PayloadOneofCase.H2HCapacity:
                if (PrintFrames) PmdPrinters.PrintH2HCapacity(serverFrame.H2HCapacity);
                break;

            case ServerFrame.PayloadOneofCase.PublicStatistic:
                if (PrintFrames) PmdPrinters.PrintPublicStatistic(serverFrame.PublicStatistic);
                break;

            case ServerFrame.PayloadOneofCase.AtcCapacity:
                if (PrintFrames) PmdPrinters.PrintAtcCapacity(serverFrame.AtcCapacity);
                break;
        }
    }

    private void MeasureRate(ServerFrame f)
    {
        var bytes = f.CalculateSize();
        switch (f.PayloadCase)
        {
            case ServerFrame.PayloadOneofCase.LocalView:
                Rates.Add(f.LocalView.IsSnapshot ? "local_view.snapshot" : "local_view.delta", f.LocalView.DeliveryAreaId, bytes, f.LocalView.LocalViews.Count);
                break;
            case ServerFrame.PayloadOneofCase.Contract:
                Rates.Add(f.Contract.IsSnapshot ? "contract.snapshot" : "contract.delta", null, bytes, f.Contract.Contracts.Count);
                break;
            case ServerFrame.PayloadOneofCase.PublicStatistic:
                Rates.Add("public_statistic", null, bytes, f.PublicStatistic.PublicStatistics.Count);
                break;
            case ServerFrame.PayloadOneofCase.H2HCapacity:
                Rates.Add("h2h_capacity", f.H2HCapacity.DeliveryAreaId, bytes, f.H2HCapacity.H2HCapacities.Count);
                break;
            default:
                Rates.Add(FrameRecorder.PayloadName(f), null, bytes, 0);
                break;
        }
    }

    // -------------------------------------------------------------------------
    // Heartbeat
    // -------------------------------------------------------------------------

    public async Task SendHeartbeatAsync(CancellationToken ct)
    {
        if (await SendAsync(new ClientFrame { Heartbeat = new Heartbeat() }, ct))
            Log("HEARTBEAT", "sent");
    }

    // ── Local View ─────────────────────────────────────────────────────────

    /// <summary>Sends a Subscribe frame for local view on the given delivery area IDs.</summary>
    public async Task SubscribeLocalViewAsync(IEnumerable<int> areas, CancellationToken ct)
    {
        var areaList = areas.ToList();
        if (await SendAsync(new ClientFrame
            {
                Subscribe = new Subscribe { LocalView = new LocalViewSubscription { DeliveryAreas = { areaList } } }
            }, ct))
        {
            LocalView.Subscribed(areaList);
            _desired.AddLocalView(areaList);
            Log("LV-SUB", $"areas=[{string.Join(", ", areaList)}]");
        }
    }

    /// <summary>Sends an Unsubscribe frame for local view. Pass an empty list to unsubscribe from all areas.</summary>
    public async Task UnsubscribeLocalViewAsync(IEnumerable<int> areas, CancellationToken ct)
    {
        var areaList = areas.ToList();
        if (await SendAsync(new ClientFrame
            {
                Unsubscribe = new Unsubscribe { LocalView = new LocalViewSubscription { DeliveryAreas = { areaList } } }
            }, ct))
        {
            LocalView.Unsubscribed(areaList); // R-01: a later re-subscribe starts from its snapshot
            _desired.RemoveLocalView(areaList);
            Log("LV-UNSUB", areaList.Count == 0 ? "all areas" : $"areas=[{string.Join(", ", areaList)}]");
        }
    }

    // ── Delivery Area ───────────────────────────────────────────────────────

    public async Task SubscribeDeliveryAreaAsync(CancellationToken ct)
    {
        if (await SendAsync(new ClientFrame { Subscribe = new Subscribe { DeliveryArea = new DeliveryAreaSubscription() } }, ct))
        {
            _desired.SetDeliveryAreas(true);
            Log("DA-SUB", "subscribed");
        }
    }

    public async Task UnsubscribeDeliveryAreaAsync(CancellationToken ct)
    {
        if (await SendAsync(new ClientFrame { Unsubscribe = new Unsubscribe { DeliveryArea = new DeliveryAreaSubscription() } }, ct))
        {
            _desired.SetDeliveryAreas(false);
            Log("DA-UNSUB", "unsubscribed");
        }
    }

    // ── Contract ────────────────────────────────────────────────────────────

    public async Task SubscribeContractAsync(CancellationToken ct)
    {
        if (await SendAsync(new ClientFrame { Subscribe = new Subscribe { Contract = new ContractSubscription() } }, ct))
        {
            _desired.SetContracts(true);
            Log("C-SUB", "subscribed");
        }
    }

    public async Task UnsubscribeContractAsync(CancellationToken ct)
    {
        if (await SendAsync(new ClientFrame { Unsubscribe = new Unsubscribe { Contract = new ContractSubscription() } }, ct))
        {
            _desired.SetContracts(false);
            Log("C-UNSUB", "unsubscribed");
        }
    }

    // ── Ticker ──────────────────────────────────────────────────────────────

    public async Task SubscribeTickerAsync(CancellationToken ct)
    {
        if (await SendAsync(new ClientFrame { Subscribe = new Subscribe { Ticker = new TickerSubscription() } }, ct))
        {
            _desired.SetTicker(true);
            Log("T-SUB", "subscribed");
        }
    }

    public async Task UnsubscribeTickerAsync(CancellationToken ct)
    {
        if (await SendAsync(new ClientFrame { Unsubscribe = new Unsubscribe { Ticker = new TickerSubscription() } }, ct))
        {
            _desired.SetTicker(false);
            Log("T-UNSUB", "unsubscribed");
        }
    }

    // ── Public Statistics ───────────────────────────────────────────────────

    public async Task SubscribePublicStatisticAsync(IEnumerable<int> areas, CancellationToken ct)
    {
        var areaList = areas.ToList();
        if (await SendAsync(new ClientFrame
            {
                Subscribe = new Subscribe { PublicStatistic = new PublicStatisticSubscription { DeliveryAreas = { areaList } } }
            }, ct))
        {
            _desired.AddPublicStatistic(areaList);
            Log("PS-SUB", $"areas=[{string.Join(", ", areaList)}]");
        }
    }

    public async Task UnsubscribePublicStatisticAsync(IEnumerable<int> areas, CancellationToken ct)
    {
        var areaList = areas.ToList();
        if (await SendAsync(new ClientFrame
            {
                Unsubscribe = new Unsubscribe { PublicStatistic = new PublicStatisticSubscription { DeliveryAreas = { areaList } } }
            }, ct))
        {
            _desired.RemovePublicStatistic(areaList);
            Log("PS-UNSUB", areaList.Count == 0 ? "all areas" : $"areas=[{string.Join(", ", areaList)}]");
        }
    }

    // ── H2H Capacity ────────────────────────────────────────────────────────

    public async Task SubscribeH2HCapacityAsync(IEnumerable<CapacityFlow> requests, CancellationToken ct)
    {
        var requestList = requests.ToList();
        if (await SendAsync(new ClientFrame
            {
                Subscribe = new Subscribe { H2HCapacity = new H2HCapacitySubscription { Flows = { requestList } } }
            }, ct))
        {
            _desired.AddCapacity(atc: false, requestList);
            Log("H2H-SUB", FormatCapacityRequests(requestList));
        }
    }

    public async Task UnsubscribeH2HCapacityAsync(IEnumerable<CapacityFlow> requests, CancellationToken ct)
    {
        var requestList = requests.ToList();
        if (await SendAsync(new ClientFrame
            {
                Unsubscribe = new Unsubscribe { H2HCapacity = new H2HCapacitySubscription { Flows = { requestList } } }
            }, ct))
        {
            _desired.RemoveCapacity(atc: false, requestList);
            Log("H2H-UNSUB", requestList.Count == 0 ? "all H2H capacity areas" : FormatCapacityRequests(requestList));
        }
    }

    // ── ATC Capacity ────────────────────────────────────────────────────────

    public async Task SubscribeAtcCapacityAsync(IEnumerable<CapacityFlow> requests, CancellationToken ct)
    {
        var requestList = requests.ToList();
        if (await SendAsync(new ClientFrame
            {
                Subscribe = new Subscribe { AtcCapacity = new AtcCapacitiesSubscription { Flows = { requestList } } }
            }, ct))
        {
            _desired.AddCapacity(atc: true, requestList);
            Log("ATC-SUB", FormatCapacityRequests(requestList));
        }
    }

    public async Task UnsubscribeAtcCapacityAsync(IEnumerable<CapacityFlow> requests, CancellationToken ct)
    {
        var requestList = requests.ToList();
        if (await SendAsync(new ClientFrame
            {
                Unsubscribe = new Unsubscribe { AtcCapacity = new AtcCapacitiesSubscription { Flows = { requestList } } }
            }, ct))
        {
            _desired.RemoveCapacity(atc: true, requestList);
            Log("ATC-UNSUB", requestList.Count == 0 ? "all ATC capacity areas" : FormatCapacityRequests(requestList));
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static string FormatCapacityRequests(List<CapacityFlow> requests) =>
        string.Join("; ", requests.Select(r =>
            $"{r.DeliveryArea}->[{string.Join(",", r.ConnectedDeliveryAreas)}]"));
}
