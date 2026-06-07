using System.Text;
using System.Threading.Channels;

namespace Mfw.Core.ClientIo;

/// <summary>
/// A fully in-memory, testable <see cref="IConsoleIo"/> with no native calls. Used
/// by unit tests and the in-process system test.
///
/// Input: tests push bytes with <see cref="FeedInput(byte[])"/> /
/// <see cref="FeedInput(string)"/>; <see cref="ReadAsync"/> drains them, blocking
/// until data is available (or the token cancels). <see cref="CompleteInput"/> (and
/// <see cref="DisposeAsync"/>) end the input so <see cref="ReadAsync"/> returns 0
/// once drained.
///
/// Output: everything written is captured; assert on it with
/// <see cref="GetWritten"/> / <see cref="GetWrittenText"/>.
///
/// Thread-safe for one reader plus concurrent writers.
/// </summary>
public sealed class InMemoryConsoleIo : IConsoleIo
{
    // Unbounded byte queue feeding ReadAsync; a single reader drains it.
    private readonly Channel<byte> _input = Channel.CreateUnbounded<byte>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    // Captures all output bytes for assertions.
    private readonly MemoryStream _output = new();
    private readonly object _outputLock = new();

    private readonly object _sizeLock = new();
    private ConsoleSize _size;
    private int _disposed;

    public InMemoryConsoleIo(int cols, int rows) => _size = new ConsoleSize(cols, rows);

    /// <inheritdoc />
    public ConsoleSize Size
    {
        get { lock (_sizeLock) return _size; }
    }

    /// <inheritdoc />
    public event Action<ConsoleSize>? Resized;

    /// <summary>True once <see cref="EnterRawMode"/> has been called (for test assertions).</summary>
    public bool RawModeEntered { get; private set; }

    /// <inheritdoc />
    public void EnterRawMode() => RawModeEntered = true;

    // ---- Test-facing input helpers -------------------------------------

    /// <summary>Queues bytes to be returned by <see cref="ReadAsync"/>. Multiple feeds concatenate.</summary>
    public void FeedInput(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        foreach (byte b in data)
            _input.Writer.TryWrite(b);
    }

    /// <summary>Queues a UTF-8 encoded string to be returned by <see cref="ReadAsync"/>.</summary>
    public void FeedInput(string utf8)
    {
        ArgumentNullException.ThrowIfNull(utf8);
        FeedInput(Encoding.UTF8.GetBytes(utf8));
    }

    /// <summary>Ends the input stream so <see cref="ReadAsync"/> returns 0 once drained.</summary>
    public void CompleteInput() => _input.Writer.TryComplete();

    // ---- Test-facing output helpers ------------------------------------

    /// <summary>Returns a snapshot of all bytes written so far.</summary>
    public byte[] GetWritten()
    {
        lock (_outputLock)
            return _output.ToArray();
    }

    /// <summary>Returns all bytes written so far decoded as UTF-8.</summary>
    public string GetWrittenText() => Encoding.UTF8.GetString(GetWritten());

    // ---- Test-facing size helpers --------------------------------------

    /// <summary>Updates <see cref="Size"/> and raises <see cref="Resized"/> with the new size.</summary>
    public void SetSize(int cols, int rows)
    {
        var newSize = new ConsoleSize(cols, rows);
        lock (_sizeLock)
            _size = newSize;
        Resized?.Invoke(newSize);
    }

    // ---- IConsoleIo ----------------------------------------------------

    /// <inheritdoc />
    public async ValueTask<int> ReadAsync(byte[] buffer, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (buffer.Length == 0) return 0;

        var reader = _input.Reader;

        // Block until at least one byte is available, the input completes, or we cancel.
        // WaitToReadAsync returns false when the channel is completed and drained.
        if (!await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            return 0; // end of input

        int count = 0;
        // Drain as many already-available bytes as fit; do not block for more.
        while (count < buffer.Length && reader.TryRead(out byte b))
            buffer[count++] = b;

        return count;
    }

    /// <inheritdoc />
    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_outputLock)
            _output.Write(data.Span);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;

        CompleteInput();
        return ValueTask.CompletedTask;
    }
}
