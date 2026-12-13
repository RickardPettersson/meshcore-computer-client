namespace MeshCore.Link;

/// <summary>
/// The first byte of every link message (one binary WebSocket message each). See docs/BRIDGE-PLAN.md §3.
/// New types get new numbers; numbers are never reused.
/// </summary>
public enum LinkMessageType : byte
{
    Hello = 0x01,
    Open = 0x02,
    Close = 0x03,
    RadioState = 0x04,
    Frame = 0x05,
    Refused = 0x06,
    Ping = 0x07,
    Pong = 0x08,
}

/// <summary>The radio connection's state, as the bridge reports it.</summary>
public enum LinkRadioState : byte
{
    Opened = 1,
    Closed = 2,
}

/// <summary>Why the bridge's radio connection closed.</summary>
public enum LinkCloseReason : byte
{
    /// <summary>The API asked for it (<see cref="CloseMessage"/>).</summary>
    Requested = 0,

    /// <summary>The radio couldn't be reached or refused the connection.</summary>
    Refused = 1,

    /// <summary>An open connection dropped.</summary>
    Dropped = 2,

    /// <summary>Another client took the radio over (the WiFi firmware serves one client at a time).</summary>
    TakenOver = 3,

    /// <summary>Anything else; see the detail text.</summary>
    Error = 4,
}

/// <summary>One link message. Encode with <see cref="LinkCodec.Encode"/>, read with <see cref="LinkCodec.TryDecode"/>.</summary>
public abstract record LinkMessage
{
    public abstract LinkMessageType Type { get; }
}

/// <summary>The bridge's first message on a new link.</summary>
/// <param name="LinkVersion">The link protocol version the bridge speaks (<see cref="LinkCodec.Version"/>).</param>
/// <param name="BridgeVersion">The bridge program's version, for the logs and the Device page.</param>
/// <param name="BridgeName">The bridge's name from its settings (<c>Bridge:Name</c>).</param>
/// <param name="Radio">How the bridge reaches the radio, e.g. <c>192.168.1.212:5000</c> or <c>COM11</c>.</param>
public sealed record HelloMessage(ushort LinkVersion, string BridgeVersion, string BridgeName, string Radio) : LinkMessage
{
    public override LinkMessageType Type => LinkMessageType.Hello;
}

/// <summary>API → bridge: open the radio connection (what <c>ITransport.OpenAsync</c> does directly).</summary>
public sealed record OpenMessage : LinkMessage
{
    public override LinkMessageType Type => LinkMessageType.Open;
}

/// <summary>API → bridge: close the radio connection.</summary>
public sealed record CloseMessage : LinkMessage
{
    public override LinkMessageType Type => LinkMessageType.Close;
}

/// <summary>Bridge → API: the radio connection opened or closed.</summary>
/// <param name="Detail">Optional text for a person, e.g. the socket error. Never frame contents.</param>
public sealed record RadioStateMessage(LinkRadioState State, LinkCloseReason Reason = LinkCloseReason.Requested, string Detail = "") : LinkMessage
{
    public override LinkMessageType Type => LinkMessageType.RadioState;
}

/// <summary>One companion frame (its payload, without the serial/TCP framing), either way.</summary>
/// <param name="ReceivedAt">When the bridge got it from the radio (the route map matches by time); null from the API.</param>
public sealed record FrameMessage(ReadOnlyMemory<byte> Payload, DateTimeOffset? ReceivedAt = null) : LinkMessage
{
    public override LinkMessageType Type => LinkMessageType.Frame;

    // ReadOnlyMemory compares by reference; frames compare by content.
    public bool Equals(FrameMessage? other) =>
        other is not null && ReceivedAt == other.ReceivedAt && Payload.Span.SequenceEqual(other.Payload.Span);

    public override int GetHashCode() => HashCode.Combine(Payload.Length, ReceivedAt);
}

/// <summary>Bridge → API: a command the bridge won't pass to the radio (factory reset, private key export/import).</summary>
/// <param name="Command">The command code (the frame's first byte).</param>
/// <param name="Name">The command's name, e.g. <c>FactoryReset</c>, as used in <c>Bridge:AllowCommands</c>.</param>
public sealed record RefusedMessage(byte Command, string Name) : LinkMessage
{
    public override LinkMessageType Type => LinkMessageType.Refused;
}

/// <summary>Either way, every 15 s; the other side answers with a <see cref="PongMessage"/> carrying the same number.</summary>
public sealed record PingMessage(ulong Id) : LinkMessage
{
    public override LinkMessageType Type => LinkMessageType.Ping;
}

/// <summary>The answer to a <see cref="PingMessage"/>; the round trip is added to command timeouts.</summary>
public sealed record PongMessage(ulong Id) : LinkMessage
{
    public override LinkMessageType Type => LinkMessageType.Pong;
}
