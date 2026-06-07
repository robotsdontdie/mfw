using System.Diagnostics;
using System.Text;
using Mfw.Core.Protocol;
using Mfw.Core.Transport;

namespace Mfw.Tests.System;

/// <summary>
/// System test "mode 2": launch the real <c>mfw.exe</c> as a self-contained E2E
/// host (<c>--host --test-pipe &lt;name&gt; --watch-pid &lt;pid&gt;</c>). This uses a real
/// named pipe and a real ConPTY-backed cmd.exe, and verifies that the host exits
/// automatically when the watched process exits.
/// </summary>
public sealed class EndToEndTests
{
    [Fact]
    public async Task RealHost_RealPipe_RealConPty_RoundTrip_And_AutoCleanup()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string exe = LocateMfwExecutable();
        string pipeName = $"mfw-e2e-{Guid.NewGuid():N}";

        // An "anchor" process the host watches. Killing it must make the host exit.
        using var anchor = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;

        using var hostProc = Process.Start(new ProcessStartInfo(exe,
            $"--host --test-pipe {pipeName} --watch-pid {anchor.Id}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;

        try
        {
            // Connect (retry while the host is still coming up).
            await using var channel = await ConnectWithRetryAsync(pipeName, cts.Token);

            await channel.SendAsync(new CreateSessionMessage("cmd.exe", 80, 25), cts.Token);

            const string marker = "MFWMARKER31337";
            var grid = new ScreenAccumulator();
            bool created = false;

            // Read until the session is created, then send the command and look for the marker.
            var deadline = Environment.TickCount64 + 30000;
            while (Environment.TickCount64 < deadline)
            {
                using var recvCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                recvCts.CancelAfter(5000);
                Message? msg;
                try { msg = await channel.ReceiveAsync(recvCts.Token); }
                catch (OperationCanceledException) when (!cts.IsCancellationRequested) { continue; }

                if (msg is null) break;

                switch (msg)
                {
                    case SessionCreatedMessage when !created:
                        created = true;
                        await channel.SendAsync(new InputMessage(
                            Encoding.ASCII.GetBytes($"echo {marker}\r\n")), cts.Token);
                        break;
                    case ScreenSnapshotMessage snap:
                        grid.ApplySnapshot(snap.Snapshot);
                        break;
                    case ScreenDeltaMessage delta:
                        grid.ApplyDelta(delta.Delta);
                        break;
                }

                if (grid.Text.Contains(marker, StringComparison.Ordinal))
                    break;
            }

            Assert.True(created, "Host never acknowledged session creation.");
            Assert.Contains(marker, grid.Text, StringComparison.Ordinal);
        }
        finally
        {
            // Trigger watch-pid auto-cleanup: kill the anchor, host should follow.
            try { if (!anchor.HasExited) anchor.Kill(true); } catch { }

            bool exited = hostProc.WaitForExit(10000);
            if (!exited)
            {
                try { hostProc.Kill(true); } catch { }
            }
            Assert.True(exited, "Host did not exit after the watched process ended (watch-pid cleanup failed).");
        }
    }

    private static async Task<IMessageChannel> ConnectWithRetryAsync(string pipeName, CancellationToken ct)
    {
        var connector = new NamedPipeConnector(pipeName, ".", connectTimeoutMs: 1000);
        var deadline = Environment.TickCount64 + 20000;
        while (true)
        {
            try { return await connector.ConnectAsync(ct); }
            catch (Exception) when (Environment.TickCount64 < deadline)
            {
                await Task.Delay(150, ct);
            }
        }
    }

    /// <summary>Locate the built mfw.exe by walking up to the repo root.</summary>
    private static string LocateMfwExecutable()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        DirectoryInfo? root = dir;
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "mfw.slnx")))
            root = root.Parent;
        Assert.NotNull(root);

        var cliBin = Path.Combine(root!.FullName, "src", "Mfw.Cli", "bin");
        Assert.True(Directory.Exists(cliBin),
            $"CLI output not found at {cliBin}. Build the solution before running E2E tests.");

        var exe = Directory.GetFiles(cliBin, "mfw.exe", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        Assert.NotNull(exe);
        return exe!;
    }

    /// <summary>Reconstructs screen text from a snapshot followed by row deltas.</summary>
    private sealed class ScreenAccumulator
    {
        private string[] _rows = Array.Empty<string>();
        private int _cols;

        public void ApplySnapshot(ScreenSnapshot s)
        {
            _cols = s.Cols;
            _rows = new string[s.Rows];
            for (int r = 0; r < s.Rows; r++)
                _rows[r] = RowText(s.Cells.AsSpan(r * s.Cols, s.Cols));
        }

        public void ApplyDelta(ScreenDelta d)
        {
            foreach (var row in d.Rows)
                if (row.Row >= 0 && row.Row < _rows.Length)
                    _rows[row.Row] = RowText(row.Cells);
        }

        public string Text => string.Join('\n', _rows);

        private static string RowText(ReadOnlySpan<ScreenCell> cells)
        {
            var sb = new StringBuilder(cells.Length);
            foreach (var c in cells)
                sb.Append(c.Char == '\0' ? ' ' : c.Char);
            return sb.ToString();
        }
    }
}
