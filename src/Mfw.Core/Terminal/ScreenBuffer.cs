using Mfw.Core.Protocol;

namespace Mfw.Core.Terminal;

/// <summary>
/// The grid model for a VT/ANSI terminal screen.
///
/// Holds a 2D grid of <see cref="ScreenCell"/> (row-major), the cursor position,
/// the current SGR rendition that newly written characters inherit, a scroll
/// region, and an alternate screen buffer. All coordinates are 0-based.
///
/// Mutations track which rows changed so callers can request incremental
/// <see cref="RowUpdate"/> deltas via <see cref="TakeDirtyRows"/>.
///
/// This class is purely a model: it performs no parsing. The <see cref="VtParser"/>
/// drives it through the mutation API below.
/// </summary>
public sealed class ScreenBuffer
{
    // The grid is stored row-major: cell (row, col) lives at _cells[row * Cols + col].
    private ScreenCell[] _cells;

    // Dirty tracking: one bool per row. Set on any mutation that changes a row,
    // cleared by TakeDirtyRows() and Snapshot().
    private bool[] _dirty;

    // Saved cursor state for DECSC/DECRC (ESC 7 / ESC 8) and the SGR at save time.
    private int _savedRow;
    private int _savedCol;
    private ScreenCell _savedAttr;
    private bool _savedPendingWrap;

    // The current SGR rendition. Newly written cells copy Fg/Bg/Flags from here.
    // The Char field is unused for the template.
    private ScreenCell _attr = ScreenCell.Blank;

    // Scroll region (top/bottom rows, inclusive), 0-based. Defaults to full screen.
    private int _scrollTop;
    private int _scrollBottom;

    // Deferred-wrap (a.k.a. pending-wrap) flag: when the cursor writes into the
    // last column, it stays there with this flag set; the *next* printable char
    // triggers the wrap. This matches xterm semantics and avoids wrapping early
    // when the last column is the final character on a line.
    private bool _pendingWrap;

    private bool _cursorVisible = true;

    // Alternate screen buffer support. When on the alternate screen, the primary
    // buffer's grid/cursor are stashed here and restored on exit.
    private bool _onAlternate;
    private ScreenCell[]? _primaryCells;
    private int _primaryRow;
    private int _primaryCol;
    private ScreenCell _primaryAttr;
    private bool _primaryPendingWrap;

    public int Cols { get; private set; }
    public int Rows { get; private set; }

    /// <summary>Current cursor row (0-based). Internal state; clamped to grid.</summary>
    public int CursorRow { get; private set; }

    /// <summary>Current cursor column (0-based). Internal state; clamped to grid.</summary>
    public int CursorCol { get; private set; }

    public ScreenBuffer(int cols, int rows)
    {
        if (cols < 1) cols = 1;
        if (rows < 1) rows = 1;
        Cols = cols;
        Rows = rows;
        _cells = new ScreenCell[cols * rows];
        _dirty = new bool[rows];
        Fill(_cells, ScreenCell.Blank);
        _scrollTop = 0;
        _scrollBottom = rows - 1;
        MarkAllDirty();
    }

    /// <summary>The current cursor as a snapshot value (position + visibility).</summary>
    public CursorState Cursor => new(CursorRow, CursorCol, _cursorVisible);

    // ---------------------------------------------------------------------
    // Dirty tracking
    // ---------------------------------------------------------------------

    private void MarkDirty(int row)
    {
        if (row >= 0 && row < Rows) _dirty[row] = true;
    }

    private void MarkAllDirty()
    {
        for (int r = 0; r < Rows; r++) _dirty[r] = true;
    }

    /// <summary>
    /// Returns the rows that changed since the last call (or last Snapshot), as
    /// <see cref="RowUpdate"/> records, then clears the dirty set. Rows are returned
    /// in ascending order. Each RowUpdate's Cells array has length == <see cref="Cols"/>.
    /// </summary>
    public IReadOnlyList<RowUpdate> TakeDirtyRows()
    {
        var updates = new List<RowUpdate>();
        for (int r = 0; r < Rows; r++)
        {
            if (!_dirty[r]) continue;
            var rowCells = new ScreenCell[Cols];
            Array.Copy(_cells, r * Cols, rowCells, 0, Cols);
            updates.Add(new RowUpdate(r, rowCells));
            _dirty[r] = false;
        }
        return updates;
    }

