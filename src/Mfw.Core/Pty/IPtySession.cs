namespace Mfw.Core.Pty;

/// <summary>
/// An abstraction over a child shell process attached to a pseudo-terminal.
/// Real implementation wraps Windows ConPTY; a fake is used for tests.
/// </summary>
public interface IPtySession : IAsyncDisposable
{
    /// <summary>Write stream into the PTY (keyboard input to the shell).</summary>
    Stream Input { get; }

    /// <summary>Read stream from the PTY (the shell's VT output).</summary>
    Stream Output { get; }

    /// <summary>Resize the pseudo-terminal.</summary>
    void Resize(int cols, int rows);

    /// <summary>Force-terminate the child process.</summary>
    void Kill();

    /// <summary>Completes when the child process exits.</summary>
    Task WaitForExitAsync(CancellationToken ct = default);

    /// <summary>True once the child has exited.</summary>
    bool HasExited { get; }

    /// <summary>Exit code, valid only after exit (otherwise 0).</summary>
    int ExitCode { get; }
}
