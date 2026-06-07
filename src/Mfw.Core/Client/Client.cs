using Mfw.Core.ClientIo;
using Mfw.Core.Hosting;
using Mfw.Core.Protocol;
using Mfw.Core.Transport;

namespace Mfw.Core.Client;

/// <summary>What the interactive client should do once connected.</summary>
public sealed record InteractiveRequest
{
    /// <summary>Attach to this existing session id, or null to create a new one.</summary>
    public int? AttachSessionId { get; init; }

    /// <summary>Shell to launch when creating a new session (null = host default).</summary>
    public string? Shell { get; init; }

    public static InteractiveRequest New(string? shell = null) => new() { Shell = shell };
    public static InteractiveRequest Attach(int sessionId) => new() { AttachSessionId = sessionId };
}

/// <summary>
/// The client mode object. Connects to a host (launching one if needed), and
/// either performs a one-shot control action (list/kill) or runs the interactive
/// attach loop. Holds no static state.
/// </summary>
public sealed class Client
{
    private const byte Prefix = 0x01;     // Ctrl-A

    /// <summary>Number of terminal rows reserved at the bottom for the mfw status bar.</summary>
    internal const int ReservedRows = 2;

    private readonly IChannelConnector _connector;
    private readonly IHostLauncher _launcher;
    private readonly TimeSpan _connectTimeout;

    public Client(IChannelConnector connector, IHostLauncher launcher, TimeSpan? connectTimeout = null)
    {
        _connector = connector;
        _launcher = launcher;
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(5);
    }

    /// <summary>List sessions on the host (launching one if none is running).</summary>
    public async Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(CancellationToken ct = default)
    {
        await using var channel = await ConnectWithLaunchAsync(ct).ConfigureAwait(false);
        await channel.SendAsync(new ListSessionsMessage(), ct).ConfigureAwait(false);
        while (await channel.ReceiveAsync(ct).ConfigureAwait(false) is { } msg)
        {
            if (msg is SessionListMessage list)
                return list.Sessions;
        }
        return Array.Empty<SessionInfo>();
    }

