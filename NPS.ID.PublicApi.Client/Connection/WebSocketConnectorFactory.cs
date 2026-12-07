using Microsoft.Extensions.Logging;
using NPS.ID.PublicApi.Client.Connection.Enums;
using NPS.ID.PublicApi.Client.Connection.Events;
using NPS.ID.PublicApi.Client.Connection.Exceptions;
using NPS.ID.PublicApi.Client.Connection.Options;
using NPS.ID.PublicApi.Client.Recording;
using NPS.ID.PublicApi.Client.Security;
using NPS.ID.PublicApi.Client.Security.Options;

namespace NPS.ID.PublicApi.Client.Connection;

public class WebSocketConnectorFactory
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly ISsoService _ssoService;
    private readonly SessionRecorder _sessionRecorder;

    public WebSocketConnectorFactory(
        ILoggerFactory loggerFactory,
        ISsoService ssoService,
        SessionRecorder sessionRecorder)
    {
        _loggerFactory = loggerFactory;
        _ssoService = ssoService;
        _sessionRecorder = sessionRecorder;
    }

    public WebSocketConnector Create(
        WebSocketOptions webSocketOptions, 
        CredentialsOptions credentialsOptions, 
        WebSocketClientTarget clientTarget,
        Func<MessageReceivedEventArgs, CancellationToken, Task> messageReceivedCallbackAsync,
        Func<Task> connectionEstablishedCallbackAsync = null,
        Func<Task> connectionClosedCallbackAsync = null,
        Func<StompConnectionException, Task> stompErrorCallbackAsync = null)
    {
        return new WebSocketConnector(
            _loggerFactory.CreateLogger<WebSocketConnector>(), 
            _ssoService, 
            webSocketOptions, 
            credentialsOptions,
            _sessionRecorder.ForConnection(clientTarget),
            messageReceivedCallbackAsync, 
            connectionEstablishedCallbackAsync, 
            connectionClosedCallbackAsync, 
            stompErrorCallbackAsync);
    }
}
