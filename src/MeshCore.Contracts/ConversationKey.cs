// Shared between MeshCore.Api and MeshCore.Web (Phase 9, tasks S-01 and S-03): plain values, no I/O.

namespace MeshCore.Data;

/// <summary>Stable string ids for conversations: <c>c:3</c> for channel 3, <c>d:&lt;12 hex&gt;</c> for a contact.</summary>
public static class ConversationKey
{
    public static string Channel(byte index) => $"c:{index}";

    public static string Direct(string keyPrefix) => $"d:{keyPrefix}";

    public static string Of(MessageKind kind, byte? channelIndex, string? contactKeyPrefix) =>
        kind == MessageKind.Channel ? Channel(channelIndex ?? 0) : Direct(contactKeyPrefix ?? "");

    /// <summary>Parses a key back into its parts; false if it isn't one of ours.</summary>
    public static bool TryParse(string? key, out MessageKind kind, out string? contactKeyPrefix, out byte? channelIndex)
    {
        kind = default;
        contactKeyPrefix = null;
        channelIndex = null;
        if (key is null || key.Length < 3 || key[1] != ':')
        {
            return false;
        }
        var value = key[2..];
        switch (key[0])
        {
            case 'c' when byte.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var idx):
                kind = MessageKind.Channel;
                channelIndex = idx;
                return true;
            case 'd' when value.Length == 12 && value.All(Uri.IsHexDigit):
                kind = MessageKind.Direct;
                contactKeyPrefix = value.ToLowerInvariant();
                return true;
            default:
                return false;
        }
    }
}
