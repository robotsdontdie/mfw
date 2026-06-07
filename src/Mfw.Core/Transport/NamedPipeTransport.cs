using System.Buffers.Binary;
using System.IO.Pipes;
using Mfw.Core.Protocol;

namespace Mfw.Core.Transport;

/// <summary>
/// Helpers for deriving stable pipe names. The Host decides which concrete name to use;
/// these are conveniences so client and host agree on naming.
/// </summary>
public static class PipeNames
{
    /// <summary>The control pipe a client dials to reach the (singleton) host for a given user.</summary>
    public static string Control(string user) => $"mfw-{user}-control";
}

/// <summary>
/// A length-framed <see cref="IMessageChannel"/> over a <see cref="PipeStream"/> (either a
/// <see cref="NamedPipeServerStream"/> or a <see cref="NamedPipeClientStream"/>).
///
/// Frame format on the wire: <c>[int32 little-endian length][payload bytes]</c>, where the
/// payload is <see cref="MessageCodec.Encode(Message)"/>. Reads use <c>ReadExactlyAsync</c>
/// so partial reads never corrupt framing; writes are serialized by a semaphore so concurrent
/// <see cref="SendAsync"/> calls cannot interleave frame bytes.
/// </summary>
public sealed class NamedPipeChannel(PipeStream pipe) : IMessageChannel
{
    /// <summary>Reject absurd frame sizes (corruption / hostile peer). 64 MiB ceiling.</summary>
    private const int MaxFrameLength = 64 * 1024 * 1024;

    private readonly PipeStream _pipe = pipe;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly byte[] _lengthBuffer = new byte[4];
    private int _disposed;

    public async ValueTask SendAsync(Message message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        var payload = MessageCodec.Encode(message);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Write the header and payload as a single buffer so the two WriteAsync calls
            // cannot be split by the kernel into separate, reader-visible chunks, and so we
            // issue exactly one syscall per frame.
            //
            // NOTE: we deliberately do NOT call FlushAsync. For Windows named pipes,
            // PipeStream.Flush maps to FlushFileBuffers, which blocks until the PEER has
            // drained everything it wrote — a deadlock when both sides write before reading.
            // WriteAsync already hands the bytes to the kernel; the peer can read immediately.
            var frame = new byte[header.Length + payload.Length];
            header.CopyTo(frame, 0);
            payload.CopyTo(frame, header.Length);
            await _pipe.WriteAsync(frame, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask<Message?> ReceiveAsync(CancellationToken ct = default)
    {
        // Read the 4-byte length header. A clean EOF here means the peer closed.
        if (!await ReadExactOrEofAsync(_lengthBuffer, ct).ConfigureAwait(false))
            return null;

        var length = BinaryPrimitives.ReadInt32LittleEndian(_lengthBuffer);
        if (length < 0 || length > MaxFrameLength)
            throw new InvalidDataException($"Invalid frame length {length} on named pipe.");

        if (length == 0)
            return MessageCodec.Decode(ReadOnlySpan<byte>.Empty);

        var payload = new byte[length];
        // After a valid header, a truncated payload is a protocol error, not a clean EOF.
        if (!await ReadExactOrEofAsync(payload, ct).ConfigureAwait(false))
            throw new EndOfStreamException("Peer closed mid-frame: payload truncated.");

        return MessageCodec.Decode(payload);
    }

    /// <summary>
    /// Fill <paramref name="buffer"/> completely. Returns true on success, false on a clean
    /// EOF that occurs <em>before any bytes were read</em> (peer closed between frames).
    /// Translates broken-pipe IO errors into a clean EOF (false) so callers see <c>null</c>.
    /// </summary>
    private async ValueTask<bool> ReadExactOrEofAsync(Memory<byte> buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            int n;
            try
            {
                n = await _pipe.ReadAsync(buffer[read..], ct).ConfigureAwait(false);
            }
            catch (IOException) when (read == 0)
            {
                // Broken pipe before this frame started: treat as clean EOF.
                return false;
            }
            catch (ObjectDisposedException) when (read == 0)
            {
                return false;
            }

            if (n == 0)
            {
                // EOF. Clean only if it lands exactly on a frame boundary.
                if (read == 0)
                    return false;
                throw new EndOfStreamException("Peer closed mid-frame.");
            }

            read += n;
        }

        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            await _pipe.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Dispose();
        }
    }
}

