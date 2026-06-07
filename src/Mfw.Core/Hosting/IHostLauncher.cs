namespace Mfw.Core.Hosting;

/// <summary>
/// Launches a background host process when the client cannot find one running.
/// Real implementation spawns the current executable with <c>--host</c>; the
/// in-process test injects a no-op (the host already exists in-process).
/// </summary>
public interface IHostLauncher
{
    /// <summary>
    /// Ensure a background host is (being) started. Implementations should return
    /// promptly; the client retries the connection afterwards.
    /// </summary>
    void EnsureHostStarted();
}
