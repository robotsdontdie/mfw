using System.Text;
using Mfw.Core.ClientIo;

namespace Mfw.Tests.ClientIo;

public sealed class InMemoryConsoleIoTests
{
    // All async waits are bounded so a regression cannot hang the test run.
    private static CancellationToken Timeout(int seconds = 5) =>
        new CancellationTokenSource(TimeSpan.FromSeconds(seconds)).Token;

    [Fact]
    public async Task ReadAsync_returns_fed_bytes()
    {
        await using var io = new InMemoryConsoleIo(80, 24);
        io.FeedInput(new byte[] { 1, 2, 3 });

        var buffer = new byte[16];
        int n = await io.ReadAsync(buffer, Timeout());

        Assert.Equal(3, n);
        Assert.Equal(new byte[] { 1, 2, 3 }, buffer.AsSpan(0, n).ToArray());
    }

    [Fact]
    public async Task FeedInput_multiple_feeds_concatenate()
    {
        await using var io = new InMemoryConsoleIo(80, 24);
        io.FeedInput("ab");
        io.FeedInput("cd");

        var buffer = new byte[16];
        var collected = new List<byte>();
        // Drain until we have all 4 bytes (reads return only already-available bytes).
        while (collected.Count < 4)
        {
            int n = await io.ReadAsync(buffer, Timeout());
            Assert.True(n > 0);
            collected.AddRange(buffer.AsSpan(0, n).ToArray());
        }

        Assert.Equal("abcd", Encoding.UTF8.GetString(collected.ToArray()));
    }

    [Fact]
    public async Task ReadAsync_blocks_until_input_arrives()
    {
        await using var io = new InMemoryConsoleIo(80, 24);
        var buffer = new byte[16];

        // Start the read before any input exists.
        ValueTask<int> readTask = io.ReadAsync(buffer, Timeout());
        Assert.False(readTask.IsCompleted, "read should block while no input is available");

        io.FeedInput("hi");
        int n = await readTask;

        Assert.Equal(2, n);
        Assert.Equal("hi", Encoding.UTF8.GetString(buffer, 0, n));
    }

    [Fact]
    public async Task CompleteInput_makes_ReadAsync_return_zero_after_drain()
    {
        await using var io = new InMemoryConsoleIo(80, 24);
        io.FeedInput("x");
        io.CompleteInput();

        var buffer = new byte[16];
        int first = await io.ReadAsync(buffer, Timeout());
        Assert.Equal(1, first);

        int second = await io.ReadAsync(buffer, Timeout());
        Assert.Equal(0, second); // end of input
    }

    [Fact]
    public async Task DisposeAsync_makes_ReadAsync_return_zero()
    {
        var io = new InMemoryConsoleIo(80, 24);
        await io.DisposeAsync();

        var buffer = new byte[16];
        int n = await io.ReadAsync(buffer, Timeout());
        Assert.Equal(0, n);
    }

    [Fact]
    public async Task WriteAsync_is_captured_and_roundtrips_utf8()
    {
        await using var io = new InMemoryConsoleIo(80, 24);
        const string text = "héllo ☃"; // includes multi-byte UTF-8 (é, snowman)
        byte[] bytes = Encoding.UTF8.GetBytes(text);

        await io.WriteAsync(bytes.AsMemory(0, 3), Timeout());
        await io.WriteAsync(bytes.AsMemory(3), Timeout());

        Assert.Equal(bytes, io.GetWritten());
        Assert.Equal(text, io.GetWrittenText());
    }

    [Fact]
    public void SetSize_updates_size_and_raises_resized()
    {
        using var io = new InMemoryConsoleIoDisposeGuard(new InMemoryConsoleIo(80, 24));
        var console = io.Value;

        ConsoleSize? raised = null;
        console.Resized += s => raised = s;

        console.SetSize(120, 40);

        Assert.Equal(new ConsoleSize(120, 40), console.Size);
        Assert.Equal(new ConsoleSize(120, 40), raised);
    }

    [Fact]
    public void EnterRawMode_sets_flag()
    {
        var io = new InMemoryConsoleIo(80, 24);
        Assert.False(io.RawModeEntered);

        io.EnterRawMode();

        Assert.True(io.RawModeEntered);
    }

    [Fact]
    public async Task ReadAsync_honors_cancellation()
    {
        await using var io = new InMemoryConsoleIo(80, 24);
        var buffer = new byte[16];

        using var cts = new CancellationTokenSource();
        ValueTask<int> readTask = io.ReadAsync(buffer, cts.Token);
        Assert.False(readTask.IsCompleted);

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await readTask);
    }

    // Small sync-disposal helper so a synchronous test can still ensure cleanup.
    private sealed class InMemoryConsoleIoDisposeGuard(InMemoryConsoleIo value) : IDisposable
    {
        public InMemoryConsoleIo Value { get; } = value;

        public void Dispose() => Value.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
