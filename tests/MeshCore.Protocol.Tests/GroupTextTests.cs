using System.Security.Cryptography;
using System.Text;
using MeshCore.Protocol.Frames;
using MeshCore.Protocol.Models;
using static MeshCore.Protocol.Tests.Wire;

namespace MeshCore.Protocol.Tests;

/// <summary>
/// Channel decryption. The packets are made here by following the firmware step by step, not with the library:
/// <c>BaseChatMesh::sendGroupMessage</c> (timestamp · flags · <c>"name: text"</c> · NUL), <c>Utils::encrypt</c>
/// (AES-128 per block, last block zero-padded), <c>Utils::encryptThenMAC</c> (HMAC-SHA256 keyed with the 32-byte secret
/// field, first 2 bytes, in front) and <c>Mesh::createGroupDatagram</c> (channel hash in front).
/// </summary>
public class GroupTextTests
{
    /// <summary>The well-known Public channel secret, the same on every MeshCore radio.</summary>
    private static readonly byte[] PublicSecret = Hex("8b3387e9c5cdea6ac9e5edbaa115cd72");

    private static readonly byte[] OtherSecret = Hex("00112233445566778899aabbccddeeff");

    /// <summary>A GRP_TXT payload, built the firmware's way.</summary>
    private static byte[] FirmwarePayload(byte[] secret16, uint timestamp, string text, byte flags = 0)
    {
        var plain = Concat(U32(timestamp), B(flags), Encoding.UTF8.GetBytes(text), B(0));
        var padded = new byte[(plain.Length + 15) / 16 * 16];
        plain.CopyTo(padded, 0);

        var cipher = new byte[padded.Length];
        using (var aes = Aes.Create())
        {
            aes.Key = secret16;
            for (var i = 0; i < padded.Length; i += 16)
            {
                aes.EncryptEcb(padded.AsSpan(i, 16), cipher.AsSpan(i, 16), PaddingMode.None);
            }
        }

        var secretField = new byte[32]; // GroupChannel.secret is PUB_KEY_SIZE bytes
        secret16.CopyTo(secretField, 0);
        var mac = HMACSHA256.HashData(secretField, cipher)[..2];
        var hash = SHA256.HashData(secret16)[0];
        return Concat(B(hash), mac, cipher);
    }

    [Fact]
    public void The_public_channel_hash_is_0x11()
    {
        // The first byte of SHA-256 of the secret, worked out separately (Python's hashlib).
        Assert.Equal(0x11, GroupText.ChannelHash(PublicSecret));
    }

    [Fact]
    public void A_32_byte_secret_with_an_empty_second_half_hashes_like_16_bytes()
    {
        Assert.Equal(GroupText.ChannelHash(PublicSecret), GroupText.ChannelHash(Concat(PublicSecret, new byte[16])));
        var full = Concat(PublicSecret, Repeat(7, 16));
        Assert.Equal(SHA256.HashData(full)[0], GroupText.ChannelHash(full));
    }

