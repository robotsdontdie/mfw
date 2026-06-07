using Mfw.Core.Protocol;
using Mfw.Core.Pty;
using Mfw.Core.Transport;

namespace Mfw.Core.Server;

/// <summary>Configuration for a <see cref="Host"/>.</summary>
public sealed class HostOptions
{
    /// <summary>Shell launched when a client does not specify one.</summary>
    public string DefaultShell { get; init; } = "cmd.exe";

    /// <summary>
    /// Factory for the PTY backing a session: (commandLine, cols, rows) -> session.
    /// Defaults to a real <see cref="ConPtySession"/>; tests inject a fake.
    /// </summary>
    public Func<string, int, int, IPtySession>? PtyFactory { get; init; }

    /// <summary>
    /// When true, the host stops once the last session exits and no clients remain.
    /// Production hosts set this so the background process does not linger.
    /// </summary>
    public bool ExitWhenEmpty { get; init; }
}

/// <summary>
/// The background server: accepts client connections and owns the set of
/// multiplexed sessions. Holds no static state — a process may host several
/// instances (the in-process system test relies on this).
/// </summary>
public sealed class Host : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly IChannelListener _listener;
    private readonly HostOptions _options;
    private readonly Dictionary<int, HostSession> _sessions = new();
    private readonly HashSet<ClientConnection> _clients = new();
    private readonly Func<string, int, int, IPtySession> _ptyFactory;

    private int _nextSessionId = 1;
    private int _clientCount;
    private CancellationTokenSource? _runCts;

    public Host(IChannelListener listener, HostOptions? options = null)
    {
        _listener = listener;
        _options = options ?? new HostOptions();
        _ptyFactory = _options.PtyFactory
            ?? ((cmd, cols, rows) => new ConPtySession(cmd, cols, rows));
    }

    /// <summary>Accept and service clients until <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        _runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _runCts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                IMessageChannel channel;
                try
                {
                    channel = await _listener.AcceptAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (IOException) { continue; }

                var conn = new ClientConnection(this, channel);
                lock (_sync) { _clients.Add(conn); _clientCount++; }
                _ = ServeClientAsync(conn, token);
            }
        }
        finally
        {
            await ShutdownAsync().ConfigureAwait(false);
        }
    }

    private async Task ServeClientAsync(ClientConnection conn, CancellationToken ct)
    {
        try
        {
            await conn.RunAsync(ct).ConfigureAwait(false);
        }
        catch (Exception) { }
        finally
        {
            lock (_sync) { _clients.Remove(conn); _clientCount--; }
            MaybeExitWhenEmpty();
        }
    }

    // ---- Session management (called by ClientConnection) ----

    public HostSession CreateSession(string? shell, int cols, int rows)
    {
        if (cols <= 0) cols = 80;
        if (rows <= 0) rows = 25;
        var command = string.IsNullOrWhiteSpace(shell) ? _options.DefaultShell : shell!;

        HostSession session;
        lock (_sync)
        {
            int id = _nextSessionId++;
            var pty = _ptyFactory(command, cols, rows);
            session = new HostSession(id, command, pty, cols, rows);
            session.Exited += OnSessionExited;
            _sessions[id] = session;
        }
        session.Start();
        return session;
    }

    public HostSession? GetSession(int id)
    {
        lock (_sync)
            return _sessions.TryGetValue(id, out var s) ? s : null;
    }

    public IReadOnlyList<SessionInfo> ListSessions()
    {
        lock (_sync)
            return _sessions.Values.Select(s => s.Info).OrderBy(i => i.Id).ToArray();
    }

    public void KillSession(int id)
    {
        HostSession? session;
        lock (_sync)
            _sessions.TryGetValue(id, out session);
        session?.Kill();
    }

    private void OnSessionExited(HostSession session)
    {
        lock (_sync)
            _sessions.Remove(session.Id);
        _ = DisposeSessionAsync(session);
        MaybeExitWhenEmpty();
    }

    private static async Task DisposeSessionAsync(HostSession session)
    {
        try { await session.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
    }

    /// <summary>
    /// Force the host to shut down: cancels the run loop regardless of
    /// <see cref="HostOptions.ExitWhenEmpty"/>. When <see cref="RunAsync"/> unwinds it
    /// disposes all sessions via the shutdown path. Safe to call more than once.
    /// </summary>
    public void RequestShutdown()
    {
        try { _runCts?.Cancel(); } catch (Exception) { }
    }

    private void MaybeExitWhenEmpty()
    {
        if (!_options.ExitWhenEmpty) return;
        lock (_sync)
        {
            if (_sessions.Count != 0 || _clientCount != 0) return;
        }
        try { _runCts?.Cancel(); } catch (Exception) { }
    }

    private async Task ShutdownAsync()
    {
        HostSession[] sessions;
        lock (_sync)
        {
            sessions = _sessions.Values.ToArray();
            _sessions.Clear();
        }
        foreach (var s in sessions)
            await DisposeSessionAsync(s).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try { _runCts?.Cancel(); } catch (Exception) { }
        await ShutdownAsync().ConfigureAwait(false);
        await _listener.DisposeAsync().ConfigureAwait(false);
        _runCts?.Dispose();
    }
}
