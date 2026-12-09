using EchoGarage.Core.Models;

namespace EchoGarage.Tests;

public sealed class TagGenreTextTests
{
    [Fact]
    public void Split_HandlesCommaSemicolonAndFullWidthComma()
    {
        Assert.Equal(
            ["Hardcore", "Future Bass", "dnb", "House"],
            TagGenreText.Split("Hardcore, Future Bass，dnb;House"));
    }

    [Fact]
    public void Split_EmptyOrWhitespace_ReturnsEmpty()
    {
        Assert.Empty(TagGenreText.Split(null));
        Assert.Empty(TagGenreText.Split("   "));
        Assert.Empty(TagGenreText.Split(" , ; ， "));
    }

    [Fact]
    public void Join_UsesCommaSpace_AndDeduplicates()
    {
        Assert.Equal(
            "Hardcore, Future Bass, dnb",
            TagGenreText.Join([" Hardcore ", "Future  Bass", "", "HARDCORE", "dnb"]));
        Assert.Equal(string.Empty, TagGenreText.Join(null));
    }

    [Fact]
    public void DefaultCase_UppercasesFirstLetterOfEachWord_ButKeepsRest()
    {
        Assert.Equal("Hardcore", TagGenreText.DefaultCase("hardcore"));
        Assert.Equal("Future Bass", TagGenreText.DefaultCase("future bass"));
        Assert.Equal("Future Bass", TagGenreText.DefaultCase("Future Bass"));
        Assert.Equal("UK Garage", TagGenreText.DefaultCase("UK Garage"));
        Assert.Equal("Demo 01", TagGenreText.DefaultCase("demo 01"));
        Assert.Equal(string.Empty, TagGenreText.DefaultCase(null));
    }

    [Fact]
    public void NormalizeEntries_DedupesTrimsAndCapsLength()
    {
        var entries = TagGenreText.NormalizeEntries(
            ["  Hardcore  ", "hardcore", "future   bass", "", null, new string('x', 100)]);

        Assert.Equal(3, entries.Count);
        Assert.Equal("Hardcore", entries[0]);
        Assert.Equal("future bass", entries[1]);
        Assert.Equal(TagGenreText.MaxEntryLength, entries[2].Length);
    }

    [Fact]
    public void NormalizeEntries_RespectsMaximumCount()
    {
        var entries = TagGenreText.NormalizeEntries(
            Enumerable.Range(0, TagGenreText.MaxEntries + 20).Select(i => $"Genre {i}"));

        Assert.Equal(TagGenreText.MaxEntries, entries.Count);
    }

    [Fact]
    public void TryGetTokenAt_ReturnsSegmentUnderCaret()
    {
        const string text = "Hardcore, Future Bass, dnb";

        Assert.True(TagGenreText.TryGetTokenAt(text, 0, out var first));
        Assert.Equal("Hardcore", first.Value);

        Assert.True(TagGenreText.TryGetTokenAt(text, text.IndexOf("Future", StringComparison.Ordinal) + 3, out var middle));
        Assert.Equal("Future Bass", middle.Value);
        Assert.Equal(10, middle.Start);
        Assert.Equal(11, middle.Length);

        Assert.True(TagGenreText.TryGetTokenAt(text, text.Length, out var last));
        Assert.Equal("dnb", last.Value);
    }

    [Fact]
    public void TryGetTokenAt_AfterSeparator_ReturnsEmptyToken()
    {
        Assert.True(TagGenreText.TryGetTokenAt("Hardcore, ", 10, out var token));
        Assert.Equal(string.Empty, token.Value);

        Assert.True(TagGenreText.TryGetTokenAt(string.Empty, 0, out var empty));
        Assert.Equal(string.Empty, empty.Value);
    }

    [Fact]
    public void ReplaceToken_ReplacesOnlyCurrentSegment_AndKeepsSeparatorStyle()
    {
        const string text = "Hardcore, Fut, dnb";
        var caret = text.IndexOf("Fut", StringComparison.Ordinal) + 3;

        var updated = TagGenreText.ReplaceToken(text, caret, "Future Bass", out var newCaret);

        Assert.Equal("Hardcore, Future Bass, dnb", updated);
        Assert.Equal(21, newCaret);
    }

    [Fact]
    public void ReplaceToken_LastSegment_AndDeduplicatesCaseInsensitively()
    {
        Assert.Equal(
            "House",
            TagGenreText.ReplaceToken("House, Hou", 10, "house", out var caret));
        Assert.Equal(5, caret);
    }

    [Fact]
    public void ReplaceToken_EmptyText_UsesValue()
    {
        Assert.Equal(
            "Future Bass",
            TagGenreText.ReplaceToken(string.Empty, 0, "Future Bass", out var caret));
        Assert.Equal(11, caret);
    }

    [Fact]
    public void ReplaceToken_LegacySeparator_NormalizesToCommaSpace()
    {
        Assert.Equal(
            "Hardcore, Future Bass",
            TagGenreText.ReplaceToken("Hardcore,Fut", 12, "Future Bass", out var caret));
        Assert.Equal(21, caret);
    }

    [Fact]
    public void ReplaceToken_CaretOnSeparator_ReplacesPreviousSegment()
    {
        Assert.Equal(
            "Future Bass, Fut",
            TagGenreText.ReplaceToken("Hardcore, Fut", 8, "Future Bass", out var caret));
        Assert.Equal(11, caret);
    }
}
