namespace Mfw.Core.Hosting;

/// <summary>
/// An <see cref="IHostLauncher"/> that does nothing. Used when a host already
/// exists in-process (the in-process system test) so the client never tries to
/// spawn an external process.
/// </summary>
public sealed class NullHostLauncher : IHostLauncher
{
    public void EnsureHostStarted() { }
}