    /// <summary>
    /// Signal a running host to shut down (terminating all sessions and exiting).
    /// Connects directly without ever launching a host: shutting down should never
    /// first spawn one. Returns <c>true</c> if the signal was sent, or <c>false</c>
    /// if no host was reachable.
    /// </summary>
    public async Task<bool> ShutdownHostAsync(CancellationToken ct = default)
    {
        IMessageChannel channel;
        try
        {
            channel = await _connector.ConnectAsync(ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return false; // no host running
        }

        try
        {
            await channel.SendAsync(new ShutdownMessage(), ct).ConfigureAwait(false);
        }
        finally
        {
            await channel.DisposeAsync().ConfigureAwait(false);
        }
        return true;
    }

    /// <summary>Request that the host kill a session.</summary>
    public async Task KillSessionAsync(int sessionId, CancellationToken ct = default)
    {
        await using var channel = await ConnectWithLaunchAsync(ct).ConfigureAwait(false);
        await channel.SendAsync(new KillSessionMessage(sessionId), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Compute the size handed to the host/session for a given console size: the
    /// full width, but two fewer rows (the bottom two are reserved for the status
    /// bar). At least one session row is always reported.
    /// </summary>
    internal static ConsoleSize SessionSize(ConsoleSize console) =>
        new(console.Cols, Math.Max(1, console.Rows - ReservedRows));

    /// <summary>
    /// Run the interactive session: paint the host's screen to <paramref name="console"/>
    /// (in the rows above the reserved status bar) and forward keystrokes. Returns
    /// the child's exit code, or 0 on detach.
    /// </summary>
    public async Task<int> RunInteractiveAsync(
        InteractiveRequest request, IConsoleIo console, CancellationToken ct = default)
    {
        console.EnterRawMode();
        await using var channel = await ConnectWithLaunchAsync(ct).ConfigureAwait(false);

        var session = new InteractiveSession(console, channel);

        var initialSize = SessionSize(console.Size);
        if (request.AttachSessionId is { } id)
        {
            session.SetCurrentId(id);
            await channel.SendAsync(new AttachMessage(id, initialSize.Cols, initialSize.Rows), ct).ConfigureAwait(false);
        }
        else
        {
            await channel.SendAsync(new CreateSessionMessage(request.Shell, initialSize.Cols, initialSize.Rows), ct).ConfigureAwait(false);
        }

        await console.WriteAsync(VtRenderer.SessionStart(), ct).ConfigureAwait(false);
        // Paint the initial status bar (shows "connecting..." until attached).
        await session.RedrawStatusAsync(ct).ConfigureAwait(false);

        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int exitCode = 0;

        void OnResized(ConsoleSize s)
        {
            var ss = SessionSize(s);
            _ = channel.SendAsync(new ResizeMessage(ss.Cols, ss.Rows), loopCts.Token).AsTask();
            _ = session.RedrawStatusAsync(loopCts.Token).AsTask();
        }
        console.Resized += OnResized;

        var inputTask = ForwardInputAsync(session, loopCts);
        try
        {
            exitCode = await ReceiveAndRenderAsync(session, loopCts.Token).ConfigureAwait(false);
        }
        finally
        {
            loopCts.Cancel();
            console.Resized -= OnResized;
            try { await inputTask.ConfigureAwait(false); } catch (Exception) { }
            try { await console.WriteAsync(VtRenderer.SessionEnd(), CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { }
        }
        return exitCode;
    }

    private static async Task<int> ReceiveAndRenderAsync(InteractiveSession session, CancellationToken ct)
    {
        var console = session.Console;
        var channel = session.Channel;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var msg = await channel.ReceiveAsync(ct).ConfigureAwait(false);
                if (msg is null) break; // host gone

                switch (msg)
                {
                    case ScreenSnapshotMessage snap:
                        // The snapshot clears the whole screen (ESC[2J), so redraw the bar after.
                        await console.WriteAsync(VtRenderer.RenderSnapshot(snap.Snapshot), ct).ConfigureAwait(false);
                        await session.RedrawStatusAsync(ct).ConfigureAwait(false);
                        break;
                    case ScreenDeltaMessage delta:
                        await console.WriteAsync(VtRenderer.RenderDelta(delta.Delta), ct).ConfigureAwait(false);
                        break;
                    case AttachedMessage attached:
                        session.SetCurrentId(attached.SessionId);
                        await session.RedrawStatusAsync(ct).ConfigureAwait(false);
                        break;
                    case SessionCreatedMessage created:
                        session.SetCurrentId(created.SessionId);
                        await session.RedrawStatusAsync(ct).ConfigureAwait(false);
                        break;
                    case SessionListMessage list:
                        session.SetSessions(list.Sessions);
                        // If we are waiting to recover from the current session exiting,
                        // drop to another session if one exists, else exit.
                        if (session.TryConsumePostExitList(out int exitCode, out var switchTo))
                        {
                            if (switchTo is { } target)
                                await session.SwitchToAsync(target, ct).ConfigureAwait(false);
                            else
                                return exitCode;
                        }
                        await session.RedrawStatusAsync(ct).ConfigureAwait(false);
                        break;
                    case SessionExitedMessage exited:
                        if (exited.SessionId == session.CurrentId)
                        {
                            // Ask for the current list; decide whether to switch or exit
                            // when it arrives (handled in the SessionListMessage case).
                            session.BeginPostExitRecovery(exited.SessionId, exited.ExitCode);
                            await channel.SendAsync(new ListSessionsMessage(), ct).ConfigureAwait(false);
                        }
                        break;
                    case ErrorMessage err:
                        await WriteLineAsync(console, $"\r\nmfw: {err.Text}\r\n", ct).ConfigureAwait(false);
                        return 1;
                }
            }
        }
        catch (OperationCanceledException) { /* detached or shutting down */ }
        catch (ObjectDisposedException) { /* console or channel closed */ }
        return 0;
    }

    private async Task ForwardInputAsync(InteractiveSession session, CancellationTokenSource loopCts)
    {
        var console = session.Console;
        var buffer = new byte[4096];
        var ct = loopCts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n;
                try { n = await console.ReadAsync(buffer, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                if (n == 0) break;

                bool detach = await ProcessInputAsync(session, buffer.AsSpan(0, n).ToArray(), ct).ConfigureAwait(false);
                if (detach)
                {
                    try { await session.Channel.SendAsync(new DetachMessage(), ct).ConfigureAwait(false); } catch (Exception) { }
                    loopCts.Cancel();
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    /// <summary>
    /// Process a chunk of raw input, applying the Ctrl-A chord. Bytes that are not
    /// part of a chord are forwarded to the session; chord commands act on the
    /// shared <paramref name="session"/> state. Returns true if the client should detach.
    /// </summary>
    private static async Task<bool> ProcessInputAsync(InteractiveSession session, byte[] input, CancellationToken ct)
    {
        var passthrough = new List<byte>(input.Length);

        // Flush any pending passthrough bytes to the session in order.
        async Task FlushAsync()
        {
            if (passthrough.Count == 0) return;
            var data = passthrough.ToArray();
            passthrough.Clear();
            await session.Channel.SendAsync(new InputMessage(data), ct).ConfigureAwait(false);
        }

        foreach (var b in input)
        {
            if (session.ChordActive)
            {
                // The chord-resolving keystroke is consumed; clear the chord first.
                session.SetChordActive(false);

                switch (b)
                {
                    case (byte)'d':
                    case (byte)'D':
                        await FlushAsync().ConfigureAwait(false);
                        await session.RedrawStatusAsync(ct).ConfigureAwait(false);
                        return true; // detach

                    case (byte)'c': // new session
                        await FlushAsync().ConfigureAwait(false);
                        await session.CreateSessionAsync(ct).ConfigureAwait(false);
                        break;

                    case (byte)'n': // next session
                        await FlushAsync().ConfigureAwait(false);
                        await session.SwitchRelativeAsync(+1, ct).ConfigureAwait(false);
                        break;

                    case (byte)'p': // previous session
                        await FlushAsync().ConfigureAwait(false);
                        await session.SwitchRelativeAsync(-1, ct).ConfigureAwait(false);
                        break;

                    case (byte)'k': // kill current session
                        await FlushAsync().ConfigureAwait(false);
                        await session.KillCurrentAsync(ct).ConfigureAwait(false);
                        break;

                    case Prefix: // Ctrl-A Ctrl-A -> literal Ctrl-A
                        passthrough.Add(Prefix);
                        break;

                    default:
                        // Unknown command: cancel the chord, swallow the key (no action).
                        break;
                }

                await session.RedrawStatusAsync(ct).ConfigureAwait(false);
            }
            else if (b == Prefix)
            {
                // Begin the chord: refresh the session list (so n/p are accurate)
                // and redraw the menu line showing the available commands.
                await FlushAsync().ConfigureAwait(false);
                session.SetChordActive(true);
                await session.Channel.SendAsync(new ListSessionsMessage(), ct).ConfigureAwait(false);
                await session.RedrawStatusAsync(ct).ConfigureAwait(false);
            }
            else
            {
                passthrough.Add(b);
            }
        }

        await FlushAsync().ConfigureAwait(false);
        return false;
    }

    private async Task<IMessageChannel> ConnectWithLaunchAsync(CancellationToken ct)
    {
        try
        {
            return await _connector.ConnectAsync(ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // No host reachable: launch one and retry until the connect timeout.
        }

        _launcher.EnsureHostStarted();

        var deadline = DateTime.UtcNow + _connectTimeout;
        Exception? last = null;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            try { return await _connector.ConnectAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) { last = ex; }
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        throw new IOException("Could not connect to the mfw host.", last);
    }

    private static ValueTask WriteLineAsync(IConsoleIo console, string text, CancellationToken ct)
        => console.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text), ct);

    /// <summary>
    /// Mutable, thread-safe state shared between the receive/render loop and the
    /// input/chord loop for one interactive run. Holds the current session id, the
    /// cached session list, the chord flag, and the post-exit recovery state. The
    /// two loops run concurrently and both draw to the console; <see cref="IConsoleIo.WriteAsync"/>
    /// writes each buffer atomically, and status-bar draws are wrapped in DECSC/DECRC
    /// so a redraw from either loop never moves the session cursor.
    /// </summary>
    private sealed class InteractiveSession
    {
        private readonly object _lock = new();
        private int? _currentId;
        private IReadOnlyList<SessionInfo> _sessions = Array.Empty<SessionInfo>();
        private bool _chordActive;

        // Post-exit recovery: set when the current session exits; consumed when the
        // next session list arrives to decide between switching and exiting.
        private bool _awaitingPostExitList;
        private int _exitedSessionId;
        private int _exitCode;

        public InteractiveSession(IConsoleIo console, IMessageChannel channel)
        {
            Console = console;
            Channel = channel;
        }

        public IConsoleIo Console { get; }
        public IMessageChannel Channel { get; }

        public int? CurrentId { get { lock (_lock) return _currentId; } }

        public void SetCurrentId(int id) { lock (_lock) _currentId = id; }

        public void SetSessions(IReadOnlyList<SessionInfo> sessions)
        {
            lock (_lock) _sessions = sessions;
        }

        public bool ChordActive { get { lock (_lock) return _chordActive; } }

        public void SetChordActive(bool active) { lock (_lock) _chordActive = active; }

        /// <summary>Snapshot the state needed to render the status bar.</summary>
        private StatusState Snapshot()
        {
            lock (_lock)
            {
                string? shell = null;
                if (_currentId is { } id)
                    foreach (var s in _sessions)
                        if (s.Id == id) { shell = s.Shell; break; }
                return new StatusState(_currentId, shell, _sessions.Count, _chordActive);
            }
        }

        /// <summary>Redraw both status-bar rows for the current console size and state.</summary>
        public async ValueTask RedrawStatusAsync(CancellationToken ct)
        {
            var bytes = StatusBar.Render(Console.Size, Snapshot());
            try { await Console.WriteAsync(bytes, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        }

        /// <summary>Create (and auto-attach to) a new session at the current session size.</summary>
        public async Task CreateSessionAsync(CancellationToken ct)
        {
            var ss = SessionSize(Console.Size);
            await Channel.SendAsync(new CreateSessionMessage(null, ss.Cols, ss.Rows), ct).ConfigureAwait(false);
        }

        /// <summary>Switch the attachment to <paramref name="targetId"/> (detach then attach).</summary>
        public async Task SwitchToAsync(int targetId, CancellationToken ct)
        {
            var ss = SessionSize(Console.Size);
            SetCurrentId(targetId);
            await Channel.SendAsync(new DetachMessage(), ct).ConfigureAwait(false);
            await Channel.SendAsync(new AttachMessage(targetId, ss.Cols, ss.Rows), ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Switch to the next (+1) or previous (-1) session relative to the current
        /// one, by id order, wrapping around. No-op if there is at most one session.
        /// </summary>
        public async Task SwitchRelativeAsync(int direction, CancellationToken ct)
        {
            int targetId;
            lock (_lock)
            {
                var ids = _sessions.Select(s => s.Id).OrderBy(x => x).ToList();
                if (ids.Count <= 1 || _currentId is not { } cur) return;
                int idx = ids.IndexOf(cur);
                if (idx < 0) idx = 0;
                int next = ((idx + direction) % ids.Count + ids.Count) % ids.Count;
                targetId = ids[next];
                if (targetId == cur) return;
            }
            await SwitchToAsync(targetId, ct).ConfigureAwait(false);
        }

        /// <summary>Request the host kill the current session (if attached).</summary>
        public async Task KillCurrentAsync(CancellationToken ct)
        {
            int? id = CurrentId;
            if (id is { } cur)
                await Channel.SendAsync(new KillSessionMessage(cur), ct).ConfigureAwait(false);
        }

        /// <summary>Record that the current session exited; await the next session list.</summary>
        public void BeginPostExitRecovery(int exitedSessionId, int exitCode)
        {
            lock (_lock)
            {
                _awaitingPostExitList = true;
                _exitedSessionId = exitedSessionId;
                _exitCode = exitCode;
            }
        }

        /// <summary>
        /// If a post-exit recovery is pending, resolve it against the freshly cached
        /// session list: pick another live session to switch to, or signal exit if
        /// none remain. Returns true when recovery was pending (and was consumed).
        /// </summary>
        public bool TryConsumePostExitList(out int exitCode, out int? switchTo)
        {
            lock (_lock)
            {
                exitCode = _exitCode;
                switchTo = null;
                if (!_awaitingPostExitList) return false;
                _awaitingPostExitList = false;

                var other = _sessions
                    .Where(s => s.Id != _exitedSessionId)
                    .OrderBy(s => s.Id)
                    .Select(s => (int?)s.Id)
                    .FirstOrDefault();
                switchTo = other; // null => exit with exitCode
                return true;
            }
        }
    }
}
