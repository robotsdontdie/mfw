using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Mfw.Core.Protocol;

namespace Mfw.Core.Transport;

/// <summary>
/// Binary serializer for <see cref="Message"/> values.
///
/// Wire format of a single message payload (framing — i.e. the outer length
/// prefix used on a stream — is the responsibility of the transport, not this codec):
///   byte           : (byte)<see cref="Message.Type"/> discriminator
///   ...            : type-specific fields
///
/// Conventions used throughout:
///   - All multi-byte integers are little-endian, fixed width.
///   - Strings: int32 length prefix (UTF-8 byte count), then UTF-8 bytes.
///     A null string is encoded as length -1 (no bytes follow).
///   - Byte arrays: int32 length prefix, then the raw bytes.
///   - <see cref="ScreenCell"/>: Char(uint16), Fg(int32), Bg(int32), Flags(byte).
///   - Collections: int32 count, then each element.
///
/// This codec is framing-agnostic: <see cref="Encode"/> produces exactly the bytes
/// for one message, and <see cref="Decode"/> consumes exactly those bytes.
/// </summary>
public static class MessageCodec
{
    /// <summary>Serialize a message to a freshly allocated byte array.</summary>
    public static byte[] Encode(Message msg)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        Write(msg, buffer);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Serialize a message into the supplied buffer writer.</summary>
    public static void Write(Message msg, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(msg);
        ArgumentNullException.ThrowIfNull(writer);

        WriteByte(writer, (byte)msg.Type);

        switch (msg)
        {
            case CreateSessionMessage m:
                WriteString(writer, m.Shell);
                WriteInt32(writer, m.Cols);
                WriteInt32(writer, m.Rows);
                break;

            case ListSessionsMessage:
                // no fields
                break;

            case AttachMessage m:
                WriteInt32(writer, m.SessionId);
                WriteInt32(writer, m.Cols);
                WriteInt32(writer, m.Rows);
                break;

            case DetachMessage:
                // no fields
                break;

            case KillSessionMessage m:
                WriteInt32(writer, m.SessionId);
                break;

            case InputMessage m:
                WriteBytes(writer, m.Data);
                break;

            case ResizeMessage m:
                WriteInt32(writer, m.Cols);
                WriteInt32(writer, m.Rows);
                break;

            case ShutdownMessage:
                // no fields
                break;

            case SessionCreatedMessage m:
                WriteInt32(writer, m.SessionId);
                break;

            case SessionListMessage m:
                WriteSessionList(writer, m.Sessions);
                break;

            case AttachedMessage m:
                WriteInt32(writer, m.SessionId);
                WriteInt32(writer, m.Cols);
                WriteInt32(writer, m.Rows);
                break;

            case ScreenSnapshotMessage m:
                WriteSnapshot(writer, m.Snapshot);
                break;

            case ScreenDeltaMessage m:
                WriteDelta(writer, m.Delta);
                break;

            case SessionExitedMessage m:
                WriteInt32(writer, m.SessionId);
                WriteInt32(writer, m.ExitCode);
                break;

            case ErrorMessage m:
                WriteString(writer, m.Text);
                break;

            default:
                throw new NotSupportedException(
                    $"MessageCodec cannot encode message type {msg.GetType().Name} ({msg.Type}).");
        }
    }

    /// <summary>Deserialize a message from the exact bytes produced by <see cref="Encode"/>.</summary>
    public static Message Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new SpanReader(payload);
        var type = (MessageType)reader.ReadByte();

        Message result = type switch
        {
            MessageType.CreateSession => DecodeCreateSession(ref reader),
            MessageType.ListSessions => new ListSessionsMessage(),
            MessageType.Attach => DecodeAttach(ref reader),
            MessageType.Detach => new DetachMessage(),
            MessageType.KillSession => new KillSessionMessage(reader.ReadInt32()),
            MessageType.Input => new InputMessage(reader.ReadBytes()),
            MessageType.Resize => new ResizeMessage(reader.ReadInt32(), reader.ReadInt32()),
            MessageType.Shutdown => new ShutdownMessage(),
            MessageType.SessionCreated => new SessionCreatedMessage(reader.ReadInt32()),
            MessageType.SessionList => DecodeSessionList(ref reader),
            MessageType.Attached => DecodeAttached(ref reader),
            MessageType.ScreenSnapshotMsg => new ScreenSnapshotMessage(ReadSnapshot(ref reader)),
            MessageType.ScreenDeltaMsg => new ScreenDeltaMessage(ReadDelta(ref reader)),
            MessageType.SessionExited => new SessionExitedMessage(reader.ReadInt32(), reader.ReadInt32()),
            MessageType.Error => new ErrorMessage(reader.ReadString() ?? string.Empty),
            _ => throw new NotSupportedException($"MessageCodec cannot decode unknown message type {(byte)type}."),
        };

