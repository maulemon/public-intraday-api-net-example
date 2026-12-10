using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Recording;

namespace NPS.ID.PublicApi.BinaryApiClient.Connection;

/// <summary>
/// Shared WebSocket plumbing for the binary (protobuf) endpoints, also reused by the STOMP recorder.
/// Handles connect → receive loop → token refresh → reconnect with exponential back-off.
/// Derived classes supply the URI, the frame parser/dispatcher and the token-refresh frame.
/// Every frame and every lifecycle step (SSO, handshake, close, error, back-off) is recorded.
/// Test hooks: read throttling (slow/pause), token error paths (refresh bad/skip) and raw frame injection.
/// </summary>
public abstract class WebSocketConnection(string logPrefix, SsoClient ssoClient, FrameRecorder recorder,
    ReconnectSettings? globalReconnect = null, ReconnectSettings? connectionReconnect = null, LoginCounter? logins = null,
    SilenceSettings? silenceSettings = null)
{
    private static readonly TimeSpan TokenRefreshBuffer = TimeSpan.FromMinutes(5);

    // Reconnect back-off (R-32). A failed attempt = a failed handshake, or a connection that ended (any reason)
    // before ResetAfterMs. Counted per connection.
    private readonly BackoffOptions _backoff = BackoffOptions.Resolve(globalReconnect, connectionReconnect);
    private int _failures;
    private long _lastDelayMs;
    private volatile bool _givenUp;
    private volatile string? _endReason;
    private volatile string? _lastServerText;
    private readonly LoginRefusal _loginRefusal = new();
    private int? _lastCloseStatus;
    private string? _lastCloseDescription;
    private TimeSpan _lastConnectedFor;

    // Automatic resubscribe (R-31).
    private bool? _autoResubscribe;
    private int _sessionCount;
    private string? _lastOpenedSession;
    private string? _previousOpenedSession;
    private volatile bool _resumedPending;

    // Refresh burst (R-34): at most one at a time per connection.
    private int _burstRunning;

    // Silence check (R-33): the receive time of the last inbound message of any kind, per session.
    private readonly SilenceSettings _silenceDefaults = silenceSettings ?? new SilenceSettings();
    private bool? _silenceEnabled;
    private bool? _silenceReconnect;
    private long _lastInboundTicks;
    private long _silenceThresholdMs = -1;
    private volatile bool _silenceArmed;
    private volatile bool _silenceOpen;
    private int _silenceSessionEpisodes;
    private int _silenceTotalEpisodes;
    private long _lastFrameSeq;
    private string? _lastFrameType;

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ClientWebSocket? _ws;
    private string? _wsSession;
    private int _attempt;
    private bool _closeSentByClient;
    private MessageParser? _discardingParser;
    private volatile bool _held;
    private TaskCompletionSource _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Read throttling (R-07): a delay before every read, or a one-off pause.
    private volatile int _slowMs;
    private long _pauseUntilTicks;

    // Token handling (R-08). The refresh loop reschedules whenever the token changes.
    private volatile string? _currentToken;
    private volatile bool _skipNextRefresh;
    private TaskCompletionSource _tokenChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Transport options (R-23), applied on the next connect. Null = the configured default.
    private int? _receiveBufferBytes;
    private bool? _deflate;

    // Socket endpoints of the current (or last) WebSocket (R-41), "ip:port".
    private volatile string? _localEndPoint;
    private volatile string? _remoteEndPoint;

    // Session-id reuse (R-41): the next connect uses the current wsSession id once ('conn … session keep').
    private volatile bool _reuseSessionNext;

    // abortExisting (R-54): 'conn … abortexisting on|off' overrides the configured default (null = the setting);
    // 'once' adds it to the next connect only.
    private bool? _abortExistingMode;
    private volatile bool _abortExistingOnce;

    // Session error code of this attempt with its own back-off rule (R-54), e.g. "disconnected-by-other-session".
    private string? _lastServerRule;

    // Silent cut of this connection's flow (R-44): the flow 'cut on' was applied to, until 'cut off'.
    private (string Local, string Remote, string? WsSession)? _cutFlow;

    /// <summary><c>BinaryApi:Blackhole</c> for <c>conn … cut</c> (R-44); null or an empty script = disabled.</summary>
    public BlackholeSettings? Blackhole { get; set; }

    // Sends at least this large get a send.start ctl event first (R-25): the server may react (close) before
    // the send completes and the out frame is recorded.
    private const int LargeSendBytes = 64 * 1024;

    // Optional connections (PMD2, STOMP) are started and stopped at runtime.
    private CancellationTokenSource? _runCts;
    private Task? _runTask;

    /// <summary>Short prefix used on every log line and as the recording <c>conn</c>, e.g. "PMD" or "TRD".</summary>
    public string LogPrefix { get; } = logPrefix;

    /// <summary>True while the WebSocket is open and frames can be sent.</summary>
    public bool IsConnected => _ws?.State == WebSocketState.Open;

    /// <summary>Session id used in the URL of the current (or last) WebSocket.</summary>
    public string? WsSession => _wsSession;

    /// <summary>Local socket endpoint (<c>ip:port</c>) of the current (or last) WebSocket (R-41).</summary>
    public string? LocalEndPoint => _localEndPoint;

    /// <summary>Remote socket endpoint (<c>ip:port</c>) of the current (or last) WebSocket (R-41).</summary>
    public string? RemoteEndPoint => _remoteEndPoint;

    /// <summary>Recording seq of the frame currently being handled.</summary>
    protected long CurrentFrameSeq { get; set; }

    /// <summary>Remembers the inbound frame just recorded (its seq and type), for the silence check.</summary>
    protected void NoteFrame(RecordedEvent evt)
    {
        CurrentFrameSeq = evt.Seq;
        _lastFrameSeq = evt.Seq;
        _lastFrameType = evt.Type;
    }

    /// <summary>When the latest connect was refused with "can login only once" (R9); null after the next accepted <c>connected</c>.</summary>
    public DateTime? LoginRefusedAt => _loginRefusal.RefusedAt;

    /// <summary>Every client's accepted <c>connected</c> calls this (R9).</summary>
    protected void NoteAccepted() => _loginRefusal.Accepted();

    /// <summary>Access token of the current WebSocket (the latest one sent).</summary>
    protected string? CurrentToken => _currentToken;

    /// <summary>Test-hook state, for <c>status</c>.</summary>
    public object TestHooks
    {
        get
        {
            var until = Interlocked.Read(ref _pauseUntilTicks);
            return new
            {
                slowMs = _slowMs,
                pausedUntil = until > DateTime.UtcNow.Ticks ? new DateTime(until, DateTimeKind.Utc) : (DateTime?)null,
                skipNextRefresh = _skipNextRefresh,
                held = _held,
                receiveBufferBytes = ReceiveBufferBytes,
                deflate = Deflate,
                backoff = BackoffStatus(),
                silence = SilenceStatus(),
                sessionReuseNext = SupportsSessionReuse ? _reuseSessionNext : (bool?)null,
                abortExisting = SupportsAbortExisting ? new { reconnects = _abortExistingMode ?? DefaultAbortExisting, overridden = _abortExistingMode is not null, once = _abortExistingOnce } : null,
                autoResubscribe = SupportsResubscribe ? AutoResubscribe : (bool?)null,
                desiredSubscriptions = SupportsResubscribe ? DesiredItems() : null,
            };
        }
    }

    /// <summary>Fixed SO_RCVBUF for the next connection; 0 = OS default.</summary>
    private int ReceiveBufferBytes => _receiveBufferBytes ?? DefaultReceiveBufferBytes;

    /// <summary>Whether the next connection offers permessage-deflate.</summary>
    private bool Deflate => _deflate ?? DefaultDeflate;

    // -------------------------------------------------------------------------
    // Abstract / virtual hooks
    // -------------------------------------------------------------------------

    /// <summary>Builds the connection URI. <paramref name="isReconnect"/> is true for every attempt after the first.</summary>
    protected abstract Uri BuildUri(string sessionId, bool isReconnect);

    /// <summary>Parser for this endpoint's ServerFrame type.</summary>
    protected abstract MessageParser FrameParser { get; }

    /// <summary>Handles one parsed server frame (already recorded).</summary>
    protected abstract Task OnFrameAsync(IMessage frame, CancellationToken ct);

    /// <summary>Builds the ClientFrame carrying a refreshed access token.</summary>
    protected abstract IMessage BuildTokenRefreshFrame(string token);

    /// <summary>Descriptor of this endpoint's ClientFrame (for the <c>send</c> command); null when not protobuf.</summary>
    protected virtual MessageDescriptor? ClientFrameDescriptor => null;

    /// <summary>Configured SO_RCVBUF (0 = OS default); overridable at runtime with <c>conn … rcvbuf</c>.</summary>
    protected virtual int DefaultReceiveBufferBytes => 0;

    /// <summary>Configured permessage-deflate offer; overridable at runtime with <c>conn … deflate</c>.</summary>
    protected virtual bool DefaultDeflate => true;

    /// <summary>Sends a token refresh. STOMP overrides this with its own command frame.</summary>
    protected virtual Task<bool> SendTokenRefreshAsync(string token, CancellationToken ct) =>
        SendAsync(BuildTokenRefreshFrame(token), ct);

    /// <summary>
    /// Optional extra loops to run for the lifetime of a connection (e.g. a heartbeat sender).
    /// The connection is torn down as soon as any returned task completes.
    /// </summary>
    protected virtual IEnumerable<Task> StartConnectionLoops(CancellationToken ct) => [];

    /// <summary>True when the session id in the URL can be reused on the next connect (<c>conn … session keep</c>, R-41): PMD, PMD2, TRD.</summary>
    protected virtual bool SupportsSessionReuse => true;

    /// <summary>True when the URL can carry <c>abortExisting=true</c> (R-54): PMD, PMD2, TRD.</summary>
    protected virtual bool SupportsAbortExisting => false;

    /// <summary>The configured abortExisting for reconnects (<c>Pmd:AbortExisting</c>, <c>Trading:AbortExisting</c>).</summary>
    protected virtual bool DefaultAbortExisting => false;

    /// <summary>True when the URL being built (<see cref="BuildUri"/>) must carry <c>abortExisting=true</c> (R-54).</summary>
    protected bool AbortExistingNow { get; private set; }

    /// <summary>Appends <c>abortExisting=true</c> to a URL with <c>?</c> or <c>&amp;</c> as needed.</summary>
    protected static string WithAbortExisting(string url) => url + (url.Contains('?') ? "&" : "?") + "abortExisting=true";

    /// <summary>Remembers a session error code with its own back-off rule for this attempt (R-54).</summary>
    protected void NoteServerRule(string rule) => _lastServerRule = rule;

    /// <summary>True when an HTTP 101 upgrade counts as a login (PMD, PMD2, TRD); STOMP counts its CONNECT frame instead (R-32).</summary>
    protected virtual bool CountsLoginOnUpgrade => true;

    /// <summary>The login counter shared by all connections (R-32); null when not wired.</summary>
    protected LoginCounter? Logins => logins;

    /// <summary>Called when a new WebSocket session is open, before any frame of it is processed.</summary>
    protected virtual void OnSessionStarted(string wsSession) { }

    /// <summary>Protocol-level goodbye before a graceful WebSocket close (STOMP DISCONNECT, R-29).</summary>
    protected virtual Task BeforeCloseAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Handles one complete WebSocket message. The default parses a protobuf ServerFrame, records it and calls
    /// <see cref="OnFrameAsync"/>; text protocols (STOMP) override this.
    /// </summary>
    protected virtual async Task OnMessageAsync(byte[] raw, WebSocketMessageType messageType, int fragments, CancellationToken ct)
    {
        if (messageType != WebSocketMessageType.Binary)
        {
            // Not expected by the spec — keep it for analysis.
            recorder.RecordControl(LogPrefix, "ws.text-frame", _wsSession,
                new { bytes = raw.Length, text = System.Text.Encoding.UTF8.GetString(raw) });
            return;
        }

        IMessage frame;
        try
        {
            frame = FrameParser.ParseFrom(raw);
        }
        catch (InvalidProtocolBufferException ex)
        {
            LogError("PARSE", ex.Message);
            recorder.RecordControl(LogPrefix, "frame.parse-error", _wsSession,
                new { bytes = raw.Length, error = ex.Message, raw = Convert.ToBase64String(raw) });
            return;
        }

        // A frame carries fields unknown to our schema when dropping them changes its size.
        _discardingParser ??= FrameParser.WithDiscardUnknownFields(true);
        var unknownFields = _discardingParser.ParseFrom(raw).CalculateSize() != frame.CalculateSize();

        var evt = recorder.Record(LogPrefix, "in", frame, new FrameMeta(raw, fragments, _wsSession, unknownFields));
        NoteFrame(evt);
        await OnFrameAsync(frame, ct);
    }

    /// <summary>The recorder shared by all connections.</summary>
    protected FrameRecorder Recorder => recorder;

    // -------------------------------------------------------------------------
    // Public API
    // -------------------------------------------------------------------------

    /// <summary>
    /// Runs the connection loop: connects, processes frames, and reconnects on failure.
    /// Stops cleanly when <paramref name="ct"/> is cancelled.
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        _failures = 0;
        _givenUp = false;
        DateTime? firstFailureAt = null;

        while (!ct.IsCancellationRequested && !_stopping)
        {
            if (_held)
            {
                Log("HOLD", "Connection held — waiting for 'resume'.");
                recorder.RecordControl(LogPrefix, "connection.held", _wsSession, new { });
                try { await _resumed.Task.WaitAsync(ct); } catch (OperationCanceledException) { break; }
                recorder.RecordControl(LogPrefix, "connection.resumed", _wsSession, new { });
                firstFailureAt = null;
                _resumedPending = true;
            }

            _endReason = null;
            _lastServerText = null;
            _lastServerRule = null;
            _lastCloseStatus = null;
            _lastCloseDescription = null;
            _lastConnectedFor = TimeSpan.Zero;
            string? lastError = null;

            try
            {
                var token = await AcquireTokenAsync("connect", ct);
                await ConnectAndRunAsync(token, ct);

                // Client-initiated close ('conn close' / 'hold'): reconnect immediately; not a failed attempt.
                if (_closeSentByClient)
                {
                    _failures = 0;
                    firstFailureAt = null;
                    continue;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
                _lastServerText ??= ex.Message + " " + ex.InnerException?.Message;
                LogError("ERROR", ex.Message);
                recorder.RecordControl(LogPrefix, "ws.error", _wsSession, DescribeException(ex));
            }

            // Quit / stop: whoever closed the socket, no back-off and no new login (T3: sso.request and reconnect.wait after quit).
            if (_stopping) break;

            // A server-initiated end: back off too, or a server that rejects every login
            // ("can login only once", invalid token) is hammered (A5: 57 logins in 17 s → login throttling).
            var options = _backoff;
            if (_lastConnectedFor.TotalMilliseconds >= options.ResetAfterMs)
            {
                _failures = 0;
                firstFailureAt = null;
            }
            _failures++;
            firstFailureAt ??= DateTime.UtcNow;
            var reason = _endReason ?? "error";
            _loginRefusal.Refused(_lastServerText, DateTime.UtcNow);

            if (options.MaxAttempts > 0 && _failures >= options.MaxAttempts)
            {
                GiveUp(reason, lastError, firstFailureAt.Value);
                continue; // the loop top waits for 'resume'
            }

            var (delayMs, capped, textRule) = ComputeDelay(_failures);
            if (!await WaitBeforeReconnectAsync(delayMs, reason, capped, textRule, ct)) break;
        }

        Log("INFO", "Connection stopped.");
        recorder.RecordControl(LogPrefix, "connection.stopped", _wsSession, new { attempts = _attempt });
    }

    /// <summary>Delay before the next attempt: doubling with cap, jitter, then the minimum for known server texts.</summary>
    private (long DelayMs, bool Capped, string? TextRule) ComputeDelay(int attempt)
    {
        var o = _backoff;
        var delay = (double)o.BaseDelayMs(attempt, out var capped);
        if (o.JitterPercent > 0)
            delay *= 1 + (Random.Shared.NextDouble() * 2 - 1) * o.JitterPercent / 100.0;

        string? rule = null;
        var text = _lastServerText;
        if (_lastServerRule is not null)
        {
            // Disconnected by another session / by the operator (R-54): the normal delay, not the login-once minimum.
            rule = _lastServerRule;
        }
        else if (text is not null)
        {
            if (text.Contains(BackoffOptions.ThrottledText, StringComparison.OrdinalIgnoreCase) && o.ThrottledDelayMs > 0)
            {
                delay = Math.Max(delay, o.ThrottledDelayMs);
                rule = "throttled";
            }
            else if (text.Contains(BackoffOptions.LoginOnceText, StringComparison.OrdinalIgnoreCase) && o.LoginOnceDelayMs > 0)
            {
                delay = Math.Max(delay, o.LoginOnceDelayMs);
                rule = "login-once";
            }
        }
        return ((long)delay, capped, rule);
    }

    /// <summary>MaxAttempts reached: stop reconnecting and enter the 'hold' state; 'resume' restarts.</summary>
    private void GiveUp(string reason, string? lastError, DateTime firstFailureAt)
    {
        Log("GIVE-UP", $"{_failures} failed attempts ({reason}) — holding; use 'conn {LogPrefix.ToLowerInvariant()} resume' to retry.");
        recorder.RecordControl(LogPrefix, "connection.given-up", _wsSession, new
        {
            attempts = _failures,
            maxAttempts = _backoff.MaxAttempts,
            lastReason = reason,
            lastCloseStatus = _lastCloseStatus,
            lastCloseDescription = _lastCloseDescription,
            lastError,
            sinceFirstFailureMs = (long)(DateTime.UtcNow - firstFailureAt).TotalMilliseconds,
        });
        _givenUp = true;
        _resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _held = true;
    }

    /// <summary>Records the server text of this attempt (error frame, close description, handshake error) for the back-off text rules.</summary>
    protected void NoteServerText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        // A later text (STOMP: close description "fake" after the ERROR frame) must not erase a login-once/throttled text.
        if (_lastServerText is null
            || text.Contains(BackoffOptions.ThrottledText, StringComparison.OrdinalIgnoreCase)
            || text.Contains(BackoffOptions.LoginOnceText, StringComparison.OrdinalIgnoreCase))
            _lastServerText = text;
    }

    /// <summary>Records and waits the back-off; false when cancelled.</summary>
    private async Task<bool> WaitBeforeReconnectAsync(long delayMs, string reason, bool capped, string? textRule, CancellationToken ct)
    {
        _lastDelayMs = delayMs;
        Log("RECONNECT", $"Waiting {delayMs / 1000.0:0.#}s before reconnecting...");
        recorder.RecordControl(LogPrefix, "reconnect.wait", _wsSession, new
        {
            delayMs,
            nextAttempt = _attempt + 1,
            attempt = _failures,
            maxAttempts = _backoff.MaxAttempts,
            reason,
            capped,
            textRule,
        });
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Back-off state for <c>status</c> (<c>hooks.backoff</c>) and <c>conn … backoff</c>.</summary>
    private object BackoffStatus()
    {
        var o = _backoff;
        return new
        {
            initialDelayMs = o.InitialDelayMs,
            maxDelayMs = o.MaxDelayMs,
            resetAfterMs = o.ResetAfterMs,
            maxAttempts = o.MaxAttempts,
            jitterPercent = o.JitterPercent,
            throttledDelayMs = o.ThrottledDelayMs,
            loginOnceDelayMs = o.LoginOnceDelayMs,
            attempt = _failures,
            nextDelayMs = o.BaseDelayMs(_failures + 1, out _),
            givenUp = _givenUp,
        };
    }

    /// <summary>True while a connection started with <see cref="Start"/> is running.</summary>
    public bool IsRunning => _runTask is { IsCompleted: false };

    /// <summary>Starts the connection loop in the background (optional connections such as PMD2 and STOMP).</summary>
    public bool Start(CancellationToken appCt)
    {
        if (IsRunning) return false;
        _stopping = false;
        _runCts = CancellationTokenSource.CreateLinkedTokenSource(appCt);
        var token = _runCts.Token;
        _runTask = Task.Run(() => RunAsync(token), CancellationToken.None);
        return true;
    }

    /// <summary>Closes gracefully and stops a connection started with <see cref="Start"/> (no reconnect).</summary>
    public async Task<bool> StopAsync()
    {
        if (!IsRunning) return false;
        _stopping = true;
        try { await CloseAsync("Client stop", CancellationToken.None); }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException) { /* stopping anyway */ }
        await _runCts!.CancelAsync();
        try { await _runTask!; } catch (OperationCanceledException) { }
        return true;
    }

    /// <summary>Quit: closes gracefully and ends <see cref="RunAsync"/> after this socket (no reconnect).</summary>
    public Task QuitAsync(string reason)
    {
        _stopping = true;
        return CloseAsync(reason, CancellationToken.None);
    }

    // Set by quit/stop: RunAsync ends after the current socket instead of reconnecting.
    private volatile bool _stopping;

    /// <summary>Gracefully closes the WebSocket (status 1000) if it is open.</summary>
    public async Task CloseAsync(string reason, CancellationToken ct)
    {
        var ws = _ws;
        if (ws is not { State: WebSocketState.Open }) return;

        await BeforeCloseAsync(ct);
        _closeSentByClient = true;
        recorder.RecordControl(LogPrefix, "ws.close-sent", _wsSession,
            new { status = (int)WebSocketCloseStatus.NormalClosure, statusName = nameof(WebSocketCloseStatus.NormalClosure), reason });
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, reason, ct);
    }

    // -------------------------------------------------------------------------
    // Connection-flow control (driven by the 'conn' command)
    // -------------------------------------------------------------------------

    /// <summary>
    /// close   — graceful close (1000); the client reconnects immediately (new wsSession).
    /// abort   — drop the socket without a close handshake (simulates a network failure); reconnect after back-off.
    /// hold    — graceful close and stay disconnected until 'resume'.
    /// resume  — allow reconnecting after 'hold'.
    /// refresh [bad|skip] — send a fresh token now; 'bad' sends an invalid token; 'skip' skips the next automatic refresh.
    /// refresh same — send a token-refresh frame with the current token, without an SSO request (R-34).
    /// refresh burst &lt;n&gt; &lt;intervalMs&gt; [same] — n refreshes in the background, intervalMs apart (R-34).
    /// slow &lt;ms&gt; — wait this long before reading each frame (0 = off), so the server's send queue fills.
    /// pause &lt;s&gt; — stop reading for this many seconds, once.
    /// rcvbuf &lt;bytes&gt; — fixed TCP receive buffer from the next connection (0 = OS default).
    /// deflate on|off — offer permessage-deflate from the next connection.
    /// silence on|off | silence reconnect on|off — silence check switch (R-33).
    /// resub on|off|now|show — automatic resubscribe after a reconnect (R-31; pmd, pmd2, stomp).
    /// session keep|new|show — reuse the current wsSession id on the next connect, once (R-41; pmd, pmd2, trd).
    /// cut on|off — drop this connection's TCP flow silently with tools/blackhole.sh (R-44, Linux, Blackhole:Script).
    /// drop — abandon the socket locally without a close handshake (like abort; with the cut on the server sees nothing).
    /// backoff [max=&lt;ms&gt; attempts=&lt;n&gt; initial=&lt;ms&gt; reset=&lt;ms&gt; jitter=&lt;pct&gt; throttled=&lt;ms&gt; loginonce=&lt;ms&gt;] — show / change the reconnect back-off (R-32).
    /// </summary>
    public async Task<string> ControlAsync(string action, string[] args, CancellationToken ct)
    {
        recorder.RecordControl(LogPrefix, "client.action", _wsSession, new { action, args });

        switch (action)
        {
            case "close":
                await CloseAsync("Client requested close", ct);
                return "closing (will reconnect)";

            case "abort":
                var ws = _ws ?? throw new InvalidOperationException("Not connected.");
                _endReason = "abort";
                ws.Abort();
                return "aborted (will reconnect after back-off)";

            case "hold":
                if (_held) return "already held";
                _resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _held = true;
                await CloseAsync("Client hold", ct);
                return "closing and holding (use 'resume')";

            case "resume":
                if (!_held) return "not held";
                _held = false;
                _givenUp = false;
                _failures = 0; // resume resets the attempt counter and the delay
                _resumed.TrySetResult();
                return "resuming";

            case "refresh":
                switch (args.FirstOrDefault()?.ToLowerInvariant())
                {
                    case null:
                    {
                        var token = await AcquireTokenAsync("manual-refresh", ct);
                        if (!await SendTokenRefreshAsync(token, ct)) return "not connected";
                        SetCurrentToken(token);
                        return "token refresh sent";
                    }
                    case "bad":
                    {
                        // JWT-shaped but invalid. Recorded as <redacted> like any token.
                        var bad = $"invalid.{Convert.ToBase64String(Guid.NewGuid().ToByteArray()).TrimEnd('=')}.invalid";
                        recorder.RecordControl(LogPrefix, "token.bad-refresh", _wsSession, new { length = bad.Length });
                        return await SendTokenRefreshAsync(bad, ct) ? "invalid token refresh sent" : "not connected";
                    }
                    case "skip":
                        _skipNextRefresh = true;
                        return "the next automatic refresh will be skipped (token.refresh-skipped, then token.expired at validTo)";
                    case "same":
                        return await RefreshSameAsync(ct) ? "token refresh sent with the current token (no SSO request)" : "not connected";
                    case "burst":
                        return StartRefreshBurst(args[1..]);
                    default:
                        throw new ArgumentException("Usage: conn <pmd|trd|pmd2|stomp> refresh [bad|skip|same|burst <n> <intervalMs> [same]]");
                }

            case "slow":
                if (args.Length != 1 || !int.TryParse(args[0], out var slowMs) || slowMs < 0)
                    throw new ArgumentException("Usage: conn <pmd|trd|pmd2|stomp> slow <ms-per-frame> (0 = off)");
                _slowMs = slowMs;
                return slowMs == 0 ? "read throttling off" : $"reading at most one frame every {slowMs} ms";

            case "pause":
                if (args.Length != 1 || !double.TryParse(args[0], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var seconds) || seconds <= 0)
                    throw new ArgumentException("Usage: conn <pmd|trd|pmd2|stomp> pause <seconds>");
                Interlocked.Exchange(ref _pauseUntilTicks, DateTime.UtcNow.AddSeconds(seconds).Ticks);
                return $"not reading for {seconds:0.###} s (takes effect before the next frame)";

            case "rcvbuf":
                if (args.Length != 1 || !int.TryParse(args[0], out var rcvbuf) || rcvbuf < 0)
                    throw new ArgumentException("Usage: conn <pmd|trd|pmd2|stomp> rcvbuf <bytes> (0 = OS default)");
                _receiveBufferBytes = rcvbuf;
                return (rcvbuf == 0 ? "TCP receive buffer: OS default" : $"TCP receive buffer: {rcvbuf:N0} bytes") +
                       " from the next connection (conn … close to reconnect now)";

            case "deflate":
                _deflate = args.FirstOrDefault()?.ToLowerInvariant() switch
                {
                    "on" => true,
                    "off" => false,
                    _ => throw new ArgumentException("Usage: conn <pmd|trd|pmd2|stomp> deflate on|off"),
                };
                return $"permessage-deflate {(_deflate.Value ? "on" : "off")} from the next connection (conn … close to reconnect now)";

            case "resub":
                return await ResubControlAsync(args, ct);

            case "silence":
                return SilenceControl(args);

            case "session":
                return SessionControl(args);

            case "abortexisting":
                return AbortExistingControl(args);

            case "cut":
                return await CutAsync(args, ct);

            case "drop":
            {
                var socket = _ws ?? throw new InvalidOperationException("Not connected.");
                var cut = _cutFlow is { } flow && flow.WsSession == _wsSession;
                recorder.RecordControl(LogPrefix, "ws.drop", _wsSession,
                    new { conn = LogPrefix, wsSession = _wsSession, local = _localEndPoint, remote = _remoteEndPoint, cut });
                _endReason = "drop";
                socket.Abort();
                return $"dropped without a close handshake{(cut ? " (flow cut: the server sees nothing)" : "")}; will reconnect after back-off";
            }

            case "backoff":
            {
                if (args.Length > 0) _backoff.Apply(args);
                var o = _backoff;
                return $"backoff initial={o.InitialDelayMs} max={o.MaxDelayMs} reset={o.ResetAfterMs} attempts={o.MaxAttempts} jitter={o.JitterPercent} " +
                       $"throttled={o.ThrottledDelayMs} loginonce={o.LoginOnceDelayMs} | attempt={_failures} nextDelayMs={o.BaseDelayMs(_failures + 1, out _)} givenUp={_givenUp}" +
                       (args.Length > 0 ? " (applies from the next wait)" : "");
            }

            default:
                throw new ArgumentException($"Unknown action '{action}'. Use close|abort|hold|resume|refresh|slow|pause|rcvbuf|deflate|backoff|resub|silence|session|abortexisting|cut|drop.");
        }
    }

    // -------------------------------------------------------------------------
    // Session-id reuse (R-41)
    // -------------------------------------------------------------------------

    private string SessionControl(string[] args)
    {
        if (!SupportsSessionReuse)
            throw new ArgumentException($"session is not supported on {LogPrefix.ToLowerInvariant()} (pmd, pmd2 and trd only).");
        switch (args.FirstOrDefault()?.ToLowerInvariant())
        {
            case "keep":
                if (_wsSession is null) throw new InvalidOperationException("No session id yet (never connected).");
                _reuseSessionNext = true;
                return $"the next connect reuses session id {_wsSession} (once)";
            case "new":
                _reuseSessionNext = false;
                return "the next connect uses a new session id";
            case "show":
                return $"session id {_wsSession ?? "(none)"}; next connect: {(_reuseSessionNext ? "reuse it" : "new id")}; local {_localEndPoint ?? "-"} remote {_remoteEndPoint ?? "-"}";
            default:
                throw new ArgumentException("Usage: conn <pmd|trd|pmd2> session keep|new|show");
        }
    }

    // -------------------------------------------------------------------------
    // abortExisting (R-54)
    // -------------------------------------------------------------------------

    /// <summary>on|off: abortExisting=true on reconnects (overrides the setting); once: on the next connect only; show.</summary>
    private string AbortExistingControl(string[] args)
    {
        if (!SupportsAbortExisting)
            throw new ArgumentException($"abortexisting is not supported on {LogPrefix.ToLowerInvariant()} (pmd, pmd2 and trd only).");
        switch (args.FirstOrDefault()?.ToLowerInvariant())
        {
            case "on":
                _abortExistingMode = true;
                return "abortExisting=true on every reconnect";
            case "off":
                _abortExistingMode = false;
                _abortExistingOnce = false;
                return "abortExisting off";
            case "once":
                _abortExistingOnce = true;
                return "abortExisting=true on the next connect only (reconnect or not)";
            case "show":
                return $"abortExisting on reconnects: {(_abortExistingMode ?? DefaultAbortExisting ? "on" : "off")}" +
                       $"{(_abortExistingMode is null ? " (setting)" : "")}; next connect only: {(_abortExistingOnce ? "yes" : "no")}";
            default:
                throw new ArgumentException("Usage: conn <pmd|trd|pmd2> abortexisting on|off|once|show");
        }
    }

    /// <summary>Whether this connect carries abortExisting=true, and why ("once" | "on" | "setting"); consumes "once".</summary>
    private (bool On, string? Mode) ResolveAbortExisting(bool isReconnect)
    {
        if (!SupportsAbortExisting) return (false, null);
        if (_abortExistingOnce)
        {
            _abortExistingOnce = false;
            return (true, "once");
        }
        if (!isReconnect || !(_abortExistingMode ?? DefaultAbortExisting)) return (false, null);
        var mode = _abortExistingMode is null ? "setting" : "on";
        return (true, mode);
    }

    // -------------------------------------------------------------------------
    // Silent cut of one flow (R-44)
    // -------------------------------------------------------------------------

    private async Task<string> CutAsync(string[] args, CancellationToken ct)
    {
        var state = args.FirstOrDefault()?.ToLowerInvariant();
        if (args.Length != 1 || state is not ("on" or "off"))
            throw new ArgumentException("Usage: conn <pmd|trd|pmd2|stomp> cut on|off");
        var script = Blackhole?.Script;
        if (string.IsNullOrWhiteSpace(script))
            throw new InvalidOperationException("conn … cut is disabled: set BinaryApi:Blackhole:Script (see docs/commands.md and docs/operations.md, R-44).");

        string local, remote;
        string? session;
        if (state == "on")
        {
            if (!IsConnected || _localEndPoint is null || _remoteEndPoint is null) throw new InvalidOperationException("Not connected.");
            (local, remote, session) = (_localEndPoint, _remoteEndPoint, _wsSession);
        }
        else if (_cutFlow is { } flow)
        {
            (local, remote, session) = flow;
        }
        else
        {
            if (_localEndPoint is null || _remoteEndPoint is null) throw new InvalidOperationException("No flow to uncut.");
            (local, remote, session) = (_localEndPoint, _remoteEndPoint, _wsSession);
        }

        var (exit, output) = await BlackholeRunner.RunAsync(Blackhole!, [state, local, remote], l => Log("CUT", l), ct);
        recorder.RecordControl(LogPrefix, "net.cut", session,
            new { conn = LogPrefix, wsSession = session, local, remote, state, exit, output });
        if (exit != 0) throw new InvalidOperationException($"blackhole.sh {state} failed (exit {exit}): {output}");
        _cutFlow = state == "on" ? (local, remote, session) : null;
        return $"cut {state}: {local} <-> {remote} (wsSession {session}){(Blackhole!.DryRun ? " [dry-run]" : "")}";
    }

    /// <summary>
    /// <c>net cut</c> (R-53) cut or uncut this connection's flow together with others: remembers the flow like
    /// <c>conn … cut</c>, so <c>conn … drop</c> reports <c>cut: true</c> and <c>conn … cut off</c> removes it.
    /// </summary>
    internal void NoteCut(string local, string remote, string? session, bool on) =>
        _cutFlow = on ? (local, remote, session) : null;

    /// <summary>The flow <c>cut on</c> / <c>net cut on</c> was applied to, if any.</summary>
    internal (string Local, string Remote, string? WsSession)? CutFlow => _cutFlow;

    /// <summary><c>ip:port</c>; an IPv4-mapped IPv6 address is written as IPv4.</summary>
    private static string? FormatEndPoint(EndPoint? endPoint) => endPoint switch
    {
        IPEndPoint ip when ip.Address.IsIPv4MappedToIPv6 => new IPEndPoint(ip.Address.MapToIPv4(), ip.Port).ToString(),
        IPEndPoint ip => ip.ToString(),
        null => null,
        var other => other.ToString(),
    };

    // -------------------------------------------------------------------------
    // Refresh with the same token and refresh burst (R-34)
    // -------------------------------------------------------------------------

    /// <summary>Sends a token-refresh frame with the current token. No SSO request. False when not connected.</summary>
    private async Task<bool> RefreshSameAsync(CancellationToken ct)
    {
        var token = _currentToken;
        if (token is null || !IsConnected) return false;
        var validTo = new JwtSecurityTokenHandler().ReadJwtToken(token).ValidTo;
        if (!await SendTokenRefreshAsync(token, ct)) return false;
        recorder.RecordControl(LogPrefix, "token.same-refresh", _wsSession, new { conn = LogPrefix, wsSession = _wsSession, validTo });
        return true;
    }

    private string StartRefreshBurst(string[] args)
    {
        const string usage = "Usage: conn <pmd|trd|pmd2|stomp> refresh burst <n 1-50> <intervalMs 0-60000> [same]";
        if (args.Length is < 2 or > 3 || !int.TryParse(args[0], out var n) || !int.TryParse(args[1], out var intervalMs)
            || n is < 1 or > 50 || intervalMs is < 0 or > 60000
            || (args.Length == 3 && !args[2].Equals("same", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException(usage);
        var same = args.Length == 3;

        if (!IsConnected) throw new InvalidOperationException("Not connected.");
        if (Interlocked.CompareExchange(ref _burstRunning, 1, 0) != 0)
            throw new InvalidOperationException("A refresh burst is already running on this connection; wait for token.burst-end.");

        _ = Task.Run(() => RunRefreshBurstAsync(n, intervalMs, same), CancellationToken.None);
        return $"burst started: {n} refresh(es), {intervalMs} ms apart, {(same ? "same token" : "new token each")} (token.burst-end when done)";
    }

    private async Task RunRefreshBurstAsync(int n, int intervalMs, bool same)
    {
        var sw = Stopwatch.StartNew();
        var errors = new List<string>();
        int sent = 0, ssoRequests = 0;
        var session = _wsSession; // the burst belongs to this socket; a reconnect ends it
        recorder.RecordControl(LogPrefix, "token.burst-start", _wsSession,
            new { conn = LogPrefix, n, intervalMs, mode = same ? "same" : "new-token" });

        try
        {
            for (var i = 0; i < n; i++)
            {
                if (i > 0 && intervalMs > 0) await Task.Delay(intervalMs);
                if (!IsConnected || _wsSession != session)
                {
                    errors.Add("socket closed");
                    break;
                }

                try
                {
                    if (same)
                    {
                        if (!await RefreshSameAsync(CancellationToken.None)) { errors.Add("socket closed"); break; }
                    }
                    else
                    {
                        ssoRequests++;
                        var token = await AcquireTokenAsync("manual-refresh", CancellationToken.None);
                        if (!await SendTokenRefreshAsync(token, CancellationToken.None)) { errors.Add("socket closed"); break; }
                        SetCurrentToken(token);
                    }
                    sent++;
                }
                catch (Exception ex)
                {
                    errors.Add(ex.Message);
                    break;
                }
            }
        }
        finally
        {
            recorder.RecordControl(LogPrefix, "token.burst-end", _wsSession,
                new { conn = LogPrefix, sent, ssoRequests, durationMs = sw.ElapsedMilliseconds, errors });
            Log("TOKEN", $"Refresh burst finished: sent {sent}/{n}, {ssoRequests} SSO request(s), {sw.ElapsedMilliseconds} ms{(errors.Count > 0 ? ", errors: " + string.Join("; ", errors) : "")}");
            Volatile.Write(ref _burstRunning, 0);
        }
    }

    // -------------------------------------------------------------------------
    // Silence check (R-33)
    // -------------------------------------------------------------------------

    /// <summary>Silence threshold before the <c>connected</c> frame is known: 30 s × multiplier (STOMP: StompSilenceMs).</summary>
    protected virtual long DefaultSilenceThresholdMs => (long)(30000 * _silenceDefaults.Multiplier);

    /// <summary>Whether <c>check.silence</c> events are recorded (record-only).</summary>
    public bool SilenceEnabled => _silenceEnabled ?? _silenceDefaults.Enabled;

    /// <summary>Whether a detected silence aborts the socket and reconnects.</summary>
    public bool SilenceReconnect => _silenceReconnect ?? _silenceDefaults.Reconnect;

    /// <summary>Silence episodes in the current WebSocket session and since start, for <c>checks</c>.</summary>
    public (int Session, int Total) SilenceEpisodes => (_silenceSessionEpisodes, _silenceTotalEpisodes);

    /// <summary>The server's <c>connected</c> (PMD, PMD2, TRD): threshold = multiplier × its heartbeat interval; starts the clock.</summary>
    protected void ArmSilenceFromHeartbeat(int heartbeatIntervalMs) =>
        ArmSilence((long)((heartbeatIntervalMs > 0 ? heartbeatIntervalMs : 30000) * _silenceDefaults.Multiplier));

    /// <summary>Starts the silence clock for this session with a fixed threshold.</summary>
    protected void ArmSilence(long thresholdMs)
    {
        _silenceThresholdMs = thresholdMs;
        Interlocked.Exchange(ref _lastInboundTicks, DateTime.UtcNow.Ticks);
        _silenceArmed = true;
    }

    private long SilenceThresholdMs => _silenceThresholdMs >= 0 ? _silenceThresholdMs : DefaultSilenceThresholdMs;

    private object SilenceStatus()
    {
        var last = Interlocked.Read(ref _lastInboundTicks);
        return new
        {
            enabled = SilenceEnabled,
            thresholdMs = SilenceThresholdMs,
            reconnect = SilenceReconnect,
            openEpisode = _silenceOpen,
            lastInboundAgoMs = _silenceArmed && last > 0 ? (long?)((DateTime.UtcNow.Ticks - last) / TimeSpan.TicksPerMillisecond) : null,
        };
    }

    private string SilenceControl(string[] args)
    {
        const string usage = "Usage: conn <pmd|trd|pmd2|stomp> silence on|off | silence reconnect on|off";
        static bool OnOff(string? v) => v?.ToLowerInvariant() switch
        {
            "on" => true,
            "off" => false,
            _ => throw new ArgumentException(usage),
        };

        if (args.Length == 2 && args[0].Equals("reconnect", StringComparison.OrdinalIgnoreCase))
        {
            _silenceReconnect = OnOff(args[1]);
            return $"silence reconnect {(SilenceReconnect ? "on" : "off")}";
        }
        if (args.Length == 1)
        {
            _silenceEnabled = OnOff(args[0]);
            return $"silence check {(SilenceEnabled ? "on" : "off")} (record-only)";
        }
        throw new ArgumentException(usage);
    }

    /// <summary>True while the operator is making a gap on purpose: not connected, held, paused or slowed.</summary>
    private bool SilenceSuppressed() =>
        !IsConnected || _held || Interlocked.Read(ref _pauseUntilTicks) > DateTime.UtcNow.Ticks || _slowMs > 0;

    private async Task SilenceLoopAsync(ClientWebSocket ws, string sessionId, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (!_silenceArmed || !SilenceEnabled) continue;

                if (SilenceSuppressed())
                {
                    // The gap is the operator's: restart the clock when the condition ends.
                    if (!_silenceOpen) Interlocked.Exchange(ref _lastInboundTicks, DateTime.UtcNow.Ticks);
                    continue;
                }

                if (_silenceOpen) continue;
                var silentMs = (DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastInboundTicks)) / TimeSpan.TicksPerMillisecond;
                var threshold = SilenceThresholdMs;
                if (silentMs < threshold) continue;

                _silenceOpen = true;
                _silenceSessionEpisodes++;
                _silenceTotalEpisodes++;
                LogError("SILENCE", $"nothing received for {silentMs / 1000.0:0.#}s (threshold {threshold / 1000.0:0.#}s)");
                recorder.RecordControl(LogPrefix, "check.silence", sessionId, new
                {
                    conn = LogPrefix,
                    wsSession = sessionId,
                    silentForMs = silentMs,
                    thresholdMs = threshold,
                    lastFrameSeq = _lastFrameSeq,
                    lastFrameType = _lastFrameType,
                });

                if (SilenceReconnect)
                {
                    recorder.RecordControl(LogPrefix, "reconnect.silence", sessionId,
                        new { conn = LogPrefix, wsSession = sessionId, silentForMs = silentMs });
                    _endReason = "silence";
                    ws.Abort();
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void EndSilenceEpisode(long previousTicks, long receivedTicks)
    {
        if (!_silenceOpen) return;
        _silenceOpen = false;
        recorder.RecordControl(LogPrefix, "check.silence-ended", _wsSession, new
        {
            conn = LogPrefix,
            wsSession = _wsSession,
            silentForMs = (receivedTicks - previousTicks) / TimeSpan.TicksPerMillisecond,
            firstFrameSeq = _lastFrameSeq,
        });
    }

    // -------------------------------------------------------------------------
    // Automatic resubscribe (R-31)
    // -------------------------------------------------------------------------

    /// <summary>True for connections that keep a desired subscription set (PMD, PMD2, STOMP).</summary>
    protected virtual bool SupportsResubscribe => false;

    /// <summary>Configured default of the automatic resubscribe switch (off).</summary>
    protected virtual bool DefaultAutoResubscribe => false;

    /// <summary>The desired subscription set as readable items, in send order.</summary>
    protected virtual IReadOnlyList<string> DesiredItems() => [];

    /// <summary>Called right before the event is recorded; returns extra event fields (STOMP: the old → new id map).</summary>
    protected virtual IDictionary<string, object?>? PrepareResubscribe() => null;

    /// <summary>Sends the desired set as subscribe frames marked <c>auto</c>, in the documented order.</summary>
    protected virtual Task SendDesiredAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>Whether the next <c>connected</c> of a reconnect resubscribes (<c>conn … resub on|off</c>).</summary>
    public bool AutoResubscribe => _autoResubscribe ?? DefaultAutoResubscribe;

    /// <summary>
    /// Derived classes call this when the server's <c>connected</c> (STOMP <c>CONNECTED</c>) arrives. On every session
    /// after the first of this process it resubscribes, or records what was not resubscribed.
    /// </summary>
    protected async Task HandleConnectedAsync(CancellationToken ct)
    {
        NoteAccepted();
        await ResubscribeOnReconnectAsync(ct);

        // P4: startup commands, after the resubscribe, off the receive loop (a command waits for this loop's frames).
        if (Startup is { } startup)
        {
            var wsSession = _wsSession;
            _ = Task.Run(async () =>
            {
                try { await startup.OnConnectedAsync(wsSession, ct); }
                catch (Exception ex) { LogError("STARTUP", $"startup commands failed: {ex.Message}"); }
            }, CancellationToken.None);
        }
    }

    /// <summary>P4: this connection's startup lines (see <see cref="StartupRunner"/>). Set only on PMD and STOMP, and only when configured.</summary>
    public StartupRunner? Startup { get; set; }

    private async Task ResubscribeOnReconnectAsync(CancellationToken ct)
    {
        var resumed = _resumedPending;
        _resumedPending = false;
        if (!SupportsResubscribe || _sessionCount <= 1) return;

        var items = DesiredItems();
        if (items.Count == 0) return;

        if (!AutoResubscribe)
        {
            recorder.RecordControl(LogPrefix, "resubscribe.skipped", _wsSession, new { conn = LogPrefix, wsSession = _wsSession, items });
            return;
        }

        await ResubscribeAsync(resumed ? "resume" : "reconnect", ct);
    }

    private async Task<int> ResubscribeAsync(string trigger, CancellationToken ct)
    {
        var items = DesiredItems();
        if (items.Count == 0) return 0;

        var data = new Dictionary<string, object?>
        {
            ["conn"] = LogPrefix,
            ["wsSession"] = _wsSession,
            ["previousWsSession"] = _previousOpenedSession,
            ["items"] = items,
            ["trigger"] = trigger,
        };
        if (PrepareResubscribe() is { } extra)
            foreach (var (k, v) in extra) data[k] = v;

        recorder.RecordControl(LogPrefix, "resubscribe.auto", _wsSession, data);
        Log("RESUB", recorder.Redactor.Scrub($"{trigger}: {string.Join(", ", items)}"));
        await SendDesiredAsync(ct);
        return items.Count;
    }

    private async Task<string> ResubControlAsync(string[] args, CancellationToken ct)
    {
        if (!SupportsResubscribe)
            throw new ArgumentException($"resub is not supported on {LogPrefix.ToLowerInvariant()} (pmd, pmd2 and stomp only).");

        switch (args.FirstOrDefault()?.ToLowerInvariant())
        {
            case "on":
                _autoResubscribe = true;
                return "auto resubscribe on (from the next 'connected' of a reconnect)";
            case "off":
                _autoResubscribe = false;
                return "auto resubscribe off";
            case "now":
            {
                if (!IsConnected) return "not connected";
                var n = await ResubscribeAsync("manual", ct);
                return n == 0
                    ? "nothing to send (the desired set is empty)"
                    : $"sent {n} item(s); a live session answers 'already exists' for subscriptions that are still active";
            }
            case "show":
                return recorder.Redactor.Scrub($"auto resubscribe {(AutoResubscribe ? "on" : "off")}; desired: [{string.Join(", ", DesiredItems())}]");
            default:
                throw new ArgumentException($"Usage: conn <pmd|pmd2|stomp> resub on|off|now|show");
        }
    }

    // -------------------------------------------------------------------------
    // Raw injection (R-09)
    // -------------------------------------------------------------------------

    /// <summary>
    /// <c>json</c> &lt;ClientFrame as protobuf JSON&gt; | <c>b64</c> &lt;base64 bytes&gt; | <c>text</c> &lt;text frame&gt; |
    /// <c>size</c> &lt;n&gt; (a heartbeat frame padded with unknown field 999 to about n bytes).
    /// </summary>
    public async Task<string> InjectAsync(string mode, string argument, CancellationToken ct)
    {
        byte[] bytes;
        var type = WebSocketMessageType.Binary;
        switch (mode)
        {
            case "json":
            {
                var descriptor = ClientFrameDescriptor ?? throw new ArgumentException($"{LogPrefix} has no protobuf ClientFrame; use text.");
                bytes = JsonParser.Default.Parse(argument, descriptor).ToByteArray();
                break;
            }
            case "b64":
                // Empty argument (or "") = an empty binary frame (R-24).
                bytes = Convert.FromBase64String(argument);
                break;
            case "text":
                bytes = System.Text.Encoding.UTF8.GetBytes(argument);
                type = WebSocketMessageType.Text;
                break;
            case "size":
                if (!int.TryParse(argument, out var size) || size < 16)
                    throw new ArgumentException("Usage: send <conn> size <bytes, at least 16>");
                bytes = PaddedFrame(size);
                break;
            default:
                throw new ArgumentException("Usage: send <pmd|trd|pmd2|stomp> <json|b64|text|size> <argument>");
        }

        return await SendRawAsync(bytes, type, ct) ? $"sent {bytes.Length:N0} bytes ({type})" : "not connected";
    }

    /// <summary>Padding n with 2 (heartbeat) + 2 (tag 999) + varint length of n + n == total (R-28).</summary>
    private static int PaddingLength(int total)
    {
        for (var lenBytes = 1; lenBytes <= 5; lenBytes++)
        {
            var n = total - 4 - lenBytes;
            if (n >= 0 && CodedOutputStream.ComputeLengthSize(n) == lenBytes) return n;
        }
        throw new ArgumentException($"Cannot build a frame of exactly {total} bytes.");
    }

    /// <summary>An empty heartbeat ClientFrame plus unknown field 999 (length-delimited), exactly <paramref name="size"/> bytes.</summary>
    private byte[] PaddedFrame(int size)
    {
        var heartbeat = ClientFrameDescriptor?.FindFieldByName("heartbeat")
            ?? throw new ArgumentException($"{LogPrefix} has no protobuf ClientFrame.");
        using var ms = new MemoryStream();
        var output = new CodedOutputStream(ms);
        output.WriteTag(heartbeat.FieldNumber, WireFormat.WireType.LengthDelimited);
        output.WriteLength(0);
        output.WriteTag(999, WireFormat.WireType.LengthDelimited);
        output.WriteBytes(ByteString.CopyFrom(Enumerable.Repeat((byte)'x', PaddingLength(size)).ToArray()));
        output.Flush();
        return ms.ToArray();
    }

    /// <summary>
    /// Sends bytes as-is. Recorded as a parsed <c>out</c> frame with <c>injected: true</c> when they parse as this
    /// endpoint's ClientFrame, otherwise as a <c>ws.injected</c> ctl event with the bytes.
    /// </summary>
    public async Task<bool> SendRawAsync(byte[] bytes, WebSocketMessageType type, CancellationToken ct)
    {
        if (!await SendBytesAsync(bytes, type, ct)) return false;

        IMessage? parsed = null;
        var descriptor = ClientFrameDescriptor;
        if (type == WebSocketMessageType.Binary && descriptor is not null && bytes.Length > 0) // R-27: 0 bytes = ws.injected
        {
            try { parsed = descriptor.Parser.ParseFrom(bytes); }
            catch (InvalidProtocolBufferException) { }
        }

        if (parsed is not null)
        {
            var unknown = descriptor!.Parser.WithDiscardUnknownFields(true).ParseFrom(bytes).CalculateSize() != parsed.CalculateSize();
            recorder.Record(LogPrefix, "out", parsed, new FrameMeta(bytes, 1, _wsSession, unknown, Injected: true));
        }
        else
        {
            var evt = recorder.RecordControl(LogPrefix, "ws.injected", _wsSession, new
            {
                messageType = type.ToString(),
                bytes = bytes.Length,
                text = type == WebSocketMessageType.Text ? System.Text.Encoding.UTF8.GetString(bytes) : null,
                raw = type == WebSocketMessageType.Binary ? Convert.ToBase64String(bytes) : null,
            });
            CommandCapture.Current?.AddSent(new SentFrame(evt.Seq, LogPrefix, "ws.injected", null));
        }
        return true;
    }

    // -------------------------------------------------------------------------
    // Sending
    // -------------------------------------------------------------------------

    /// <summary>
    /// Serialises and sends a protobuf frame. Returns false (and logs) when not connected.
    /// </summary>
    protected async Task<bool> SendAsync(IMessage frame, CancellationToken ct, bool auto = false)
    {
        var bytes = frame.ToByteArray();
        if (!await SendBytesAsync(bytes, WebSocketMessageType.Binary, ct)) return false;
        recorder.Record(LogPrefix, "out", frame, new FrameMeta(bytes, 1, _wsSession, Auto: auto));
        return true;
    }

    /// <summary>Sends one WebSocket message without recording it. Returns false (and logs) when not connected.</summary>
    protected async Task<bool> SendBytesAsync(byte[] bytes, WebSocketMessageType type, CancellationToken ct)
    {
        var ws = _ws;
        if (ws is not { State: WebSocketState.Open })
        {
            LogError("SEND", "Not connected — frame dropped.");
            return false;
        }

        // ClientWebSocket allows only one outstanding send; console, control API and heartbeat loops share it.
        await _sendLock.WaitAsync(ct);
        try
        {
            // The out frame is recorded after the send completes; for a large frame the server may already have
            // answered (or closed) by then, so mark the start too (R-25: close seq 19232 < out frame seq 19233).
            if (bytes.Length >= LargeSendBytes)
                recorder.RecordControl(LogPrefix, "send.start", _wsSession, new { bytes = bytes.Length, messageType = type.ToString() });
            await ws.SendAsync(bytes, type, endOfMessage: true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
        return true;
    }

    // -------------------------------------------------------------------------
    // SSO
    // -------------------------------------------------------------------------

    /// <summary>Fetches a token and records its metadata and decoded JWT claims (never the token itself).</summary>
    private async Task<string> AcquireTokenAsync(string reason, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        recorder.RecordControl(LogPrefix, "sso.request", _wsSession, new { reason });
        try
        {
            var token = await ssoClient.GetToken(ct);
            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token.AccessToken);

            recorder.RecordControl(LogPrefix, "sso.token", _wsSession, new
            {
                reason,
                durationMs = sw.ElapsedMilliseconds,
                httpStatus = token.HttpStatus,
                tokenType = token.TokenType,
                expiresIn = token.ExpiresIn,
                scope = token.Scope,
                validFrom = jwt.ValidFrom,
                validTo = jwt.ValidTo,
                header = jwt.Header.ToDictionary(h => h.Key, h => h.Value?.ToString()),
                claims = jwt.Claims.GroupBy(c => c.Type).ToDictionary(
                    g => g.Key, g => g.Count() == 1 ? (object)g.First().Value : g.Select(c => c.Value).ToArray()),
            });

            return token.AccessToken;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            recorder.RecordControl(LogPrefix, "sso.error", _wsSession,
                new { reason, durationMs = sw.ElapsedMilliseconds, error = DescribeException(ex) });
            throw;
        }
    }

    // -------------------------------------------------------------------------
    // Connection loop
    // -------------------------------------------------------------------------

    /// <returns>How long the WebSocket was open.</returns>
    private async Task<TimeSpan> ConnectAndRunAsync(string token, CancellationToken ct)
    {
        var reuse = _reuseSessionNext && _wsSession is not null && SupportsSessionReuse;
        _reuseSessionNext = false;
        var sessionId = reuse ? _wsSession! : Guid.NewGuid().ToString("N");
        if (reuse)
        {
            Log("SESSION", $"reusing session id {sessionId}");
            recorder.RecordControl(LogPrefix, "session.reuse", sessionId, new { conn = LogPrefix, wsSession = sessionId });
        }
        var isReconnect = _attempt > 0;
        var (abortExisting, abortMode) = ResolveAbortExisting(isReconnect);
        AbortExistingNow = abortExisting;
        if (abortExisting)
        {
            Log("SESSION", $"abortExisting=true on this connect ({abortMode})");
            recorder.RecordControl(LogPrefix, "session.abort-existing", sessionId, new { conn = LogPrefix, wsSession = sessionId, mode = abortMode });
        }
        var uri = BuildUri(sessionId, isReconnect);
        _attempt++;
        _wsSession = sessionId;
        _closeSentByClient = false;
        _currentToken = token;

        using var webSocket = new ClientWebSocket();
        webSocket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        webSocket.Options.CollectHttpResponseDetails = true; // keep handshake status + headers, also on failure

        // Enable permessage-deflate compression as recommended by the spec (can be switched off for slow-consumer tests).
        var deflate = Deflate ? new WebSocketDeflateOptions() : null;
        webSocket.Options.DangerousDeflateOptions = deflate;

        // Our own socket (R-41): its endpoints are recorded, and a fixed SO_RCVBUF must be set before connecting (the TCP
        // window scale is negotiated then). rcvbuf 0 leaves the OS default (auto-tuning).
        var receiveBufferBytes = ReceiveBufferBytes;
        int? effectiveReceiveBuffer = null;
        string? localEndPoint = null, remoteEndPoint = null;
        using var invoker = new HttpMessageInvoker(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.Zero, // as ClientWebSocket's own handler
            ConnectCallback = async (context, token) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                if (receiveBufferBytes > 0) socket.ReceiveBufferSize = receiveBufferBytes;
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, token);
                    if (receiveBufferBytes > 0) effectiveReceiveBuffer = socket.ReceiveBufferSize;
                    localEndPoint = FormatEndPoint(socket.LocalEndPoint);
                    remoteEndPoint = FormatEndPoint(socket.RemoteEndPoint);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        });

        Log("CONNECT", uri.ToString());
        recorder.RecordControl(LogPrefix, "ws.connecting", sessionId, new
        {
            attempt = _attempt,
            isReconnect,
            url = uri.ToString(),
            requestHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer <redacted>" },
            deflate = deflate is null ? null : new
            {
                deflate.ClientMaxWindowBits, deflate.ClientContextTakeover,
                deflate.ServerMaxWindowBits, deflate.ServerContextTakeover,
            },
            receiveBufferBytes = receiveBufferBytes > 0 ? receiveBufferBytes : (int?)null,
            keepAliveIntervalMs = (long)webSocket.Options.KeepAliveInterval.TotalMilliseconds,
        });

        var sw = Stopwatch.StartNew();
        try
        {
            await webSocket.ConnectAsync(uri, invoker, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            recorder.RecordControl(LogPrefix, "ws.handshake-failed", sessionId, new
            {
                durationMs = sw.ElapsedMilliseconds,
                httpStatus = (int)webSocket.HttpStatusCode,
                responseHeaders = webSocket.HttpResponseHeaders,
                error = DescribeException(ex),
            });
            _endReason ??= "handshake-failed";
            _lastServerText = ex.Message + " " + ex.InnerException?.Message;
            throw;
        }

        _ws = webSocket;
        _localEndPoint = localEndPoint;
        _remoteEndPoint = remoteEndPoint;
        _silenceArmed = false;
        _silenceOpen = false;
        _silenceSessionEpisodes = 0;
        _sessionCount++;
        _previousOpenedSession = _lastOpenedSession;
        _lastOpenedSession = sessionId;
        Log("CONNECT", "WebSocket open");
        recorder.RecordControl(LogPrefix, "ws.open", sessionId, new
        {
            durationMs = sw.ElapsedMilliseconds,
            httpStatus = (int)webSocket.HttpStatusCode,
            responseHeaders = webSocket.HttpResponseHeaders,
            subProtocol = webSocket.SubProtocol,
            receiveBufferBytes = effectiveReceiveBuffer, // as reported by the OS (Linux doubles the request)
            localEndPoint,
            remoteEndPoint,
        });
        webSocket.HttpResponseHeaders = null; // release, as recommended by the API
        if (CountsLoginOnUpgrade) logins?.Record(LogPrefix);
        OnSessionStarted(sessionId);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var receiveTask = ReceiveLoopAsync(webSocket, linkedCts.Token);
        var refreshTask = TokenRefreshLoopAsync(linkedCts.Token);
        var tasks = new List<Task> { receiveTask, refreshTask };
        tasks.AddRange(StartConnectionLoops(linkedCts.Token));

        _ = Task.Run(() => SilenceLoopAsync(webSocket, sessionId, linkedCts.Token), CancellationToken.None);

        // A connection that stays open ResetAfterMs resets the attempt counter (R-32) while it is still open.
        _ = Task.Delay(_backoff.ResetAfterMs, linkedCts.Token).ContinueWith(
            t => { if (t.IsCompletedSuccessfully) Volatile.Write(ref _failures, 0); }, TaskScheduler.Default);

        try
        {
            // Stop all loops as soon as any finishes (connection closed or a loop failed).
            var first = await Task.WhenAny(tasks);
            recorder.RecordControl(LogPrefix, "ws.ended", sessionId, new
            {
                endedBy = first == receiveTask ? "receive-loop" : first == refreshTask ? "token-refresh-loop" : "connection-loop",
                faulted = first.IsFaulted,
                error = first.Exception?.GetBaseException().Message,
                state = webSocket.State.ToString(),
                closeStatus = (int?)webSocket.CloseStatus,
                closeStatusDescription = webSocket.CloseStatusDescription,
                connectedForMs = sw.ElapsedMilliseconds,
            });
            await linkedCts.CancelAsync();

            // Surface any exception from the receive loop.
            await receiveTask;
        }
        finally
        {
            _ws = null;
            _lastConnectedFor = sw.Elapsed;
        }

        return sw.Elapsed;
    }

    // -------------------------------------------------------------------------
    // Token refresh loop
    // -------------------------------------------------------------------------

    private void SetCurrentToken(string token)
    {
        _currentToken = token;
        var changed = _tokenChanged;
        _tokenChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        changed.TrySetResult();
    }

    private async Task TokenRefreshLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var token = _currentToken!;
            var changed = _tokenChanged.Task;
            var delay = GetTimeUntilRefresh(token);
            if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;

            Log("TOKEN", $"Next refresh in {delay.TotalMinutes:0.#} min");
            await Task.WhenAny(Task.Delay(delay, ct), changed);
            ct.ThrowIfCancellationRequested();
            if (changed.IsCompleted) continue; // a manual refresh replaced the token: reschedule

            if (_skipNextRefresh)
            {
                _skipNextRefresh = false;
                var validTo = new JwtSecurityTokenHandler().ReadJwtToken(token).ValidTo;
                Log("TOKEN", $"Automatic refresh skipped; the token expires at {validTo:HH:mm:ss}Z");
                recorder.RecordControl(LogPrefix, "token.refresh-skipped", _wsSession, new { validTo });

                var untilExpiry = validTo - DateTime.UtcNow;
                if (untilExpiry > TimeSpan.Zero) await Task.WhenAny(Task.Delay(untilExpiry, ct), changed);
                ct.ThrowIfCancellationRequested();
                if (changed.IsCompleted) continue;

                recorder.RecordControl(LogPrefix, "token.expired", _wsSession, new { validTo, connected = IsConnected });
                Log("TOKEN", "Token expired on an open socket; no automatic refresh until 'conn … refresh'.");
                await changed.WaitAsync(ct);
                continue;
            }

            try
            {
                Log("TOKEN", "Refreshing token...");
                var newToken = await AcquireTokenAsync("refresh", ct);
                await SendTokenRefreshAsync(newToken, ct);
                SetCurrentToken(newToken);
                Log("TOKEN", "Token refreshed successfully");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogError("TOKEN", $"Token refresh failed: {ex.Message}");
                throw;
            }
        }
    }

    private static TimeSpan GetTimeUntilRefresh(string token)
    {
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        var refreshAt = jwt.ValidTo - TokenRefreshBuffer;
        return refreshAt - DateTime.UtcNow;
    }

    // -------------------------------------------------------------------------
    // Receive loop
    // -------------------------------------------------------------------------

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            await ThrottleAsync(ct);

            message.SetLength(0);
            WebSocketReceiveResult result;
            var fragments = 0;

            do
            {
                result = await ws.ReceiveAsync(buffer, ct);
                fragments++;

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    Log("CLOSE", $"{result.CloseStatus} — {result.CloseStatusDescription}");
                    _lastCloseStatus = (int?)result.CloseStatus;
                    _lastCloseDescription = result.CloseStatusDescription;
                    NoteServerText(result.CloseStatusDescription);
                    if (!_closeSentByClient) _endReason ??= "server-close";
                    recorder.RecordControl(LogPrefix, "ws.close", _wsSession, new
                    {
                        initiator = _closeSentByClient ? "client" : "server",
                        status = (int?)result.CloseStatus,
                        statusName = result.CloseStatus?.ToString(),
                        description = result.CloseStatusDescription,
                    });
                    if (ws.State == WebSocketState.CloseReceived)
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Acknowledged", CancellationToken.None);
                    return;
                }

                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            var receivedAt = DateTime.UtcNow.Ticks;
            var previous = Interlocked.Exchange(ref _lastInboundTicks, receivedAt);
            await OnMessageAsync(message.ToArray(), result.MessageType, fragments, ct);
            EndSilenceEpisode(previous, receivedAt);
        }
    }

    /// <summary>Applies 'conn … pause' and 'conn … slow' before the next read (R-07).</summary>
    private async Task ThrottleAsync(CancellationToken ct)
    {
        var until = Interlocked.Read(ref _pauseUntilTicks);
        var now = DateTime.UtcNow.Ticks;
        if (until > now)
        {
            var sw = Stopwatch.StartNew();
            recorder.RecordControl(LogPrefix, "receive.paused", _wsSession, new { until = new DateTime(until, DateTimeKind.Utc) });
            await Task.Delay(TimeSpan.FromTicks(until - now), ct);
            Interlocked.CompareExchange(ref _pauseUntilTicks, 0, until);
            recorder.RecordControl(LogPrefix, "receive.resumed", _wsSession, new { pausedMs = sw.ElapsedMilliseconds });
        }

        var slow = _slowMs;
        if (slow > 0) await Task.Delay(slow, ct);
    }

    // -------------------------------------------------------------------------
    // Diagnostics
    // -------------------------------------------------------------------------

    private static object DescribeException(Exception ex) => new
    {
        type = ex.GetType().FullName,
        message = ex.Message,
        webSocketErrorCode = (ex as WebSocketException)?.WebSocketErrorCode.ToString(),
        nativeErrorCode = (ex as WebSocketException)?.NativeErrorCode,
        httpStatus = (ex as SsoException) is { } sso ? (int)sso.Status : (int?)null,
        httpBody = (ex as SsoException)?.Body,
        inner = ex.InnerException is null ? null : DescribeException(ex.InnerException),
    };

    // -------------------------------------------------------------------------
    // Logging
    // -------------------------------------------------------------------------

    protected void Log(string tag, string msg) =>
        ConsoleIO.Write($"[{LogPrefix}] [{tag,-11}] {msg}");

    protected void LogError(string tag, string msg) =>
        ConsoleIO.WriteError($"[{LogPrefix}] [{tag,-11}] {msg}");
}
