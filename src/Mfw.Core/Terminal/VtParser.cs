using System.Text;
using Mfw.Core.Protocol;

namespace Mfw.Core.Terminal;

/// <summary>
/// A byte-stream VT/ANSI state machine that drives a <see cref="ScreenBuffer"/>.
///
/// The parser is incremental: <see cref="Feed"/> may be called with arbitrary
/// chunk boundaries. All parser state (current state, accumulated CSI params,
/// OSC string, partial UTF-8 rune) is preserved between calls so a sequence or a
/// multi-byte rune split across two feeds is handled correctly.
///
/// State model (loosely following the canonical VT500 parser):
///   Ground       - normal text + control chars; UTF-8 decoding happens here.
///   Escape       - after ESC (0x1B); next byte selects the sequence type.
///   CsiEntry     - after ESC [ ; collecting parameters, intermediates, final.
///   OscString    - after ESC ] ; collecting a string terminated by BEL or ST.
///   DcsIgnore    - after ESC P / X / ^ / _ ; ignored, consumed until ST.
/// </summary>
internal sealed class VtParser
{
    private enum State
    {
        Ground,
        Escape,
        CsiEntry,
        OscString,
        DcsIgnore,
    }

    private readonly ScreenBuffer _screen;
    private State _state = State.Ground;

    // CSI accumulation. Parameters are collected as semicolon-separated decimals.
    // We keep both the numeric list (with -1 meaning "absent/default") and any
    // private prefix marker (e.g. '?') and intermediate bytes.
    private readonly List<int> _params = new();
    private int _curParam = -1;     // -1 means no digits accumulated yet
    private bool _hasCurParam;
    private char _privateMarker;    // '?' for DEC private modes, else '\0'
    private readonly StringBuilder _intermediates = new();

    // OSC string accumulation.
    private readonly StringBuilder _oscString = new();

    // UTF-8 partial-rune buffer for Ground state. Holds 0..3 leading bytes of a
    // multi-byte sequence awaiting completion across chunk boundaries.
    private readonly byte[] _utf8Buf = new byte[4];
    private int _utf8Len;       // bytes currently in _utf8Buf
    private int _utf8Needed;    // total bytes expected for the current rune

    // Used to recognise the ST terminator (ESC \) while inside OSC/DCS strings.
    private bool _stringEscapePending;

    public VtParser(ScreenBuffer screen) => _screen = screen;

    /// <summary>Feeds a chunk of bytes through the state machine.</summary>
    public void Feed(ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
            Step(b);
    }

    private void Step(byte b)
    {
        switch (_state)
        {
            case State.Ground: Ground(b); break;
            case State.Escape: Escape(b); break;
            case State.CsiEntry: Csi(b); break;
            case State.OscString: Osc(b); break;
            case State.DcsIgnore: DcsIgnore(b); break;
        }
    }

    // ---------------------------------------------------------------------
    // Ground state: control chars + UTF-8 text
    // ---------------------------------------------------------------------

    private void Ground(byte b)
    {
        // If we're mid-rune, continue collecting UTF-8 continuation bytes.
        if (_utf8Needed > 0)
        {
            if ((b & 0xC0) == 0x80)
            {
                _utf8Buf[_utf8Len++] = b;
                if (_utf8Len == _utf8Needed) FlushRune();
                return;
            }
            // Invalid continuation: emit replacement for the broken sequence and
            // fall through to reprocess this byte as a fresh code point.
            EmitReplacement();
            _utf8Len = 0;
            _utf8Needed = 0;
        }

        if (b == 0x1B) // ESC
        {
            BeginEscape();
            return;
        }

        if (b < 0x20) // C0 control characters
        {
            Control(b);
            return;
        }

        if (b < 0x80) // plain ASCII printable
        {
            _screen.WriteChar((char)b);
            return;
        }

        // Start of a UTF-8 multi-byte sequence.
        if ((b & 0xE0) == 0xC0) { _utf8Needed = 2; }
        else if ((b & 0xF0) == 0xE0) { _utf8Needed = 3; }
        else if ((b & 0xF8) == 0xF0) { _utf8Needed = 4; }
        else { EmitReplacement(); return; } // stray continuation/invalid lead byte

        _utf8Len = 0;
        _utf8Buf[_utf8Len++] = b;
    }

    private void FlushRune()
    {
        // Decode the buffered bytes into one or more UTF-16 chars and write them.
        // For BMP code points this is a single char; astral code points become a
        // surrogate pair (we write both, which keeps the grid lossless even though
        // it occupies two cells — acceptable for this subset).
        try
        {
            string s = Encoding.UTF8.GetString(_utf8Buf, 0, _utf8Len);
            foreach (char c in s) _screen.WriteChar(c);
        }
        catch
        {
            EmitReplacement();
        }
        _utf8Len = 0;
        _utf8Needed = 0;
    }

