using System.Buffers.Binary;
using System.Text;

namespace MeshCore.Link;

/// <summary>Why a link message couldn't be read.</summary>
public enum LinkError
{
    None,

    /// <summary>Empty, cut short, or with bytes left over.</summary>
    Malformed,

    /// <summary>A type this program doesn't know (a newer peer, or garbage).</summary>
    UnknownType,

    /// <summary>A hello with a link version newer than <see cref="LinkCodec.Version"/>: the other program needs an update.</summary>
    NewerVersion,

    /// <summary>Larger than <see cref="LinkCodec.MaxMessageBytes"/>, or a frame or text over its limit.</summary>
    TooLarge,
}

/// <summary>
/// The link's binary layout. Every message is <c>type (1) · body</c>; integers are little-endian; texts are
/// <c>length (1) · UTF-8</c>. Reading is strict: a message must be complete with nothing left over.
/// </summary>
/// <remarks>
/// <list type="table">
/// <item><term>Hello</term><description>version (u16) · bridge version · bridge name · radio</description></item>
/// <item><term>Open, Close</term><description>nothing</description></item>
/// <item><term>RadioState</term><description>state (1) · reason (1) · detail</description></item>
/// <item><term>Frame</term><description>received at (i64 Unix ms, 0 = none) · payload (the rest, 1–1024 bytes)</description></item>
/// <item><term>Refused</term><description>command (1) · name</description></item>
/// <item><term>Ping, Pong</term><description>id (u64)</description></item>
/// </list>
/// </remarks>
public static class LinkCodec
{
    /// <summary>The link protocol version this program speaks. Raise it when a layout changes.</summary>
    public const ushort Version = 1;

    /// <summary>The largest frame payload carried (the firmware's frames are at most 176 bytes).</summary>
    public const int MaxFrameBytes = 1024;

    /// <summary>The largest text field, in UTF-8 bytes.</summary>
    public const int MaxTextBytes = 255;

    /// <summary>The largest message: a WebSocket reader can refuse anything bigger before reading it.</summary>
    public const int MaxMessageBytes = 1 + 8 + MaxFrameBytes;

    private const long MaxUnixMs = 253_402_300_799_999; // DateTimeOffset.MaxValue

    public static byte[] Encode(LinkMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var body = new List<byte>(16) { (byte)message.Type };
        switch (message)
        {
            case HelloMessage h:
                AddU16(body, h.LinkVersion);
                AddText(body, h.BridgeVersion);
                AddText(body, h.BridgeName);
                AddText(body, h.Radio);
                break;
            case OpenMessage or CloseMessage:
                break;
            case RadioStateMessage s:
                body.Add((byte)s.State);
                body.Add((byte)s.Reason);
                AddText(body, s.Detail);
                break;
            case FrameMessage f:
                if (f.Payload.Length is 0 or > MaxFrameBytes)
                {
                    throw new ArgumentException($"A frame carries 1 to {MaxFrameBytes} bytes, not {f.Payload.Length}.", nameof(message));
                }
                var at = f.ReceivedAt?.ToUnixTimeMilliseconds() ?? 0;
                if (at < 0)
                {
                    throw new ArgumentException("A frame's time can't be before 1970.", nameof(message));
                }
                AddI64(body, at);
                body.AddRange(f.Payload.Span);
                break;
            case RefusedMessage r:
                body.Add(r.Command);
                AddText(body, r.Name);
                break;
            case PingMessage p:
                AddU64(body, p.Id);
                break;
            case PongMessage p:
                AddU64(body, p.Id);
                break;
            default:
                throw new ArgumentException($"Unknown link message {message.GetType().Name}.", nameof(message));
        }
        return [.. body];
    }

