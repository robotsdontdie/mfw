using System.Text;
using Mfw.Core.Pty;

namespace Mfw.Tests.Pty;

/// <summary>
/// Tests for <see cref="FakePtySession"/>. These never touch native APIs and always run.
/// </summary>
public class FakePtySessionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task EmitOutput_IsReadableFromOutput()
    {
        await using var pty = new FakePtySession();
        var payload = Encoding.UTF8.GetBytes("hello from pty");
        pty.EmitOutput(payload);

        var buf = new byte[payload.Length];
        int read = await ReadExactlyAsync(pty.Output, buf, payload.Length);

        Assert.Equal(payload.Length, read);
        Assert.Equal("hello from pty", Encoding.UTF8.GetString(buf));
    }

    [Fact]
    public async Task Input_BytesAreObservable()
    {
        await using var pty = new FakePtySession();
        var bytes = Encoding.UTF8.GetBytes("echo test\r\n");
        await pty.Input.WriteAsync(bytes);
        await pty.Input.FlushAsync();

        Assert.Equal(bytes, pty.ReadInput());
    }

    [Fact]
    public async Task EchoInput_EmitsWrittenBytesToOutput()
    {
        await using var pty = new FakePtySession { EchoInput = true };
        var bytes = Encoding.UTF8.GetBytes("xyz");
        await pty.Input.WriteAsync(bytes);

        var buf = new byte[bytes.Length];
        int read = await ReadExactlyAsync(pty.Output, buf, bytes.Length);

        Assert.Equal(bytes.Length, read);
        Assert.Equal("xyz", Encoding.UTF8.GetString(buf));
    }

    [Fact]
    public async Task Resize_RecordsLastSize()
    {
        await using var pty = new FakePtySession();
        pty.Resize(120, 40);
        Assert.Equal((120, 40), pty.LastSize);
    }

    [Fact]
    public async Task SignalExit_CompletesWaitAndSetsState()
    {
        await using var pty = new FakePtySession();
        Assert.False(pty.HasExited);

        pty.SignalExit(42);

        using var cts = new CancellationTokenSource(Timeout);
        await pty.WaitForExitAsync(cts.Token);

        Assert.True(pty.HasExited);
        Assert.Equal(42, pty.ExitCode);
    }

    [Fact]
    public async Task Kill_SignalsExit()
    {
        await using var pty = new FakePtySession();
        pty.Kill();

        using var cts = new CancellationTokenSource(Timeout);
        await pty.WaitForExitAsync(cts.Token);

        Assert.True(pty.HasExited);
        Assert.Equal(1, pty.ExitCode);
    }

    [Fact]
    public async Task WaitForExitAsync_HonorsCancellation()
    {
        await using var pty = new FakePtySession();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => pty.WaitForExitAsync(cts.Token));
    }

    [Fact]
    public async Task SignalExit_UnblocksPendingOutputRead()
    {
        await using var pty = new FakePtySession();
        var buf = new byte[16];

        // Start a read that will block until exit signals EOF.
        var readTask = pty.Output.ReadAsync(buf).AsTask();
        Assert.False(readTask.IsCompleted);

        pty.SignalExit(0);

        var completed = await Task.WhenAny(readTask, Task.Delay(Timeout));
        Assert.Same(readTask, completed);
        Assert.Equal(0, await readTask); // EOF
    }

    private static async Task<int> ReadExactlyAsync(Stream s, byte[] buf, int count)
    {
        int total = 0;
        using var cts = new CancellationTokenSource(Timeout);
        while (total < count)
        {
            int n = await s.ReadAsync(buf.AsMemory(total, count - total), cts.Token);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
