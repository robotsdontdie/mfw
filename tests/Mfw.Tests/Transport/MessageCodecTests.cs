using Mfw.Core.Protocol;
using Mfw.Core.Transport;

namespace Mfw.Tests.Transport;

/// <summary>
/// Round-trip tests for <see cref="MessageCodec"/>: every message type must encode and
/// decode back to a structurally equal value.
/// </summary>
public class MessageCodecTests
{
    private static Message RoundTrip(Message msg) => MessageCodec.Decode(MessageCodec.Encode(msg));

    [Fact]
    public void CreateSession_WithShell_RoundTrips()
    {
        var msg = new CreateSessionMessage("pwsh.exe", 120, 40);
        Assert.Equal(msg, RoundTrip(msg));
    }

    [Fact]
    public void CreateSession_NullShell_RoundTrips()
    {
        var msg = new CreateSessionMessage(null, 80, 24);
        var decoded = (CreateSessionMessage)RoundTrip(msg);
        Assert.Null(decoded.Shell);
        Assert.Equal(msg, decoded);
    }

    [Fact]
    public void ListSessions_RoundTrips()
    {
        var msg = new ListSessionsMessage();
        Assert.Equal(msg, RoundTrip(msg));
    }

    [Fact]
    public void Attach_RoundTrips()
    {
        var msg = new AttachMessage(7, 100, 30);
        Assert.Equal(msg, RoundTrip(msg));
    }

    [Fact]
    public void Detach_RoundTrips()
    {
        var msg = new DetachMessage();
        Assert.Equal(msg, RoundTrip(msg));
    }

    [Fact]
    public void KillSession_RoundTrips()
    {
        var msg = new KillSessionMessage(42);
        Assert.Equal(msg, RoundTrip(msg));
    }

    [Fact]
    public void Input_BinaryData_IncludingNullBytes_RoundTrips()
    {
        var data = new byte[] { 0x00, 0x1B, 0x5B, 0x41, 0xFF, 0x00, 0x7F, 0x80 };
        var msg = new InputMessage(data);
        var decoded = (InputMessage)RoundTrip(msg);
        Assert.Equal(data, decoded.Data); // sequence equality
    }

    [Fact]
    public void Input_EmptyData_RoundTrips()
    {
        var msg = new InputMessage([]);
        var decoded = (InputMessage)RoundTrip(msg);
        Assert.Empty(decoded.Data);
    }

    [Fact]
    public void Resize_RoundTrips()
    {
        var msg = new ResizeMessage(200, 60);
        Assert.Equal(msg, RoundTrip(msg));
    }

    [Fact]
    public void Shutdown_RoundTrips()
    {
        var msg = new ShutdownMessage();
        Assert.Equal(msg, RoundTrip(msg));
    }

    [Fact]
    public void SessionCreated_RoundTrips()
    {
        var msg = new SessionCreatedMessage(3);
        Assert.Equal(msg, RoundTrip(msg));
    }

    [Fact]
    public void SessionList_RoundTrips()
    {
        var msg = new SessionListMessage(new List<SessionInfo>
        {
            new(1, "pwsh", 80, 24, 0),
            new(2, "cmd", 120, 30, 2),
            new(3, "bash", 100, 40, 1),
        });

        var decoded = (SessionListMessage)RoundTrip(msg);
        Assert.Equal(msg.Sessions, decoded.Sessions);
    }

    [Fact]
    public void SessionList_Empty_RoundTrips()
    {
        var msg = new SessionListMessage([]);
        var decoded = (SessionListMessage)RoundTrip(msg);
        Assert.Empty(decoded.Sessions);
    }

    [Fact]
    public void Attached_RoundTrips()
    {
        var msg = new AttachedMessage(5, 90, 25);
        Assert.Equal(msg, RoundTrip(msg));
    }

    [Fact]
    public void SessionExited_RoundTrips()
    {
        var msg = new SessionExitedMessage(9, -1);
        Assert.Equal(msg, RoundTrip(msg));
    }

    [Fact]
    public void Error_RoundTrips()
    {
        var msg = new ErrorMessage("something went über wrong 😀");
        Assert.Equal(msg, RoundTrip(msg));
    }

    [Fact]
    public void Error_Empty_RoundTrips()
    {
        var msg = new ErrorMessage("");
        Assert.Equal(msg, RoundTrip(msg));
    }

    [Fact]
    public void ScreenSnapshot_WithVariedCells_RoundTrips()
    {
        var cols = 4;
        var rows = 2;
        var cells = new ScreenCell[]
        {
            new('H', ScreenCell.DefaultColor, ScreenCell.DefaultColor, CellFlags.None),       // default colors
            new('i', 1, 2, CellFlags.Bold | CellFlags.Underline),                              // palette colors
            new('!', (1 << 24) | 0xFF8800, (1 << 24) | 0x112233, CellFlags.Italic),            // truecolor
            new(' ', 255, 0, CellFlags.Reverse | CellFlags.Strikethrough | CellFlags.Blink),  // palette extremes
            new('é', 7, 8, CellFlags.Dim),                                                // non-ascii char
            new('A', -1, 200, CellFlags.Invisible),
            new('Z', 16, (1 << 24) | 0x000000, CellFlags.None),
            new('0', (1 << 24) | 0xFFFFFF, -1, CellFlags.Bold),
        };
        var cursor = new CursorState(1, 3, Visible: true);
        var snapshot = new ScreenSnapshot(cols, rows, cells, cursor);
        var msg = new ScreenSnapshotMessage(snapshot);

        var decoded = (ScreenSnapshotMessage)RoundTrip(msg);
        Assert.Equal(snapshot.Cols, decoded.Snapshot.Cols);
        Assert.Equal(snapshot.Rows, decoded.Snapshot.Rows);
        Assert.Equal(snapshot.Cursor, decoded.Snapshot.Cursor);
        Assert.Equal(snapshot.Cells, decoded.Snapshot.Cells); // ScreenCell value equality, sequence-wise
    }

    [Fact]
    public void ScreenDelta_WithSeveralRows_RoundTrips()
    {
        var rows = new List<RowUpdate>
        {
            new(0, new ScreenCell[]
            {
                new('a', -1, -1, CellFlags.None),
                new('b', 1, 2, CellFlags.Bold),
            }),
            new(5, new ScreenCell[]
            {
                new('c', (1 << 24) | 0xABCDEF, 9, CellFlags.Underline | CellFlags.Italic),
                new('ÿ', 200, 100, CellFlags.Reverse),
                new('d', -1, 0, CellFlags.None),
            }),
        };
        var cursor = new CursorState(5, 2, Visible: false);
        var delta = new ScreenDelta(rows, cursor);
        var msg = new ScreenDeltaMessage(delta);

        var decoded = (ScreenDeltaMessage)RoundTrip(msg);
        Assert.Equal(delta.Cursor, decoded.Delta.Cursor);
        Assert.Equal(delta.Rows.Count, decoded.Delta.Rows.Count);
        for (var i = 0; i < delta.Rows.Count; i++)
        {
            Assert.Equal(delta.Rows[i].Row, decoded.Delta.Rows[i].Row);
            Assert.Equal(delta.Rows[i].Cells, decoded.Delta.Rows[i].Cells);
        }
    }

    [Fact]
    public void Decode_TruncatedPayload_Throws()
    {
        var full = MessageCodec.Encode(new AttachMessage(1, 2, 3));
        var truncated = full.AsSpan(0, full.Length - 2).ToArray();
        Assert.ThrowsAny<Exception>(() => MessageCodec.Decode(truncated));
    }
}
