using Mfw.Core.Protocol;
using Mfw.Core.Pty;
using Mfw.Core.Terminal;

namespace Mfw.Core.Server;

/// <summary>
/// One multiplexed shell session: a PTY-backed child process whose VT output is
/// parsed into a screen buffer and relayed to attached clients as a snapshot
/// (on attach) followed by dirty-row deltas.
///
/// The terminal emulator is not thread-safe, so all emulator access plus the
/// per-client outbound enqueues are serialized under <see cref="_sync"/>. The
/// PTY read pump is the only producer of deltas, and it broadcasts under the same
/// lock as attach-time snapshots, which guarantees each client receives a
/// snapshot followed by strictly-ordered deltas with none lost or duplicated.
/// </summary>
public sealed class HostSession : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly IPtySession _pty;
    private readonly TerminalEmulator _emulator;
    private readonly HashSet<ClientConnection> _subscribers = new();
    private readonly CancellationTokenSource _cts = new();

    private int _cols;
    private int _rows;
    private CursorState _lastCursor;
    private int _disposed;

    public int Id { get; }
    public string Shell { get; }
    public bool HasExited => _pty.HasExited;
    public int ExitCode { get; private set; }

    /// <summary>Raised exactly once when the child process has exited.</summary>
    public event Action<HostSession>? Exited;

    public HostSession(int id, string shell, IPtySession pty, int cols, int rows)
    {
        Id = id;
        Shell = shell;
        _pty = pty;
        _cols = cols;
        _rows = rows;
        _emulator = new TerminalEmulator(cols, rows);
        _lastCursor = _emulator.Screen.Cursor;
    }

    /// <summary>Snapshot of session metadata for <c>ListSessions</c>.</summary>
    public SessionInfo Info
    {
        get
        {
            lock (_sync)
                return new SessionInfo(Id, Shell, _cols, _rows, _subscribers.Count);
        }
    }

    /// <summary>Start the background PTY read pump.</summary>
    public void Start() => _ = Task.Run(() => PumpAsync(_cts.Token));

    /// <summary>Forward raw keyboard bytes to the shell.</summary>
    public async ValueTask WriteInputAsync(byte[] data, CancellationToken ct = default)
    {
        if (_pty.HasExited) return;
        try
        {
            await _pty.Input.WriteAsync(data, ct).ConfigureAwait(false);
            await _pty.Input.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (IOException) { /* pipe gone: child exiting */ }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Resize the session (PTY + emulator) and push a fresh full snapshot to all
    /// attached clients so they re-render at the new dimensions.
    /// </summary>
    public void Resize(int cols, int rows)
    {
        if (cols <= 0 || rows <= 0) return;
        lock (_sync)
        {
            if (cols == _cols && rows == _rows) return;
            _cols = cols;
            _rows = rows;
            _emulator.Resize(cols, rows);
            try { _pty.Resize(cols, rows); } catch (Exception) { /* child may be exiting */ }
            _emulator.TakeDirtyRows(); // clear; we send a full snapshot instead
            var snapshot = _emulator.Snapshot();
            _lastCursor = snapshot.Cursor;
            foreach (var c in _subscribers)
            {
                c.Enqueue(new AttachedMessage(Id, cols, rows));
                c.Enqueue(new ScreenSnapshotMessage(snapshot));
            }
        }
    }

    /// <summary>
    /// Attach a client: atomically add it as a subscriber and hand it the current
    /// snapshot, so no delta can slip in between snapshot and subscription.
    /// </summary>
    public void Subscribe(ClientConnection client)
    {
        lock (_sync)
        {
            _subscribers.Add(client);
            client.Enqueue(new AttachedMessage(Id, _cols, _rows));
            client.Enqueue(new ScreenSnapshotMessage(_emulator.Snapshot()));
        }
    }

    public void Unsubscribe(ClientConnection client)
    {
        lock (_sync)
            _subscribers.Remove(client);
    }

    private async Task PumpAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n;
                try
                {
                    n = await _pty.Output.ReadAsync(buffer, ct).ConfigureAwait(false);
                }
                catch (IOException) { break; }     // pseudoconsole closed
                catch (ObjectDisposedException) { break; }
                catch (OperationCanceledException) { break; }

                if (n == 0) break;                  // EOF -> child exited

                lock (_sync)
                {
                    _emulator.Feed(buffer.AsSpan(0, n));
                    var dirty = _emulator.TakeDirtyRows();
                    var cursor = _emulator.Screen.Cursor;
                    bool cursorMoved = cursor != _lastCursor;
                    if (dirty.Count > 0 || cursorMoved)
                    {
                        _lastCursor = cursor;
                        var delta = new ScreenDelta(dirty, cursor);
                        foreach (var c in _subscribers)
                            c.Enqueue(new ScreenDeltaMessage(delta));
                    }
                }
            }
        }
        catch (Exception)
        {
            // Pump must never crash the host; fall through to exit handling.
        }
        finally
        {
            await OnChildExitedAsync().ConfigureAwait(false);
        }
    }

    private async Task OnChildExitedAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _pty.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception) { }

        ExitCode = _pty.HasExited ? _pty.ExitCode : 0;

        ClientConnection[] subs;
        lock (_sync)
        {
            subs = _subscribers.ToArray();
            _subscribers.Clear();
        }
        foreach (var c in subs)
            c.Enqueue(new SessionExitedMessage(Id, ExitCode));

        Exited?.Invoke(this);
    }

    public void Kill()
    {
        try { _pty.Kill(); } catch (Exception) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch (Exception) { }
        try { _pty.Kill(); } catch (Exception) { }
        await _pty.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
