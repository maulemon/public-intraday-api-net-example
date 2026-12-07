using System.Buffers;
using System.IdentityModel.Tokens.Jwt;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Nordpool.ID.PublicApi.v1.Command;
using NPS.ID.PublicApi.Client.Connection.Enums;
using NPS.ID.PublicApi.Client.Connection.Events;
using NPS.ID.PublicApi.Client.Connection.Exceptions;
using NPS.ID.PublicApi.Client.Connection.Messages;
using NPS.ID.PublicApi.Client.Connection.Options;
using NPS.ID.PublicApi.Client.Recording;
using NPS.ID.PublicApi.Client.Security;
using NPS.ID.PublicApi.Client.Security.Options;
using NPS.ID.PublicApi.Client.Connection.Extensions;

namespace NPS.ID.PublicApi.Client.Connection;

public class WebSocketConnector : IAsyncDisposable
{
    private const string SecureWebSocketProtocol = "wss";
    private const string PlainWebSocketProtocol = "ws";

    private bool _isConnected;
    public bool IsConnected => _isConnected && _webSocket.State == WebSocketState.Open;

    public string ConnectionUri { get; private set; }

    private readonly ILogger<WebSocketConnector> _logger;
    
    private readonly ISsoService _ssoService;

    private string _currentAuthToken;
    private readonly ClientWebSocket _webSocket;
    private readonly WebSocketOptions _webSocketOptions;
    private readonly CredentialsOptions _credentialsOptions;
    private readonly ConnectionRecorder _recorder;

    // Who ended the connection, for the recording (connection.closed)
    private string _closeInitiator = "client";
    private WebSocketCloseStatus? _closeStatus = WebSocketCloseStatus.NormalClosure;
    private string _closeDescription;
    private int _closeRecorded;
    private volatile bool _stopRequested;
    private volatile string _pendingReceiptId;
    private volatile TaskCompletionSource<bool> _pendingReceipt;
    private static readonly TimeSpan DisconnectTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Whether the RECEIPT for our DISCONNECT arrived (null: no DISCONNECT sent).</summary>
    public bool? DisconnectReceiptReceived { get; private set; }

    private readonly Func<Task> _connectionEstablishedCallbackAsync;
    private readonly Func<Task> _connectionClosedCallbackAsync;
    private readonly Func<MessageReceivedEventArgs, CancellationToken, Task> _messageReceivedCallbackAsync;
    private readonly Func<StompConnectionException, Task> _stompErrorCallbackAsync;

    private readonly CancellationTokenSource _connectorCancellationTokenSource = new();
    private readonly JwtSecurityTokenHandler _jwtSecurityTokenHandler = new();

    private readonly string _serverId;
    public WebSocketConnector(ILogger<WebSocketConnector> logger,
        ISsoService ssoService,
        WebSocketOptions webSocketOptions,
        CredentialsOptions credentialsOptions,
        ConnectionRecorder recorder,
        Func<MessageReceivedEventArgs, CancellationToken, Task> messageReceivedCallbackAsync,
        Func<Task> connectionEstablishedCallbackAsync = null,
        Func<Task> connectionClosedCallbackAsync = null,
        Func<StompConnectionException, Task> stompErrorCallbackAsync = null)
    {
        _logger = logger;
        _ssoService = ssoService;

        _webSocketOptions = webSocketOptions;
        _credentialsOptions = credentialsOptions;
        _recorder = recorder;

        _webSocket = new ClientWebSocket();
        // NOTE: This is not dangerous option if we use JWT
        if (_webSocketOptions.EnablePermessageDeflate)
        {
            _webSocket.Options.DangerousDeflateOptions = new WebSocketDeflateOptions();
        }

        _messageReceivedCallbackAsync = messageReceivedCallbackAsync;
        _connectionEstablishedCallbackAsync = connectionEstablishedCallbackAsync;
        _connectionClosedCallbackAsync = connectionClosedCallbackAsync;
        _stompErrorCallbackAsync = stompErrorCallbackAsync;
        
        _serverId = ConstructServerId();
    }

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        _currentAuthToken = await _ssoService.GetAuthTokenAsync(_credentialsOptions.UserName, _credentialsOptions.Password,
            cancellationToken);
        RecordToken("connect");

