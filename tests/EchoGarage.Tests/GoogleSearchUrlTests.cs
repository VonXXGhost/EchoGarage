using EchoGarage.Core.Services;

namespace EchoGarage.Tests;

public sealed class GoogleSearchUrlTests
{
    [Fact]
    public void NormalizeKeyword_ReplacesHyphensWithSpaces()
    {
        Assert.Equal("Various Artists Demo Album", GoogleSearchUrl.NormalizeKeyword("Various-Artists Demo-Album"));
    }

    [Fact]
    public void NormalizeKeyword_CollapsesWhitespaceLeftByHyphens()
    {
        Assert.Equal("Demo Album A", GoogleSearchUrl.NormalizeKeyword("  Demo - Album  A "));
    }

    [Fact]
    public void NormalizeKeyword_HandlesFullWidthAndUnicodeHyphens()
    {
        // 全角连字符 / Unicode 连字符都按连字符处理。
        Assert.Equal("Demo Album B", GoogleSearchUrl.NormalizeKeyword("Demo－Album\u2010B"));
    }

    [Fact]
    public void NormalizeKeyword_KeepsJapaneseLongVowelMarkAndDashes()
    {
        // 「ー」是日语长音符，不是连字符；破折号（— –）也不会触发 Google 排除语法。
        Assert.Equal("ディズニープリンセス — ベスト", GoogleSearchUrl.NormalizeKeyword("ディズニープリンセス — ベスト"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-")]
    [InlineData(" - - ")]
    public void NormalizeKeyword_ReturnsEmptyWhenNothingSearchable(string? keyword)
    {
        Assert.Equal(string.Empty, GoogleSearchUrl.NormalizeKeyword(keyword));
        Assert.Equal(string.Empty, GoogleSearchUrl.Build(keyword));
    }

    [Fact]
    public void Build_ProducesEscapedGoogleSearchUrl()
    {
        var url = GoogleSearchUrl.Build("Demo-Artist ラブパレット！");

        Assert.StartsWith("https://www.google.com/search?q=", url, StringComparison.Ordinal);
        Assert.DoesNotContain(' ', url);
        Assert.DoesNotContain("%2D", url, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Uri.EscapeDataString("Demo Artist ラブパレット！"), url);
    }
}
