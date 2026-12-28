namespace MelvorLink.Core;

public enum ReceivedKind { Text, Binary, Close }

/// <summary>What one receive brought. CloseStatus is set for a close that had one.</summary>
public readonly record struct Received(int Count, bool EndOfMessage, ReceivedKind Kind, int? CloseStatus = null);

/// <summary>One WebSocket, for one attempt. Dispose aborts it and ends whatever is pending.</summary>
public interface ISocket : IDisposable
{
    /// <summary>The HTTP status of the answer to the handshake, or 0 when no answer came.</summary>
    int HttpStatus { get; }

    Task ConnectAsync(CancellationToken limit);

    /// <summary>Sends one whole text message.</summary>
    Task SendAsync(ReadOnlyMemory<byte> text, CancellationToken limit);

    /// <summary>Takes no cancellation: cancelling a pending read aborts the socket.</summary>
    Task<Received> ReceiveAsync(Memory<byte> buffer);
}
