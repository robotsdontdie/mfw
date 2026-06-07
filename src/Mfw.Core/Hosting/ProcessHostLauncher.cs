using System.Diagnostics;

namespace Mfw.Core.Hosting;

/// <summary>
/// Launches the background host by starting a detached copy of the current
/// executable with <c>--host</c>. Used by the production client when no host is
/// reachable. The spawned process is independent (not killed when the client
/// exits) so it can outlive detach.
/// </summary>
public sealed class ProcessHostLauncher : IHostLauncher
{
    private readonly string _executablePath;
    private readonly string _hostArguments;

    public ProcessHostLauncher(string? executablePath = null, string hostArguments = "--host")
    {
        _executablePath = executablePath ?? ResolveExecutablePath();
        _hostArguments = hostArguments;
    }

    public void EnsureHostStarted()
    {
        var psi = new ProcessStartInfo
        {
            FileName = _executablePath,
            Arguments = _hostArguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        Process.Start(psi);
    }

    private static string ResolveExecutablePath()
    {
        // Prefer the actual host process image (the .exe), not the managed dll.
        var module = Process.GetCurrentProcess().MainModule?.FileName;
        if (!string.IsNullOrEmpty(module))
            return module!;
        return Environment.ProcessPath ?? "mfw.exe";
    }
}
