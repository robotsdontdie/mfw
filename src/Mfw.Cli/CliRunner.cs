using System.Diagnostics;
using Mfw.Core.Client;
using Mfw.Core.ClientIo;
using Mfw.Core.Hosting;
using Mfw.Core.Protocol;
using Mfw.Core.Pty;
using Mfw.Core.Server;
using Mfw.Core.Transport;

namespace Mfw.Cli;

/// <summary>Implements each run mode of the single <c>mfw</c> binary.</summary>
public static class CliRunner
{
    // ---- Production host (singleton) ----

    public static async Task<int> RunHostAsync(CancellationToken ct)
    {
        var user = PipeNaming.CurrentUser;

        // Singleton enforcement: claim the lock pipe. If another host owns it, exit quietly.
        if (!NamedPipeListener.TryCreateSingletonServer(PipeNaming.Lock(user), out var lockServer))
            return 0;

        using (lockServer)
        await using (var listener = new NamedPipeListener(PipeNaming.Control(user)))
        await using (var host = new Host(listener, new HostOptions { ExitWhenEmpty = true }))
        {
            await host.RunAsync(ct).ConfigureAwait(false);
        }
        return 0;
    }

    // ---- Self-contained E2E host (no singleton, unique pipe, monitors a process) ----

    public static async Task<int> RunTestHostAsync(string pipeName, int watchPid, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // Tie our lifetime to the launching process: when it exits, we exit.
        try
        {
            var watched = Process.GetProcessById(watchPid);
            watched.EnableRaisingEvents = true;
            watched.Exited += (_, _) => cts.Cancel();
            if (watched.HasExited)
                return 0;
        }
        catch (ArgumentException)
        {
            return 0; // process already gone
        }

        await using var listener = new NamedPipeListener(pipeName);
        await using var host = new Host(listener, new HostOptions { ExitWhenEmpty = false });
        await host.RunAsync(cts.Token).ConfigureAwait(false);
        return 0;
    }

    // ---- Interactive client (new or attach) ----

    public static async Task<int> RunInteractiveAsync(InteractiveRequest request, CancellationToken ct)
    {
        var connector = new NamedPipeConnector(PipeNaming.Control(PipeNaming.CurrentUser));
        var launcher = new ProcessHostLauncher();
        var client = new Client(connector, launcher);

        await using var console = new WindowsConsoleIo();
        try
        {
            return await client.RunInteractiveAsync(request, console, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
    }

    // ---- One-shot control commands ----

    public static async Task<int> RunListAsync(CancellationToken ct)
    {
        var client = MakeControlClient();
        var sessions = await client.ListSessionsAsync(ct).ConfigureAwait(false);
        if (sessions.Count == 0)
        {
            Console.WriteLine("No sessions.");
            return 0;
        }
        Console.WriteLine($"{"ID",-5} {"SHELL",-24} {"SIZE",-9} CLIENTS");
        foreach (var s in sessions)
            Console.WriteLine($"{s.Id,-5} {Truncate(s.Shell, 24),-24} {s.Cols + "x" + s.Rows,-9} {s.AttachedClients}");
        return 0;
    }

    public static async Task<int> RunKillAsync(int sessionId, CancellationToken ct)
    {
        var client = MakeControlClient();
        await client.KillSessionAsync(sessionId, ct).ConfigureAwait(false);
        Console.WriteLine($"Requested kill of session {sessionId}.");
        return 0;
    }

    public static async Task<int> RunShutdownAsync(CancellationToken ct)
    {
        var connector = new NamedPipeConnector(PipeNaming.Control(PipeNaming.CurrentUser));
        var client = new Client(connector, new NullHostLauncher());
        bool ok = await client.ShutdownHostAsync(ct).ConfigureAwait(false);
        Console.WriteLine(ok ? "Shutdown signal sent." : "No mfw host is running.");
        return 0;
    }

    private static Client MakeControlClient()
    {
        var connector = new NamedPipeConnector(PipeNaming.Control(PipeNaming.CurrentUser));
        return new Client(connector, new ProcessHostLauncher());
    }

    // ---- In-process self test (client + host + fake pipe, no real processes) ----

    public static async Task<int> RunInProcessSelfTestAsync(CancellationToken ct)
    {
        var rendezvous = new InMemoryRendezvous();

        // Host backed by an echoing fake PTY so the test needs no real shell.
        await using var host = new Host(rendezvous.Listener, new HostOptions
        {
            PtyFactory = (_, _, _) => new FakePtySession { EchoInput = true },
        });
        var hostTask = host.RunAsync(ct);

        var client = new Client(rendezvous.Connector, new NullHostLauncher());
        var console = new InMemoryConsoleIo(80, 25);

        var run = client.RunInteractiveAsync(InteractiveRequest.New(), console, ct);

        // Drive some input through the round trip and check it lands on the rendered screen.
        await Task.Delay(150, ct);
        console.FeedInput("hello world");
        await Task.Delay(300, ct);

        var rendered = console.GetWrittenText();
        bool ok = rendered.Contains("hello world", StringComparison.Ordinal);

        console.CompleteInput();
        try { await run.WaitAsync(TimeSpan.FromSeconds(2), ct); } catch (Exception) { }

        Console.WriteLine(ok
            ? "selftest-inproc: OK (round-tripped input rendered to screen)"
            : "selftest-inproc: FAIL (expected text not found on screen)");
        return ok ? 0 : 1;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
