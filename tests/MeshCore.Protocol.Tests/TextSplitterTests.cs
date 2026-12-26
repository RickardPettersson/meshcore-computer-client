using MeshCore.Protocol.Binary;

namespace MeshCore.Protocol.Tests;

public class TextSplitterTests
{
    [Fact]
    public void Text_that_fits_is_one_part_as_it_is()
    {
        Assert.Equal([" hello  mesh "], TextSplitter.Split(" hello  mesh ", 160));
        Assert.Equal([new string('x', 160)], TextSplitter.Split(new string('x', 160), 160));
    }

    [Fact]
    public void Long_text_breaks_at_the_last_space_that_fits()
    {
        var parts = TextSplitter.Split("the quick brown fox jumps over the lazy dog", 16);

        Assert.Equal(["the quick brown", "fox jumps over", "the lazy dog"], parts);
    }

    [Fact]
    public void No_word_is_cut_and_nothing_is_lost()
    {
        var words = Enumerable.Range(1, 120).Select(i => i % 7 == 0 ? $"word{i}!" : $"w{i}").ToArray();
        var text = string.Join(' ', words);

        var parts = TextSplitter.Split(text, 154);

        Assert.True(parts.Count > 1);
        Assert.All(parts, p => Assert.InRange(Utf8.ByteCount(p), 1, 154));
        Assert.Equal(words, parts.SelectMany(p => p.Split(' ')));
        // Each part is as full as it can be: the next part's first word wouldn't have fitted.
        for (var i = 0; i < parts.Count - 1; i++)
        {
            Assert.True(Utf8.ByteCount(parts[i] + " " + parts[i + 1].Split(' ')[0]) > 154);
        }
    }

    [Fact]
    public void Line_breaks_count_as_places_to_split_and_are_kept_inside_a_part()
    {
        var parts = TextSplitter.Split("first line\nsecond line\nthird", 22);

        Assert.Equal(["first line\nsecond line", "third"], parts);
    }

    [Fact]
    public void A_word_longer_than_a_message_is_cut_where_it_must()
    {
        var link = "https://example.com/" + new string('a', 30);

        var parts = TextSplitter.Split("see " + link + " ok", 20);

        Assert.Equal(["see", link[..20], link[20..40], link[40..] + " ok"], parts);
    }

    [Fact]
    public void Multi_byte_characters_are_never_cut_in_half()
    {
        var text = string.Concat(Enumerable.Repeat("åäö😀👍🏽", 20)); // 2-byte letters, a 4-byte emoji, an emoji with a skin tone

        var parts = TextSplitter.Split(text, 25);

        Assert.All(parts, p => Assert.InRange(Utf8.ByteCount(p), 1, 25));
        Assert.All(parts, p => Assert.False(char.IsHighSurrogate(p[^1]), "a part ends in half an emoji"));
        Assert.All(parts, p => Assert.False(p.StartsWith("🏽", StringComparison.Ordinal), "a skin tone was split from its emoji"));
        Assert.Equal(text, string.Concat(parts));
    }

    [Fact]
    public void Spaces_around_the_breaks_are_dropped()
    {
        Assert.Equal(["aaaa", "bbbb"], TextSplitter.Split("  aaaa     bbbb  ", 6));
    }
}