/// <summary>
/// Host-side acceptor. Each <see cref="AcceptAsync"/> spins up a fresh
/// <see cref="NamedPipeServerStream"/> on the configured name and waits for one client.
///
/// Host usage:
///   1. Claim singleton ownership first:
///        <c>if (!NamedPipeListener.TryCreateSingletonServer(name, out var claim)) return; // another host owns it</c>
///      Keep <paramref name="claim"/> alive for the host's lifetime (it is the first server
///      instance and holds the name). Service the FIRST client on it by wrapping it:
///        <c>var firstChannel = new NamedPipeChannel(claim); await claim.WaitForConnectionAsync(ct); ...</c>
///   2. For all subsequent clients, loop on a listener constructed with the same name:
///        <c>var listener = new NamedPipeListener(name);
///           while (true) { var ch = await listener.AcceptAsync(ct); _ = Handle(ch); }</c>
///      The normal listener uses <see cref="NamedPipeServerStream.MaxAllowedServerInstances"/>
///      so N concurrent clients are supported alongside the singleton claim.
/// </summary>
public sealed class NamedPipeListener : IChannelListener
{
    private readonly string _pipeName;
    private readonly int _maxInstances;
    private int _disposed;

    /// <param name="pipeName">The pipe name (without the <c>\\.\pipe\</c> prefix).</param>
    /// <param name="singleInstance">
    /// When true, each created server instance is limited to <c>maxNumberOfServerInstances = 1</c>,
    /// which makes the FIRST creation succeed and any concurrent creation of the same name throw
    /// <see cref="IOException"/>. Used for singleton-host enforcement. Default false allows many
    /// concurrent instances (the normal post-claim listener).
    /// </param>
    public NamedPipeListener(string pipeName, bool singleInstance = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
        _pipeName = pipeName;
        _maxInstances = singleInstance ? 1 : NamedPipeServerStream.MaxAllowedServerInstances;
    }

    public async ValueTask<IMessageChannel> AcceptAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var server = CreateServerStream(_pipeName, _maxInstances);
        try
        {
            await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            return new NamedPipeChannel(server);
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Attempt to claim a pipe name as a singleton (max instances = 1). Returns false if the
    /// name is already owned by another process (creation throws <see cref="IOException"/>).
    /// On success, the caller owns <paramref name="server"/> and must dispose it to release the
    /// claim. The returned stream is not yet connected; call <c>WaitForConnectionAsync</c> to
    /// service the first client, or just hold it to reserve the name.
    /// </summary>
    public static bool TryCreateSingletonServer(string pipeName, out NamedPipeServerStream? server)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
        try
        {
            server = CreateServerStream(pipeName, maxInstances: 1);
            return true;
        }
        catch (IOException)
        {
            // All instances of the pipe are busy / name already claimed with maxInstances=1.
            server = null;
            return false;
        }
    }

    /// <summary>
    /// Kernel pipe buffer size (bytes) requested for each direction. A non-zero buffer lets a
    /// small <c>WriteAsync</c> complete immediately into the kernel rather than blocking until
    /// the peer issues a read — important so a sender is never gated on the receiver's timing
    /// (and so sequential send-then-receive patterns do not deadlock). The server owns the
    /// buffer configuration for both directions of the pipe.
    /// </summary>
    internal const int PipeBufferSize = 64 * 1024;

    private static NamedPipeServerStream CreateServerStream(string pipeName, int maxInstances) =>
        new(
            pipeName,
            PipeDirection.InOut,
            maxInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: PipeBufferSize,
            outBufferSize: PipeBufferSize);

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        // Individual accepted server streams are owned by their NamedPipeChannel; nothing to
        // dispose here (the listener itself holds no live stream between accepts).
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Client-side connector. <see cref="ConnectAsync"/> dials the named pipe and returns a
/// connected <see cref="NamedPipeChannel"/>, throwing if no host is reachable within the
/// configured timeout (the caller then launches a host and retries).
/// </summary>
public sealed class NamedPipeConnector(
    string pipeName,
    string serverName = ".",
    int connectTimeoutMs = 2000) : IChannelConnector
{
    private readonly string _pipeName = !string.IsNullOrEmpty(pipeName)
        ? pipeName
        : throw new ArgumentException("Pipe name is required.", nameof(pipeName));
    private readonly string _serverName = serverName;
    private readonly int _connectTimeoutMs = connectTimeoutMs;

    public async ValueTask<IMessageChannel> ConnectAsync(CancellationToken ct = default)
    {
        var client = new NamedPipeClientStream(
            _serverName,
            _pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);

        try
        {
            // Bound the wait so a missing host fails fast; honor caller cancellation too.
            using var timeoutCts = new CancellationTokenSource(_connectTimeoutMs);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            try
            {
                await client.ConnectAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"No host listening on pipe '{_pipeName}' within {_connectTimeoutMs} ms.");
            }

            return new NamedPipeChannel(client);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
