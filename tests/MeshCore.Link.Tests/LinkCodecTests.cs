namespace MeshCore.Link.Tests;

/// <summary>B-02: the bridge ↔ API link messages, their layout, and what's refused.</summary>
public class LinkCodecTests
{
    public static TheoryData<LinkMessage> EveryMessage => new()
    {
        new HelloMessage(LinkCodec.Version, "2.2.0", "Garage bridge", "192.168.1.212:5000"),
        new HelloMessage(LinkCodec.Version, "", "", ""),
        new HelloMessage(LinkCodec.Version, "2.2.0", "Brücke Öst 🛰", "COM11"),
        new OpenMessage(),
        new CloseMessage(),
        new RadioStateMessage(LinkRadioState.Opened),
        new RadioStateMessage(LinkRadioState.Closed, LinkCloseReason.TakenOver, "Another client connected."),
        new RadioStateMessage(LinkRadioState.Closed, LinkCloseReason.Refused, "Connection refused"),
        new FrameMessage(new byte[] { 0x16, 0x03 }),
        new FrameMessage(Enumerable.Range(0, 176).Select(i => (byte)i).ToArray(), DateTimeOffset.FromUnixTimeMilliseconds(1_765_000_000_123)),
        new FrameMessage(new byte[LinkCodec.MaxFrameBytes], DateTimeOffset.FromUnixTimeMilliseconds(1)),
        new RefusedMessage(51, "FactoryReset"),
        new PingMessage(0),
        new PingMessage(ulong.MaxValue),
        new PongMessage(42),
    };

    [Theory]
    [MemberData(nameof(EveryMessage))]
    public void Every_message_survives_a_round_trip(LinkMessage message)
    {
        var bytes = LinkCodec.Encode(message);

        Assert.True(LinkCodec.TryDecode(bytes, out var read, out var error, out var detail), detail);
        Assert.Equal(LinkError.None, error);
        Assert.Equal(message, read);
        Assert.Equal((byte)message.Type, bytes[0]);
        Assert.True(bytes.Length <= LinkCodec.MaxMessageBytes);
    }

    [Fact]
    public void Every_type_is_covered_by_the_round_trip()
    {
        var covered = EveryMessage.Cast<object[]>().Select(row => ((LinkMessage)row[0]).Type).ToHashSet();

        Assert.Equal(Enum.GetValues<LinkMessageType>().ToHashSet(), covered);
    }

    [Fact]
    public void The_layout_is_fixed()
    {
        // Pinned bytes: a change here breaks bridges and APIs of the other version, so it needs a new link version.
        Assert.Equal(
            new byte[] { 0x01, 0x01, 0x00, 0x03, (byte)'2', (byte)'.', (byte)'2', 0x01, (byte)'B', 0x04, (byte)'C', (byte)'O', (byte)'M', (byte)'3' },
            LinkCodec.Encode(new HelloMessage(1, "2.2", "B", "COM3")));
        Assert.Equal(
            new byte[] { 0x05, 0x7B, 0, 0, 0, 0, 0, 0, 0, 0xAA, 0xBB },
            LinkCodec.Encode(new FrameMessage(new byte[] { 0xAA, 0xBB }, DateTimeOffset.FromUnixTimeMilliseconds(123))));
        Assert.Equal(new byte[] { 0x05, 0, 0, 0, 0, 0, 0, 0, 0, 0x01 }, LinkCodec.Encode(new FrameMessage(new byte[] { 0x01 })));
        Assert.Equal(new byte[] { 0x06, 51, 0x02, (byte)'F', (byte)'R' }, LinkCodec.Encode(new RefusedMessage(51, "FR")));
        Assert.Equal(new byte[] { 0x07, 1, 0, 0, 0, 0, 0, 0, 0 }, LinkCodec.Encode(new PingMessage(1)));
        Assert.Equal(new byte[] { 0x04, 2, 3, 0 }, LinkCodec.Encode(new RadioStateMessage(LinkRadioState.Closed, LinkCloseReason.TakenOver)));
        Assert.Equal(new byte[] { 0x02 }, LinkCodec.Encode(new OpenMessage()));
    }

