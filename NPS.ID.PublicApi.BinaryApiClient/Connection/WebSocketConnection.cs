using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net.WebSockets;
using Google.Protobuf;
using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Recording;

namespace NPS.ID.PublicApi.BinaryApiClient.Connection;

/// <summary>
/// Shared WebSocket plumbing for the binary (protobuf) endpoints.
/// Handles connect → receive loop → token refresh → reconnect with exponential back-off.
/// Derived classes supply the URI, the frame parser/dispatcher and the token-refresh frame.
/// Every frame and every lifecycle step (SSO, handshake, close, error, back-off) is recorded.
/// </summary>
public abstract class WebSocketConnection(string logPrefix, SsoClient ssoClient, FrameRecorder recorder)
{
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TokenRefreshBuffer = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ClientWebSocket? _ws;
    private string? _wsSession;
    private int _attempt;
    private bool _closeSentByClient;
    private MessageParser? _discardingParser;
    private volatile bool _held;
    private TaskCompletionSource _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Short prefix used on every log line, e.g. "PMD" or "TRD".</summary>
    public string LogPrefix { get; } = logPrefix;

    /// <summary>True while the WebSocket is open and frames can be sent.</summary>
    public bool IsConnected => _ws?.State == WebSocketState.Open;

    /// <summary>Session id used in the URL of the current (or last) WebSocket.</summary>
    public string? WsSession => _wsSession;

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

    /// <summary>
    /// Optional extra loops to run for the lifetime of a connection (e.g. a heartbeat sender).
    /// The connection is torn down as soon as any returned task completes.
    /// </summary>
    protected virtual IEnumerable<Task> StartConnectionLoops(CancellationToken ct) => [];

    /// <summary>Called when a new WebSocket session is open, before any frame of it is processed.</summary>
    protected virtual void OnSessionStarted(string wsSession) { }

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
        var backoff = TimeSpan.FromSeconds(1);

        while (!ct.IsCancellationRequested)
        {
            if (_held)
            {
                Log("HOLD", "Connection held — waiting for 'resume'.");
                recorder.RecordControl(LogPrefix, "connection.held", _wsSession, new { });
                try { await _resumed.Task.WaitAsync(ct); } catch (OperationCanceledException) { break; }
                recorder.RecordControl(LogPrefix, "connection.resumed", _wsSession, new { });
            }

            try
            {
                var token = await AcquireTokenAsync("connect", ct);
                await ConnectAndRunAsync(token, ct);
                backoff = TimeSpan.FromSeconds(1); // reset on clean exit
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogError("ERROR", ex.Message);
                recorder.RecordControl(LogPrefix, "ws.error", _wsSession, DescribeException(ex));

                Log("RECONNECT", $"Waiting {backoff.TotalSeconds:0}s before reconnecting...");
                recorder.RecordControl(LogPrefix, "reconnect.wait", _wsSession,
                    new { delayMs = (long)backoff.TotalMilliseconds, nextAttempt = _attempt + 1 });
                try { await Task.Delay(backoff, ct); } catch (OperationCanceledException) { break; }
                backoff = backoff * 2 < MaxBackoff ? backoff * 2 : MaxBackoff;
            }
        }

