using Mfw.Core.Protocol;
using Mfw.Core.Transport;

namespace Mfw.Tests.Transport;

/// <summary>Tests for <see cref="InMemoryTransport"/>, <see cref="InMemoryRendezvous"/>.</summary>
public class InMemoryTransportTests
{
    private static CancellationTokenSource Timeout() => new(TimeSpan.FromSeconds(5));

    [Fact]
    public async Task Pair_SendsBothDirections_InOrder()
    {
        using var cts = Timeout();
        var (client, server) = InMemoryTransport.CreatePair();

        // client -> server
        await client.SendAsync(new InputMessage([1, 2, 3]), cts.Token);
        await client.SendAsync(new ResizeMessage(80, 24), cts.Token);

        var r1 = await server.ReceiveAsync(cts.Token);
        var r2 = await server.ReceiveAsync(cts.Token);
        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.IsType<InputMessage>(r1).Data);
        Assert.Equal(new ResizeMessage(80, 24), r2);

        // server -> client
        await server.SendAsync(new SessionCreatedMessage(11), cts.Token);
        var r3 = await client.ReceiveAsync(cts.Token);
        Assert.Equal(new SessionCreatedMessage(11), r3);

        await client.DisposeAsync();
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Receive_ReturnsNull_AfterPeerDispose()
    {
        using var cts = Timeout();
        var (client, server) = InMemoryTransport.CreatePair();

        await client.SendAsync(new DetachMessage(), cts.Token);
        await client.DisposeAsync();

        // Buffered message is still delivered first...
        var buffered = await server.ReceiveAsync(cts.Token);
        Assert.Equal(new DetachMessage(), buffered);

        // ...then EOF surfaces as null.
        var eof = await server.ReceiveAsync(cts.Token);
        Assert.Null(eof);

        await server.DisposeAsync();
    }

    [Fact]
    public async Task ConnectorListener_DeliversMessages()
    {
        using var cts = Timeout();
        var rendezvous = new InMemoryRendezvous();
        await using var listener = rendezvous.Listener;
        var connector = rendezvous.Connector;

        var acceptTask = listener.AcceptAsync(cts.Token);
        var client = await connector.ConnectAsync(cts.Token);
        var server = await acceptTask;

        await client.SendAsync(new CreateSessionMessage("pwsh", 80, 24), cts.Token);
        var received = await server.ReceiveAsync(cts.Token);
        Assert.Equal(new CreateSessionMessage("pwsh", 80, 24), received);

        await server.SendAsync(new SessionCreatedMessage(1), cts.Token);
        Assert.Equal(new SessionCreatedMessage(1), await client.ReceiveAsync(cts.Token));

        await client.DisposeAsync();
        await server.DisposeAsync();
    }

    [Fact]
    public async Task TwoConcurrentConnections_AreIndependent()
    {
        using var cts = Timeout();
        var rendezvous = new InMemoryRendezvous();
        await using var listener = rendezvous.Listener;
        var connector = rendezvous.Connector;

        var clientA = await connector.ConnectAsync(cts.Token);
        var clientB = await connector.ConnectAsync(cts.Token);
        var serverA = await listener.AcceptAsync(cts.Token);
        var serverB = await listener.AcceptAsync(cts.Token);

        await clientA.SendAsync(new KillSessionMessage(100), cts.Token);
        await clientB.SendAsync(new KillSessionMessage(200), cts.Token);

        // Each server only sees its own client's traffic.
        Assert.Equal(new KillSessionMessage(100), await serverA.ReceiveAsync(cts.Token));
        Assert.Equal(new KillSessionMessage(200), await serverB.ReceiveAsync(cts.Token));

        // Disposing A does not affect B.
        await clientA.DisposeAsync();
        Assert.Null(await serverA.ReceiveAsync(cts.Token));

        await clientB.SendAsync(new DetachMessage(), cts.Token);
        Assert.Equal(new DetachMessage(), await serverB.ReceiveAsync(cts.Token));

        await clientB.DisposeAsync();
        await serverA.DisposeAsync();
        await serverB.DisposeAsync();
    }

    [Fact]
    public async Task Accept_RespectsCancellation()
    {
        var rendezvous = new InMemoryRendezvous();
        await using var listener = rendezvous.Listener;
        using var cts = new CancellationTokenSource(100);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await listener.AcceptAsync(cts.Token));
    }
}
