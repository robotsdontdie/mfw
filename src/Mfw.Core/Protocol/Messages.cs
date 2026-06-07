namespace Mfw.Core.Protocol;

/// <summary>Discriminator for the wire protocol. One value per concrete message.</summary>
public enum MessageType : byte
{
    // Client -> Host
    CreateSession = 1,
    ListSessions = 2,
    Attach = 3,
    Detach = 4,
    KillSession = 5,
    Input = 6,
    Resize = 7,
    Shutdown = 8,

    // Host -> Client
    SessionCreated = 100,
    SessionList = 101,
    Attached = 102,
    ScreenSnapshotMsg = 103,
    ScreenDeltaMsg = 104,
    SessionExited = 105,
    Error = 106,
}

/// <summary>Base type for all protocol messages exchanged over an <c>IMessageChannel</c>.</summary>
public abstract record Message
{
    public abstract MessageType Type { get; }
}

/// <summary>Metadata about a single host session, returned by <see cref="ListSessionsMessage"/>.</summary>
public sealed record SessionInfo(int Id, string Shell, int Cols, int Rows, int AttachedClients);

// ---- Client -> Host ----

/// <summary>Request to create a new shell session. <paramref name="Shell"/> null = host default.</summary>
public sealed record CreateSessionMessage(string? Shell, int Cols, int Rows) : Message
{
    public override MessageType Type => MessageType.CreateSession;
}

public sealed record ListSessionsMessage : Message
{
    public override MessageType Type => MessageType.ListSessions;
}

/// <summary>Attach this connection to an existing session, requesting the given client size.</summary>
public sealed record AttachMessage(int SessionId, int Cols, int Rows) : Message
{
    public override MessageType Type => MessageType.Attach;
}

public sealed record DetachMessage : Message
{
    public override MessageType Type => MessageType.Detach;
}

public sealed record KillSessionMessage(int SessionId) : Message
{
    public override MessageType Type => MessageType.KillSession;
}

/// <summary>Raw keyboard input bytes (already VT-encoded by the client) to feed to the PTY.</summary>
public sealed record InputMessage(byte[] Data) : Message
{
    public override MessageType Type => MessageType.Input;
}

/// <summary>The attached client's terminal was resized.</summary>
public sealed record ResizeMessage(int Cols, int Rows) : Message
{
    public override MessageType Type => MessageType.Resize;
}

/// <summary>Request that the host shut itself down: terminate all sessions and exit.</summary>
public sealed record ShutdownMessage : Message
{
    public override MessageType Type => MessageType.Shutdown;
}

// ---- Host -> Client ----

public sealed record SessionCreatedMessage(int SessionId) : Message
{
    public override MessageType Type => MessageType.SessionCreated;
}

public sealed record SessionListMessage(IReadOnlyList<SessionInfo> Sessions) : Message
{
    public override MessageType Type => MessageType.SessionList;
}

/// <summary>Confirms attach; the session's authoritative size follows.</summary>
public sealed record AttachedMessage(int SessionId, int Cols, int Rows) : Message
{
    public override MessageType Type => MessageType.Attached;
}

/// <summary>Full screen grid, sent immediately after a successful attach.</summary>
public sealed record ScreenSnapshotMessage(ScreenSnapshot Snapshot) : Message
{
    public override MessageType Type => MessageType.ScreenSnapshotMsg;
}

/// <summary>Incremental screen update (changed rows + cursor).</summary>
public sealed record ScreenDeltaMessage(ScreenDelta Delta) : Message
{
    public override MessageType Type => MessageType.ScreenDeltaMsg;
}

public sealed record SessionExitedMessage(int SessionId, int ExitCode) : Message
{
    public override MessageType Type => MessageType.SessionExited;
}

public sealed record ErrorMessage(string Text) : Message
{
    public override MessageType Type => MessageType.Error;
}