    private void EmitReplacement() => _screen.WriteChar('�');

    private void Control(byte b)
    {
        switch (b)
        {
            case 0x07: break;                       // BEL: no-op
            case 0x08: _screen.Backspace(); break;  // BS
            case 0x09: _screen.Tab(); break;        // HT
            case 0x0A:                              // LF
            case 0x0B:                              // VT
            case 0x0C: _screen.LineFeed(); break;   // FF
            case 0x0D: _screen.CarriageReturn(); break; // CR
            default: break;                         // other C0: ignore
        }
    }

    // ---------------------------------------------------------------------
    // Escape state
    // ---------------------------------------------------------------------

    private void BeginEscape()
    {
        // Flush any incomplete rune before switching states.
        if (_utf8Needed > 0) { EmitReplacement(); _utf8Len = 0; _utf8Needed = 0; }
        _state = State.Escape;
    }

    private void Escape(byte b)
    {
        switch (b)
        {
            case (byte)'[': // CSI
                ResetCsi();
                _state = State.CsiEntry;
                break;
            case (byte)']': // OSC
                _oscString.Clear();
                _stringEscapePending = false;
                _state = State.OscString;
                break;
            case (byte)'P': // DCS
            case (byte)'X': // SOS
            case (byte)'^': // PM
            case (byte)'_': // APC
                _stringEscapePending = false;
                _state = State.DcsIgnore;
                break;
            case (byte)'c': _screen.Reset(); _state = State.Ground; break;          // RIS
            case (byte)'7': _screen.SaveCursor(); _state = State.Ground; break;      // DECSC
            case (byte)'8': _screen.RestoreCursor(); _state = State.Ground; break;   // DECRC
            case (byte)'D': _screen.Index(); _state = State.Ground; break;           // IND
            case (byte)'M': _screen.ReverseIndex(); _state = State.Ground; break;    // RI
            case (byte)'E': _screen.NextLine(); _state = State.Ground; break;        // NEL
            case (byte)'(': // designate G0 charset — consume the next byte and ignore
            case (byte)')':
            case (byte)'*':
            case (byte)'+':
                _intermediates.Clear();
                _intermediates.Append((char)b);
                _state = State.Escape; // wait for the charset designator byte
                _charsetPending = true;
                break;
            default:
                if (_charsetPending)
                {
                    // This byte is the charset designator (e.g. 'B', '0'); ignore it.
                    _charsetPending = false;
                }
                // Any other ESC <byte>: unsupported, swallow and return to ground.
                _state = State.Ground;
                break;
        }
    }

    private bool _charsetPending;

    // ---------------------------------------------------------------------
    // CSI state
    // ---------------------------------------------------------------------

    private void ResetCsi()
    {
        _params.Clear();
        _curParam = -1;
        _hasCurParam = false;
        _privateMarker = '\0';
        _intermediates.Clear();
    }

    private void Csi(byte b)
    {
        if (b >= '0' && b <= '9')
        {
            if (!_hasCurParam) { _curParam = 0; _hasCurParam = true; }
            _curParam = _curParam * 10 + (b - '0');
            // Guard against runaway integers from malformed input.
            if (_curParam > 1_000_000) _curParam = 1_000_000;
            return;
        }
        if (b == ';')
        {
            _params.Add(_hasCurParam ? _curParam : -1);
            _curParam = -1;
            _hasCurParam = false;
            return;
        }
        if (b == ':')
        {
            // Sub-parameter separator (used by some SGR forms). Treat like ';' for
            // our purposes so that 38:5:n / 38:2:r:g:b also parse.
            _params.Add(_hasCurParam ? _curParam : -1);
            _curParam = -1;
            _hasCurParam = false;
            return;
        }
        if (b == '?' || b == '<' || b == '=' || b == '>')
        {
            // Private parameter marker (only meaningful as the first byte).
            _privateMarker = (char)b;
            return;
        }
        if (b >= 0x20 && b <= 0x2F)
        {
            // Intermediate byte (e.g. space, '!', '"').
            _intermediates.Append((char)b);
            return;
        }
        if (b >= 0x40 && b <= 0x7E)
        {
            // Final byte: terminate the parameter list and dispatch.
            _params.Add(_hasCurParam ? _curParam : -1);
            Dispatch((char)b);
            _state = State.Ground;
            return;
        }
        // Control characters embedded in a CSI are executed immediately (per spec)
        // without aborting the sequence; we keep it simple and just handle C0.
        if (b < 0x20)
        {
            Control(b);
            return;
        }
        // Anything else: abort to ground.
        _state = State.Ground;
    }

