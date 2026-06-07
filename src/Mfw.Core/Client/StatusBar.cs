using System.Text;
using Mfw.Core.ClientIo;

namespace Mfw.Core.Client;

/// <summary>
/// Snapshot of the mfw client state that the <see cref="StatusBar"/> renders into
/// the two reserved rows at the bottom of the terminal.
/// </summary>
/// <param name="SessionId">The currently attached session id, or null if not yet attached.</param>
/// <param name="Shell">The shell of the attached session, or null if unknown.</param>
/// <param name="SessionCount">Number of sessions known on the host (0 = unknown).</param>
/// <param name="ChordActive">True when the Ctrl-A chord prefix is pending.</param>
public readonly record struct StatusState(
    int? SessionId,
    string? Shell,
    int SessionCount,
    bool ChordActive);

/// <summary>
/// Renders the mfw status bar: two reserved lines at the bottom of the client's
/// terminal. The top reserved line is a reverse-video status line showing the
/// attached session; the bottom line is a menu line that shows either a short
/// hint or, when the Ctrl-A chord is pending, the list of available commands.
///
/// All output is wrapped in DECSC/DECRC (<c>ESC 7</c> / <c>ESC 8</c>) so drawing
/// the bar never disturbs the session's cursor position, and each line is reset
/// (<c>ESC[0m</c>) and truncated/padded to exactly the terminal width so the bar
/// stays within its two rows (autowrap is off on the client).
/// </summary>
public static class StatusBar
{
    private const string Esc = "\x1b";

    /// <summary>
    /// The list of commands shown on the menu line when the Ctrl-A chord is active.
    /// These MUST match the chord handling in the client.
    /// </summary>
    internal const string ChordMenu =
        " d detach   c new   n next   p prev   k kill   ^A literal ";

    /// <summary>The default menu-line hint shown when no chord is pending.</summary>
    internal const string DefaultHint = " Ctrl-A  shortcuts ";

    /// <summary>
    /// Produce the VT bytes that paint both reserved status rows for the given
    /// terminal <paramref name="size"/> and client <paramref name="state"/>.
    /// The cursor is saved before and restored after, so the session's cursor is
    /// left untouched.
    /// </summary>
    public static byte[] Render(ConsoleSize size, StatusState state)
    {
        int cols = Math.Max(1, size.Cols);
        int rows = Math.Max(1, size.Rows);

        // 0-based reserved rows are (Rows-2) and (Rows-1); VT positions are 1-based.
        // When the terminal is only one row tall there is no room for a menu line,
        // so the status line collapses onto the single available row.
        int statusRow = rows >= 2 ? rows - 1 : rows; // second-to-last (1-based)
        int menuRow = rows;                          // last (1-based)

        var sb = new StringBuilder(cols * 2 + 64);

        // Save cursor so painting the bar does not move the session's cursor.
        sb.Append(Esc).Append('7');

        // --- Status line: reverse-video bar ---
        sb.Append(Esc).Append("[0m");
        sb.Append(Esc).Append('[').Append(statusRow).Append(";1H");
        sb.Append(Esc).Append("[7m"); // reverse video
        sb.Append(Fit(StatusText(state), cols));
        sb.Append(Esc).Append("[0m");

        // --- Menu line: normal (non-reverse) so it reads as distinct from the bar ---
        if (rows >= 2)
        {
            sb.Append(Esc).Append('[').Append(menuRow).Append(";1H");
            sb.Append(Esc).Append("[0m");
            sb.Append(Fit(state.ChordActive ? ChordMenu : DefaultHint, cols));
        }

        sb.Append(Esc).Append("[0m");

        // Restore the cursor to wherever the session left it.
        sb.Append(Esc).Append('8');

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    /// <summary>Compose the status-line content from the current state.</summary>
    private static string StatusText(StatusState state)
    {
        if (state.SessionId is not { } id)
            return " mfw  connecting... ";

        var sb = new StringBuilder(48);
        sb.Append(" mfw  session ").Append(id);
        if (state.SessionCount > 0)
            sb.Append(" (").Append(state.SessionCount).Append(" total)");
        if (!string.IsNullOrEmpty(state.Shell))
            sb.Append(": ").Append(state.Shell);
        sb.Append(' ');
        return sb.ToString();
    }

    /// <summary>Truncate or right-pad <paramref name="text"/> to exactly <paramref name="cols"/> chars.</summary>
    private static string Fit(string text, int cols)
    {
        if (text.Length == cols) return text;
        if (text.Length > cols) return text[..cols];
        return text.PadRight(cols);
    }
}
