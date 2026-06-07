using System.Text;
using Mfw.Core.Protocol;
using Mfw.Core.Terminal;

namespace Mfw.Tests.Terminal;

/// <summary>
/// Tests for <see cref="TerminalEmulator"/> / <see cref="ScreenBuffer"/> / VtParser.
/// Each test feeds raw bytes and asserts grid/cursor/snapshot/dirty state.
/// </summary>
public class TerminalEmulatorTests
{
    // ---- helpers -------------------------------------------------------

    private static TerminalEmulator New(int cols = 10, int rows = 5) => new(cols, rows);

    private static void Feed(TerminalEmulator t, string ascii) =>
        t.Feed(Encoding.ASCII.GetBytes(ascii));

    private static void FeedUtf8(TerminalEmulator t, string s) =>
        t.Feed(Encoding.UTF8.GetBytes(s));

    /// <summary>Returns the character at (row, col) from a fresh snapshot.</summary>
    private static char CharAt(TerminalEmulator t, int row, int col)
    {
        var snap = t.Snapshot();
        return snap.Cells[row * snap.Cols + col].Char;
    }

    private static ScreenCell CellAt(TerminalEmulator t, int row, int col)
    {
        var snap = t.Snapshot();
        return snap.Cells[row * snap.Cols + col];
    }

    /// <summary>Returns the text of a row trimmed of trailing blanks.</summary>
    private static string RowText(TerminalEmulator t, int row)
    {
        var snap = t.Snapshot();
        var sb = new StringBuilder();
        for (int c = 0; c < snap.Cols; c++) sb.Append(snap.Cells[row * snap.Cols + c].Char);
        return sb.ToString().TrimEnd();
    }

    private const string Esc = "";

    // ---- basic text & cursor ------------------------------------------

    [Fact]
    public void PlainText_PlacedAndCursorAdvances()
    {
        var t = New();
        Feed(t, "Hi");
        Assert.Equal('H', CharAt(t, 0, 0));
        Assert.Equal('i', CharAt(t, 0, 1));
        Assert.Equal(0, t.Screen.Cursor.Row);
        Assert.Equal(2, t.Screen.Cursor.Col);
    }

    [Fact]
    public void LineWrap_AtRightMargin()
    {
        var t = New(cols: 3, rows: 3);
        Feed(t, "abcd"); // 'abc' fills row 0, 'd' wraps to row 1
        Assert.Equal("abc", RowText(t, 0));
        Assert.Equal("d", RowText(t, 1));
        Assert.Equal(1, t.Screen.Cursor.Row);
        Assert.Equal(1, t.Screen.Cursor.Col);
    }

    [Fact]
    public void DeferredWrap_LastColumnDoesNotWrapPrematurely()
    {
        var t = New(cols: 3, rows: 3);
        Feed(t, "abc"); // exactly fills row 0; cursor should stay on row 0 (pending wrap)
        Assert.Equal(0, t.Screen.Cursor.Row);
        // Next char wraps.
        Feed(t, "d");
        Assert.Equal(1, t.Screen.Cursor.Row);
        Assert.Equal('d', CharAt(t, 1, 0));
    }

    [Fact]
    public void CarriageReturn_ResetsColumn()
    {
        var t = New();
        Feed(t, "abc\rX");
        Assert.Equal('X', CharAt(t, 0, 0));
        Assert.Equal('b', CharAt(t, 0, 1));
        Assert.Equal(1, t.Screen.Cursor.Col);
    }

    [Fact]
    public void LineFeed_MovesDownSameColumn()
    {
        var t = New();
        Feed(t, "ab\nc");
        Assert.Equal("ab", RowText(t, 0));
        Assert.Equal(1, t.Screen.Cursor.Row);
        Assert.Equal('c', CharAt(t, 1, 2));
    }

    [Fact]
    public void Backspace_MovesLeftWithoutErasing()
    {
        var t = New();
        Feed(t, "ab\b");
        Assert.Equal(1, t.Screen.Cursor.Col);
        Assert.Equal('b', CharAt(t, 0, 1)); // not erased
        Feed(t, "X");
        Assert.Equal('X', CharAt(t, 0, 1));
    }

    [Fact]
    public void Tab_AdvancesToNextEightStop()
    {
        var t = New(cols: 20, rows: 3);
        Feed(t, "a\tb");
        Assert.Equal(0, t.Screen.Cursor.Row);
        Assert.Equal('a', CharAt(t, 0, 0));
        Assert.Equal('b', CharAt(t, 0, 8));
        Assert.Equal(9, t.Screen.Cursor.Col);
    }

