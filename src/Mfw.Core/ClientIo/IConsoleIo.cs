namespace Mfw.Core.ClientIo;

/// <summary>Terminal size in character cells.</summary>
public readonly record struct ConsoleSize(int Cols, int Rows);

/// <summary>
/// Abstraction over the client's interactive terminal: raw byte input,
/// byte output, size, and resize notifications. Real implementation drives the
/// Windows console (VT in/out, raw mode); a fake is used for tests.
/// </summary>
public interface IConsoleIo : IAsyncDisposable
{
    /// <summary>Current terminal size.</summary>
    ConsoleSize Size { get; }

    /// <summary>Raised when the terminal is resized.</summary>
    event Action<ConsoleSize>? Resized;

    /// <summary>
    /// Switch the terminal into raw mode (no line buffering/echo, VT input and
    /// output enabled). The original modes are restored on dispose.
    /// </summary>
    void EnterRawMode();

    /// <summary>Read raw input bytes (VT-encoded keystrokes). Returns 0 at end of input.</summary>
    ValueTask<int> ReadAsync(byte[] buffer, CancellationToken ct = default);

    /// <summary>Write raw bytes (VT sequences) to the terminal.</summary>
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default);
}
