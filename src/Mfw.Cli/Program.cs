using Mfw.Cli;
using Mfw.Core.Client;

// Single binary, multiple modes. Parse argv and dispatch.
//
//   mfw                      create a new session and attach
//   mfw new [shell]          create a new session running [shell] and attach
//   mfw attach <id>          attach to an existing session
//   mfw ls | list            list sessions
//   mfw kill <id>            kill a session
//   mfw --host               run the background host (singleton; internal)
//   mfw --host --test-pipe <name> --watch-pid <pid>
//                            run a self-contained E2E host (no singleton, unique
//                            pipe, exits when the watched process exits)
//   mfw --selftest-inproc    run the in-process client+host self test
//   mfw --help               show usage

using var cts = new CancellationTokenSource();

var first = args.Length > 0 ? args[0] : string.Empty;
bool interactive = first is "" or "new" or "attach";

// For non-interactive modes, Ctrl-C cancels. Interactive mode leaves Ctrl-C to
// the raw console so it is forwarded to the shell as a keystroke.
if (!interactive)
{
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
}

try
{
    return await DispatchAsync(args, cts.Token);
}
catch (OperationCanceledException)
{
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"mfw: {ex.Message}");
    return 1;
}

async Task<int> DispatchAsync(string[] a, CancellationToken ct)
{
    string cmd = a.Length > 0 ? a[0] : string.Empty;
    switch (cmd)
    {
        case "":
            return await CliRunner.RunInteractiveAsync(InteractiveRequest.New(), ct);

        case "new":
            return await CliRunner.RunInteractiveAsync(
                InteractiveRequest.New(a.Length > 1 ? a[1] : null), ct);

        case "attach":
            if (a.Length < 2 || !int.TryParse(a[1], out var attachId))
            {
                Console.Error.WriteLine("usage: mfw attach <id>");
                return 2;
            }
            return await CliRunner.RunInteractiveAsync(InteractiveRequest.Attach(attachId), ct);

        case "ls":
        case "list":
            return await CliRunner.RunListAsync(ct);

        case "kill":
            if (a.Length < 2 || !int.TryParse(a[1], out var killId))
            {
                Console.Error.WriteLine("usage: mfw kill <id>");
                return 2;
            }
            return await CliRunner.RunKillAsync(killId, ct);

        case "shutdown":
            return await CliRunner.RunShutdownAsync(ct);

        case "--host":
            return await RunHostModeAsync(a, ct);

        case "--selftest-inproc":
            return await CliRunner.RunInProcessSelfTestAsync(ct);

        case "--help":
        case "-h":
            PrintUsage();
            return 0;

        default:
            Console.Error.WriteLine($"mfw: unknown command '{cmd}'. Try 'mfw --help'.");
            return 2;
    }
}

async Task<int> RunHostModeAsync(string[] a, CancellationToken ct)
{
    string? testPipe = GetOption(a, "--test-pipe");
    string? watchPidStr = GetOption(a, "--watch-pid");

    if (testPipe is not null || watchPidStr is not null)
    {
        if (testPipe is null || watchPidStr is null || !int.TryParse(watchPidStr, out var pid))
        {
            Console.Error.WriteLine("usage: mfw --host --test-pipe <name> --watch-pid <pid>");
            return 2;
        }
        return await CliRunner.RunTestHostAsync(testPipe, pid, ct);
    }

    return await CliRunner.RunHostAsync(ct);
}

static string? GetOption(string[] a, string name)
{
    for (int i = 0; i < a.Length - 1; i++)
        if (a[i] == name)
            return a[i + 1];
    return null;
}

static void PrintUsage()
{
    Console.WriteLine(
        """
        mfw - a terminal multiplexer for Windows

        usage:
          mfw                      create a new session and attach
          mfw new [shell]          create a session running [shell] (default: cmd.exe)
          mfw attach <id>          attach to an existing session
          mfw ls                   list sessions
          mfw kill <id>            kill a session
          mfw shutdown             stop the background host and all sessions

        while attached (Ctrl-A prefix):
          Ctrl-A d                 detach (leave the session running)
          Ctrl-A c                 create a new session and switch to it
          Ctrl-A n                 switch to the next session
          Ctrl-A p                 switch to the previous session
          Ctrl-A k                 kill the current session
          Ctrl-A Ctrl-A            send a literal Ctrl-A

        diagnostics:
          mfw --selftest-inproc    run the in-process self test
        """);
}