    [Fact]
    public void LineFeed_AtBottom_Scrolls()
    {
        var t = New(cols: 5, rows: 2);
        Feed(t, "A\r\nB\r\nC"); // A on row0, B row1, then LF scrolls so B->row0, C->row1
        Assert.Equal("B", RowText(t, 0));
        Assert.Equal("C", RowText(t, 1));
        Assert.Equal(1, t.Screen.Cursor.Row);
    }

    // ---- CSI cursor positioning ---------------------------------------

    [Fact]
    public void Cup_PositionsCursorOneBased()
    {
        var t = New();
        Feed(t, $"{Esc}[2;3HX");
        Assert.Equal('X', CharAt(t, 1, 2));
        // cursor advanced past the X
        Assert.Equal(1, t.Screen.Cursor.Row);
        Assert.Equal(3, t.Screen.Cursor.Col);
    }

    [Fact]
    public void Cup_NoParams_GoesHome()
    {
        var t = New();
        Feed(t, "xxxx");
        Feed(t, $"{Esc}[H");
        Assert.Equal(0, t.Screen.Cursor.Row);
        Assert.Equal(0, t.Screen.Cursor.Col);
    }

    [Fact]
    public void CursorMoves_AndClampAtEdges()
    {
        var t = New(cols: 10, rows: 5);
        Feed(t, $"{Esc}[5;5H"); // row 4, col 4
        Feed(t, $"{Esc}[2A");   // up 2 -> row 2
        Assert.Equal(2, t.Screen.Cursor.Row);
        Feed(t, $"{Esc}[3C");   // forward 3 -> col 7
        Assert.Equal(7, t.Screen.Cursor.Col);
        Feed(t, $"{Esc}[2D");   // back 2 -> col 5
        Assert.Equal(5, t.Screen.Cursor.Col);
        Feed(t, $"{Esc}[10B");  // down 10 -> clamp to row 4
        Assert.Equal(4, t.Screen.Cursor.Row);
        Feed(t, $"{Esc}[100A"); // up 100 -> clamp to row 0
        Assert.Equal(0, t.Screen.Cursor.Row);
        Feed(t, $"{Esc}[100D"); // back 100 -> clamp to col 0
        Assert.Equal(0, t.Screen.Cursor.Col);
    }

    [Fact]
    public void Cha_And_Vpa_AbsolutePositioning()
    {
        var t = New();
        Feed(t, $"{Esc}[5G"); // CHA col 5 (1-based) -> col 4
        Assert.Equal(4, t.Screen.Cursor.Col);
        Feed(t, $"{Esc}[3d"); // VPA row 3 -> row 2
        Assert.Equal(2, t.Screen.Cursor.Row);
    }

    // ---- erase ---------------------------------------------------------

    [Fact]
    public void EraseInLine_Modes()
    {
        var t = New(cols: 6, rows: 2);
        Feed(t, "ABCDEF");           // row 0 full
        Feed(t, $"{Esc}[1;3H");      // cursor at col 2 ('C')
        Feed(t, $"{Esc}[0K");        // erase cursor->end
        Assert.Equal("AB", RowText(t, 0));

        Feed(t, $"{Esc}[H");         // home
        Feed(t, "ABCDEF");
        Feed(t, $"{Esc}[1;3H");
        Feed(t, $"{Esc}[1K");        // erase start->cursor (inclusive)
        Assert.Equal(' ', CharAt(t, 0, 0)); // blanked
        Assert.Equal(' ', CharAt(t, 0, 2));
        Assert.Equal('D', CharAt(t, 0, 3));

        Feed(t, $"{Esc}[2K");        // erase whole line
        Assert.Equal("", RowText(t, 0));
    }

    [Fact]
    public void EraseInDisplay_Modes()
    {
        var t = New(cols: 4, rows: 3);
        Feed(t, "aaaa\r\nbbbb\r\ncccc");
        Feed(t, $"{Esc}[2;2H");   // row1 col1
        Feed(t, $"{Esc}[0J");     // cursor->end of screen
        Assert.Equal("aaaa", RowText(t, 0));
        Assert.Equal("b", RowText(t, 1)); // col0 kept, col1.. erased
        Assert.Equal("", RowText(t, 2));

        var t2 = New(cols: 4, rows: 3);
        Feed(t2, "aaaa\r\nbbbb\r\ncccc");
        Feed(t2, $"{Esc}[2J");    // entire screen
        Assert.Equal("", RowText(t2, 0));
        Assert.Equal("", RowText(t2, 1));
        Assert.Equal("", RowText(t2, 2));
    }

