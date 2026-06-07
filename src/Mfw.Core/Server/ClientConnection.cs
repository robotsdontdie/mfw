using System.Threading.Channels;
using Mfw.Core.Protocol;
using Mfw.Core.Transport;

namespace Mfw.Core.Server;

/// <summary>
/// Handles one connected client: a read loop that dispatches inbound requests to
/// the <see cref="Host"/>, plus a dedicated outbound writer task draining a queue.
///
/// The outbound queue decouples per-client send latency from the session pump, so
/// one slow client cannot stall the session or other clients (head-of-line
/// blocking is contained to that client's own queue).
/// </summary>
public sealed class ClientConnection
{
    private readonly Host _host;
    private readonly IMessageChannel _channel;
    private readonly Channel<Message> _outbound =
        System.Threading.Channels.Channel.CreateUnbounded<Message>(
            new UnboundedChannelOptions { SingleReader = true });

    private HostSession? _attached;

    public ClientConnection(Host host, IMessageChannel channel)
    {
        _host = host;
        _channel = channel;
    }

    /// <summary>Queue a message for delivery. Non-blocking; safe from any thread.</summary>
    public void Enqueue(Message message) => _outbound.Writer.TryWrite(message);

    /// <summary>Run the read and write loops until the client disconnects.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var writer = Task.Run(() => WriteLoopAsync(linked.Token));
        try
        {
            await ReadLoopAsync(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            DetachFromSession();
            _outbound.Writer.TryComplete();
            linked.Cancel();
            try { await writer.ConfigureAwait(false); } catch (Exception) { }
            await _channel.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Message? msg;
            try
            {
                msg = await _channel.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (IOException) { break; }
            catch (ObjectDisposedException) { break; }

            if (msg is null) break; // peer closed

            await DispatchAsync(msg, ct).ConfigureAwait(false);
        }
    }

    private async Task DispatchAsync(Message msg, CancellationToken ct)
    {
        switch (msg)
        {
            case CreateSessionMessage create:
            {
                var session = _host.CreateSession(create.Shell, create.Cols, create.Rows);
                Enqueue(new SessionCreatedMessage(session.Id));
                AttachTo(session);
                break;
            }
            case ListSessionsMessage:
                Enqueue(new SessionListMessage(_host.ListSessions()));
                break;
            case AttachMessage attach:
            {
                var session = _host.GetSession(attach.SessionId);
                if (session is null || session.HasExited)
                {
                    Enqueue(new ErrorMessage($"No such session: {attach.SessionId}"));
                    break;
                }
                if (attach.Cols > 0 && attach.Rows > 0)
                    session.Resize(attach.Cols, attach.Rows);
                AttachTo(session);
                break;
            }
            case DetachMessage:
                DetachFromSession();
                break;
            case KillSessionMessage kill:
                _host.KillSession(kill.SessionId);
                break;
            case InputMessage input:
                if (_attached is { } s)
                    await s.WriteInputAsync(input.Data, ct).ConfigureAwait(false);
                break;
            case ResizeMessage resize:
                _attached?.Resize(resize.Cols, resize.Rows);
                break;
            case ShutdownMessage:
                _host.RequestShutdown();
                break;
        }
    }

    private void AttachTo(HostSession session)
    {
        DetachFromSession();
        _attached = session;
        session.Subscribe(this);
    }

    private void DetachFromSession()
    {
        var prev = Interlocked.Exchange(ref _attached, null);
        prev?.Unsubscribe(this);
    }

    private async Task WriteLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var msg in _outbound.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await _channel.SendAsync(msg, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (IOException) { break; }     // client vanished
                catch (ObjectDisposedException) { break; }
            }
        }
        catch (OperationCanceledException) { }
    }
}