    [Fact]
    public void A_firmware_packet_decrypts_to_its_message()
    {
        var payload = FirmwarePayload(PublicSecret, Time, "Hilltop: Hej från toppen 🏔️");

        Assert.True(GroupText.TryDecrypt(payload, PublicSecret, out var message));
        Assert.Equal(0x11, message!.ChannelHash);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(Time), message.SenderTimestamp);
        Assert.Equal(0, message.Flags);
        Assert.Equal("Hilltop: Hej från toppen 🏔️", message.Text);
    }

    [Fact]
    public void A_text_that_fills_its_last_block_exactly()
    {
        // 5 header bytes + 26 text bytes + NUL = 32: two whole blocks, no padding.
        var text = "Bob: abcdefghijklmnopqrstu";
        Assert.Equal(26, text.Length);

        Assert.True(GroupText.TryDecrypt(FirmwarePayload(PublicSecret, Time, text), PublicSecret, out var message));
        Assert.Equal(text, message!.Text);
    }

    [Fact]
    public void The_low_two_flag_bits_are_kept_and_still_plain_text()
    {
        Assert.True(GroupText.TryDecrypt(FirmwarePayload(PublicSecret, Time, "A: hi", flags: 0x01), PublicSecret, out var message));
        Assert.Equal(1, message!.Flags);
    }

    [Fact]
    public void A_wrong_mac_is_rejected()
    {
        var payload = FirmwarePayload(PublicSecret, Time, "A: hi");
        payload[1] ^= 0x01;

        Assert.False(GroupText.TryDecrypt(payload, PublicSecret, out var message));
        Assert.Null(message);
    }

    [Fact]
    public void Changed_data_is_rejected_by_the_mac()
    {
        var payload = FirmwarePayload(PublicSecret, Time, "A: hi");
        payload[^1] ^= 0x80;

        Assert.False(GroupText.TryDecrypt(payload, PublicSecret, out _));
    }

    [Fact]
    public void Another_channels_packet_is_rejected()
    {
        Assert.False(GroupText.TryDecrypt(FirmwarePayload(OtherSecret, Time, "A: hi"), PublicSecret, out _));
    }

    [Fact]
    public void A_matching_hash_with_the_wrong_secret_is_rejected_by_the_mac()
    {
        // Channels share hashes often (one byte); find another secret with the Public channel's hash.
        var other = new byte[16];
        for (var i = 0; ; i++)
        {
            BitConverter.TryWriteBytes(other, i);
            if (GroupText.ChannelHash(other) == 0x11 && !other.SequenceEqual(PublicSecret))
            {
                break;
            }
        }

        Assert.False(GroupText.TryDecrypt(FirmwarePayload(other, Time, "A: hi"), PublicSecret, out _));
    }

    [Fact]
    public void A_non_plain_text_type_is_rejected()
    {
        // Flags 0x08: text type 2 (signed), which onGroupDataRecv drops for channels.
        Assert.False(GroupText.TryDecrypt(FirmwarePayload(PublicSecret, Time, "A: hi", flags: 0x08), PublicSecret, out _));
    }

    [Theory]
    [InlineData(0)]   // empty
    [InlineData(3)]   // hash and MAC only
    [InlineData(18)]  // hash, MAC and a part block
    public void A_short_or_part_block_payload_is_rejected(int length)
    {
        var payload = FirmwarePayload(PublicSecret, Time, "A: hi")[..length];

        Assert.False(GroupText.TryDecrypt(payload, PublicSecret, out _));
    }

    [Fact]
    public void The_library_encrypts_the_way_the_firmware_does()
    {
        var text = "RickardP-PC: test 123 åäö";

        Assert.Equal(FirmwarePayload(PublicSecret, Time, text), GroupText.Encrypt(PublicSecret, DateTimeOffset.FromUnixTimeSeconds(Time), text));
    }

    [Fact]
    public void A_text_too_long_for_a_packet_is_refused()
    {
        Assert.Throws<ArgumentException>(() => GroupText.Encrypt(PublicSecret, DateTimeOffset.UnixEpoch, new string('x', 200)));
    }

    [Fact]
    public void A_secret_of_the_wrong_size_is_refused()
    {
        Assert.Throws<ArgumentException>(() => GroupText.ChannelHash(new byte[15]));
        Assert.Throws<ArgumentException>(() => GroupText.TryDecrypt(new byte[19], new byte[20], out _));
    }

    [Fact]
    public void A_heard_channel_packet_reads_all_the_way_from_the_0x88_frame()
    {
        var payload = FirmwarePayload(PublicSecret, Time, "Hilltop: hello");
        var frame = Concat(B(0x88, 24, unchecked((byte)-97)), B(0x15, 0x02), Hex("A1B2"), payload); // flood, GRP_TXT, 2 hops

        var push = Assert.IsType<RxLogDataPush>(FrameParser.Parse(frame));
        var packet = push.Packet!;
        Assert.Equal(PayloadType.GroupText, packet.PayloadType);
        Assert.True(GroupText.TryDecrypt(packet.Payload, PublicSecret, out var message));
        Assert.Equal("Hilltop: hello", message!.Text);
        Assert.Equal(["a1", "b2"], packet.HopHashes);
    }
}
