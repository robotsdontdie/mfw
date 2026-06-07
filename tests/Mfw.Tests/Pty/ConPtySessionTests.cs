using System.Text;
using Mfw.Core.Pty;

namespace Mfw.Tests.Pty;

/// <summary>
/// Integration tests for <see cref="ConPtySession"/> using the real Windows ConPTY API.
/// All reads/waits use cancellation timeouts so a misbehaving ConPTY fails fast instead
/// of hanging. Every session is disposed via await-using to avoid orphaned processes.
/// </summary>
public class ConPtySessionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task RunCommand_MarkerAppearsInOutput()
    {
        const string marker = "mfw_marker_123";
        await using var pty = new ConPtySession($"cmd.exe /c echo {marker}", 80, 25);

        string output = await ReadUntilAsync(pty, marker);

        Assert.Contains(marker, output);
    }

    [Fact]
    public async Task Process_ExitsAndExposesExitState()
    {
        await using var pty = new ConPtySession("cmd.exe /c exit 7", 80, 25);

        using var cts = new CancellationTokenSource(Timeout);
        await pty.WaitForExitAsync(cts.Token);

        Assert.True(pty.HasExited);
        Assert.Equal(7, pty.ExitCode);
    }

    [Fact]
    public async Task Interactive_EchoThenExit_ProducesMarkerAndExits()
    {
        const string marker = "mfw_interactive_456";
        await using var pty = new ConPtySession("cmd.exe", 80, 25);

        var write = Encoding.ASCII.GetBytes($"echo {marker}\r\nexit\r\n");
        await pty.Input.WriteAsync(write);
        await pty.Input.FlushAsync();

        string output = await ReadUntilAsync(pty, marker);
        Assert.Contains(marker, output);

        using var cts = new CancellationTokenSource(Timeout);
        await pty.WaitForExitAsync(cts.Token);
        Assert.True(pty.HasExited);
    }

    [Fact]
    public async Task Resize_DoesNotThrow()
    {
        await using var pty = new ConPtySession("cmd.exe", 80, 25);

        var ex = Record.Exception(() => pty.Resize(120, 40));
        Assert.Null(ex);

        pty.Kill();
        using var cts = new CancellationTokenSource(Timeout);
        await pty.WaitForExitAsync(cts.Token);
    }

    [Fact]
    public async Task Kill_TerminatesProcess()
    {
        await using var pty = new ConPtySession("cmd.exe", 80, 25);

        Assert.False(pty.HasExited);
        pty.Kill();

        using var cts = new CancellationTokenSource(Timeout);
        await pty.WaitForExitAsync(cts.Token);
        Assert.True(pty.HasExited);
    }

    /// <summary>
    /// Reads from the session's Output until <paramref name="needle"/> is found or the
    /// process exits / a timeout elapses. Returns the accumulated decoded text.
    /// </summary>
    private static async Task<string> ReadUntilAsync(IPtySession pty, string needle)
    {
        using var cts = new CancellationTokenSource(Timeout);
        var sb = new StringBuilder();
        var buf = new byte[4096];

        try
        {
            while (!cts.IsCancellationRequested)
            {
                int n;
                try
                {
                    n = await pty.Output.ReadAsync(buf.AsMemory(), cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (n == 0) break; // EOF: pseudo console / process closed.

                sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                if (sb.ToString().Contains(needle))
                    return sb.ToString();
            }
        }
        catch (IOException)
        {
            // Output stream closed concurrently with dispose; return what we have.
        }

        var text = sb.ToString();
        Assert.True(
            text.Contains(needle),
            $"Expected to find '{needle}' in ConPTY output within {Timeout.TotalSeconds}s. " +
            $"Got {text.Length} chars. ConPTY may be unavailable. Output (escaped): " +
            text.Replace('\x1b', '.'));
        return text;
    }
}
