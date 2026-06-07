using System.IO.Pipes;
using Mfw.Core.Protocol;
using Mfw.Core.Transport;

namespace Mfw.Tests.Transport;

/// <summary>
/// Tests for the named-pipe transport using real pipes in-process. Each test uses a unique
/// pipe name (Guid) and short timeouts so failures surface quickly and never hang.
/// </summary>
public class NamedPipeTransportTests
{
    private static string UniquePipeName() => $"mfw-test-{Guid.NewGuid():N}";

    private static CancellationTokenSource Timeout() => new(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task ExchangesMessagesBothDirections()
    {
        using var cts = Timeout();
        var pipeName = UniquePipeName();

        await using var listener = new NamedPipeListener(pipeName);
        var connector = new NamedPipeConnector(pipeName);

        var acceptTask = listener.AcceptAsync(cts.Token).AsTask();
        var clientTask = connector.ConnectAsync(cts.Token).AsTask();

        var server = await acceptTask;
        var client = await clientTask;

        try
        {
            // client -> server
            await client.SendAsync(new CreateSessionMessage("pwsh.exe", 120, 40), cts.Token);
            await client.SendAsync(new InputMessage([0x00, 0x1B, 0xFF]), cts.Token);

            Assert.Equal(
                new CreateSessionMessage("pwsh.exe", 120, 40),
                await server.ReceiveAsync(cts.Token));
            var input = Assert.IsType<InputMessage>(await server.ReceiveAsync(cts.Token));
            Assert.Equal(new byte[] { 0x00, 0x1B, 0xFF }, input.Data);

            // server -> client, including a screen snapshot
            var snapshot = new ScreenSnapshot(
                2, 1,
                new ScreenCell[]
                {
                    new('O', (1 << 24) | 0x00FF00, -1, CellFlags.Bold),
                    new('k', 3, 4, CellFlags.Underline),
                },
                new CursorState(0, 1, true));
            await server.SendAsync(new ScreenSnapshotMessage(snapshot), cts.Token);
            await server.SendAsync(new SessionExitedMessage(1, 0), cts.Token);

            var snapMsg = Assert.IsType<ScreenSnapshotMessage>(await client.ReceiveAsync(cts.Token));
            Assert.Equal(snapshot.Cells, snapMsg.Snapshot.Cells);
            Assert.Equal(snapshot.Cursor, snapMsg.Snapshot.Cursor);
            Assert.Equal(new SessionExitedMessage(1, 0), await client.ReceiveAsync(cts.Token));
        }
        finally
        {
            await client.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task ClientReceive_ReturnsNull_AfterServerDispose()
    {
        using var cts = Timeout();
        var pipeName = UniquePipeName();

        await using var listener = new NamedPipeListener(pipeName);
        var connector = new NamedPipeConnector(pipeName);

        var acceptTask = listener.AcceptAsync(cts.Token).AsTask();
        var client = await connector.ConnectAsync(cts.Token);
        var server = await acceptTask;

        // Send one message, then close the server side.
        await server.SendAsync(new DetachMessage(), cts.Token);
        await server.DisposeAsync();

        // Buffered message arrives first, then clean EOF as null.
        Assert.Equal(new DetachMessage(), await client.ReceiveAsync(cts.Token));
        Assert.Null(await client.ReceiveAsync(cts.Token));

        await client.DisposeAsync();
    }

    [Fact]
    public async Task Connector_Throws_WhenNoHost()
    {
        var pipeName = UniquePipeName();
        var connector = new NamedPipeConnector(pipeName, ".", connectTimeoutMs: 300);

        await Assert.ThrowsAnyAsync<Exception>(
            async () => await connector.ConnectAsync(CancellationToken.None));
    }

    [Fact]
    public void SingletonClaim_SecondClaimFails_ThenReleasable()
    {
        var pipeName = UniquePipeName();

        // First claim succeeds.
        Assert.True(NamedPipeListener.TryCreateSingletonServer(pipeName, out var first));
        Assert.NotNull(first);

        // Second concurrent claim of the same singleton name fails fast.
        Assert.False(NamedPipeListener.TryCreateSingletonServer(pipeName, out var second));
        Assert.Null(second);

        // Release the claim.
        first!.Dispose();

        // After release, the name can be claimed again.
        Assert.True(NamedPipeListener.TryCreateSingletonServer(pipeName, out var third));
        Assert.NotNull(third);
        third!.Dispose();
    }

    [Fact]
    public async Task SingletonClaim_CanServiceFirstClient()
    {
        using var cts = Timeout();
        var pipeName = UniquePipeName();

        // Host claims singleton ownership and services the first client directly on the claim.
        Assert.True(NamedPipeListener.TryCreateSingletonServer(pipeName, out var claim));
        await using var serverChannel = new NamedPipeChannel(claim!);

        var waitTask = claim!.WaitForConnectionAsync(cts.Token);
        var connector = new NamedPipeConnector(pipeName);
        await using var client = await connector.ConnectAsync(cts.Token);
        await waitTask;

        await client.SendAsync(new ListSessionsMessage(), cts.Token);
        Assert.Equal(new ListSessionsMessage(), await serverChannel.ReceiveAsync(cts.Token));
    }
}
