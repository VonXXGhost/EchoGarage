using EchoGarage.Core.Models;
using EchoGarage.Infrastructure.Audio;
using EchoGarage.Infrastructure.Configuration;
using EchoGarage.Infrastructure.Logging;
using EchoGarage.Infrastructure.Tagging;

namespace EchoGarage.Tests;

public sealed class SharedAudioFileReaderTests
{
    [Fact]
    public void WriteTags_WhileReaderIsOpen_ReplacesFileAndPlaybackContinues()
    {
        using var workspace = new TempWorkspace();
        var paths = new AppPaths(workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new FileLogger(paths);
        var path = workspace.Combine("seamless.wav");
        TestAudio.CreateWav(path, seconds: 2);
        var tags = new TagLibTagService(logger);

        using var reader = new SharedAudioFileReader(path);
        var buffer = new float[44100];
        Assert.True(reader.Read(buffer, 0, buffer.Length) > 0);
        var positionBeforeWrite = reader.CurrentTime;

        // The reader keeps the file open with FileShare.ReadWrite | FileShare.Delete, so the tag
        // writer must detect the lock and swap in a new copy instead of writing in place.
        tags.Write(path, new TagEditModel { Title = "Seamless", Artist = "Tester" });

        Assert.Equal("Seamless", tags.Read(path, includeCover: false).Title);
        Assert.True(reader.Read(buffer, 0, 1000) > 0);
        Assert.True(reader.CurrentTime > positionBeforeWrite);
    }

    [Theory]
    [InlineData("corrupt.wav")]
    [InlineData("corrupt.mp3")]
    public void Constructor_CorruptAudioFile_ThrowsWithoutLeakingHandle(string fileName)
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Combine(fileName);
        File.WriteAllBytes(path, [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08]);

        Assert.ThrowsAny<Exception>(() => new SharedAudioFileReader(path));

        // Open with FileShare.None first because FileShare.Delete would allow File.Delete even if a handle leaked.
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }

        File.Delete(path);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task WriteTags_WhileFlacReaderIsOpen_ThenSeekMultipleTimes_ContinuesCleanly()
    {
        var flacPath = TestTools.ResolveTool("flac.exe");
        if (flacPath is null)
        {
            Assert.Skip("tools\\flac.exe is not available.");
        }

        using var workspace = new TempWorkspace();
        var paths = new AppPaths(workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new FileLogger(paths);
        var wav = workspace.Combine("source.wav");
        var flac = workspace.Combine("seamless.flac");
        TestAudio.CreateWav(wav, seconds: 6);

        var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = flacPath,
            Arguments = $"-f -s \"{wav}\" -o \"{flac}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        Assert.NotNull(process);
        await process!.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        File.Delete(wav);

        var tags = new TagLibTagService(logger);
        using var reader = new SharedAudioFileReader(flac);
        var buffer = new float[8820];
        Assert.True(reader.Read(buffer, 0, buffer.Length) > 0);

        // ADR-020: atomically replace the FLAC file on disk while the reader holds the open handle.
        tags.Write(flac, new TagEditModel { Title = "Seamless FLAC", Artist = "Demo Artist" });
        Assert.Equal("Seamless FLAC", tags.Read(flac, includeCover: false).Title);

        // Repeated seeks recreate IMFSourceReader over the already-open FileStream handle.
        foreach (var sec in new[] { 3.5, 1.0, 0.0, 4.2 })
        {
            reader.CurrentTime = TimeSpan.FromSeconds(sec);
            var read = reader.Read(buffer, 0, buffer.Length);
            Assert.True(read > 0, $"Expected readable samples after seeking to {sec}s.");
        }
    }
}
