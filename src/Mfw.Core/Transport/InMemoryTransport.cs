using System.Threading.Channels;
using Mfw.Core.Protocol;

namespace Mfw.Core.Transport;

/// <summary>
/// An in-process transport that links two <see cref="IMessageChannel"/> endpoints with
/// no serialization: <see cref="Message"/> instances are passed by reference through
/// <see cref="System.Threading.Channels.Channel{T}"/>. Intended for tests and for wiring
/// the client and host in the same process.
/// </summary>
public static class InMemoryTransport
{
    /// <summary>
    /// Create a connected client/server pair. Anything one endpoint sends is received by
    /// the other; disposing one endpoint surfaces as a <c>null</c> receive on the peer.
    /// </summary>
    public static (IMessageChannel client, IMessageChannel server) CreatePair()
    {
        // Two unbounded single-reader/single-writer channels, one per direction.
        var clientToServer = Channel.CreateUnbounded<Message>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });
        var serverToClient = Channel.CreateUnbounded<Message>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });

        // Client reads serverToClient, writes clientToServer.
        var client = new InMemoryChannel(inbound: serverToClient, outbound: clientToServer);
        // Server reads clientToServer, writes serverToClient.
        var server = new InMemoryChannel(inbound: clientToServer, outbound: serverToClient);

        return (client, server);
    }

    /// <summary>
    /// One endpoint of an in-memory connection. Reads come from <paramref name="inbound"/>;
    /// sends go to <paramref name="outbound"/>. Disposing completes the outbound writer so
    /// the peer's <see cref="ReceiveAsync"/> returns <c>null</c> once drained.
    /// </summary>
    private sealed class InMemoryChannel(Channel<Message> inbound, Channel<Message> outbound) : IMessageChannel
    {
        private readonly ChannelReader<Message> _inbound = inbound.Reader;
        private readonly ChannelWriter<Message> _outbound = outbound.Writer;
        private int _disposed;

        public ValueTask SendAsync(Message message, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(message);
            // WriteAsync throws ChannelClosedException if the writer was completed (we disposed).
            return _outbound.WriteAsync(message, ct);
        }

        public async ValueTask<Message?> ReceiveAsync(CancellationToken ct = default)
        {
            try
            {
                // WaitToReadAsync returns false when the writer is completed AND drained.
                if (await _inbound.WaitToReadAsync(ct).ConfigureAwait(false) &&
                    _inbound.TryRead(out var message))
                {
                    return message;
                }
            }
            catch (ChannelClosedException)
            {
                // Peer completed the channel: treat as clean EOF.
            }

            return null;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                // Signal the peer that no more messages will arrive from this side.
                _outbound.TryComplete();
            }
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// A rendezvous pairing <see cref="InMemoryConnector"/> with <see cref="InMemoryListener"/>.
/// Each connect produces a fresh linked pair; the server end is queued for the listener's
/// <see cref="InMemoryListener.AcceptAsync"/>, and the client end is returned to the caller.
/// Supports multiple concurrent connections.
/// </summary>
public sealed class InMemoryRendezvous
{
    // Server endpoints waiting to be accepted. Unbounded so connecting never blocks on a
    // slow acceptor; the connector hands off and returns immediately.
    private readonly Channel<IMessageChannel> _pending =
        Channel.CreateUnbounded<IMessageChannel>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false,
        });

    /// <summary>A connector that dials this rendezvous.</summary>
    public IChannelConnector Connector => new InMemoryConnector(this);

    /// <summary>A listener that accepts connections dialed at this rendezvous.</summary>
    public IChannelListener Listener => new InMemoryListener(this);

    internal IMessageChannel Connect()
    {
        var (client, server) = InMemoryTransport.CreatePair();
        // Hand the server end to the listener. Unbounded writer: this always succeeds
        // unless the listener has been disposed (writer completed).
        if (!_pending.Writer.TryWrite(server))
            throw new InvalidOperationException("Listener has been disposed; no host is accepting connections.");
        return client;
    }

    internal async ValueTask<IMessageChannel> AcceptAsync(CancellationToken ct)
    {
        try
        {
            if (await _pending.Reader.WaitToReadAsync(ct).ConfigureAwait(false) &&
                _pending.Reader.TryRead(out var server))
            {
                return server;
            }
        }
        catch (ChannelClosedException)
        {
            // fall through to the throw below
        }

        throw new InvalidOperationException("Listener has been disposed.");
    }

    internal void CompleteListener() => _pending.Writer.TryComplete();
}

/// <summary>Listener half of an <see cref="InMemoryRendezvous"/>.</summary>
public sealed class InMemoryListener(InMemoryRendezvous rendezvous) : IChannelListener
{
    private readonly InMemoryRendezvous _rendezvous = rendezvous;

    public ValueTask<IMessageChannel> AcceptAsync(CancellationToken ct = default) =>
        _rendezvous.AcceptAsync(ct);

    public ValueTask DisposeAsync()
    {
        _rendezvous.CompleteListener();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Connector half of an <see cref="InMemoryRendezvous"/>.</summary>
public sealed class InMemoryConnector(InMemoryRendezvous rendezvous) : IChannelConnector
{
    private readonly InMemoryRendezvous _rendezvous = rendezvous;

    public ValueTask<IMessageChannel> ConnectAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_rendezvous.Connect());
    }
}