    [Fact]
    public void EraseChars_BlanksWithoutMovingCursor()
    {
        var t = New(cols: 8, rows: 2);
        Feed(t, "ABCDEFGH");
        Feed(t, $"{Esc}[1;3H"); // col 2
        Feed(t, $"{Esc}[2X");   // erase 2 chars
        Assert.Equal(' ', CharAt(t, 0, 2));
        Assert.Equal(' ', CharAt(t, 0, 3));
        Assert.Equal('E', CharAt(t, 0, 4));
        Assert.Equal(2, t.Screen.Cursor.Col); // unmoved
    }

    // ---- SGR -----------------------------------------------------------

    [Fact]
    public void Sgr_BoldColored_CarriesAttributes()
    {
        var t = New();
        Feed(t, $"{Esc}[1;31;42mX");
        var cell = CellAt(t, 0, 0);
        Assert.Equal('X', cell.Char);
        Assert.True(cell.Flags.HasFlag(CellFlags.Bold));
        Assert.Equal(1, cell.Fg);  // red = 31-30
        Assert.Equal(2, cell.Bg);  // green = 42-40
    }

    [Fact]
    public void Sgr_Reset_ClearsAttributes()
    {
        var t = New();
        Feed(t, $"{Esc}[1;31mA{Esc}[0mB");
        var a = CellAt(t, 0, 0);
        var b = CellAt(t, 0, 1);
        Assert.True(a.Flags.HasFlag(CellFlags.Bold));
        Assert.Equal(CellFlags.None, b.Flags);
        Assert.Equal(ScreenCell.DefaultColor, b.Fg);
        Assert.Equal(ScreenCell.DefaultColor, b.Bg);
    }

    [Fact]
    public void Sgr_EmptyParam_IsReset()
    {
        var t = New();
        Feed(t, $"{Esc}[1mA{Esc}[mB");
        Assert.True(CellAt(t, 0, 0).Flags.HasFlag(CellFlags.Bold));
        Assert.Equal(CellFlags.None, CellAt(t, 0, 1).Flags);
    }

    [Fact]
    public void Sgr_256Color()
    {
        var t = New();
        Feed(t, $"{Esc}[38;5;200mX");
        Assert.Equal(200, CellAt(t, 0, 0).Fg);
    }

    [Fact]
    public void Sgr_Truecolor()
    {
        var t = New();
        Feed(t, $"{Esc}[38;2;10;20;30mX");
        int expected = (1 << 24) | (10 << 16) | (20 << 8) | 30;
        Assert.Equal(expected, CellAt(t, 0, 0).Fg);
    }

    [Fact]
    public void Sgr_256Color_ColonSeparated()
    {
        var t = New();
        Feed(t, $"{Esc}[38:5:123mX");
        Assert.Equal(123, CellAt(t, 0, 0).Fg);
    }

    [Fact]
    public void Sgr_BrightColors_MapToHighPalette()
    {
        var t = New();
        Feed(t, $"{Esc}[91;102mX");
        var c = CellAt(t, 0, 0);
        Assert.Equal(9, c.Fg);   // bright red -> 8 + (91-90)
        Assert.Equal(10, c.Bg);  // bright green -> 8 + (102-100)
    }

    [Fact]
    public void Sgr_DefaultColorResets()
    {
        var t = New();
        Feed(t, $"{Esc}[31;42mA{Esc}[39;49mB");
        var b = CellAt(t, 0, 1);
        Assert.Equal(ScreenCell.DefaultColor, b.Fg);
        Assert.Equal(ScreenCell.DefaultColor, b.Bg);
    }

    [Fact]
    public void Sgr_AttributeResetsIndividually()
    {
        var t = New();
        Feed(t, $"{Esc}[1;4mA{Esc}[24mB"); // bold+underline, then remove underline
        Assert.True(CellAt(t, 0, 0).Flags.HasFlag(CellFlags.Underline));
        var b = CellAt(t, 0, 1);
        Assert.True(b.Flags.HasFlag(CellFlags.Bold));
        Assert.False(b.Flags.HasFlag(CellFlags.Underline));
    }