    /// <summary>Produces a full snapshot of the grid and cursor, and clears the dirty set.</summary>
    public ScreenSnapshot Snapshot()
    {
        var copy = new ScreenCell[_cells.Length];
        Array.Copy(_cells, copy, _cells.Length);
        for (int r = 0; r < Rows; r++) _dirty[r] = false;
        return new ScreenSnapshot(Cols, Rows, copy, Cursor);
    }

    // ---------------------------------------------------------------------
    // Cursor / attribute accessors used by the parser
    // ---------------------------------------------------------------------

    public bool CursorVisible
    {
        get => _cursorVisible;
        set => _cursorVisible = value;
    }

    /// <summary>Sets the cursor visibility flag (DECTCEM ?25h/l).</summary>
    public void SetCursorVisible(bool visible) => _cursorVisible = visible;

    // ---------------------------------------------------------------------
    // Cursor movement
    // ---------------------------------------------------------------------

    /// <summary>
    /// Moves the cursor to an absolute (row, col). Coordinates are clamped to the
    /// grid. Any pending wrap is cancelled.
    /// </summary>
    public void SetCursor(int row, int col)
    {
        CursorRow = Math.Clamp(row, 0, Rows - 1);
        CursorCol = Math.Clamp(col, 0, Cols - 1);
        _pendingWrap = false;
    }

    public void SetCursorRow(int row)
    {
        CursorRow = Math.Clamp(row, 0, Rows - 1);
        _pendingWrap = false;
    }

    public void SetCursorCol(int col)
    {
        CursorCol = Math.Clamp(col, 0, Cols - 1);
        _pendingWrap = false;
    }

    public void CursorUp(int n) => SetCursor(CursorRow - Math.Max(1, n), CursorCol);
    public void CursorDown(int n) => SetCursor(CursorRow + Math.Max(1, n), CursorCol);
    public void CursorForward(int n) => SetCursor(CursorRow, CursorCol + Math.Max(1, n));
    public void CursorBack(int n) => SetCursor(CursorRow, CursorCol - Math.Max(1, n));

    /// <summary>Carriage return: cursor to column 0 on the current row.</summary>
    public void CarriageReturn()
    {
        CursorCol = 0;
        _pendingWrap = false;
    }

    /// <summary>Backspace: cursor left one column (no wrap, no erase).</summary>
    public void Backspace()
    {
        if (CursorCol > 0) CursorCol--;
        _pendingWrap = false;
    }

    /// <summary>Horizontal tab: advance to the next 8-column tab stop, clamped to last column.</summary>
    public void Tab()
    {
        int next = ((CursorCol / 8) + 1) * 8;
        CursorCol = Math.Min(next, Cols - 1);
        _pendingWrap = false;
    }

    // ---------------------------------------------------------------------
    // Line feed / index family
    // ---------------------------------------------------------------------

    /// <summary>
    /// Line feed (LF/VT/FF): move down one row; if at the bottom of the scroll
    /// region, scroll the region up by one. Column is preserved.
    /// </summary>
    public void LineFeed()
    {
        if (CursorRow == _scrollBottom)
        {
            ScrollUp(1);
        }
        else if (CursorRow < Rows - 1)
        {
            CursorRow++;
        }
        _pendingWrap = false;
    }

    /// <summary>Index (IND / ESC D): like line feed but defined as "move down, scroll if needed".</summary>
    public void Index() => LineFeed();

    /// <summary>Reverse index (RI / ESC M): move up one row; if at top of region, scroll down.</summary>
    public void ReverseIndex()
    {
        if (CursorRow == _scrollTop)
        {
            ScrollDown(1);
        }
        else if (CursorRow > 0)
        {
            CursorRow--;
        }
        _pendingWrap = false;
    }

    /// <summary>Next line (NEL / ESC E): CR + LF.</summary>
    public void NextLine()
    {
        CarriageReturn();
        LineFeed();
    }

    // ---------------------------------------------------------------------
    // Writing characters
    // ---------------------------------------------------------------------

    /// <summary>
    /// Writes a single character at the cursor using the current SGR rendition,
    /// then advances the cursor with deferred-wrap semantics: writing into the
    /// last column leaves the cursor there with a pending-wrap flag; the next
    /// write first wraps to the start of the following line (scrolling if needed).
    /// </summary>
    public void WriteChar(char ch)
    {
        if (_pendingWrap)
        {
            // Deferred wrap: move to next line, scrolling within the region if at bottom.
            CarriageReturn();
            LineFeed();
        }

        int idx = CursorRow * Cols + CursorCol;
        _cells[idx] = new ScreenCell(ch, _attr.Fg, _attr.Bg, _attr.Flags);
        MarkDirty(CursorRow);

        if (CursorCol == Cols - 1)
        {
            // At the right margin: set the pending-wrap flag instead of moving.
            _pendingWrap = true;
        }
        else
        {
            CursorCol++;
        }
    }

