using Mfw.Core.Protocol;

namespace Mfw.Core.Transport;

/// <summary>
/// A bidirectional, message-framed connection between a client and the host.
/// Implementations: in-memory (tests) and named-pipe (production).
/// </summary>
public interface IMessageChannel : IAsyncDisposable
{
    /// <summary>Send one message. Completes when the message is handed to the transport.</summary>
    ValueTask SendAsync(Message message, CancellationToken ct = default);

    /// <summary>
    /// Receive the next message, or <c>null</c> when the peer has closed the channel.
    /// </summary>
    ValueTask<Message?> ReceiveAsync(CancellationToken ct = default);
}

/// <summary>Host-side acceptor for inbound client connections.</summary>
public interface IChannelListener : IAsyncDisposable
{
    /// <summary>Wait for and return the next inbound connection.</summary>
    ValueTask<IMessageChannel> AcceptAsync(CancellationToken ct = default);
}

/// <summary>Client-side connector to a running host.</summary>
public interface IChannelConnector
{
    /// <summary>
    /// Connect to the host. Throws if no host is reachable (the client then
    /// launches one via <c>IHostLauncher</c> and retries).
    /// </summary>
    ValueTask<IMessageChannel> ConnectAsync(CancellationToken ct = default);
}