    /// <summary>Reads one message. Never throws for bad input: returns false with the reason instead.</summary>
    /// <param name="detail">For a person and the log: what was wrong (never the message's contents).</param>
    public static bool TryDecode(ReadOnlySpan<byte> data, out LinkMessage? message, out LinkError error, out string? detail)
    {
        message = null;
        detail = null;
        if (data.Length > MaxMessageBytes)
        {
            error = LinkError.TooLarge;
            detail = $"{data.Length} bytes; the limit is {MaxMessageBytes}.";
            return false;
        }
        if (data.IsEmpty)
        {
            error = LinkError.Malformed;
            detail = "An empty message.";
            return false;
        }

        var type = (LinkMessageType)data[0];
        var reader = new Reader(data[1..]);
        switch (type)
        {
            case LinkMessageType.Hello:
                if (!reader.U16(out var version))
                {
                    break;
                }
                if (version > Version)
                {
                    // A newer layout may follow; don't try to read it.
                    error = LinkError.NewerVersion;
                    detail = $"The other side speaks link version {version}; this program speaks {Version}. Update this program.";
                    return false;
                }
                if (reader.Text(out var bridgeVersion) && reader.Text(out var name) && reader.Text(out var radio))
                {
                    message = new HelloMessage(version, bridgeVersion, name, radio);
                }
                break;
            case LinkMessageType.Open:
                message = new OpenMessage();
                break;
            case LinkMessageType.Close:
                message = new CloseMessage();
                break;
            case LinkMessageType.RadioState:
                if (reader.Byte(out var state) && reader.Byte(out var reason) && reader.Text(out var stateDetail)
                    && Enum.IsDefined((LinkRadioState)state) && Enum.IsDefined((LinkCloseReason)reason))
                {
                    message = new RadioStateMessage((LinkRadioState)state, (LinkCloseReason)reason, stateDetail);
                }
                break;
            case LinkMessageType.Frame:
                // A time must be a real one (from 1970 to the year 9999); 0 means none.
                if (reader.I64(out var at) && at is >= 0 and <= MaxUnixMs)
                {
                    var payload = reader.Rest();
                    if (payload.Length is 0)
                    {
                        break;
                    }
                    if (payload.Length > MaxFrameBytes)
                    {
                        error = LinkError.TooLarge;
                        detail = $"A {payload.Length}-byte frame; the limit is {MaxFrameBytes}.";
                        return false;
                    }
                    message = new FrameMessage(payload.ToArray(), at == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(at));
                }
                break;
            case LinkMessageType.Refused:
                if (reader.Byte(out var command) && reader.Text(out var commandName))
                {
                    message = new RefusedMessage(command, commandName);
                }
                break;
            case LinkMessageType.Ping:
                if (reader.U64(out var pingId))
                {
                    message = new PingMessage(pingId);
                }
                break;
            case LinkMessageType.Pong:
                if (reader.U64(out var pongId))
                {
                    message = new PongMessage(pongId);
                }
                break;
            default:
                error = LinkError.UnknownType;
                detail = $"Unknown message type 0x{data[0]:X2}.";
                return false;
        }

        if (message is null || !reader.AtEnd)
        {
            message = null;
            error = LinkError.Malformed;
            detail = $"A {type} message that is cut short or has bytes left over ({data.Length} bytes).";
            return false;
        }
        error = LinkError.None;
        return true;
    }

    private static void AddU16(List<byte> b, ushort v)
    {
        Span<byte> s = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(s, v);
        b.AddRange(s);
    }

    private static void AddU64(List<byte> b, ulong v)
    {
        Span<byte> s = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(s, v);
        b.AddRange(s);
    }

    private static void AddI64(List<byte> b, long v)
    {
        Span<byte> s = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(s, v);
        b.AddRange(s);
    }

    private static void AddText(List<byte> b, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > MaxTextBytes)
        {
            throw new ArgumentException($"A link text is at most {MaxTextBytes} UTF-8 bytes, not {bytes.Length}.", nameof(text));
        }
        b.Add((byte)bytes.Length);
        b.AddRange(bytes);
    }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> _rest = data;

        public readonly bool AtEnd => _rest.IsEmpty;

        public bool Byte(out byte value)
        {
            value = Take(1, out var s) ? s[0] : (byte)0;
            return s.Length == 1;
        }

        public bool U16(out ushort value)
        {
            value = Take(2, out var s) ? BinaryPrimitives.ReadUInt16LittleEndian(s) : (ushort)0;
            return s.Length == 2;
        }

        public bool U64(out ulong value)
        {
            value = Take(8, out var s) ? BinaryPrimitives.ReadUInt64LittleEndian(s) : 0;
            return s.Length == 8;
        }

        public bool I64(out long value)
        {
            value = Take(8, out var s) ? BinaryPrimitives.ReadInt64LittleEndian(s) : 0;
            return s.Length == 8;
        }

        public bool Text(out string value)
        {
            value = "";
            if (!Byte(out var length) || !Take(length, out var s))
            {
                return false;
            }
            try
            {
                value = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(s);
                return true;
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }

        public ReadOnlySpan<byte> Rest()
        {
            var all = _rest;
            _rest = default;
            return all;
        }

        private bool Take(int count, out ReadOnlySpan<byte> taken)
        {
            if (_rest.Length < count)
            {
                taken = default;
                return false;
            }
            taken = _rest[..count];
            _rest = _rest[count..];
            return true;
        }
    }
}