        Log("INFO", "Connection stopped.");
        recorder.RecordControl(LogPrefix, "connection.stopped", _wsSession, new { attempts = _attempt });
    }

    /// <summary>Gracefully closes the WebSocket (status 1000) if it is open.</summary>
    public async Task CloseAsync(string reason, CancellationToken ct)
    {
        var ws = _ws;
        if (ws is not { State: WebSocketState.Open }) return;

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
    /// refresh — fetch a new token and send a token refresh frame now.
    /// </summary>
    public async Task<string> ControlAsync(string action, CancellationToken ct)
    {
        recorder.RecordControl(LogPrefix, "client.action", _wsSession, new { action });

        switch (action)
        {
            case "close":
                await CloseAsync("Client requested close", ct);
                return "closing (will reconnect)";

            case "abort":
                var ws = _ws ?? throw new InvalidOperationException("Not connected.");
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
                _resumed.TrySetResult();
                return "resuming";

            case "refresh":
                var token = await AcquireTokenAsync("manual-refresh", ct);
                return await SendAsync(BuildTokenRefreshFrame(token), ct) ? "token refresh sent" : "not connected";

            default:
                throw new ArgumentException($"Unknown action '{action}'. Use close|abort|hold|resume|refresh.");
        }
    }

    // -------------------------------------------------------------------------
    // Sending
    // -------------------------------------------------------------------------

    /// <summary>
    /// Serialises and sends a protobuf frame. Returns false (and logs) when not connected.
    /// </summary>
    protected async Task<bool> SendAsync(IMessage frame, CancellationToken ct)
    {
        var ws = _ws;
        if (ws is not { State: WebSocketState.Open })
        {
            LogError("SEND", "Not connected — frame dropped.");
            return false;
        }

        var bytes = frame.ToByteArray();

        // ClientWebSocket allows only one outstanding send; console, control API and heartbeat loops share it.
        await _sendLock.WaitAsync(ct);
        try
        {
            await ws.SendAsync(bytes, WebSocketMessageType.Binary, endOfMessage: true, ct);
        }
        finally
        {
            _sendLock.Release();
        }

        recorder.Record(LogPrefix, "out", frame, new FrameMeta(bytes, 1, _wsSession));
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

    private async Task ConnectAndRunAsync(string token, CancellationToken ct)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        var isReconnect = _attempt > 0;
        var uri = BuildUri(sessionId, isReconnect);
        _attempt++;
        _wsSession = sessionId;
        _closeSentByClient = false;

        using var webSocket = new ClientWebSocket();
        webSocket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        webSocket.Options.CollectHttpResponseDetails = true; // keep handshake status + headers, also on failure

        // Enable permessage-deflate compression as recommended by the spec.
        var deflate = new WebSocketDeflateOptions();
        webSocket.Options.DangerousDeflateOptions = deflate;

        Log("CONNECT", uri.ToString());
        recorder.RecordControl(LogPrefix, "ws.connecting", sessionId, new
        {
            attempt = _attempt,
            isReconnect,
            url = uri.ToString(),
            requestHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer <redacted>" },
            deflate = new
            {
                deflate.ClientMaxWindowBits, deflate.ClientContextTakeover,
                deflate.ServerMaxWindowBits, deflate.ServerContextTakeover,
            },
            keepAliveIntervalMs = (long)webSocket.Options.KeepAliveInterval.TotalMilliseconds,
        });

        var sw = Stopwatch.StartNew();
        try
        {
            await webSocket.ConnectAsync(uri, ct);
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
            throw;
        }

        _ws = webSocket;
        Log("CONNECT", "WebSocket open");
        recorder.RecordControl(LogPrefix, "ws.open", sessionId, new
        {
            durationMs = sw.ElapsedMilliseconds,
            httpStatus = (int)webSocket.HttpStatusCode,
            responseHeaders = webSocket.HttpResponseHeaders,
            subProtocol = webSocket.SubProtocol,
        });
        webSocket.HttpResponseHeaders = null; // release, as recommended by the API
        OnSessionStarted(sessionId);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var receiveTask = ReceiveLoopAsync(webSocket, linkedCts.Token);
        var refreshTask = TokenRefreshLoopAsync(token, linkedCts.Token);
        var tasks = new List<Task> { receiveTask, refreshTask };
        tasks.AddRange(StartConnectionLoops(linkedCts.Token));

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
        }
    }

    // -------------------------------------------------------------------------
    // Token refresh loop
    // -------------------------------------------------------------------------

    private async Task TokenRefreshLoopAsync(string initialToken, CancellationToken ct)
    {
        var currentToken = initialToken;

        while (!ct.IsCancellationRequested)
        {
            var delay = GetTimeUntilRefresh(currentToken);
            if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;

            Log("TOKEN", $"Next refresh in {delay.TotalMinutes:0.#} min");
            await Task.Delay(delay, ct);

            try
            {
                Log("TOKEN", "Refreshing token...");
                var newToken = await AcquireTokenAsync("refresh", ct);
                await SendAsync(BuildTokenRefreshFrame(newToken), ct);
                currentToken = newToken;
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
        _discardingParser ??= FrameParser.WithDiscardUnknownFields(true);

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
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

            var raw = message.ToArray();

            if (result.MessageType != WebSocketMessageType.Binary)
            {
                // Not expected by the spec — keep it for analysis.
                recorder.RecordControl(LogPrefix, "ws.text-frame", _wsSession,
                    new { bytes = raw.Length, text = System.Text.Encoding.UTF8.GetString(raw) });
                continue;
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
                continue;
            }

            // A frame carries fields unknown to our schema when dropping them changes its size.
            var unknownFields = _discardingParser.ParseFrom(raw).CalculateSize() != frame.CalculateSize();

            recorder.Record(LogPrefix, "in", frame, new FrameMeta(raw, fragments, _wsSession, unknownFields));
            await OnFrameAsync(frame, ct);
        }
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
