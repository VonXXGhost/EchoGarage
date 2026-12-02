using EchoGarage.Infrastructure.Library;

namespace EchoGarage.Tests;

public sealed class FileWatcherTests
{
    [Theory]
    [InlineData(@"D:\Music\Album\01 - Track.echogarage-a1b2c3d4e5f6.flac", true)]
    [InlineData(@"D:\Music\song.ECHOGARAGE-1234.mp3", true)]
    [InlineData(@"01.echogarage-tmp.wav", true)]
    [InlineData(@"D:\Music\Album\01 - Track.flac", false)]
    [InlineData(@"D:\Music\.echogarage\01 - Track.mp3", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsInternalTempFile_DetectsAdr020AtomicReplacementTempFiles(string? path, bool expected)
    {
        Assert.Equal(expected, LibraryFileWatcher.IsInternalTempFile(path));
    }
}