    // ---- scroll region / IL / DL --------------------------------------

    [Fact]
    public void ScrollRegion_LfAtBottom_ScrollsOnlyRegion()
    {
        var t = New(cols: 4, rows: 5);
        Feed(t, "r0\r\nr1\r\nr2\r\nr3\r\nr4"); // fill rows
        // set region rows 2..4 (1-based 3;5)
        Feed(t, $"{Esc}[3;5r");
        // cursor went home; move to bottom of region (row4)
        Feed(t, $"{Esc}[5;1H");
        Feed(t, "\n"); // LF at region bottom scrolls region only
        Assert.Equal("r0", RowText(t, 0)); // outside region, unchanged
        Assert.Equal("r1", RowText(t, 1)); // outside region, unchanged
        Assert.Equal("r3", RowText(t, 2)); // r2 scrolled out, r3 up
        Assert.Equal("r4", RowText(t, 3));
        Assert.Equal("", RowText(t, 4));   // new blank line
    }

    [Fact]
    public void InsertLines_ShiftsDownWithinRegion()
    {
        var t = New(cols: 4, rows: 4);
        Feed(t, "r0\r\nr1\r\nr2\r\nr3");
        Feed(t, $"{Esc}[2;1H"); // row1
        Feed(t, $"{Esc}[1L");   // insert 1 line
        Assert.Equal("r0", RowText(t, 0));
        Assert.Equal("", RowText(t, 1));    // blank inserted
        Assert.Equal("r1", RowText(t, 2));
        Assert.Equal("r2", RowText(t, 3));  // r3 pushed off
    }

    [Fact]
    public void DeleteLines_ShiftsUpWithinRegion()
    {
        var t = New(cols: 4, rows: 4);
        Feed(t, "r0\r\nr1\r\nr2\r\nr3");
        Feed(t, $"{Esc}[2;1H"); // row1
        Feed(t, $"{Esc}[1M");   // delete 1 line
        Assert.Equal("r0", RowText(t, 0));
        Assert.Equal("r2", RowText(t, 1));
        Assert.Equal("r3", RowText(t, 2));
        Assert.Equal("", RowText(t, 3));
    }

    [Fact]
    public void InsertChars_And_DeleteChars()
    {
        var t = New(cols: 6, rows: 2);
        Feed(t, "ABCDEF");
        Feed(t, $"{Esc}[1;3H"); // col2 ('C')
        Feed(t, $"{Esc}[2@");   // insert 2 blanks
        Assert.Equal("AB", RowText(t, 0).Substring(0, 2));
        Assert.Equal(' ', CharAt(t, 0, 2));
        Assert.Equal(' ', CharAt(t, 0, 3));
        Assert.Equal('C', CharAt(t, 0, 4));

        var t2 = New(cols: 6, rows: 2);
        Feed(t2, "ABCDEF");
        Feed(t2, $"{Esc}[1;3H");
        Feed(t2, $"{Esc}[2P");  // delete 2 chars
        Assert.Equal('A', CharAt(t2, 0, 0));
        Assert.Equal('B', CharAt(t2, 0, 1));
        Assert.Equal('E', CharAt(t2, 0, 2));
        Assert.Equal('F', CharAt(t2, 0, 3));
    }

    [Fact]
    public void ScrollUp_And_ScrollDown()
    {
        var t = New(cols: 4, rows: 3);
        Feed(t, "r0\r\nr1\r\nr2");
        Feed(t, $"{Esc}[1S"); // scroll up 1
        Assert.Equal("r1", RowText(t, 0));
        Assert.Equal("r2", RowText(t, 1));
        Assert.Equal("", RowText(t, 2));

        var t2 = New(cols: 4, rows: 3);
        Feed(t2, "r0\r\nr1\r\nr2");
        Feed(t2, $"{Esc}[1T"); // scroll down 1
        Assert.Equal("", RowText(t2, 0));
        Assert.Equal("r0", RowText(t2, 1));
        Assert.Equal("r1", RowText(t2, 2));
    }

    // ---- alternate screen ---------------------------------------------

    [Fact]
    public void AlternateScreen_PreservesAndRestoresPrimary()
    {
        var t = New(cols: 6, rows: 3);
        Feed(t, "primary");
        Feed(t, $"{Esc}[?1049h"); // enter alt
        Assert.Equal("", RowText(t, 0)); // alt is blank
        Feed(t, "alt");
        Assert.Equal("alt", RowText(t, 0));
        Feed(t, $"{Esc}[?1049l"); // leave alt
        Assert.Equal("primar", RowText(t, 0)); // primary restored (6 cols)
    }

