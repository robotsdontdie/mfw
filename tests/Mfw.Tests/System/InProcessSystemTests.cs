using Mfw.Core.Client;
using Mfw.Core.ClientIo;
using Mfw.Core.Hosting;
using Mfw.Core.Pty;
using Mfw.Core.Server;
using Mfw.Core.Transport;

namespace Mfw.Tests.System;

/// <summary>
/// System test "mode 1": the client and host run concurrently in one process,
/// sharing an in-memory (fake) transport. This is only possible because neither
/// mode holds static state — both are plain objects wired via injected
/// dependencies (transport, PTY factory, console, host launcher).
/// </summary>
public sealed class InProcessSystemTests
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
    public async Task Input_RoundTrips_AndRendersToScreen()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var rendezvous = new InMemoryRendezvous();

        await using var host = new Host(rendezvous.Listener, new HostOptions
        {
            PtyFactory = (_, _, _) => new FakePtySession { EchoInput = true },
        });
        var hostTask = host.RunAsync(cts.Token);

        var client = new Client(rendezvous.Connector, new NullHostLauncher());
        var console = new InMemoryConsoleIo(80, 25);
        var run = client.RunInteractiveAsync(InteractiveRequest.New(), console, cts.Token);

        // Wait until the client has entered raw mode and painted the initial snapshot.
        await WaitUntilAsync(() => console.RawModeEntered, cts.Token);
        await WaitUntilAsync(() => console.GetWrittenText().Length > 0, cts.Token);

        console.FeedInput("hello world");

        await WaitUntilAsync(
            () => console.GetWrittenText().Contains("hello world", StringComparison.Ordinal),
            cts.Token);

        Assert.Contains("hello world", console.GetWrittenText(), StringComparison.Ordinal);

        console.CompleteInput();
        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task TwoClients_AttachedToSameSession_SeeSameScreen()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var rendezvous = new InMemoryRendezvous();

        await using var host = new Host(rendezvous.Listener, new HostOptions
        {
            PtyFactory = (_, _, _) => new FakePtySession { EchoInput = true },
        });
        _ = host.RunAsync(cts.Token);

        // Client 1 creates a session and types text.
        var client1 = new Client(rendezvous.Connector, new NullHostLauncher());
        var console1 = new InMemoryConsoleIo(80, 25);
        var run1 = client1.RunInteractiveAsync(InteractiveRequest.New(), console1, cts.Token);

        await WaitUntilAsync(() => console1.GetWrittenText().Length > 0, cts.Token);
        console1.FeedInput("shared screen");
        await WaitUntilAsync(
            () => console1.GetWrittenText().Contains("shared screen", StringComparison.Ordinal),
            cts.Token);

        // Discover the session id via a separate control client.
        var control = new Client(rendezvous.Connector, new NullHostLauncher());
        var sessions = await control.ListSessionsAsync(cts.Token);
        Assert.Single(sessions);
        int id = sessions[0].Id;

        // Client 2 attaches to the same session and should receive the same screen.
        var client2 = new Client(rendezvous.Connector, new NullHostLauncher());
        var console2 = new InMemoryConsoleIo(80, 25);
        var run2 = client2.RunInteractiveAsync(InteractiveRequest.Attach(id), console2, cts.Token);

        await WaitUntilAsync(
            () => console2.GetWrittenText().Contains("shared screen", StringComparison.Ordinal),
            cts.Token);

        Assert.Contains("shared screen", console2.GetWrittenText(), StringComparison.Ordinal);

        cts.Cancel();
        try { await Task.WhenAll(run1, run2); } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task DetachChord_EndsInteractiveSession_LeavesSessionAlive()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var rendezvous = new InMemoryRendezvous();

        await using var host = new Host(rendezvous.Listener, new HostOptions
        {
            PtyFactory = (_, _, _) => new FakePtySession { EchoInput = true },
        });
        _ = host.RunAsync(cts.Token);

        var client = new Client(rendezvous.Connector, new NullHostLauncher());
        var console = new InMemoryConsoleIo(80, 25);
        var run = client.RunInteractiveAsync(InteractiveRequest.New(), console, cts.Token);

        await WaitUntilAsync(() => console.GetWrittenText().Length > 0, cts.Token);

        // Send the detach chord: Ctrl-A then 'd'.
        console.FeedInput(new byte[] { 0x01, (byte)'d' });

        // The interactive run should complete (detached) on its own, not via cancellation.
        var completed = await Task.WhenAny(run, Task.Delay(5000, cts.Token));
        Assert.Same(run, completed);
        Assert.Equal(0, await run);

        // The session is still alive on the host after detach.
        var control = new Client(rendezvous.Connector, new NullHostLauncher());
        var sessions = await control.ListSessionsAsync(cts.Token);
        Assert.Single(sessions);

        cts.Cancel();
    }
}