    /// <summary>Returns parameter at index, or <paramref name="def"/> if absent/default.</summary>
    private int P(int index, int def)
    {
        if (index >= _params.Count) return def;
        int v = _params[index];
        return v < 0 ? def : v;
    }

    private void Dispatch(char final)
    {
        // Private (DEC) sequences with '?' marker: mode set/reset.
        if (_privateMarker == '?')
        {
            if (final == 'h') { SetPrivateModes(true); return; }
            if (final == 'l') { SetPrivateModes(false); return; }
            // Other private finals (e.g. DECSCUSR with '?') are ignored.
            return;
        }
        // Non-private sequences with other markers ('<','=','>') are ignored.
        if (_privateMarker != '\0') return;

        switch (final)
        {
            case 'A': _screen.CursorUp(P(0, 1)); break;                              // CUU
            case 'B': _screen.CursorDown(P(0, 1)); break;                            // CUD
            case 'C': _screen.CursorForward(P(0, 1)); break;                         // CUF
            case 'D': _screen.CursorBack(P(0, 1)); break;                            // CUB
            case 'E': _screen.SetCursor(_screen.CursorRow + P(0, 1), 0); break;      // CNL
            case 'F': _screen.SetCursor(_screen.CursorRow - P(0, 1), 0); break;      // CPL
            case 'G': _screen.SetCursorCol(P(0, 1) - 1); break;                      // CHA
            case '`': _screen.SetCursorCol(P(0, 1) - 1); break;                      // HPA
            case 'd': _screen.SetCursorRow(P(0, 1) - 1); break;                      // VPA
            case 'H':                                                                // CUP
            case 'f': _screen.SetCursor(P(0, 1) - 1, P(1, 1) - 1); break;            // HVP
            case 'J': _screen.EraseInDisplay(P(0, 0)); break;                        // ED
            case 'K': _screen.EraseInLine(P(0, 0)); break;                           // EL
            case 'L': _screen.InsertLines(P(0, 1)); break;                           // IL
            case 'M': _screen.DeleteLines(P(0, 1)); break;                           // DL
            case 'P': _screen.DeleteChars(P(0, 1)); break;                           // DCH
            case '@': _screen.InsertChars(P(0, 1)); break;                           // ICH
            case 'X': _screen.EraseChars(P(0, 1)); break;                            // ECH
            case 'S': _screen.ScrollUp(P(0, 1)); break;                              // SU
            case 'T': _screen.ScrollDown(P(0, 1)); break;                            // SD
            case 'r': SetScrollRegion(); break;                                      // DECSTBM
            case 'm': ApplySgr(); break;                                             // SGR
            case 's': _screen.SaveCursor(); break;                                   // SCOSC (save)
            case 'u': _screen.RestoreCursor(); break;                                // SCORC (restore)
            // Device status / cursor position reports (n), DA (c), etc. are
            // requests for replies; with no write-back channel we ignore them.
            default: break;
        }
    }

    private void SetScrollRegion()
    {
        // DECSTBM: params are 1-based [top; bottom]. Absent => full screen.
        int top = P(0, 1) - 1;
        int bottom = _params.Count > 1 && _params[1] > 0 ? _params[1] - 1 : _screen.Rows - 1;
        _screen.SetScrollRegion(top, bottom);
    }

    private void SetPrivateModes(bool enable)
    {
        // Each numeric parameter is a DEC private mode number.
        foreach (int mode in _params)
        {
            switch (mode)
            {
                case 25: // DECTCEM: cursor visibility
                    _screen.SetCursorVisible(enable);
                    break;
                case 47:    // alternate screen (legacy)
                case 1047:  // alternate screen (clears on exit)
                case 1049:  // alternate screen + save/restore cursor
                    if (enable) _screen.EnterAlternateScreen();
                    else _screen.LeaveAlternateScreen();
                    break;
                default:
                    // All other private modes (e.g. ?1 cursor keys, ?7 autowrap,
                    // ?12 blink, ?2004 bracketed paste) are parsed and ignored.
                    break;
            }
        }
    }

    // ---------------------------------------------------------------------
    // SGR (Select Graphic Rendition)
    // ---------------------------------------------------------------------