    [Fact]
    public void AlternateScreen_47Variant()
    {
        var t = New(cols: 6, rows: 3);
        Feed(t, "abc");
        Feed(t, $"{Esc}[?47h");
        Feed(t, "ZZ");
        Assert.Equal("ZZ", RowText(t, 0));
        Feed(t, $"{Esc}[?47l");
        Assert.Equal("abc", RowText(t, 0));
    }

    // ---- cursor visibility --------------------------------------------

    [Fact]
    public void CursorVisibility_Toggle()
    {
        var t = New();
        Assert.True(t.Screen.Cursor.Visible);
        Feed(t, $"{Esc}[?25l");
        Assert.False(t.Screen.Cursor.Visible);
        Feed(t, $"{Esc}[?25h");
        Assert.True(t.Screen.Cursor.Visible);
    }

    // ---- save/restore, RI/IND/NEL, RIS --------------------------------

    [Fact]
    public void SaveRestoreCursor_DecscDecrc()
    {
        var t = New();
        Feed(t, $"{Esc}[3;4H"); // row2 col3
        Feed(t, $"{Esc}7");     // save
        Feed(t, $"{Esc}[1;1H"); // home
        Feed(t, $"{Esc}8");     // restore
        Assert.Equal(2, t.Screen.Cursor.Row);
        Assert.Equal(3, t.Screen.Cursor.Col);
    }

    [Fact]
    public void ReverseIndex_AtTopScrollsDown()
    {
        var t = New(cols: 4, rows: 3);
        Feed(t, "r0\r\nr1\r\nr2");
        Feed(t, $"{Esc}[1;1H"); // home (top)
        Feed(t, $"{Esc}M");     // RI at top -> scroll down
        Assert.Equal("", RowText(t, 0));
        Assert.Equal("r0", RowText(t, 1));
    }

    [Fact]
    public void NextLine_DoesCrLf()
    {
        var t = New();
        Feed(t, "ab");
        Feed(t, $"{Esc}E");
        Assert.Equal(1, t.Screen.Cursor.Row);
        Assert.Equal(0, t.Screen.Cursor.Col);
    }

    [Fact]
    public void Ris_ResetsEverything()
    {
        var t = New();
        Feed(t, $"{Esc}[1;31mABC");
        Feed(t, $"{Esc}c"); // RIS
        Assert.Equal("", RowText(t, 0));
        Assert.Equal(0, t.Screen.Cursor.Row);
        Assert.Equal(0, t.Screen.Cursor.Col);
        Feed(t, "X");
        Assert.Equal(CellFlags.None, CellAt(t, 0, 0).Flags); // attributes reset
    }

    // ---- chunk-boundary robustness ------------------------------------

    [Fact]
    public void CsiSequence_SplitAcrossFeeds()
    {
        var t = New();
        t.Feed(Encoding.ASCII.GetBytes($"{Esc}[2"));  // partial CSI
        t.Feed(Encoding.ASCII.GetBytes(";3HX"));      // completion + char
        Assert.Equal('X', CharAt(t, 1, 2));
    }

    [Fact]
    public void Utf8Rune_SplitAcrossFeeds()
    {
        var t = New();
        byte[] bytes = Encoding.UTF8.GetBytes("é"); // 2 bytes: C3 A9
        Assert.Equal(2, bytes.Length);
        t.Feed(bytes.AsSpan(0, 1)); // first byte only
        Assert.Equal(' ', CharAt(t, 0, 0)); // nothing placed yet
        t.Feed(bytes.AsSpan(1, 1)); // second byte completes
        Assert.Equal('é', CharAt(t, 0, 0));
    }

    [Fact]
    public void Utf8_ThreeByteRune()
    {
        var t = New();
        FeedUtf8(t, "中"); // 3-byte CJK
        Assert.Equal('中', CharAt(t, 0, 0));
    }

    [Fact]
    public void EscSplitAcrossFeeds()
    {
        var t = New();
        t.Feed(new byte[] { 0x1B });           // lone ESC
        t.Feed(Encoding.ASCII.GetBytes("[31mX")); // rest of SGR + char
        Assert.Equal(1, CellAt(t, 0, 0).Fg);
    }

