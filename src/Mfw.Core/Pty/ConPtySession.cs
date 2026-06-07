using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using static Mfw.Core.Pty.NativeMethods;

namespace Mfw.Core.Pty;

/// <summary>
/// A real Windows ConPTY (pseudo console) session. Spawns a child process attached
/// to a pseudo console and exposes its VT input/output as <see cref="Stream"/>s.
///
/// Handle ownership follows the canonical Microsoft "MiniTerm" sample:
///  - input pipe:  we keep the write end; ConPTY owns the read end.
///  - output pipe: we keep the read end;  ConPTY owns the write end.
/// After <c>CreatePseudoConsole</c> we close OUR copies of the two ends the
/// pseudo console now owns (input-read, output-write). Closing the pseudo console
/// in dispose signals EOF on the output reader, unblocking any pending read.
/// </summary>
public sealed class ConPtySession : IPtySession
{
    // SetStdHandle is process-global, so the clear/CreateProcess/restore sequence in the
    // constructor must be serialized across concurrent session creations.
    private static readonly object SpawnLock = new();

    private readonly IntPtr _hPC;
    private readonly IntPtr _attributeList;
    private readonly FileStream _input;
    private readonly FileStream _output;

    private IntPtr _hProcess;
    private IntPtr _hThread;

    private int _disposed;
    private int _killed;

    /// <summary>
    /// Starts a new ConPTY session running <paramref name="commandLine"/>.
    /// </summary>
    /// <param name="commandLine">Command line to execute (defaults to cmd.exe when empty).</param>
    /// <param name="cols">Initial column count.</param>
    /// <param name="rows">Initial row count.</param>
    public ConPtySession(string commandLine, int cols, int rows)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("ConPtySession requires Windows.");

        if (string.IsNullOrWhiteSpace(commandLine))
            commandLine = "cmd.exe";

        if (cols <= 0) cols = 80;
        if (rows <= 0) rows = 25;

        SafeFileHandle? inputRead = null;
        SafeFileHandle? inputWrite = null;
        SafeFileHandle? outputRead = null;
        SafeFileHandle? outputWrite = null;
        IntPtr attributeList = IntPtr.Zero;
        IntPtr hPC = IntPtr.Zero;
        bool ok = false;

