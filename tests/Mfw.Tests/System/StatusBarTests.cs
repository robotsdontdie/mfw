using Mfw.Core.Client;
using Mfw.Core.ClientIo;
using Mfw.Core.Hosting;
using Mfw.Core.Protocol;
using Mfw.Core.Pty;
using Mfw.Core.Server;
using Mfw.Core.Transport;

namespace Mfw.Tests.System;

/// <summary>
/// In-process system tests for the status bar feature: reserved rows, status/menu
/// line content, and the Ctrl-A chord commands (new / next / prev). Reuses the
/// InMemoryRendezvous + Host(FakePtySession) + InMemoryConsoleIo wiring.
/// </summary>
public sealed class StatusBarTests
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

    private static Host NewHost(InMemoryRendezvous r) => new(r.Listener, new HostOptions
    {
        PtyFactory = (_, _, _) => new FakePtySession { EchoInput = true },
    });

    [Fact]
    public async Task ReportedSessionSize_IsTwoRowsLessThanConsole()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var rendezvous = new InMemoryRendezvous();
        await using var host = NewHost(rendezvous);
        _ = host.RunAsync(cts.Token);

        var client = new Client(rendezvous.Connector, new NullHostLauncher());
        var console = new InMemoryConsoleIo(80, 25);
        var run = client.RunInteractiveAsync(InteractiveRequest.New(), console, cts.Token);

        await WaitUntilAsync(() => console.GetWrittenText().Length > 0, cts.Token);

        var control = new Client(rendezvous.Connector, new NullHostLauncher());
        IReadOnlyList<SessionInfo> sessions = Array.Empty<SessionInfo>();
        await WaitUntilAsync(() =>
        {
            sessions = control.ListSessionsAsync(cts.Token).GetAwaiter().GetResult();
            return sessions.Count == 1;
        }, cts.Token);

        Assert.Equal(80, sessions[0].Cols);
        Assert.Equal(23, sessions[0].Rows); // 25 - 2 reserved status rows

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task StatusLine_ShowsMfwAndSessionId_AfterAttach()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var rendezvous = new InMemoryRendezvous();
        await using var host = NewHost(rendezvous);
        _ = host.RunAsync(cts.Token);

        var client = new Client(rendezvous.Connector, new NullHostLauncher());
        var console = new InMemoryConsoleIo(80, 25);
        var run = client.RunInteractiveAsync(InteractiveRequest.New(), console, cts.Token);

        // Discover the assigned id via a control client.
        var control = new Client(rendezvous.Connector, new NullHostLauncher());
        int id = 0;
        await WaitUntilAsync(() =>
        {
            var s = control.ListSessionsAsync(cts.Token).GetAwaiter().GetResult();
            if (s.Count == 1) { id = s[0].Id; return true; }
            return false;
        }, cts.Token);

        await WaitUntilAsync(
            () => console.GetWrittenText().Contains($"session {id}", StringComparison.Ordinal),
            cts.Token);

        var text = console.GetWrittenText();
        Assert.Contains("mfw", text, StringComparison.Ordinal);
        Assert.Contains("session", text, StringComparison.Ordinal);
        Assert.Contains(id.ToString(), text, StringComparison.Ordinal);

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task MenuLine_ShowsHint_ThenCommands_WhenChordActivated()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var rendezvous = new InMemoryRendezvous();
        await using var host = NewHost(rendezvous);
        _ = host.RunAsync(cts.Token);

        var client = new Client(rendezvous.Connector, new NullHostLauncher());
        var console = new InMemoryConsoleIo(80, 25);
        var run = client.RunInteractiveAsync(InteractiveRequest.New(), console, cts.Token);

        // Default hint is present before any chord.
        await WaitUntilAsync(
            () => console.GetWrittenText().Contains("Ctrl-A", StringComparison.Ordinal),
            cts.Token);

        // Activate the chord; the menu should now list the available commands.
        console.FeedInput(new byte[] { 0x01 });
        await WaitUntilAsync(
            () => console.GetWrittenText().Contains("detach", StringComparison.Ordinal),
            cts.Token);

        var text = console.GetWrittenText();
        Assert.Contains("detach", text, StringComparison.Ordinal);
        Assert.Contains("new", text, StringComparison.Ordinal);
        Assert.Contains("next", text, StringComparison.Ordinal);

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task ChordNew_CreatesSecondSession()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var rendezvous = new InMemoryRendezvous();
        await using var host = NewHost(rendezvous);
        _ = host.RunAsync(cts.Token);

        var client = new Client(rendezvous.Connector, new NullHostLauncher());
        var console = new InMemoryConsoleIo(80, 25);
        var run = client.RunInteractiveAsync(InteractiveRequest.New(), console, cts.Token);

        var control = new Client(rendezvous.Connector, new NullHostLauncher());
        await WaitUntilAsync(
            () => control.ListSessionsAsync(cts.Token).GetAwaiter().GetResult().Count == 1,
            cts.Token);

        // Ctrl-A c -> new session.
        console.FeedInput(new byte[] { 0x01, (byte)'c' });

        await WaitUntilAsync(
            () => control.ListSessionsAsync(cts.Token).GetAwaiter().GetResult().Count == 2,
            cts.Token);

        Assert.Equal(2, (await control.ListSessionsAsync(cts.Token)).Count);

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task ChordNext_SwitchesToAnotherSession()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var rendezvous = new InMemoryRendezvous();
        await using var host = NewHost(rendezvous);
        _ = host.RunAsync(cts.Token);

        var client = new Client(rendezvous.Connector, new NullHostLauncher());
        var console = new InMemoryConsoleIo(80, 25);
        var run = client.RunInteractiveAsync(InteractiveRequest.New(), console, cts.Token);

        var control = new Client(rendezvous.Connector, new NullHostLauncher());
        await WaitUntilAsync(
            () => control.ListSessionsAsync(cts.Token).GetAwaiter().GetResult().Count == 1,
            cts.Token);

        int firstId = (await control.ListSessionsAsync(cts.Token))[0].Id;

        // Create a second session via the chord, then ensure we observe its id in the bar.
        console.FeedInput(new byte[] { 0x01, (byte)'c' });
        await WaitUntilAsync(
            () => control.ListSessionsAsync(cts.Token).GetAwaiter().GetResult().Count == 2,
            cts.Token);

        int secondId = (await control.ListSessionsAsync(cts.Token))
            .Select(s => s.Id).First(idv => idv != firstId);

        // We should currently be attached to the second (newly created) session.
        await WaitUntilAsync(
            () => console.GetWrittenText().Contains($"session {secondId}", StringComparison.Ordinal),
            cts.Token);

        // Ctrl-A n -> wrap to the other session (the first one).
        console.FeedInput(new byte[] { 0x01, (byte)'n' });

        await WaitUntilAsync(
            () => console.GetWrittenText().Contains($"session {firstId}", StringComparison.Ordinal),
            cts.Token);

        Assert.Contains($"session {firstId}", console.GetWrittenText(), StringComparison.Ordinal);

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
    }
}
