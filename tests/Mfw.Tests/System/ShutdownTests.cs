using Mfw.Core.Client;
using Mfw.Core.ClientIo;
using Mfw.Core.Hosting;
using Mfw.Core.Pty;
using Mfw.Core.Server;
using Mfw.Core.Transport;

namespace Mfw.Tests.System;

/// <summary>
/// Tests for the shutdown feature: a client can signal a running host to terminate
/// all sessions and exit, and the signal cleanly reports whether a host was reachable.
/// </summary>
public sealed class ShutdownTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("Condition not met in time.");
            await Task.Delay(20, ct);
        }
    }

    [Fact]
    public async Task ShutdownHost_WithRunningSession_ExitsHost_AndReturnsTrue()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var rendezvous = new InMemoryRendezvous();

        await using var host = new Host(rendezvous.Listener, new HostOptions
        {
            PtyFactory = (_, _, _) => new FakePtySession { EchoInput = true },
        });
        var hostTask = host.RunAsync(cts.Token);

        // A client creates and stays attached to a live session.
        var client = new Client(rendezvous.Connector, new NullHostLauncher());
        var console = new InMemoryConsoleIo(80, 25);
        var run = client.RunInteractiveAsync(InteractiveRequest.New(), console, cts.Token);
        await WaitUntilAsync(() => console.GetWrittenText().Length > 0, cts.Token);

        // A separate control client signals the host to shut down.
        var control = new Client(rendezvous.Connector, new NullHostLauncher());
        bool ok = await control.ShutdownHostAsync(cts.Token);
        Assert.True(ok);

        // The host's run loop should complete (host exited) within a bounded time.
        var completed = await Task.WhenAny(hostTask, Task.Delay(5000, cts.Token));
        Assert.Same(hostTask, completed);
        await hostTask; // surface any exception

        // The interactive client loop ends once the host tears the connection down.
        try { await run.WaitAsync(TimeSpan.FromSeconds(5), cts.Token); } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task ShutdownHost_NoHostListening_ReturnsFalse()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var rendezvous = new InMemoryRendezvous();

        // Dispose the listener so a connect attempt throws (no host accepting).
        await rendezvous.Listener.DisposeAsync();

        var client = new Client(rendezvous.Connector, new NullHostLauncher());
        bool ok = await client.ShutdownHostAsync(cts.Token);
        Assert.False(ok);
    }
}
