using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MeshCore.Protocol.Models;

/// <summary>A channel message read from a raw <see cref="PayloadType.GroupText"/> packet.</summary>
/// <param name="ChannelHash">The packet's channel hash (see <see cref="GroupText.ChannelHash"/>).</param>
/// <param name="SenderTimestamp">The sender's clock when it was sent.</param>
/// <param name="Flags">The flags byte: the text type in the top 6 bits (always plain here), the low 2 bits unused.</param>
/// <param name="Text">The text as the radio delivers it: <c>"&lt;sender name&gt;: &lt;message&gt;"</c>.</param>
public sealed record GroupTextMessage(byte ChannelHash, DateTimeOffset SenderTimestamp, byte Flags, string Text);

/// <summary>
/// Channel (group) encryption, as the firmware does it, so a raw packet can be matched exactly to the channel message it
/// carries. A <c>GRP_TXT</c> payload is <c>channel hash (1) · MAC (2) · AES-128-ECB data</c>
/// (<c>Mesh::createGroupDatagram</c>):
/// <list type="bullet">
/// <item>the channel hash is the first byte of SHA-256 of the secret (<c>BaseChatMesh::setChannel</c>);</item>
/// <item>the MAC is the first 2 bytes of HMAC-SHA256 over the encrypted data, keyed with the secret zero-padded to
/// 32 bytes (<c>Utils::encryptThenMAC</c>);</item>
/// <item>the data is AES-128-ECB with the secret's first 16 bytes, the last block zero-padded: timestamp (uint32 LE) ·
/// flags · <c>"name: text"</c> (<c>BaseChatMesh::sendGroupMessage</c>).</item>
/// </list>
/// </summary>
public static class GroupText
{
    /// <summary><c>CIPHER_MAC_SIZE</c> in <c>MeshCore.h</c>.</summary>
    public const int MacSize = 2;

    private const int BlockSize = 16;
    private const int HmacKeySize = 32; // PUB_KEY_SIZE: the secret field is 32 bytes, zero-padded
    private const int HeaderSize = 5;   // timestamp · flags

    /// <summary>
    /// The 1-byte hash that tells radios which channel a packet is for. Several channels can share a hash, so it only
    /// picks candidates; the MAC decides.
    /// </summary>
    /// <param name="secret">The channel secret: 16 bytes, or 32 (a 32-byte secret whose last 16 bytes are zero counts as 16).</param>
    /// <exception cref="ArgumentException">The secret isn't 16 or 32 bytes.</exception>
    public static byte ChannelHash(ReadOnlySpan<byte> secret)
    {
        var key = KeyBytes(secret);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(key, hash);
        return hash[0];
    }

    /// <summary>
    /// Reads <paramref name="payload"/> (a <see cref="RawPacket.Payload"/>) with the channel <paramref name="secret"/>.
    /// Fails, without throwing, when the hash or MAC doesn't match (another channel, or a damaged packet), or when the
    /// data isn't a text message the firmware would show.
    /// </summary>
    /// <exception cref="ArgumentException">The secret isn't 16 or 32 bytes.</exception>
    public static bool TryDecrypt(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> secret, out GroupTextMessage? message)
    {
        message = null;
        var key = KeyBytes(secret);
        if (payload.Length < 1 + MacSize + BlockSize || payload[0] != ChannelHash(key))
        {
            return false;
        }

        var mac = payload.Slice(1, MacSize);
        var cipher = payload[(1 + MacSize)..];
        if (cipher.Length % BlockSize != 0)
        {
            return false; // Utils::MACThenDecrypt rejects data that isn't whole blocks
        }

        Span<byte> expected = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(HmacKey(key), cipher, expected);
        if (!CryptographicOperations.FixedTimeEquals(expected[..MacSize], mac))
        {
            return false;
        }

        using var aes = Aes.Create();
        aes.Key = key[..BlockSize].ToArray();
        var data = aes.DecryptEcb(cipher, PaddingMode.None);

        var flags = data[4];
        if (flags >> 2 != 0)
        {
            return false; // onGroupDataRecv drops anything but plain text
        }

        var text = data.AsSpan(HeaderSize);
        var end = text.IndexOf((byte)0);
        message = new GroupTextMessage(
            payload[0],
            DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadUInt32LittleEndian(data)),
            flags,
            Encoding.UTF8.GetString(end < 0 ? text : text[..end]));
        return true;
    }

    /// <summary>
    /// Builds a <c>GRP_TXT</c> payload the way the firmware does, for the simulator. <paramref name="text"/> is the whole
    /// <c>"name: message"</c>; it isn't shortened here.
    /// </summary>
    /// <exception cref="ArgumentException">The secret isn't 16 or 32 bytes, or the result is larger than a packet payload.</exception>
    public static byte[] Encrypt(ReadOnlySpan<byte> secret, DateTimeOffset senderTimestamp, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var key = KeyBytes(secret);
        var body = Encoding.UTF8.GetBytes(text);
        // sendGroupMessage writes a NUL after the text; encrypt() zero-pads the last block.
        var plain = new byte[(HeaderSize + body.Length + BlockSize - 1) / BlockSize * BlockSize];
        BinaryPrimitives.WriteUInt32LittleEndian(plain, (uint)senderTimestamp.ToUnixTimeSeconds());
        body.CopyTo(plain, HeaderSize);
        if (1 + MacSize + plain.Length > RawPacket.MaxPayloadSize)
        {
            throw new ArgumentException($"The text is too long for one packet ({RawPacket.MaxPayloadSize} bytes).", nameof(text));
        }

        using var aes = Aes.Create();
        aes.Key = key[..BlockSize].ToArray();
        var cipher = aes.EncryptEcb(plain, PaddingMode.None);

        var payload = new byte[1 + MacSize + cipher.Length];
        payload[0] = ChannelHash(key);
        HMACSHA256.HashData(HmacKey(key), cipher).AsSpan(0, MacSize).CopyTo(payload.AsSpan(1));
        cipher.CopyTo(payload, 1 + MacSize);
        return payload;
    }

    /// <summary>The secret as the firmware hashes it: 16 bytes, or 32 when the second half isn't all zero.</summary>
    private static ReadOnlySpan<byte> KeyBytes(ReadOnlySpan<byte> secret)
    {
        if (secret.Length is not (16 or 32))
        {
            throw new ArgumentException($"A channel secret is 16 or 32 bytes, got {secret.Length}.", nameof(secret));
        }
        return secret.Length == 32 && !secret[16..].ContainsAnyExcept((byte)0) ? secret[..16] : secret;
    }

    private static byte[] HmacKey(ReadOnlySpan<byte> key)
    {
        var padded = new byte[HmacKeySize];
        key.CopyTo(padded);
        return padded;
    }
}
