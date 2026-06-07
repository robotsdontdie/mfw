using System.Runtime.InteropServices;

namespace Mfw.Core.ClientIo;

/// <summary>
/// Drives the real Windows console for an interactive <c>mfw</c> client.
///
/// Responsibilities:
/// <list type="bullet">
///   <item>Switch the console into raw mode (no line buffering/echo, VT input and
///   output enabled) via kernel32 P/Invoke, saving and reliably restoring the
///   original modes and code pages on dispose.</item>
///   <item>Expose the current console size and raise <see cref="Resized"/> when it
///   changes, detected by a lightweight background polling watcher.</item>
///   <item>Stream raw bytes in (VT-encoded keystrokes) and out (VT sequences).</item>
/// </list>
///
/// This type manipulates process-global console state, so it is exercised by the
/// real client rather than unit tests. All state is instance-level; there is no
/// static mutable state.
/// </summary>
public sealed partial class WindowsConsoleIo : IConsoleIo
{
    // ---- Console mode flags (wincon.h) ---------------------------------

    // Output modes.
    private const uint ENABLE_PROCESSED_OUTPUT = 0x0001;
    private const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;
    private const uint DISABLE_NEWLINE_AUTO_RETURN = 0x0008;

    // Input modes.
    private const uint ENABLE_PROCESSED_INPUT = 0x0001;
    private const uint ENABLE_LINE_INPUT = 0x0002;
    private const uint ENABLE_ECHO_INPUT = 0x0004;
    private const uint ENABLE_VIRTUAL_TERMINAL_INPUT = 0x0200;

    // Standard handle ids.
    private const int STD_INPUT_HANDLE = -10;
    private const int STD_OUTPUT_HANDLE = -11;

    private const uint CP_UTF8 = 65001;

    // How often the resize watcher samples the console size.
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    private readonly nint _inputHandle;
    private readonly nint _outputHandle;

    // The standard streams used for raw byte I/O.
    private readonly Stream _stdin;
    private readonly Stream _stdout;

    // Serializes concurrent writers so byte streams to stdout never interleave.
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    // Cancels the resize watcher on dispose.
    private readonly CancellationTokenSource _watcherCts = new();
    private Task? _watcherTask;

    // Original state captured before we mutate it, restored on dispose.
    private uint _originalInputMode;
    private uint _originalOutputMode;
    private uint _originalInputCp;
    private uint _originalOutputCp;
    private bool _inputModeSaved;
    private bool _outputModeSaved;
    private bool _inputCpSaved;
    private bool _outputCpSaved;

    private readonly object _sizeLock = new();
    private ConsoleSize _size;
    private bool _rawModeEntered;
    private int _disposed;

    public WindowsConsoleIo()
    {
        _inputHandle = GetStdHandle(STD_INPUT_HANDLE);
        _outputHandle = GetStdHandle(STD_OUTPUT_HANDLE);
        _stdin = Console.OpenStandardInput();
        _stdout = Console.OpenStandardOutput();
        _size = QuerySize();
    }

    /// <inheritdoc />
    public ConsoleSize Size
    {
        get { lock (_sizeLock) return _size; }
    }

    /// <inheritdoc />
    public event Action<ConsoleSize>? Resized;

    /// <inheritdoc />
    public void EnterRawMode()
    {
        if (_rawModeEntered) return;
        _rawModeEntered = true;

        // ---- Code pages: write/read UTF-8 so our byte streams render correctly.
        _originalOutputCp = GetConsoleOutputCP();
        _outputCpSaved = true;
        SetConsoleOutputCP(CP_UTF8);

        _originalInputCp = GetConsoleCP();
        _inputCpSaved = true;
        SetConsoleCP(CP_UTF8);

        // ---- Output mode: enable VT processing so we can paint with escape sequences.
        if (GetConsoleMode(_outputHandle, out _originalOutputMode))
        {
            _outputModeSaved = true;
            uint outMode = _originalOutputMode
                           | ENABLE_PROCESSED_OUTPUT
                           | ENABLE_VIRTUAL_TERMINAL_PROCESSING
                           | DISABLE_NEWLINE_AUTO_RETURN;
            SetConsoleMode(_outputHandle, outMode);
        }

        // ---- Input mode: raw VT input, no line buffering / echo / Ctrl-C handling.
        if (GetConsoleMode(_inputHandle, out _originalInputMode))
        {
            _inputModeSaved = true;
            uint inMode = _originalInputMode;
            inMode |= ENABLE_VIRTUAL_TERMINAL_INPUT;
            inMode &= ~(ENABLE_LINE_INPUT | ENABLE_ECHO_INPUT | ENABLE_PROCESSED_INPUT);
            SetConsoleMode(_inputHandle, inMode);
        }

        // Refresh the cached size now that the console is configured, then start
        // the polling watcher that raises Resized on subsequent changes.
        lock (_sizeLock)
            _size = QuerySize();
        _watcherTask = Task.Run(() => WatchResizeAsync(_watcherCts.Token));
    }