        var uri = ConstructUri();
        await _webSocket.ConnectAsync(uri, cancellationToken);
        _recorder.Ctl("connection.open", new { host = _webSocketOptions.Host, port = _webSocketOptions.SslPort, tls = _webSocketOptions.UseTls });
        _recorder.StartHeartbeatReport();

        _logger.LogDebug("Web socket opened");

        _ = Task.Run(() => StartReceivingMessagesAsync(_connectorCancellationTokenSource.Token), cancellationToken);
    }
    
    /// <summary>Records that a token was obtained (validity only, never the token) and keeps it out of the recording.</summary>
    private void RecordToken(string reason)
    {
        _recorder.AddSecret(_currentAuthToken);
        var validTo = new DateTimeOffset(_jwtSecurityTokenHandler.ReadToken(_currentAuthToken).ValidTo, TimeSpan.Zero);
        _recorder.Ctl("sso.token", new
        {
            reason,
            expiresIn = (int)Math.Round((validTo - DateTimeOffset.UtcNow).TotalSeconds),
            validTo = validTo.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")
        });
    }

    private void RecordClosed()
    {
        if (Interlocked.Exchange(ref _closeRecorded, 1) == 1)
        {
            return;
        }

        _recorder.StopHeartbeatReport();
        _recorder.Ctl("connection.closed", new
        {
            initiator = _closeInitiator,
            code = _closeStatus is null ? (int?)null : (int)_closeStatus.Value,
            status = _closeStatus?.ToString(),
            reason = _closeDescription
        });
    }

    private Uri ConstructUri()
    {
        var sessionId = Guid.NewGuid().ToString("N");
        var uri =
            $"{(_webSocketOptions.UseTls ? SecureWebSocketProtocol : PlainWebSocketProtocol)}://{_webSocketOptions.Host}:{_webSocketOptions.SslPort}{_webSocketOptions.Uri}/{_serverId}/{sessionId}/websocket";

        _logger.LogDebug("Connecting to: {uri}", uri);
        ConnectionUri = uri;
        return new Uri(uri);
    }
    
    private static string ConstructServerId()
    {
        var serverId = Random.Shared.Next(0, 999);

        return serverId.ToString().PadLeft(3, '0');
    }
    
    public async Task SendAsync(ArraySegment<byte> message, CancellationToken cancellationToken)
    {
        if (_webSocket.State != WebSocketState.Open)
        {
            _logger.LogWarning("Trying to send message {Message} while connection is in {WebSocketState} state", Encoding.UTF8.GetString(message), _webSocket.State);
            return;
        }

        await _webSocket.SendAsync(message, WebSocketMessageType.Text, true, cancellationToken);
        _recorder.Out(Encoding.UTF8.GetString(message));
    }

    private async Task StartReceivingMessagesAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();

        var receiveBuffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        var message = new ReceivedMessage();

        try
        {
            while (_webSocket.State != WebSocketState.Closed && !cancellationToken.IsCancellationRequested)
            {
                var receiveResult = await _webSocket.ReceiveAsync(receiveBuffer, cancellationToken);

                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (_webSocket.State == WebSocketState.CloseReceived &&
                    receiveResult.MessageType == WebSocketMessageType.Close)
                {
                    _closeInitiator = _stopRequested ? "client" : "server";
                    _closeStatus = receiveResult.CloseStatus;
                    _closeDescription = receiveResult.CloseStatusDescription;
                    await CloseConnectionAsync(cancellationToken);
                    break;
                }

                if (_webSocket.State == WebSocketState.Open && receiveResult.MessageType != WebSocketMessageType.Close)
                {
                    message.Append(receiveBuffer, 0, receiveResult.Count, receiveResult.EndOfMessage);

                    if (receiveResult.EndOfMessage)
                    {
                        await HandleReceivedMessageAsync(message, cancellationToken);
                        message.Dispose();
                        message = new ReceivedMessage();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("Stop application request received. Stopped receiving WebSocket messages.");
        }
        catch (Exception ex)
        {
            _recorder.Ctl("error", new { where = "receive", exception = ex.GetType().Name, message = ex.Message });
            _closeInitiator = "error";
            _closeStatus = null;
            _closeDescription = ex.Message;
            await CloseConnectionAsync(CancellationToken.None);
            _logger.LogWarning(ex, "An error on web socket message receiving");
        }
        finally
        {
            RecordClosed();
            ArrayPool<byte>.Shared.Return(receiveBuffer);
            message.Dispose();
        }
    }
    
    private async Task HandleReceivedMessageAsync(ReceivedMessage message, CancellationToken cancellationToken)
    {
        try
        {
            var timestamp = DateTimeOffset.UtcNow;

            // Record every received message (STOMP frames of any command, SockJS o/h/c) before anything filters it
            _recorder.In(message.AsText());

            if (message.IsSockJsStart())
            {
                var connectCommand = StompMessageFactory.ConnectionFrame(_currentAuthToken, _webSocketOptions.HeartbeatOutgoingInterval);
                await SendAsync(connectCommand.ConvertToMessageBytes(), cancellationToken);
                return;
            }

            if (message.IsError())
            {
                await OnWebSocketErrorAsync(message);
                return;
            }

            if (message.IsHeartBeat())
            {
                return;
            }

            if (message.IsReceiptCommand())
            {
                var receiptId = message.ConvertToStompFrame().Properties.TryGetValue(Headers.Server.ReceiptId, out var id) ? id : null;
                if (receiptId is not null && receiptId == _pendingReceiptId)
                {
                    _pendingReceipt?.TrySetResult(true);
                }

                return;
            }

            if (message.IsDisconnectCode())
            {
                return;
            }

            if (message.IsConnectedCommand())
            {
                _isConnected = true;
                await OnWebSocketConnectedAsync();
            }
            else
            {
                await OnMessageReceivedAsync(new MessageReceivedEventArgs { Message = message, Timestamp = timestamp }, cancellationToken);
            }
        }
        catch (Exception e)
        {
            _recorder.Ctl("error", new { where = "message-callback", exception = e.GetType().Name, message = e.Message });
            _logger.LogWarning(e, "An error on web socket message callback");
        }
    }

    private async Task OnWebSocketErrorAsync(ReceivedMessage message)
    {
        try
        {
            var stompFrame = message.ConvertToStompFrame();
            if (stompFrame.Properties.TryGetValue(Headers.Server.Message, out var errorMessage) && _stompErrorCallbackAsync is not null)
                await _stompErrorCallbackAsync.Invoke(new StompConnectionException(errorMessage));
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "An error on web socket error callback");
        }
    }
    
    private async Task CloseConnectionAsync(CancellationToken cancellationToken)
    {
        if (!_isConnected)
        {
            return;
        }

        _isConnected = false;

        switch (_webSocket.State)
        {
            case WebSocketState.Open:
                _stopRequested = true;
                await CloseOpenWebSocketAsync(cancellationToken);
                break;
            case WebSocketState.CloseReceived:
                _logger.LogInformation("Closing WebSocket due to `CloseReceived` state");
                await _webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, cancellationToken);
                break;
            default:
                _logger.LogWarning("Unsupported ws state {State} when closing connection", _webSocket.State);
                break;
        }

        await _connectorCancellationTokenSource.CancelAsync();

        await OnWebSocketClosedAsync();
    }

    /// <summary>
    /// Ends an open session: a STOMP DISCONNECT with a receipt header, up to 2 s for the RECEIPT, then the WebSocket close (1000).
    /// Without a RECEIPT the legacy SockJS "1000" text is sent as before.
    /// </summary>
    private async Task CloseOpenWebSocketAsync(CancellationToken cancellationToken)
    {
        try
        {
            DisconnectReceiptReceived = await SendStompDisconnectAsync(cancellationToken);
            if (_webSocket.State == WebSocketState.Open && DisconnectReceiptReceived != true)
            {
                await SendDisconnectAsync(cancellationToken);
            }

            using var closeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            closeTimeout.CancelAfter(DisconnectTimeout);

            if (_webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, closeTimeout.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or InvalidOperationException)
        {
            _recorder.Ctl("error", new { where = "close", exception = e.GetType().Name, message = e.Message });
            _logger.LogWarning(e, "WebSocket did not close cleanly, aborting");
            _webSocket.Abort();
        }
    }

    private async Task<bool> SendStompDisconnectAsync(CancellationToken cancellationToken)
    {
        var receiptId = $"disconnect-{Guid.NewGuid():N}";
        var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingReceiptId = receiptId;
        _pendingReceipt = receipt;

        _logger.LogDebug("Sending STOMP DISCONNECT with receipt {ReceiptId}", receiptId);
        await this.SendStompFrameAsync(StompMessageFactory.DisconnectFrame(receiptId), cancellationToken);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var completed = await Task.WhenAny(receipt.Task, Task.Delay(DisconnectTimeout, timeout.Token));
        await timeout.CancelAsync();
        return completed == receipt.Task;
    }

    private Task SendDisconnectAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("Sending Disconnect \"1000\"");
        return SendAsync(WebSocketMessages.DisconnectCode, cancellationToken);
    }
    
    private async Task OnWebSocketConnectedAsync()
    {
        _ = Task.Run(() => PeriodicallyRefreshTokenAsync(_connectorCancellationTokenSource.Token));
        _ = Task.Run(() => PeriodicallySendHeartBeatMessagesAsync(_connectorCancellationTokenSource.Token));

        try
        {
            if (_connectionEstablishedCallbackAsync is not null)
                await _connectionEstablishedCallbackAsync.Invoke();
        
            _logger.LogDebug("WebSocket Connection established");
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "An error on web socket connected callback");
        }
    }
    
    private async Task PeriodicallyRefreshTokenAsync(CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(_currentAuthToken);

        while (IsConnected && !cancellationToken.IsCancellationRequested)
        {
            var jwt = _jwtSecurityTokenHandler.ReadToken(_currentAuthToken);
            var expirationDate = new DateTimeOffset(jwt.ValidTo, TimeSpan.Zero);
            var refreshPeriod = expirationDate.Subtract(DateTimeOffset.UtcNow.AddMinutes(5));

            using var timer = new PeriodicTimer(refreshPeriod);
            await timer.WaitForNextTickAsync(cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            await RefreshAccessTokenAsync(cancellationToken);
        }
    }

    private async Task RefreshAccessTokenAsync(CancellationToken cancellationToken)
    {
        var previousAuthToken = _currentAuthToken;
        _currentAuthToken = await _ssoService.GetAuthTokenAsync(_credentialsOptions.UserName, _credentialsOptions.Password, cancellationToken);
        RecordToken("refresh");

        var refreshTokenCommand = new TokenRefreshCommand
        {
            NewToken = _currentAuthToken,
            OldToken = previousAuthToken,
            Type = CommandType.TOKEN_REFRESH
        };
        
        var options = new JsonSerializerOptions();
        options.Converters.Add(new JsonStringEnumConverter());

        var refreshTokenCommandPayload = JsonSerializer.Serialize(refreshTokenCommand, options);
        
        var stompFrame = StompMessageFactory.SendFrame(refreshTokenCommandPayload, "/v1/command");

        _logger.LogDebug("Sending token refresh frame");

        await SendAsync(stompFrame.ConvertToMessageBytes(), cancellationToken);
    }

    private async Task PeriodicallySendHeartBeatMessagesAsync(CancellationToken cancellationToken)
    {
        if (_webSocketOptions.HeartbeatOutgoingInterval == 0)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_webSocketOptions.HeartbeatOutgoingInterval));
        while (IsConnected && !cancellationToken.IsCancellationRequested)
        {
            await timer.WaitForNextTickAsync(cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            _logger.LogDebug("Sending heartbeat frame");

            // must send an end-of-line as heartbeat frame
            await SendAsync(WebSocketMessages.ClientHeartBeat, cancellationToken);
        }
    }

    private async Task OnWebSocketClosedAsync()
    {
        RecordClosed();

        try
        {
            if (_connectionClosedCallbackAsync is not null)
                await _connectionClosedCallbackAsync.Invoke();
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Error on web socket closed callback");
        }
    }

    private async Task OnMessageReceivedAsync(MessageReceivedEventArgs eventArgs, CancellationToken cancellationToken)
    {
        _logger.LogDebug("Received new message: {Message}", eventArgs.Message);

        try
        {
            if (_messageReceivedCallbackAsync is not null)
                await _messageReceivedCallbackAsync.Invoke(eventArgs, cancellationToken);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Error on web socket message received callback");
        }
    }
    
    public async ValueTask DisposeAsync()
    {
        if (_isConnected)
        {
            await CloseConnectionAsync(CancellationToken.None);
        }

        _connectorCancellationTokenSource.Dispose();
        _webSocket.Dispose();
    }
}