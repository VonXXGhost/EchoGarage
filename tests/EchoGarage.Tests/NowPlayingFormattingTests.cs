using EchoGarage.App.ViewModels;

namespace EchoGarage.Tests;

public sealed class NowPlayingFormattingTests
{
    [Fact]
    public void FormatArtistAlbum_BothPresent_JoinsWithMiddleDotAndTrims()
    {
        Assert.Equal(
            "Demo Artist · Demo Album",
            TrackRowViewModel.FormatArtistAlbum("  Demo Artist ", " Demo Album  "));
    }

    [Theory]
    [InlineData("Demo Artist", null, "Demo Artist")]
    [InlineData("Demo Artist", "", "Demo Artist")]
    [InlineData("Demo Artist", "   ", "Demo Artist")]
    [InlineData(null, "Demo Album", "Demo Album")]
    [InlineData("", "Demo Album", "Demo Album")]
    [InlineData("   ", "Demo Album", "Demo Album")]
    [InlineData(null, null, "")]
    [InlineData("", "", "")]
    [InlineData("   ", "\t", "")]
    public void FormatArtistAlbum_MissingParts_OmitsSeparator(
        string? artist,
        string? album,
        string expected)
    {
        Assert.Equal(expected, TrackRowViewModel.FormatArtistAlbum(artist, album));
    }

    [Fact]
    public void JoinNonEmpty_BothPresent_JoinsWithSeparatorAndTrims()
    {
        Assert.Equal(
            "Demo Artist  ·  Demo Album",
            MainViewModel.JoinNonEmpty("  ·  ", " Demo Artist ", " Demo Album "));
    }

    [Theory]
    [InlineData("Demo Artist", null, "Demo Artist")]
    [InlineData("Demo Artist", "", "Demo Artist")]
    [InlineData("Demo Artist", "   ", "Demo Artist")]
    [InlineData(null, "Demo Album", "Demo Album")]
    [InlineData("", "Demo Album", "Demo Album")]
    [InlineData("   ", "Demo Album", "Demo Album")]
    [InlineData(null, null, "")]
    [InlineData("", "   ", "")]
    public void JoinNonEmpty_MissingParts_NeverLeavesStraySeparator(
        string? first,
        string? second,
        string expected)
    {
        Assert.Equal(expected, MainViewModel.JoinNonEmpty("  ·  ", first, second));
    }

    [Fact]
    public void JoinNonEmpty_NoParts_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, MainViewModel.JoinNonEmpty("  ·  "));
    }
}
