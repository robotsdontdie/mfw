namespace Mfw.Core.Protocol;

/// <summary>
/// Text rendition attributes for a single cell. Combinable bit flags.
/// </summary>
[Flags]
public enum CellFlags : byte
{
    None = 0,
    Bold = 1 << 0,
    Dim = 1 << 1,
    Italic = 1 << 2,
    Underline = 1 << 3,
    Blink = 1 << 4,
    Reverse = 1 << 5,
    Invisible = 1 << 6,
    Strikethrough = 1 << 7,
}

/// <summary>
/// A single character cell in the screen grid.
///
/// Color convention for <see cref="Fg"/>/<see cref="Bg"/>:
///   -1                          = terminal default color
///   0..255                      = xterm 256-color palette index
///   (1 &lt;&lt; 24) | 0xRRGGBB  = 24-bit truecolor (top bit set as a marker)
/// </summary>
public readonly record struct ScreenCell(char Char, int Fg, int Bg, CellFlags Flags)
{
    public const int DefaultColor = -1;

    /// <summary>A blank cell with default colors and no attributes.</summary>
    public static readonly ScreenCell Blank = new(' ', DefaultColor, DefaultColor, CellFlags.None);
}

/// <summary>Cursor position (0-based) and visibility.</summary>
public readonly record struct CursorState(int Row, int Col, bool Visible);

/// <summary>
/// A full snapshot of the screen grid. <see cref="Cells"/> is row-major,
/// length == <see cref="Cols"/> * <see cref="Rows"/>.
/// </summary>
public sealed record ScreenSnapshot(int Cols, int Rows, ScreenCell[] Cells, CursorState Cursor);

/// <summary>A single changed row. <see cref="Cells"/> length == screen column count.</summary>
public sealed record RowUpdate(int Row, ScreenCell[] Cells);

/// <summary>An incremental update: only the rows that changed, plus the cursor.</summary>
public sealed record ScreenDelta(IReadOnlyList<RowUpdate> Rows, CursorState Cursor);
