using System.Text;
using Mfw.Core.Protocol;

namespace Mfw.Core.Client;

/// <summary>
/// Converts the host's screen model (snapshots and dirty-row deltas) into VT
/// escape sequences the client writes to its own terminal. Autowrap is assumed
/// disabled by the client (it positions every row explicitly), so painting the
/// last column never triggers a scroll.
/// </summary>
public static class VtRenderer
{
    private const string Esc = "\x1b";

    /// <summary>VT to emit once when the interactive session starts.</summary>
    public static byte[] SessionStart()
        => Encoding.UTF8.GetBytes($"{Esc}[?7l{Esc}[2J{Esc}[H{Esc}[0m");

    /// <summary>VT to emit when leaving (restore autowrap, attributes, cursor).</summary>
    public static byte[] SessionEnd()
        => Encoding.UTF8.GetBytes($"{Esc}[0m{Esc}[?7h{Esc}[?25h{Esc}[H{Esc}[2J");

    public static byte[] RenderSnapshot(ScreenSnapshot s)
    {
        var sb = new StringBuilder(s.Cols * s.Rows + 64);
        sb.Append(Esc).Append("[0m").Append(Esc).Append("[2J");
        for (int row = 0; row < s.Rows; row++)
        {
            var span = s.Cells.AsSpan(row * s.Cols, s.Cols);
            AppendRow(sb, row, span);
        }
        AppendCursor(sb, s.Cursor);
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    public static byte[] RenderDelta(ScreenDelta d)
    {
        var sb = new StringBuilder(256);
        foreach (var row in d.Rows)
            AppendRow(sb, row.Row, row.Cells);
        AppendCursor(sb, d.Cursor);
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static void AppendRow(StringBuilder sb, int row, ReadOnlySpan<ScreenCell> cells)
    {
        // Move to row start (1-based), reset attributes, clear the line.
        sb.Append(Esc).Append('[').Append(row + 1).Append(";1H");
        sb.Append(Esc).Append("[0m").Append(Esc).Append("[2K");

        int curFg = ScreenCell.DefaultColor, curBg = ScreenCell.DefaultColor;
        CellFlags curFlags = CellFlags.None;

        foreach (var cell in cells)
        {
            if (cell.Fg != curFg || cell.Bg != curBg || cell.Flags != curFlags)
            {
                AppendSgr(sb, cell);
                curFg = cell.Fg; curBg = cell.Bg; curFlags = cell.Flags;
            }
            sb.Append(cell.Char == '\0' ? ' ' : cell.Char);
        }
    }

    private static void AppendCursor(StringBuilder sb, CursorState cursor)
    {
        sb.Append(Esc).Append("[0m");
        sb.Append(Esc).Append('[').Append(cursor.Row + 1).Append(';').Append(cursor.Col + 1).Append('H');
        sb.Append(Esc).Append(cursor.Visible ? "[?25h" : "[?25l");
    }

    private static void AppendSgr(StringBuilder sb, ScreenCell cell)
    {
        sb.Append(Esc).Append("[0");
        var f = cell.Flags;
        if ((f & CellFlags.Bold) != 0) sb.Append(";1");
        if ((f & CellFlags.Dim) != 0) sb.Append(";2");
        if ((f & CellFlags.Italic) != 0) sb.Append(";3");
        if ((f & CellFlags.Underline) != 0) sb.Append(";4");
        if ((f & CellFlags.Blink) != 0) sb.Append(";5");
        if ((f & CellFlags.Reverse) != 0) sb.Append(";7");
        if ((f & CellFlags.Invisible) != 0) sb.Append(";8");
        if ((f & CellFlags.Strikethrough) != 0) sb.Append(";9");
        AppendColor(sb, cell.Fg, foreground: true);
        AppendColor(sb, cell.Bg, foreground: false);
        sb.Append('m');
    }

    private static void AppendColor(StringBuilder sb, int color, bool foreground)
    {
        if (color == ScreenCell.DefaultColor)
            return; // default already implied by the leading reset
        if ((color & (1 << 24)) != 0)
        {
            int r = (color >> 16) & 0xFF, g = (color >> 8) & 0xFF, b = color & 0xFF;
            sb.Append(foreground ? ";38;2;" : ";48;2;").Append(r).Append(';').Append(g).Append(';').Append(b);
        }
        else if (color is >= 0 and <= 7)
            sb.Append(';').Append((foreground ? 30 : 40) + color);
        else if (color is >= 8 and <= 15)
            sb.Append(';').Append((foreground ? 90 : 100) + (color - 8));
        else if (color is >= 16 and <= 255)
            sb.Append(foreground ? ";38;5;" : ";48;5;").Append(color);
    }
}