    // ---- OSC / unknown handling ---------------------------------------

    [Fact]
    public void Osc_TitleConsumedNotRendered_BelTerminated()
    {
        var t = New();
        Feed(t, $"{Esc}]0;My TitleABC");
        Assert.Equal("ABC", RowText(t, 0)); // title bytes not in grid
    }

    [Fact]
    public void Osc_TitleConsumed_StTerminated()
    {
        var t = New();
        Feed(t, $"{Esc}]2;Title{Esc}\\ABC");
        Assert.Equal("ABC", RowText(t, 0));
    }

    [Fact]
    public void UnknownSequence_Ignored()
    {
        var t = New();
        Feed(t, $"{Esc}[99zABC"); // 'z' is an unsupported final
        Assert.Equal("ABC", RowText(t, 0)); // no escape bytes leaked
    }

    [Fact]
    public void PrivateModeUnknown_ParsedAndIgnored()
    {
        var t = New();
        Feed(t, $"{Esc}[?2004hABC"); // bracketed paste mode, ignored
        Assert.Equal("ABC", RowText(t, 0));
    }

    // ---- dirty rows & snapshot ----------------------------------------

    [Fact]
    public void TakeDirtyRows_ReturnsOnlyChanged_ThenClears()
    {
        var t = New(cols: 5, rows: 4);
        t.Snapshot();                 // clear initial dirty set
        Feed(t, $"{Esc}[2;1HX");      // write to row 1 only
        var dirty = t.TakeDirtyRows();
        Assert.Single(dirty);
        Assert.Equal(1, dirty[0].Row);
        Assert.Equal(5, dirty[0].Cells.Length);
        Assert.Equal('X', dirty[0].Cells[0].Char);

        // After taking, the set is cleared.
        var again = t.TakeDirtyRows();
        Assert.Empty(again);
    }

    [Fact]
    public void Snapshot_ClearsDirtyAndHasCorrectShape()
    {
        var t = New(cols: 6, rows: 3);
        Feed(t, "hello");
        var snap = t.Snapshot();
        Assert.Equal(6, snap.Cols);
        Assert.Equal(3, snap.Rows);
        Assert.Equal(18, snap.Cells.Length);
        Assert.Equal('h', snap.Cells[0].Char);
        // Snapshot clears dirty.
        Assert.Empty(t.TakeDirtyRows());
    }

    [Fact]
    public void TakeDirtyRows_MultipleRowsAndOrder()
    {
        var t = New(cols: 4, rows: 4);
        t.Snapshot();
        Feed(t, "a\r\nb\r\nc"); // touches rows 0,1,2
        var dirty = t.TakeDirtyRows();
        Assert.Equal(new[] { 0, 1, 2 }, dirty.Select(d => d.Row).ToArray());
    }

    // ---- resize --------------------------------------------------------

    [Fact]
    public void Resize_PreservesTopLeftContent()
    {
        var t = New(cols: 4, rows: 3);
        Feed(t, "abcd"); // fills row0
        t.Resize(6, 4);
        Assert.Equal(6, t.Screen.Cols);
        Assert.Equal(4, t.Screen.Rows);
        Assert.Equal('a', CharAt(t, 0, 0));
        Assert.Equal('d', CharAt(t, 0, 3));
        var snap = t.Snapshot();
        Assert.Equal(24, snap.Cells.Length);
    }

    [Fact]
    public void Resize_Smaller_ClampsCursor()
    {
        var t = New(cols: 10, rows: 5);
        Feed(t, $"{Esc}[5;9H");
        t.Resize(4, 3);
        Assert.True(t.Screen.Cursor.Row <= 2);
        Assert.True(t.Screen.Cursor.Col <= 3);
    }

    // ---- integration sanity -------------------------------------------

    [Fact]
    public void MixedSequence_PowerShellLike()
    {
        var t = New(cols: 20, rows: 4);
        Feed(t, $"{Esc}[2J{Esc}[H");        // clear + home
        Feed(t, $"PS C:\\> {Esc}[32mecho{Esc}[0m hi");
        Assert.Equal("PS C:\\> echo hi", RowText(t, 0));
        // 'echo' should be green (fg=2)
        Assert.Equal(2, CellAt(t, 0, 8).Fg);
        // ' hi' after reset should be default fg
        var hi = CellAt(t, 0, 12);
        Assert.Equal(ScreenCell.DefaultColor, hi.Fg);
    }
}