    // ---------------------------------------------------------------------
    // Erase operations
    // ---------------------------------------------------------------------

    /// <summary>Erase in line (EL). mode 0 = cursor→end, 1 = start→cursor, 2 = whole line.</summary>
    public void EraseInLine(int mode)
    {
        int start, end;
        switch (mode)
        {
            case 1: start = 0; end = CursorCol; break;
            case 2: start = 0; end = Cols - 1; break;
            default: start = CursorCol; end = Cols - 1; break; // mode 0
        }
        int rowBase = CursorRow * Cols;
        for (int c = start; c <= end; c++) _cells[rowBase + c] = ScreenCell.Blank;
        MarkDirty(CursorRow);
        _pendingWrap = false;
    }

    /// <summary>
    /// Erase in display (ED). mode 0 = cursor→end of screen, 1 = start→cursor,
    /// 2 = entire screen, 3 = entire screen (scrollback not modeled, treated as 2).
    /// </summary>
    public void EraseInDisplay(int mode)
    {
        switch (mode)
        {
            case 1:
                // From start of screen to (and including) the cursor.
                EraseRowRange(0, CursorRow - 1);
                EraseRowSegment(CursorRow, 0, CursorCol);
                break;
            case 2:
            case 3:
                EraseRowRange(0, Rows - 1);
                break;
            default: // mode 0: from cursor to end of screen
                EraseRowSegment(CursorRow, CursorCol, Cols - 1);
                EraseRowRange(CursorRow + 1, Rows - 1);
                break;
        }
        _pendingWrap = false;
    }

    private void EraseRowRange(int firstRow, int lastRow)
    {
        for (int r = firstRow; r <= lastRow; r++)
        {
            if (r < 0 || r >= Rows) continue;
            int b = r * Cols;
            for (int c = 0; c < Cols; c++) _cells[b + c] = ScreenCell.Blank;
            MarkDirty(r);
        }
    }

    private void EraseRowSegment(int row, int startCol, int endCol)
    {
        if (row < 0 || row >= Rows) return;
        int b = row * Cols;
        for (int c = startCol; c <= endCol; c++)
        {
            if (c < 0 || c >= Cols) continue;
            _cells[b + c] = ScreenCell.Blank;
        }
        MarkDirty(row);
    }

    /// <summary>Erase character (ECH): blank n cells from the cursor without moving it.</summary>
    public void EraseChars(int n)
    {
        n = Math.Max(1, n);
        int b = CursorRow * Cols;
        for (int i = 0; i < n; i++)
        {
            int c = CursorCol + i;
            if (c >= Cols) break;
            _cells[b + c] = ScreenCell.Blank;
        }
        MarkDirty(CursorRow);
        _pendingWrap = false;
    }

    // ---------------------------------------------------------------------
    // Insert / delete characters
    // ---------------------------------------------------------------------

    /// <summary>Insert n blank characters at the cursor, shifting the rest of the line right.</summary>
    public void InsertChars(int n)
    {
        n = Math.Max(1, n);
        n = Math.Min(n, Cols - CursorCol);
        int b = CursorRow * Cols;
        // Shift right from the end toward the cursor.
        for (int c = Cols - 1; c >= CursorCol + n; c--)
            _cells[b + c] = _cells[b + c - n];
        for (int c = CursorCol; c < CursorCol + n; c++)
            _cells[b + c] = ScreenCell.Blank;
        MarkDirty(CursorRow);
        _pendingWrap = false;
    }

    /// <summary>Delete n characters at the cursor, shifting the rest of the line left.</summary>
    public void DeleteChars(int n)
    {
        n = Math.Max(1, n);
        n = Math.Min(n, Cols - CursorCol);
        int b = CursorRow * Cols;
        for (int c = CursorCol; c < Cols - n; c++)
            _cells[b + c] = _cells[b + c + n];
        for (int c = Cols - n; c < Cols; c++)
            _cells[b + c] = ScreenCell.Blank;
        MarkDirty(CursorRow);
        _pendingWrap = false;
    }

    // ---------------------------------------------------------------------
    // Insert / delete lines and scrolling
    // ---------------------------------------------------------------------

    /// <summary>
    /// Insert n blank lines at the cursor row, pushing lines below it down within
    /// the scroll region. Only valid when the cursor is inside the region.
    /// </summary>
    public void InsertLines(int n)
    {
        if (CursorRow < _scrollTop || CursorRow > _scrollBottom) return;
        n = Math.Max(1, n);
        ScrollRegionDown(CursorRow, _scrollBottom, n);
        _pendingWrap = false;
    }