    [Theory]
    [InlineData(new byte[] { 0x00 })]
    [InlineData(new byte[] { 0x09 })]
    [InlineData(new byte[] { 0xFF, 1, 2, 3 })]
    public void An_unknown_type_is_refused(byte[] data)
    {
        Assert.False(LinkCodec.TryDecode(data, out var message, out var error, out var detail));
        Assert.Null(message);
        Assert.Equal(LinkError.UnknownType, error);
        Assert.Contains($"0x{data[0]:X2}", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_newer_link_version_is_refused_without_reading_further()
    {
        // Version 2, followed by bytes this version couldn't make sense of.
        byte[] data = [0x01, 0x02, 0x00, 0xDE, 0xAD, 0xBE, 0xEF];

        Assert.False(LinkCodec.TryDecode(data, out var message, out var error, out var detail));
        Assert.Null(message);
        Assert.Equal(LinkError.NewerVersion, error);
        Assert.Contains("link version 2", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void An_older_link_version_is_read()
    {
        var data = LinkCodec.Encode(new HelloMessage(0, "0.9", "Old", "COM1"));

        Assert.True(LinkCodec.TryDecode(data, out var message, out _, out _));
        Assert.Equal(0, ((HelloMessage)message!).LinkVersion);
    }

    [Theory]
    [InlineData(new byte[0])]                                   // nothing
    [InlineData(new byte[] { 0x01, 0x01 })]                     // hello cut inside the version
    [InlineData(new byte[] { 0x01, 0x01, 0x00, 0x05, 0x41 })]   // a text shorter than its length
    [InlineData(new byte[] { 0x01, 0x01, 0x00, 0x00, 0x00 })]   // hello without its last text
    [InlineData(new byte[] { 0x02, 0x00 })]                     // open with a byte left over
    [InlineData(new byte[] { 0x04, 0x03, 0x00, 0x00 })]         // an unknown radio state
    [InlineData(new byte[] { 0x04, 0x02, 0x09, 0x00 })]         // an unknown close reason
    [InlineData(new byte[] { 0x05, 0, 0, 0, 0, 0, 0, 0, 0 })]   // a frame with no payload
    [InlineData(new byte[] { 0x05, 0, 0, 0 })]                  // a frame cut inside its time
    [InlineData(new byte[] { 0x05, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x7F, 0x01 })] // a time after the year 9999
    [InlineData(new byte[] { 0x05, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01 })] // a time before 1970
    [InlineData(new byte[] { 0x06, 0x33, 0x02, 0xC3, 0x28 })]   // a name that isn't UTF-8
    [InlineData(new byte[] { 0x07, 1, 2, 3 })]                  // a ping cut short
    [InlineData(new byte[] { 0x08, 1, 0, 0, 0, 0, 0, 0, 0, 9 })] // a pong with a byte left over
    public void Malformed_messages_are_refused_without_throwing(byte[] data)
    {
        Assert.False(LinkCodec.TryDecode(data, out var message, out var error, out var detail));
        Assert.Null(message);
        Assert.Equal(LinkError.Malformed, error);
        Assert.False(string.IsNullOrEmpty(detail));
    }

    [Fact]
    public void Oversized_messages_and_frames_are_refused()
    {
        var huge = new byte[LinkCodec.MaxMessageBytes + 1];
        huge[0] = (byte)LinkMessageType.Frame;

        Assert.False(LinkCodec.TryDecode(huge, out _, out var error, out _));
        Assert.Equal(LinkError.TooLarge, error);
        Assert.Throws<ArgumentException>(() => LinkCodec.Encode(new FrameMessage(new byte[LinkCodec.MaxFrameBytes + 1])));
        Assert.Throws<ArgumentException>(() => LinkCodec.Encode(new FrameMessage(ReadOnlyMemory<byte>.Empty)));
        Assert.Throws<ArgumentException>(() => LinkCodec.Encode(new HelloMessage(1, new string('x', 256), "", "")));
    }

    [Fact]
    public void Random_bytes_never_throw()
    {
        var random = new Random(1234);
        for (var i = 0; i < 20_000; i++)
        {
            var data = new byte[random.Next(0, 40)];
            random.NextBytes(data);
            if (data.Length > 0)
            {
                data[0] = (byte)random.Next(0, 10); // mostly known types, so the bodies get exercised
            }
            var ok = LinkCodec.TryDecode(data, out var message, out var error, out _);
            Assert.Equal(ok, message is not null);
            Assert.Equal(ok, error == LinkError.None);
            if (ok)
            {
                Assert.Equal(data, LinkCodec.Encode(message!)); // anything read encodes back to the same bytes
            }
        }
    }
}