        IntPtr savedIn = IntPtr.Zero, savedOut = IntPtr.Zero, savedErr = IntPtr.Zero;
        bool stdHandlesCleared = false;
        try
        {
            // 1. Create the two pipes.
            if (!CreatePipe(out inputRead, out inputWrite, IntPtr.Zero, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (input) failed.");
            if (!CreatePipe(out outputRead, out outputWrite, IntPtr.Zero, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (output) failed.");

            // 2. Create the pseudo console from the ConPTY-owned ends.
            var size = new COORD((short)cols, (short)rows);
            int hr = CreatePseudoConsole(size, inputRead, outputWrite, 0, out hPC);
            if (hr != S_OK)
                throw new InvalidOperationException(
                    $"CreatePseudoConsole failed with HRESULT 0x{hr:X8}. " +
                    "ConPTY requires Windows 10 1809 or later.");

            // The pseudo console now owns input-read and output-write; release our copies.
            inputRead.Dispose();
            inputRead = null;
            outputWrite.Dispose();
            outputWrite = null;

            // 3. Build the STARTUPINFOEX with the pseudoconsole attribute. We deliberately
            //    do NOT set STARTF_USESTDHANDLES: the child must attach to the pseudo console
            //    (conveyed via the attribute), not to any explicit handle.
            attributeList = BuildAttributeList(hPC);

            var startupInfoEx = new STARTUPINFOEX();
            startupInfoEx.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
            startupInfoEx.lpAttributeList = attributeList;

            // Windows has a legacy behavior where a console child created without explicit
            // std handles inherits the *parent's* std handles (its console or whatever they
            // are redirected to). When our process has a console or redirected std handles
            // (e.g. under a terminal, a test host, or when our output is piped), that causes
            // the child to bind to OUR handles instead of the pseudo console, so its output
            // never reaches the ConPTY pipe and our input never reaches it.
            // See microsoft/terminal #11276. Temporarily clearing our std handles around
            // CreateProcess removes anything for that legacy path to copy, forcing the child
            // to bind to the pseudo console. We restore them immediately afterwards.
            bool created;
            int createErr;
            PROCESS_INFORMATION pi;
            lock (SpawnLock)
            {
                savedIn = GetStdHandle(STD_INPUT_HANDLE);
                savedOut = GetStdHandle(STD_OUTPUT_HANDLE);
                savedErr = GetStdHandle(STD_ERROR_HANDLE);
                SetStdHandle(STD_INPUT_HANDLE, IntPtr.Zero);
                SetStdHandle(STD_OUTPUT_HANDLE, IntPtr.Zero);
                SetStdHandle(STD_ERROR_HANDLE, IntPtr.Zero);
                stdHandlesCleared = true;

                // 4. Launch the process. ConPTY is passed via the attribute, not std handles,
                //    so we do not inherit handles.
                created = CreateProcess(
                    lpApplicationName: null,
                    lpCommandLine: commandLine,
                    lpProcessAttributes: IntPtr.Zero,
                    lpThreadAttributes: IntPtr.Zero,
                    bInheritHandles: false,
                    dwCreationFlags: EXTENDED_STARTUPINFO_PRESENT,
                    lpEnvironment: IntPtr.Zero,
                    lpCurrentDirectory: null,
                    lpStartupInfo: ref startupInfoEx,
                    lpProcessInformation: out pi);

                createErr = Marshal.GetLastWin32Error();

                // Restore our std handles immediately, before any error handling.
                SetStdHandle(STD_INPUT_HANDLE, savedIn);
                SetStdHandle(STD_OUTPUT_HANDLE, savedOut);
                SetStdHandle(STD_ERROR_HANDLE, savedErr);
                stdHandlesCleared = false;
            }

            if (!created)
                throw new Win32Exception(createErr,
                    $"CreateProcess failed for command line: {commandLine}");

            _hProcess = pi.hProcess;
            _hThread = pi.hThread;

            // 5. Wrap the ends we keep as streams. The streams own the handles.
            _input = new FileStream(inputWrite, FileAccess.Write);
            _output = new FileStream(outputRead, FileAccess.Read);
            // Streams now own these handles; null out so finally doesn't dispose them.
            inputWrite = null;
            outputRead = null;

            _hPC = hPC;
            _attributeList = attributeList;
            ok = true;
        }
        finally
        {
            // If we cleared our std handles but an exception was thrown before restoring
            // them (between the clear and the restore), put them back now.
            if (stdHandlesCleared)
            {
                lock (SpawnLock)
                {
                    SetStdHandle(STD_INPUT_HANDLE, savedIn);
                    SetStdHandle(STD_OUTPUT_HANDLE, savedOut);
                    SetStdHandle(STD_ERROR_HANDLE, savedErr);
                }
            }

            if (!ok)
            {
                // Cleanup on failure path.
                inputRead?.Dispose();
                inputWrite?.Dispose();
                outputRead?.Dispose();
                outputWrite?.Dispose();
                if (hPC != IntPtr.Zero) ClosePseudoConsole(hPC);
                if (attributeList != IntPtr.Zero)
                {
                    DeleteProcThreadAttributeList(attributeList);
                    Marshal.FreeHGlobal(attributeList);
                }
                if (_hThread != IntPtr.Zero) CloseHandle(_hThread);
                if (_hProcess != IntPtr.Zero) CloseHandle(_hProcess);
            }
        }
    }

    /// <summary>Convenience factory mirroring the constructor.</summary>
    public static ConPtySession Start(string commandLine, int cols, int rows) =>
        new(commandLine, cols, rows);

    public Stream Input => _input;

    public Stream Output => _output;

    public void Resize(int cols, int rows)
    {
        if (cols <= 0 || rows <= 0) return;
        ThrowIfDisposed();
        int hr = ResizePseudoConsole(_hPC, new COORD((short)cols, (short)rows));
        if (hr != S_OK)
            throw new InvalidOperationException($"ResizePseudoConsole failed with HRESULT 0x{hr:X8}.");
    }

    public void Kill()
    {
        if (Interlocked.Exchange(ref _killed, 1) != 0) return;
        if (_hProcess == IntPtr.Zero) return;
        if (HasExited) return;
        // 1 is an arbitrary nonzero exit code for forced termination.
        TerminateProcess(_hProcess, 1);
    }

    public bool HasExited
    {
        get
        {
            if (_hProcess == IntPtr.Zero) return true;
            if (!GetExitCodeProcess(_hProcess, out uint code))
                return false;
            return code != STILL_ACTIVE;
        }
    }

    public int ExitCode
    {
        get
        {
            if (_hProcess == IntPtr.Zero) return 0;
            if (!GetExitCodeProcess(_hProcess, out uint code))
                return 0;
            return code == STILL_ACTIVE ? 0 : unchecked((int)code);
        }
    }

    public Task WaitForExitAsync(CancellationToken ct = default)
    {
        if (_hProcess == IntPtr.Zero || HasExited)
            return Task.CompletedTask;

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Register a kernel wait on the process handle (no busy-poll).
        var waitHandle = new ProcessWaitHandle(_hProcess);
        RegisteredWaitHandle? registration = null;
        CancellationTokenRegistration ctReg = default;

        registration = ThreadPool.RegisterWaitForSingleObject(
            waitHandle,
            (state, timedOut) =>
            {
                ctReg.Dispose();
                registration?.Unregister(null);
                waitHandle.Dispose();
                tcs.TrySetResult();
            },
            state: null,
            millisecondsTimeOutInterval: -1,
            executeOnlyOnce: true);

        if (ct.CanBeCanceled)
        {
            ctReg = ct.Register(() =>
            {
                registration?.Unregister(null);
                waitHandle.Dispose();
                tcs.TrySetCanceled(ct);
            });
        }

        return tcs.Task;
    }

    /// <summary>A minimal WaitHandle wrapping a raw process handle for ThreadPool waits.</summary>
    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(IntPtr processHandle)
        {
            // Wrap without owning: the session owns the lifetime of the process handle.
            SafeWaitHandle = new SafeWaitHandle(processHandle, ownsHandle: false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // Closing the pseudo console signals EOF to the output reader, unblocking reads.
        if (_hPC != IntPtr.Zero)
            ClosePseudoConsole(_hPC);

        // Dispose the streams (closes input-write and output-read).
        try { await _input.DisposeAsync().ConfigureAwait(false); } catch { /* best effort */ }
        try { await _output.DisposeAsync().ConfigureAwait(false); } catch { /* best effort */ }

        // Delete + free the attribute list.
        if (_attributeList != IntPtr.Zero)
        {
            DeleteProcThreadAttributeList(_attributeList);
            Marshal.FreeHGlobal(_attributeList);
        }

        // Close process/thread handles.
        if (_hThread != IntPtr.Zero)
        {
            CloseHandle(_hThread);
            _hThread = IntPtr.Zero;
        }
        if (_hProcess != IntPtr.Zero)
        {
            CloseHandle(_hProcess);
            _hProcess = IntPtr.Zero;
        }
    }

    // ---- helpers -------------------------------------------------------

    private static IntPtr BuildAttributeList(IntPtr hPC)
    {
        nint size = 0;
        // First call computes the required size (expected to "fail" with size set).
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        if (size == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(),
                "InitializeProcThreadAttributeList sizing call returned zero size.");

        IntPtr list = Marshal.AllocHGlobal(size);
        bool initialized = false;
        try
        {
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref size))
                throw new Win32Exception(Marshal.GetLastWin32Error(),
                    "InitializeProcThreadAttributeList failed.");

            if (!UpdateProcThreadAttribute(
                    list,
                    0,
                    (IntPtr)PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                    hPC,
                    Marshal.SizeOf<IntPtr>(),
                    IntPtr.Zero,
                    IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(),
                    "UpdateProcThreadAttribute (PSEUDOCONSOLE) failed.");

            initialized = true;
            return list;
        }
        finally
        {
            if (!initialized)
            {
                DeleteProcThreadAttributeList(list);
                Marshal.FreeHGlobal(list);
            }
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(ConPtySession));
    }
}