    /// <summary>
    /// Delete n lines at the cursor row, pulling lines below it up within the
    /// scroll region. Only valid when the cursor is inside the region.
    /// </summary>
    public void DeleteLines(int n)
    {
        if (CursorRow < _scrollTop || CursorRow > _scrollBottom) return;
        n = Math.Max(1, n);
        ScrollRegionUp(CursorRow, _scrollBottom, n);
        _pendingWrap = false;
    }

    /// <summary>Scroll up (SU): scroll the whole scroll region up by n lines.</summary>
    public void ScrollUp(int n) => ScrollRegionUp(_scrollTop, _scrollBottom, Math.Max(1, n));

    /// <summary>Scroll down (SD): scroll the whole scroll region down by n lines.</summary>
    public void ScrollDown(int n) => ScrollRegionDown(_scrollTop, _scrollBottom, Math.Max(1, n));

    /// <summary>
    /// Scrolls the rows [top, bottom] up by n (content moves up, blank lines enter
    /// at the bottom). Used both by SU and by line feed at the scroll bottom.
    /// </summary>
    private void ScrollRegionUp(int top, int bottom, int n)
    {
        if (top > bottom) return;
        int regionHeight = bottom - top + 1;
        if (n >= regionHeight)
        {
            EraseRowRange(top, bottom);
            return;
        }
        for (int r = top; r <= bottom - n; r++)
        {
            Array.Copy(_cells, (r + n) * Cols, _cells, r * Cols, Cols);
            MarkDirty(r);
        }
        for (int r = bottom - n + 1; r <= bottom; r++)
        {
            int b = r * Cols;
            for (int c = 0; c < Cols; c++) _cells[b + c] = ScreenCell.Blank;
            MarkDirty(r);
        }
    }

    /// <summary>
    /// Scrolls the rows [top, bottom] down by n (content moves down, blank lines
    /// enter at the top). Used by SD, RI at the scroll top, and IL.
    /// </summary>
    private void ScrollRegionDown(int top, int bottom, int n)
    {
        if (top > bottom) return;
        int regionHeight = bottom - top + 1;
        if (n >= regionHeight)
        {
            EraseRowRange(top, bottom);
            return;
        }
        for (int r = bottom; r >= top + n; r--)
        {
            Array.Copy(_cells, (r - n) * Cols, _cells, r * Cols, Cols);
            MarkDirty(r);
        }
        for (int r = top; r < top + n; r++)
        {
            int b = r * Cols;
            for (int c = 0; c < Cols; c++) _cells[b + c] = ScreenCell.Blank;
            MarkDirty(r);
        }
    }

    /// <summary>
    /// Sets the scroll region (DECSTBM) to rows [top, bottom] inclusive (0-based).
    /// Invalid/empty regions reset to the full screen. After setting, the cursor
    /// moves to home (0,0) per the VT100 spec.
    /// </summary>
    public void SetScrollRegion(int top, int bottom)
    {
        if (top < 0) top = 0;
        if (bottom > Rows - 1 || bottom <= 0) bottom = Rows - 1;
        if (top >= bottom)
        {
            // Reset to full screen on an invalid region.
            top = 0;
            bottom = Rows - 1;
        }
        _scrollTop = top;
        _scrollBottom = bottom;
        SetCursor(0, 0);
    }

    public int ScrollTop => _scrollTop;
    public int ScrollBottom => _scrollBottom;

    // ---------------------------------------------------------------------
    // SGR rendition
    // ---------------------------------------------------------------------

    /// <summary>Resets the current rendition to default colors and no flags (SGR 0).</summary>
    public void ResetAttributes() => _attr = ScreenCell.Blank;

    public int CurrentFg => _attr.Fg;
    public int CurrentBg => _attr.Bg;
    public CellFlags CurrentFlags => _attr.Flags;

    public void SetFg(int color) => _attr = _attr with { Fg = color };
    public void SetBg(int color) => _attr = _attr with { Bg = color };
    public void AddFlag(CellFlags flag) => _attr = _attr with { Flags = _attr.Flags | flag };
    public void RemoveFlag(CellFlags flag) => _attr = _attr with { Flags = _attr.Flags & ~flag };

    // ---------------------------------------------------------------------
    // Save / restore cursor (DECSC / DECRC)
    // ---------------------------------------------------------------------