        return result;
    }

    /// <summary>Convenience overload for callers holding a <see cref="ReadOnlyMemory{T}"/>.</summary>
    public static Message Decode(ReadOnlyMemory<byte> payload) => Decode(payload.Span);

    // ---- per-message decode helpers (kept separate so field read order is explicit) ----

    private static CreateSessionMessage DecodeCreateSession(ref SpanReader r)
    {
        var shell = r.ReadString();
        var cols = r.ReadInt32();
        var rows = r.ReadInt32();
        return new CreateSessionMessage(shell, cols, rows);
    }

    private static AttachMessage DecodeAttach(ref SpanReader r)
    {
        var id = r.ReadInt32();
        var cols = r.ReadInt32();
        var rows = r.ReadInt32();
        return new AttachMessage(id, cols, rows);
    }

    private static AttachedMessage DecodeAttached(ref SpanReader r)
    {
        var id = r.ReadInt32();
        var cols = r.ReadInt32();
        var rows = r.ReadInt32();
        return new AttachedMessage(id, cols, rows);
    }

    // ---- SessionInfo list ----

    private static void WriteSessionList(IBufferWriter<byte> w, IReadOnlyList<SessionInfo> sessions)
    {
        WriteInt32(w, sessions.Count);
        foreach (var s in sessions)
        {
            WriteInt32(w, s.Id);
            WriteString(w, s.Shell);
            WriteInt32(w, s.Cols);
            WriteInt32(w, s.Rows);
            WriteInt32(w, s.AttachedClients);
        }
    }

    private static SessionListMessage DecodeSessionList(ref SpanReader r)
    {
        var count = r.ReadInt32();
        var list = new List<SessionInfo>(count);
        for (var i = 0; i < count; i++)
        {
            var id = r.ReadInt32();
            var shell = r.ReadString() ?? string.Empty;
            var cols = r.ReadInt32();
            var rows = r.ReadInt32();
            var attached = r.ReadInt32();
            list.Add(new SessionInfo(id, shell, cols, rows, attached));
        }
        return new SessionListMessage(list);
    }

    // ---- ScreenSnapshot / ScreenDelta ----

    private static void WriteSnapshot(IBufferWriter<byte> w, ScreenSnapshot snap)
    {
        WriteInt32(w, snap.Cols);
        WriteInt32(w, snap.Rows);
        WriteInt32(w, snap.Cells.Length);
        foreach (var cell in snap.Cells)
            WriteCell(w, cell);
        WriteCursor(w, snap.Cursor);
    }

    private static ScreenSnapshot ReadSnapshot(ref SpanReader r)
    {
        var cols = r.ReadInt32();
        var rows = r.ReadInt32();
        var cellCount = r.ReadInt32();
        var cells = new ScreenCell[cellCount];
        for (var i = 0; i < cellCount; i++)
            cells[i] = ReadCell(ref r);
        var cursor = ReadCursor(ref r);
        return new ScreenSnapshot(cols, rows, cells, cursor);
    }

    private static void WriteDelta(IBufferWriter<byte> w, ScreenDelta delta)
    {
        WriteInt32(w, delta.Rows.Count);
        foreach (var row in delta.Rows)
        {
            WriteInt32(w, row.Row);
            WriteInt32(w, row.Cells.Length);
            foreach (var cell in row.Cells)
                WriteCell(w, cell);
        }
        WriteCursor(w, delta.Cursor);
    }

    private static ScreenDelta ReadDelta(ref SpanReader r)
    {
        var rowCount = r.ReadInt32();
        var rows = new List<RowUpdate>(rowCount);
        for (var i = 0; i < rowCount; i++)
        {
            var rowIndex = r.ReadInt32();
            var cellCount = r.ReadInt32();
            var cells = new ScreenCell[cellCount];
            for (var j = 0; j < cellCount; j++)
                cells[j] = ReadCell(ref r);
            rows.Add(new RowUpdate(rowIndex, cells));
        }
        var cursor = ReadCursor(ref r);
        return new ScreenDelta(rows, cursor);
    }

    private static void WriteCell(IBufferWriter<byte> w, ScreenCell cell)
    {
        WriteUInt16(w, cell.Char);
        WriteInt32(w, cell.Fg);
        WriteInt32(w, cell.Bg);
        WriteByte(w, (byte)cell.Flags);
    }

    private static ScreenCell ReadCell(ref SpanReader r)
    {
        var ch = (char)r.ReadUInt16();
        var fg = r.ReadInt32();
        var bg = r.ReadInt32();
        var flags = (CellFlags)r.ReadByte();
        return new ScreenCell(ch, fg, bg, flags);
    }

    private static void WriteCursor(IBufferWriter<byte> w, CursorState cursor)
    {
        WriteInt32(w, cursor.Row);
        WriteInt32(w, cursor.Col);
        WriteByte(w, cursor.Visible ? (byte)1 : (byte)0);
    }

    private static CursorState ReadCursor(ref SpanReader r)
    {
        var row = r.ReadInt32();
        var col = r.ReadInt32();
        var visible = r.ReadByte() != 0;
        return new CursorState(row, col, visible);
    }

    // ---- primitive writers (IBufferWriter based) ----

    private static void WriteByte(IBufferWriter<byte> w, byte value)
    {
        var span = w.GetSpan(1);
        span[0] = value;
        w.Advance(1);
    }

    private static void WriteUInt16(IBufferWriter<byte> w, ushort value)
    {
        var span = w.GetSpan(2);
        BinaryPrimitives.WriteUInt16LittleEndian(span, value);
        w.Advance(2);
    }

    private static void WriteInt32(IBufferWriter<byte> w, int value)
    {
        var span = w.GetSpan(4);
        BinaryPrimitives.WriteInt32LittleEndian(span, value);
        w.Advance(4);
    }

    private static void WriteString(IBufferWriter<byte> w, string? value)
    {
        if (value is null)
        {
            WriteInt32(w, -1);
            return;
        }

        var byteCount = Encoding.UTF8.GetByteCount(value);
        WriteInt32(w, byteCount);
        if (byteCount == 0)
            return;

        var span = w.GetSpan(byteCount);
        Encoding.UTF8.GetBytes(value, span);
        w.Advance(byteCount);
    }

    private static void WriteBytes(IBufferWriter<byte> w, byte[] value)
    {
        WriteInt32(w, value.Length);
        if (value.Length == 0)
            return;
        w.Write(value);
    }

    /// <summary>
    /// Forward-only reader over a payload span. Throws <see cref="EndOfStreamException"/>
    /// if a read would run past the end of the payload (i.e. a truncated/corrupt frame).
    /// </summary>
    private ref struct SpanReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos = 0;

        public byte ReadByte()
        {
            EnsureAvailable(1);
            return _data[_pos++];
        }

        public ushort ReadUInt16()
        {
            EnsureAvailable(2);
            var value = BinaryPrimitives.ReadUInt16LittleEndian(_data.Slice(_pos, 2));
            _pos += 2;
            return value;
        }

        public int ReadInt32()
        {
            EnsureAvailable(4);
            var value = BinaryPrimitives.ReadInt32LittleEndian(_data.Slice(_pos, 4));
            _pos += 4;
            return value;
        }

        public string? ReadString()
        {
            var len = ReadInt32();
            if (len < 0)
                return null;
            if (len == 0)
                return string.Empty;
            EnsureAvailable(len);
            var s = Encoding.UTF8.GetString(_data.Slice(_pos, len));
            _pos += len;
            return s;
        }

        public byte[] ReadBytes()
        {
            var len = ReadInt32();
            if (len < 0)
                throw new InvalidDataException("Negative byte-array length in payload.");
            if (len == 0)
                return [];
            EnsureAvailable(len);
            var bytes = _data.Slice(_pos, len).ToArray();
            _pos += len;
            return bytes;
        }

        private readonly void EnsureAvailable(int count)
        {
            if (_pos + count > _data.Length)
                throw new EndOfStreamException(
                    $"Payload truncated: needed {count} bytes at offset {_pos}, only {_data.Length - _pos} available.");
        }
    }
}
