using Mfw.Core.Protocol;

namespace Mfw.Core.Terminal;

/// <summary>
/// A VT/ANSI terminal emulator: a <see cref="VtParser"/> driving a
/// <see cref="ScreenBuffer"/>. Feed it raw PTY output bytes and read the
/// resulting screen state via <see cref="Screen"/> (snapshots and dirty-row deltas).
///
/// <see cref="Feed"/> is safe to call with arbitrary chunk boundaries; the parser
/// keeps its state across calls so escape sequences and UTF-8 runes split across
/// chunks are handled correctly.
/// </summary>
public sealed class TerminalEmulator
{
    private readonly VtParser _parser;

    /// <summary>The underlying screen grid model.</summary>
    public ScreenBuffer Screen { get; }

    public TerminalEmulator(int cols, int rows)
    {
        Screen = new ScreenBuffer(cols, rows);
        _parser = new VtParser(Screen);
    }

    /// <summary>Parses a chunk of PTY output and applies it to the screen.</summary>
    public void Feed(ReadOnlySpan<byte> bytes) => _parser.Feed(bytes);

    /// <summary>Resizes the terminal grid.</summary>
    public void Resize(int cols, int rows) => Screen.Resize(cols, rows);

    /// <summary>Produces a full snapshot of the current screen state.</summary>
    public ScreenSnapshot Snapshot() => Screen.Snapshot();

    /// <summary>Returns the rows changed since the last call and clears the dirty set.</summary>
    public IReadOnlyList<RowUpdate> TakeDirtyRows() => Screen.TakeDirtyRows();
}
