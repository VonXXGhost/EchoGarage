using System.Text;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.Tests;

public sealed class M3u8PlaylistSerializerTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    [Fact]
    public void Serialize_WritesExtM3uAndRelativePathsWhenBaseProvided()
    {
        var baseDir = _workspace.Combine("playlists");
        var track1 = new Track
        {
            Path = _workspace.Combine("playlists", "Sub", "Demo Track 01.flac"),
            Title = "Demo Track 01",
            Artist = "Demo Artist",
            DurationMs = 123400
        };
        var track2 = new Track
        {
            Path = _workspace.Combine("other", "Demo Track 02.mp3"),
            Title = "Demo Track 02",
            DurationMs = 0
        };

        var m3u8 = M3u8PlaylistSerializer.Serialize([track1, track2], baseDir);

        Assert.StartsWith("#EXTM3U", m3u8);
        Assert.Contains("#EXTINF:123,Demo Artist - Demo Track 01", m3u8);
        Assert.Contains(Path.Combine("Sub", "Demo Track 01.flac"), m3u8);
        Assert.Contains("#EXTINF:-1,Demo Track 02", m3u8);
        Assert.Contains(Path.Combine("..", "other", "Demo Track 02.mp3"), m3u8);
    }

    [Fact]
    public void Parse_HandlesCommentsBlankLinesFileUrisRelativePathsAndDeduplicates()
    {
        var baseDir = _workspace.Combine("lists");
        var absPath = _workspace.Combine("media", "Demo Track 03.wav");
        var fileUri = new Uri(absPath).AbsoluteUri;
        var content = $"""
            #EXTM3U
            # comment line

            #EXTINF:180,Demo Artist - Demo Track 01
            Sub/Demo Track 01.flac
            SUB\demo track 01.flac
            #EXTINF:200,Demo Track 03
            {fileUri}
            {absPath}
            """;

        var parsed = M3u8PlaylistSerializer.Parse(content, baseDir);

        Assert.Equal(2, parsed.Count);
        Assert.Equal(_workspace.Combine("lists", "Sub", "Demo Track 01.flac"), parsed[0]);
        Assert.Equal(absPath, parsed[1]);
    }

    [Fact]
    public void WriteFileAndReadFile_UsesUtf8WithoutBomAndRoundTrips()
    {
        var playlistPath = _workspace.Combine("exports", "Demo List.m3u8");
        var trackA = new Track
        {
            Path = _workspace.Combine("exports", "Music", "Demo Track 01.flac"),
            Title = "演示曲目 01",
            Artist = "Demo Artist",
            DurationMs = 60000
        };
        var trackB = new Track
        {
            Path = _workspace.Combine("Music", "Demo Track 02.wav"),
            Title = "Demo Track 02",
            Artist = "Demo Artist",
            DurationMs = 95000
        };

        M3u8PlaylistSerializer.WriteFile(playlistPath, [trackA, trackB], useRelativePaths: true);

        var bytes = File.ReadAllBytes(playlistPath);
        // UTF-8 without BOM must not start with EF BB BF
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        var text = Encoding.UTF8.GetString(bytes);
        Assert.Contains("演示曲目 01", text);

        var readBack = M3u8PlaylistSerializer.ReadFile(playlistPath);
        Assert.Equal([trackA.Path, trackB.Path], readBack);
    }

    public void Dispose() => _workspace.Dispose();
}