    public void SaveCursor()
    {
        _savedRow = CursorRow;
        _savedCol = CursorCol;
        _savedAttr = _attr;
        _savedPendingWrap = _pendingWrap;
    }

    public void RestoreCursor()
    {
        CursorRow = Math.Clamp(_savedRow, 0, Rows - 1);
        CursorCol = Math.Clamp(_savedCol, 0, Cols - 1);
        _attr = _savedAttr;
        _pendingWrap = _savedPendingWrap;
    }

    // ---------------------------------------------------------------------
    // Alternate screen buffer (?1049 / ?47 / ?1047)
    // ---------------------------------------------------------------------

    /// <summary>
    /// Switches to the alternate screen buffer, stashing the primary grid and
    /// cursor. The alternate buffer starts cleared. No-op if already on alt.
    /// </summary>
    public void EnterAlternateScreen()
    {
        if (_onAlternate) return;
        _onAlternate = true;
        _primaryCells = _cells;
        _primaryRow = CursorRow;
        _primaryCol = CursorCol;
        _primaryAttr = _attr;
        _primaryPendingWrap = _pendingWrap;

        _cells = new ScreenCell[Cols * Rows];
        Fill(_cells, ScreenCell.Blank);
        CursorRow = 0;
        CursorCol = 0;
        _pendingWrap = false;
        MarkAllDirty();
    }

    /// <summary>
    /// Leaves the alternate screen, restoring the primary grid and cursor.
    /// No-op if not on the alternate screen.
    /// </summary>
    public void LeaveAlternateScreen()
    {
        if (!_onAlternate || _primaryCells is null) return;
        _onAlternate = false;
        _cells = _primaryCells;
        _primaryCells = null;
        CursorRow = Math.Clamp(_primaryRow, 0, Rows - 1);
        CursorCol = Math.Clamp(_primaryCol, 0, Cols - 1);
        _attr = _primaryAttr;
        _pendingWrap = _primaryPendingWrap;
        MarkAllDirty();
    }

    public bool OnAlternateScreen => _onAlternate;

    // ---------------------------------------------------------------------
    // Full reset (RIS / ESC c)
    // ---------------------------------------------------------------------

    /// <summary>Hard reset: clears the active grid, resets cursor, attributes, region, modes.</summary>
    public void Reset()
    {
        Fill(_cells, ScreenCell.Blank);
        CursorRow = 0;
        CursorCol = 0;
        _attr = ScreenCell.Blank;
        _scrollTop = 0;
        _scrollBottom = Rows - 1;
        _pendingWrap = false;
        _cursorVisible = true;
        _savedRow = 0;
        _savedCol = 0;
        _savedAttr = ScreenCell.Blank;
        _savedPendingWrap = false;
        MarkAllDirty();
    }

    // ---------------------------------------------------------------------
    // Resize
    // ---------------------------------------------------------------------

    /// <summary>
    /// Resizes the grid to (cols, rows), preserving content at matching
    /// coordinates (top-left anchored). Cursor and scroll region are clamped.
    /// If on the alternate screen, the stashed primary buffer is resized too.
    /// </summary>
    public void Resize(int cols, int rows)
    {
        if (cols < 1) cols = 1;
        if (rows < 1) rows = 1;
        if (cols == Cols && rows == Rows) return;

        _cells = ResizeGrid(_cells, Cols, Rows, cols, rows);
        if (_primaryCells is not null)
            _primaryCells = ResizeGrid(_primaryCells, Cols, Rows, cols, rows);

        Cols = cols;
        Rows = rows;
        _dirty = new bool[rows];

        // Reset scroll region to full screen and clamp cursor.
        _scrollTop = 0;
        _scrollBottom = rows - 1;
        CursorRow = Math.Clamp(CursorRow, 0, rows - 1);
        CursorCol = Math.Clamp(CursorCol, 0, cols - 1);
        _pendingWrap = false;
        MarkAllDirty();
    }

    private static ScreenCell[] ResizeGrid(ScreenCell[] old, int oldCols, int oldRows, int newCols, int newRows)
    {
        var grid = new ScreenCell[newCols * newRows];
        Fill(grid, ScreenCell.Blank);
        int copyRows = Math.Min(oldRows, newRows);
        int copyCols = Math.Min(oldCols, newCols);
        for (int r = 0; r < copyRows; r++)
            Array.Copy(old, r * oldCols, grid, r * newCols, copyCols);
        return grid;
    }

    private static void Fill(ScreenCell[] arr, ScreenCell value)
    {
        for (int i = 0; i < arr.Length; i++) arr[i] = value;
    }
}