    private void ApplySgr()
    {
        // Empty parameter list (CSI m) == reset.
        if (_params.Count == 0 || (_params.Count == 1 && _params[0] < 0))
        {
            _screen.ResetAttributes();
            return;
        }

        for (int i = 0; i < _params.Count; i++)
        {
            int code = _params[i] < 0 ? 0 : _params[i];
            switch (code)
            {
                case 0: _screen.ResetAttributes(); break;
                case 1: _screen.AddFlag(CellFlags.Bold); break;
                case 2: _screen.AddFlag(CellFlags.Dim); break;
                case 3: _screen.AddFlag(CellFlags.Italic); break;
                case 4: _screen.AddFlag(CellFlags.Underline); break;
                case 5: _screen.AddFlag(CellFlags.Blink); break;
                case 7: _screen.AddFlag(CellFlags.Reverse); break;
                case 8: _screen.AddFlag(CellFlags.Invisible); break;
                case 9: _screen.AddFlag(CellFlags.Strikethrough); break;
                case 22: _screen.RemoveFlag(CellFlags.Bold | CellFlags.Dim); break;
                case 23: _screen.RemoveFlag(CellFlags.Italic); break;
                case 24: _screen.RemoveFlag(CellFlags.Underline); break;
                case 25: _screen.RemoveFlag(CellFlags.Blink); break;
                case 27: _screen.RemoveFlag(CellFlags.Reverse); break;
                case 28: _screen.RemoveFlag(CellFlags.Invisible); break;
                case 29: _screen.RemoveFlag(CellFlags.Strikethrough); break;

                case >= 30 and <= 37: _screen.SetFg(code - 30); break;     // standard fg
                case 38: i = ParseExtendedColor(i, foreground: true); break;
                case 39: _screen.SetFg(ScreenCell.DefaultColor); break;    // default fg
                case >= 40 and <= 47: _screen.SetBg(code - 40); break;     // standard bg
                case 48: i = ParseExtendedColor(i, foreground: false); break;
                case 49: _screen.SetBg(ScreenCell.DefaultColor); break;    // default bg

                case >= 90 and <= 97: _screen.SetFg(code - 90 + 8); break;   // bright fg -> 8..15
                case >= 100 and <= 107: _screen.SetBg(code - 100 + 8); break; // bright bg -> 8..15

                default: break; // unknown SGR code: ignore
            }
        }
    }

    /// <summary>
    /// Parses an extended color spec starting at index <paramref name="i"/> (the 38/48
    /// code). Supports "5;n" (256-color) and "2;r;g;b" (truecolor). Returns the index
    /// of the last consumed parameter so the caller's loop advances correctly.
    /// Handles both ';' and ':' separated forms (both are flattened into _params).
    /// </summary>
    private int ParseExtendedColor(int i, bool foreground)
    {
        int mode = i + 1 < _params.Count ? _params[i + 1] : -1;
        if (mode == 5)
        {
            int idx = i + 2 < _params.Count ? _params[i + 2] : 0;
            if (idx < 0) idx = 0;
            int color = Math.Clamp(idx, 0, 255);
            if (foreground) _screen.SetFg(color); else _screen.SetBg(color);
            return i + 2;
        }
        if (mode == 2)
        {
            int r = i + 2 < _params.Count ? Math.Max(0, _params[i + 2]) : 0;
            int g = i + 3 < _params.Count ? Math.Max(0, _params[i + 3]) : 0;
            int bl = i + 4 < _params.Count ? Math.Max(0, _params[i + 4]) : 0;
            int color = (1 << 24) | ((r & 0xFF) << 16) | ((g & 0xFF) << 8) | (bl & 0xFF);
            if (foreground) _screen.SetFg(color); else _screen.SetBg(color);
            return i + 4;
        }
        // Unknown extended form: consume just the mode parameter.
        return i + 1;
    }

    // ---------------------------------------------------------------------
    // OSC state
    // ---------------------------------------------------------------------

    private void Osc(byte b)
    {
        if (_stringEscapePending)
        {
            // We saw ESC inside the OSC string; a following '\' completes ST.
            _stringEscapePending = false;
            if (b == (byte)'\\')
            {
                FinishOsc();
                return;
            }
            // ESC followed by something else: abort the OSC, reprocess from Escape.
            _oscString.Clear();
            _state = State.Escape;
            Escape(b);
            return;
        }

        if (b == 0x07) // BEL terminator
        {
            FinishOsc();
            return;
        }
        if (b == 0x1B) // possible start of ST (ESC \)
        {
            _stringEscapePending = true;
            return;
        }
        _oscString.Append((char)b);
    }

    private void FinishOsc()
    {
        // OSC 0/2 set the window title; we parse and ignore the payload.
        // All other OSC commands are likewise ignored for this subset.
        _oscString.Clear();
        _state = State.Ground;
    }

    // ---------------------------------------------------------------------
    // DCS / other string sequences: consumed and ignored until ST.
    // ---------------------------------------------------------------------

    private void DcsIgnore(byte b)
    {
        if (_stringEscapePending)
        {
            _stringEscapePending = false;
            if (b == (byte)'\\') { _state = State.Ground; return; } // ST
            _state = State.Escape;
            Escape(b);
            return;
        }
        if (b == 0x07) { _state = State.Ground; return; } // some emit BEL
        if (b == 0x1B) { _stringEscapePending = true; return; }
        // Otherwise keep consuming the string body.
    }
}
