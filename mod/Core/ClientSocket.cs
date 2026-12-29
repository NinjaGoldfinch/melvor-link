using System.Net.WebSockets;

namespace MelvorLink.Core;

/// <summary>A thin <see cref="ClientWebSocket"/>.</summary>
public sealed class ClientSocket : ISocket
{
    static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

    readonly Uri _address;
    readonly ClientWebSocket _socket;
    readonly HttpMessageInvoker _invoker;

    public ClientSocket(Uri address)
    {
        _address = address;
        (_socket, SocketsHttpHandler handler) = Build(address);
        _invoker = new HttpMessageInvoker(handler);
    }

    public int HttpStatus { get; private set; }

    /// <summary>
    /// The socket and the handler it connects through. With a handler passed in, a proxy set on the socket's
    /// options is ignored, so it is set on the handler.
    /// </summary>
    public static (ClientWebSocket Socket, SocketsHttpHandler Handler) Build(Uri address)
    {
        var handler = new SocketsHttpHandler
        {
            // A redirect would take the token to an address that was never checked.
            AllowAutoRedirect = false,
            UseCookies = false,
            // A proxy would carry the token off this computer in the clear.
            UseProxy = address.Scheme != Uri.UriSchemeWs,
        };
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = KeepAlive;
        socket.Options.KeepAliveTimeout = KeepAlive;
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("User-Agent", "melvor-link");
        return (socket, handler);
    }

    public async Task ConnectAsync(CancellationToken limit)
    {
        try
        {
            await _socket.ConnectAsync(_address, _invoker, limit);
        }
        finally
        {
            HttpStatus = (int)_socket.HttpStatusCode;
            _socket.HttpResponseHeaders = null;
        }
    }

    public Task SendAsync(ReadOnlyMemory<byte> text, CancellationToken limit) =>
        _socket.SendAsync(text, WebSocketMessageType.Text, endOfMessage: true, limit).AsTask();

    public async Task<Received> ReceiveAsync(Memory<byte> buffer)
    {
        ValueWebSocketReceiveResult result = await _socket.ReceiveAsync(buffer, CancellationToken.None);
        ReceivedKind kind = result.MessageType switch
        {
            WebSocketMessageType.Text => ReceivedKind.Text,
            WebSocketMessageType.Binary => ReceivedKind.Binary,
            _ => ReceivedKind.Close,
        };
        return new Received(
            result.Count, result.EndOfMessage, kind, kind == ReceivedKind.Close ? (int?)_socket.CloseStatus : null);
    }

    public void Dispose()
    {
        _socket.Dispose();
        _invoker.Dispose();
    }
}