    /// <inheritdoc />
    public ValueTask<int> ReadAsync(byte[] buffer, CancellationToken ct = default)
    {
        // Reads raw input bytes; with VT input mode set these are UTF-8/VT byte
        // sequences. Returns 0 at end of input. Honors cancellation.
        return _stdin.ReadAsync(buffer.AsMemory(), ct);
    }

    /// <inheritdoc />
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stdout.WriteAsync(data, ct).ConfigureAwait(false);
            await _stdout.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Stop the resize watcher first.
        _watcherCts.Cancel();
        if (_watcherTask is not null)
        {
            try { await _watcherTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { /* expected on shutdown */ }
        }

        // Restore console state. Each step is independent so a failure in one
        // does not prevent the others — restoration must be reliable.
        if (_inputModeSaved) TryRestore(() => SetConsoleMode(_inputHandle, _originalInputMode));
        if (_outputModeSaved) TryRestore(() => SetConsoleMode(_outputHandle, _originalOutputMode));
        if (_inputCpSaved) TryRestore(() => SetConsoleCP(_originalInputCp));
        if (_outputCpSaved) TryRestore(() => SetConsoleOutputCP(_originalOutputCp));

        await _stdin.DisposeAsync().ConfigureAwait(false);
        await _stdout.DisposeAsync().ConfigureAwait(false);
        _writeLock.Dispose();
        _watcherCts.Dispose();
    }

    private static void TryRestore(Action restore)
    {
        try { restore(); }
        catch { /* best effort; never throw out of dispose */ }
    }

    /// <summary>
    /// Background loop that samples the console size and raises <see cref="Resized"/>
    /// when it changes. There is no reliable blocking resize signal with VT input,
    /// so we poll cheaply on a fixed interval.
    /// </summary>
    private async Task WatchResizeAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(PollInterval, ct).ConfigureAwait(false);

                ConsoleSize current = QuerySize();
                bool changed;
                lock (_sizeLock)
                {
                    changed = current != _size;
                    if (changed) _size = current;
                }
                if (changed)
                    Resized?.Invoke(current);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    /// <summary>
    /// Reads the current visible window size from the screen buffer info, falling
    /// back to <see cref="Console"/> if the native call fails.
    /// </summary>
    private ConsoleSize QuerySize()
    {
        if (GetConsoleScreenBufferInfo(_outputHandle, out CONSOLE_SCREEN_BUFFER_INFO info))
        {
            int cols = info.srWindow.Right - info.srWindow.Left + 1;
            int rows = info.srWindow.Bottom - info.srWindow.Top + 1;
            if (cols > 0 && rows > 0)
                return new ConsoleSize(cols, rows);
        }

        try
        {
            return new ConsoleSize(Console.WindowWidth, Console.WindowHeight);
        }
        catch
        {
            // No real console (e.g. redirected). Report an empty size rather than throw.
            return new ConsoleSize(0, 0);
        }
    }

    // ---- P/Invoke ------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct COORD
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SMALL_RECT
    {
        public short Left;
        public short Top;
        public short Right;
        public short Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CONSOLE_SCREEN_BUFFER_INFO
    {
        public COORD dwSize;
        public COORD dwCursorPosition;
        public ushort wAttributes;
        public SMALL_RECT srWindow;
        public COORD dwMaximumWindowSize;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GetStdHandle(int nStdHandle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(nint hConsoleHandle, out uint lpMode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleMode(nint hConsoleHandle, uint dwMode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleScreenBufferInfo(nint hConsoleOutput, out CONSOLE_SCREEN_BUFFER_INFO lpConsoleScreenBufferInfo);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetConsoleCP();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetConsoleOutputCP();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleCP(uint wCodePageID);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleOutputCP(uint wCodePageID);
}
