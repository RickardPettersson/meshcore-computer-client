using System.Globalization;
using System.Text;

namespace MeshCore.Protocol.Binary;

/// <summary>
/// Splits text that's too long for one mesh message into several, each at most a given number of UTF-8 bytes. It breaks at
/// the last space or line break that fits, so no word is cut in two. Only a single word longer than a whole message (a long
/// link) is cut where it must, between characters. The chat page's counter (<c>site.js</c>) counts parts the same way.
/// </summary>
public static class TextSplitter
{
    /// <summary>The most messages one text is sent as: a limit on airtime, not on the protocol.</summary>
    public const int MaxParts = 10;

    /// <summary>
    /// The parts to send, in order. Text that fits is returned as it is, in one part. Otherwise the whitespace at each break
    /// is dropped and the parts are trimmed.
    /// </summary>
    /// <param name="maxBytes">The byte budget of one message, at least 4 (one character can take 4 bytes).</param>
    public static IReadOnlyList<string> Split(string text, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 4);
        if (Utf8.ByteCount(text) <= maxBytes)
        {
            return [text];
        }

        var parts = new List<string>();
        var rest = text.Trim();
        while (Utf8.ByteCount(rest) > maxBytes)
        {
            var fit = FittingLength(rest, maxBytes); // rest[fit] exists: the whole of rest doesn't fit
            var cut = LastBreak(rest, fit);
            parts.Add(cut > 0 ? rest[..cut].TrimEnd() : rest[..fit]);
            rest = rest[(cut > 0 ? cut : fit)..].TrimStart();
        }
        if (rest.Length > 0)
        {
            parts.Add(rest);
        }
        return parts;
    }

    /// <summary>How many UTF-16 characters of <paramref name="text"/> fit in <paramref name="maxBytes"/>, cutting only between
    /// whole characters (an emoji with its modifiers stays together; failing that, between code points).</summary>
    private static int FittingLength(string text, int maxBytes)
    {
        var length = 0;
        var used = 0;
        while (length < text.Length)
        {
            var element = StringInfo.GetNextTextElementLength(text, length);
            var bytes = Encoding.UTF8.GetByteCount(text.AsSpan(length, element));
            if (used + bytes > maxBytes)
            {
                break;
            }
            used += bytes;
            length += element;
        }
        if (length > 0)
        {
            return length;
        }

        // One "character" larger than a whole message (a long run of combining marks): cut between code points.
        foreach (var rune in text.EnumerateRunes())
        {
            if (used + rune.Utf8SequenceLength > maxBytes)
            {
                break;
            }
            used += rune.Utf8SequenceLength;
            length += rune.Utf16SequenceLength;
        }
        return length;
    }

    /// <summary>The position of the last whitespace at or before <paramref name="fit"/>, after the first character; 0 if none.</summary>
    private static int LastBreak(string text, int fit)
    {
        for (var i = fit; i > 0; i--)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return i;
            }
        }
        return 0;
    }
}
