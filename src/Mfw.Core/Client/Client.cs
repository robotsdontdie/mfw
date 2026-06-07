using Mfw.Core.ClientIo;
using Mfw.Core.Hosting;
using Mfw.Core.Protocol;
using Mfw.Core.Transport;

namespace Mfw.Core.Client;

/// <summary>What the interactive client should do once connected.</summary>
public sealed record InteractiveRequest
{
    /// <summary>Attach to this existing session id, or null to create a new one.</summary>
    public int? AttachSessionId { get; init; }

    /// <summary>Shell to launch when creating a new session (null = host default).</summary>
    public string? Shell { get; init; }

    public static InteractiveRequest New(string? shell = null) => new() { Shell = shell };
    public static InteractiveRequest Attach(int sessionId) => new() { AttachSessionId = sessionId };
}

/// <summary>
/// The client mode object. Connects to a host (launching one if needed), and
/// either performs a one-shot control action (list/kill) or runs the interactive
/// attach loop. Holds no static state.
/// </summary>
public sealed class Client
{
    private const byte Prefix = 0x01;     // Ctrl-A
    private const byte DetachKey = (byte)'d';

    private readonly IChannelConnector _connector;
    private readonly IHostLauncher _launcher;
    private readonly TimeSpan _connectTimeout;

    public Client(IChannelConnector connector, IHostLauncher launcher, TimeSpan? connectTimeout = null)
    {
        _connector = connector;
        _launcher = launcher;
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(5);
    }

    /// <summary>List sessions on the host (launching one if none is running).</summary>
    public async Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(CancellationToken ct = default)
    {
        await using var channel = await ConnectWithLaunchAsync(ct).ConfigureAwait(false);
        await channel.SendAsync(new ListSessionsMessage(), ct).ConfigureAwait(false);
        while (await channel.ReceiveAsync(ct).ConfigureAwait(false) is { } msg)
        {
            if (msg is SessionListMessage list)
                return list.Sessions;
        }
        return Array.Empty<SessionInfo>();
    }

    /// <summary>Request that the host kill a session.</summary>
    public async Task KillSessionAsync(int sessionId, CancellationToken ct = default)
    {
        await using var channel = await ConnectWithLaunchAsync(ct).ConfigureAwait(false);
        await channel.SendAsync(new KillSessionMessage(sessionId), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Run the interactive session: paint the host's screen to <paramref name="console"/>
    /// and forward keystrokes. Returns the child's exit code, or 0 on detach.
    /// </summary>
    public async Task<int> RunInteractiveAsync(
        InteractiveRequest request, IConsoleIo console, CancellationToken ct = default)
    {
        console.EnterRawMode();
        await using var channel = await ConnectWithLaunchAsync(ct).ConfigureAwait(false);

        var size = console.Size;
        if (request.AttachSessionId is { } id)
            await channel.SendAsync(new AttachMessage(id, size.Cols, size.Rows), ct).ConfigureAwait(false);
        else
            await channel.SendAsync(new CreateSessionMessage(request.Shell, size.Cols, size.Rows), ct).ConfigureAwait(false);

        await console.WriteAsync(VtRenderer.SessionStart(), ct).ConfigureAwait(false);

        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int exitCode = 0;

        void OnResized(ConsoleSize s) =>
            _ = channel.SendAsync(new ResizeMessage(s.Cols, s.Rows), loopCts.Token).AsTask();
        console.Resized += OnResized;

        var inputTask = ForwardInputAsync(console, channel, loopCts);
        try
        {
            exitCode = await ReceiveAndRenderAsync(console, channel, loopCts.Token).ConfigureAwait(false);
        }
        finally
        {
            loopCts.Cancel();
            console.Resized -= OnResized;
            try { await inputTask.ConfigureAwait(false); } catch (Exception) { }
            try { await console.WriteAsync(VtRenderer.SessionEnd(), CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { }
        }
        return exitCode;
    }

    private async Task<int> ReceiveAndRenderAsync(
        IConsoleIo console, IMessageChannel channel, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var msg = await channel.ReceiveAsync(ct).ConfigureAwait(false);
                if (msg is null) break; // host gone

                switch (msg)
                {
                    case ScreenSnapshotMessage snap:
                        await console.WriteAsync(VtRenderer.RenderSnapshot(snap.Snapshot), ct).ConfigureAwait(false);
                        break;
                    case ScreenDeltaMessage delta:
                        await console.WriteAsync(VtRenderer.RenderDelta(delta.Delta), ct).ConfigureAwait(false);
                        break;
                    case SessionExitedMessage exited:
                        return exited.ExitCode;
                    case ErrorMessage err:
                        await WriteLineAsync(console, $"\r\nmfw: {err.Text}\r\n", ct).ConfigureAwait(false);
                        return 1;
                }
            }
        }
        catch (OperationCanceledException) { /* detached or shutting down */ }
        catch (ObjectDisposedException) { /* console or channel closed */ }
        return 0;
    }

    private async Task ForwardInputAsync(
        IConsoleIo console, IMessageChannel channel, CancellationTokenSource loopCts)
    {
        var buffer = new byte[4096];
        bool prefixActive = false;
        var ct = loopCts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n;
                try { n = await console.ReadAsync(buffer, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                if (n == 0) break;

                var (toSend, detach) = ProcessInput(buffer.AsSpan(0, n), ref prefixActive);
                if (toSend.Count > 0)
                    await channel.SendAsync(new InputMessage(toSend.ToArray()), ct).ConfigureAwait(false);
                if (detach)
                {
                    try { await channel.SendAsync(new DetachMessage(), ct).ConfigureAwait(false); } catch (Exception) { }
                    loopCts.Cancel();
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    /// <summary>
    /// Filter the Ctrl-A detach chord out of the input stream. Ctrl-A d detaches;
    /// Ctrl-A Ctrl-A sends a literal Ctrl-A; Ctrl-A &lt;other&gt; passes both through.
    /// </summary>
    internal static (List<byte> ToSend, bool Detach) ProcessInput(ReadOnlySpan<byte> input, ref bool prefixActive)
    {
        var outBytes = new List<byte>(input.Length);
        foreach (var b in input)
        {
            if (prefixActive)
            {
                prefixActive = false;
                if (b == DetachKey || b == (byte)'D')
                    return (outBytes, true);
                if (b == Prefix) { outBytes.Add(Prefix); }
                else { outBytes.Add(Prefix); outBytes.Add(b); }
            }
            else if (b == Prefix)
            {
                prefixActive = true;
            }
            else
            {
                outBytes.Add(b);
            }
        }
        return (outBytes, false);
    }

    private async Task<IMessageChannel> ConnectWithLaunchAsync(CancellationToken ct)
    {
        try
        {
            return await _connector.ConnectAsync(ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // No host reachable: launch one and retry until the connect timeout.
        }

        _launcher.EnsureHostStarted();

        var deadline = DateTime.UtcNow + _connectTimeout;
        Exception? last = null;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            try { return await _connector.ConnectAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) { last = ex; }
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        throw new IOException("Could not connect to the mfw host.", last);
    }

    private static ValueTask WriteLineAsync(IConsoleIo console, string text, CancellationToken ct)
        => console.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text), ct);
}
