using System.IO.Pipelines;
using System.Threading;

namespace Mfw.Core.Pty;

/// <summary>
/// An in-memory test double for <see cref="IPtySession"/> with no native calls.
///
/// Output: test code pushes bytes with <see cref="EmitOutput"/>; consumers read them
/// from <see cref="Output"/> (blocking async until data, echo, or exit).
/// Input: bytes written to <see cref="Input"/> are buffered and observable via
/// <see cref="ReadInput"/>. When <see cref="EchoInput"/> is true, bytes written to
/// Input are also emitted to Output.
/// </summary>
public sealed class FakePtySession : IPtySession
{
    // Output channel: EmitOutput writes the producer side; Output exposes the reader side.
    private readonly Pipe _outputPipe = new();
    private readonly Stream _output;

    // Input channel: consumers write here; we capture bytes into a buffer.
    private readonly InputCaptureStream _input;

    private readonly TaskCompletionSource _exitTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly object _gate = new();
    private int _exited;
    private int _disposed;

    /// <summary>When true, bytes written to <see cref="Input"/> are echoed to <see cref="Output"/>.</summary>
    public bool EchoInput { get; set; }

    /// <summary>The last size passed to <see cref="Resize"/>.</summary>
    public (int Cols, int Rows) LastSize { get; private set; }

    public FakePtySession()
    {
        _output = _outputPipe.Reader.AsStream();
        _input = new InputCaptureStream(OnInputWritten);
    }

    public Stream Input => _input;

    public Stream Output => _output;

    public bool HasExited => Volatile.Read(ref _exited) != 0;

    public int ExitCode { get; private set; }

    public void Resize(int cols, int rows) => LastSize = (cols, rows);

    public void Kill() => SignalExit(1);

    public Task WaitForExitAsync(CancellationToken ct = default)
    {
        if (HasExited) return Task.CompletedTask;
        if (!ct.CanBeCanceled) return _exitTcs.Task;
        return WaitWithCancellation(ct);
    }

    private async Task WaitWithCancellation(CancellationToken ct)
    {
        var cancelTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var reg = ct.Register(() => cancelTcs.TrySetCanceled(ct));
        var completed = await Task.WhenAny(_exitTcs.Task, cancelTcs.Task).ConfigureAwait(false);
        await completed.ConfigureAwait(false); // propagate cancellation if that's what won
    }

    /// <summary>Makes <paramref name="data"/> available to read from <see cref="Output"/>.</summary>
    public void EmitOutput(ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            if (HasExited) return;
            var span = _outputPipe.Writer.GetSpan(data.Length);
            data.CopyTo(span);
            _outputPipe.Writer.Advance(data.Length);
        }
        // Flush is safe to fire outside the lock; it just makes data readable.
        _ = _outputPipe.Writer.FlushAsync();
    }

    /// <summary>Convenience overload for byte arrays.</summary>
    public void EmitOutput(byte[] data) => EmitOutput(data.AsSpan());

    /// <summary>Returns a snapshot of all bytes written to <see cref="Input"/> so far.</summary>
    public byte[] ReadInput() => _input.Snapshot();

    /// <summary>Marks the session as exited with the given code and completes waiters.</summary>
    public void SignalExit(int code)
    {
        if (Interlocked.Exchange(ref _exited, 1) != 0) return;
        ExitCode = code;
        // Completing the output writer signals EOF on the Output stream, unblocking readers.
        _outputPipe.Writer.Complete();
        _exitTcs.TrySetResult();
    }

    private void OnInputWritten(ReadOnlySpan<byte> data)
    {
        if (EchoInput)
            EmitOutput(data);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;

        SignalExit(ExitCode);
        _outputPipe.Reader.Complete();
        _input.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>Writable stream that captures everything written and notifies a callback.</summary>
    private sealed class InputCaptureStream : Stream
    {
        private readonly MemoryStream _buffer = new();
        private readonly object _lock = new();
        private readonly Action<ReadOnlySpan<byte>> _onWrite;

        public InputCaptureStream(Action<ReadOnlySpan<byte>> onWrite) => _onWrite = onWrite;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override void Write(byte[] buffer, int offset, int count) =>
            Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            lock (_lock)
            {
                _buffer.Write(buffer);
            }
            _onWrite(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public byte[] Snapshot()
        {
            lock (_lock)
            {
                return _buffer.ToArray();
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _buffer.Dispose();
            base.Dispose(disposing);
        }
    }
}
