using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Audio;
using EchoGarage.Infrastructure.Configuration;
using EchoGarage.Infrastructure.Conversion;
using EchoGarage.Infrastructure.Cue;
using EchoGarage.Infrastructure.Logging;
using EchoGarage.Infrastructure.Tagging;

namespace EchoGarage.Tests;

public sealed class FfmpegDecoderTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly AppPaths _paths;
    private readonly FileLogger _logger;
    private readonly TagLibTagService _tags;

    public FfmpegDecoderTests()
    {
        _paths = new AppPaths(_workspace.Combine("state"));
        _paths.EnsureCreated();
        _logger = new FileLogger(_paths);
        _tags = new TagLibTagService(_logger);
    }

    [Fact]
    public void FfmpegNative_LoadsBundledLgplBridgeAndReportsVersion()
    {
        var version = FfmpegNative.GetVersionInfo();

        Assert.Contains("FFmpeg", version, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("avcodec", version, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("avformat", version, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(FfmpegNative.LoadedDirectory);
    }

    [Fact]
    public async Task Flac24Bit_FfmpegReportsLosslessBitDepthAndDecodesAccurately()
    {
        var flacPath = TestTools.ResolveTool("flac.exe");
        if (flacPath is null)
        {
            Assert.Skip("tools\\flac.exe is not available.");
        }

        var wavPath = Create24BitStereoWav(_workspace.Combine("src24.wav"), seconds: 2, sampleRate: 48000);
        var flacFile = _workspace.Combine("src24.flac");
        Assert.True(await TestTools.RunAsync(flacPath, ["-f", "-s", wavPath, "-o", flacFile]));

        using var reader = new FfmpegAudioReader(flacFile);
        Assert.Equal("FFmpeg 解码器（FLAC）", reader.DecoderName);
        Assert.Equal(48000, reader.WaveFormat.SampleRate);
        Assert.Equal(2, reader.WaveFormat.Channels);
        Assert.Equal(24, reader.SourceBitsPerSample);
        Assert.True(reader.IsLossless);
        Assert.InRange(reader.TotalTime.TotalSeconds, 1.9, 2.1);

        var totalFloats = DrainAll(reader);
        Assert.Equal(48000 * 2 * 2, totalFloats);
    }

    [Fact]
    public async Task Mp3_FfmpegDecodesAndSeeksRepeatedly()
    {
        var lamePath = TestTools.ResolveTool("lame.exe");
        if (lamePath is null)
        {
            Assert.Skip("tools\\lame.exe is not available.");
        }

        var wavPath = CreateSteppedStereoWav(_workspace.Combine("stepped.wav"), sampleRate: 44100, [
            (2.0, 440.0, 0.12f),
            (2.0, 660.0, 0.55f),
            (2.0, 880.0, 0.85f),
        ]);
        var mp3Path = _workspace.Combine("stepped.mp3");
        Assert.True(await TestTools.RunAsync(lamePath, ["--silent", "-b", "192", wavPath, mp3Path]));

        using var reader = new FfmpegAudioReader(mp3Path);
        Assert.Equal("FFmpeg 解码器（MP3）", reader.DecoderName);
        Assert.False(reader.IsLossless);
        Assert.Equal(0, reader.SourceBitsPerSample);
        Assert.Equal(44100, reader.WaveFormat.SampleRate);
        Assert.Equal(2, reader.WaveFormat.Channels);

        Assert.InRange(ReadPeakAt(reader, 0.5), 0.06f, 0.22f);
        Assert.InRange(ReadPeakAt(reader, 2.6), 0.42f, 0.68f);
        Assert.InRange(ReadPeakAt(reader, 4.6), 0.70f, 0.98f);
        Assert.InRange(ReadPeakAt(reader, 0.2), 0.06f, 0.22f);
        Assert.InRange(ReadPeakAt(reader, 4.3), 0.70f, 0.98f);
    }

    [Fact]
    public async Task AlacM4a_DecodesSeeksTagsAndSupportsAdr020WriteWhileOpen()
    {
        var wavPath = CreateSteppedStereoWav(_workspace.Combine("alac-src.wav"), sampleRate: 44100, [
            (2.0, 440.0, 0.15f),
            (2.0, 660.0, 0.60f),
            (2.0, 880.0, 0.85f),
        ]);
        var alacPath = _workspace.Combine("demo.m4a");
        if (!await TestTools.TryCreateWithFfmpegAsync(wavPath, alacPath, "-c:a", "alac"))
        {
            Assert.Skip("System ffmpeg is not available to generate ALAC fixture.");
        }

        // TagLib# must classify ALAC M4A as "ALAC" (not "AAC"), report non-zero bitrate & real bit depth.
        _tags.Write(alacPath, new TagEditModel
        {
            Title = "Demo ALAC Track",
            Artist = "Demo Artist",
            Album = "Demo Album A",
            Year = 2024,
            YearText = "2024-05-10",
            TrackNumber = 3,
            Bpm = 126.0,
            BpmChanged = true,
            NewCoverBytes = TestAudio.CoverBytes(),
            NewCoverMime = "image/png"
        });

        var tagData = _tags.Read(alacPath, includeCover: true);
        Assert.Equal("ALAC", tagData.Codec);
        Assert.Equal("Demo ALAC Track", tagData.Title);
        Assert.Equal("2024-05-10", tagData.YearText);
        Assert.Equal(126.0, tagData.Bpm);
        Assert.Equal(16, tagData.BitsPerSample);
        Assert.True(tagData.Bitrate > 0, "ALAC bitrate fallback should be > 0.");
        Assert.NotNull(tagData.CoverBytes);

        // SharedAudioFileReader + ADR-020 write-while-playing + repeated seeks
        using var reader = new SharedAudioFileReader(alacPath);
        Assert.Equal("FFmpeg 解码器（ALAC）", reader.DecoderName);
        Assert.InRange(ReadPeakAt(reader, 0.4), 0.08f, 0.22f);
        Assert.InRange(ReadPeakAt(reader, 2.5), 0.50f, 0.70f);

        _tags.Write(alacPath, new TagEditModel { Title = "Demo ALAC Updated", Artist = "Demo Artist" });
        Assert.Equal("Demo ALAC Updated", _tags.Read(alacPath, includeCover: false).Title);

        Assert.InRange(ReadPeakAt(reader, 4.5), 0.75f, 0.95f);
        Assert.InRange(ReadPeakAt(reader, 0.0), 0.08f, 0.22f);

        // Conversion ALAC -> WAV
        var converter = new AudioConverter(_tags, _logger, _paths);
        var outWav = _workspace.Combine("alac-out.wav");
        var conv = await converter.ConvertAsync(
            new ConversionRequest(alacPath, outWav, new ConversionPreset { Format = ConversionFormat.Wav }, new ConversionEncoderPaths()),
            progress: null);
        Assert.True(conv.Success, conv.Error);
        Assert.InRange(_tags.Read(outWav, includeCover: false).DurationMs, 5800, 6200);
    }

    [Fact]
    public async Task Opus_DecodesSeeksTagsLoudnessWaveformAndConverts()
    {
        var wavPath = CreateSteppedStereoWav(_workspace.Combine("opus-src.wav"), sampleRate: 48000, [
            (2.0, 440.0, 0.15f),
            (2.0, 660.0, 0.60f),
            (2.0, 880.0, 0.85f),
        ]);
        var opusPath = _workspace.Combine("demo.opus");
        if (!await TestTools.TryCreateWithFfmpegAsync(wavPath, opusPath, "-c:a", "libopus", "-b:a", "128k"))
        {
            Assert.Skip("System ffmpeg is not available to generate Opus fixture.");
        }

        _tags.Write(opusPath, new TagEditModel
        {
            Title = "Demo Opus Track",
            Artist = "Demo Artist",
            Album = "Demo Album B",
            Year = 2025,
            YearText = "2025-02-14",
            TrackNumber = 2,
            Bpm = 132.5,
            BpmChanged = true,
            NewCoverBytes = TestAudio.CoverBytes(),
            NewCoverMime = "image/png"
        });

        var tagData = _tags.Read(opusPath, includeCover: true);
        Assert.Equal("OPUS", tagData.Codec);
        Assert.Equal("Demo Opus Track", tagData.Title);
        Assert.Equal("2025-02-14", tagData.YearText);
        Assert.Equal(132.5, tagData.Bpm);
        Assert.True(tagData.Bitrate > 0, "Opus bitrate fallback should be > 0.");
        Assert.NotNull(tagData.CoverBytes);

        using (var reader = new SharedAudioFileReader(opusPath))
        {
            Assert.Equal("FFmpeg 解码器（Opus）", reader.DecoderName);
            Assert.Equal(48000, reader.WaveFormat.SampleRate);
            Assert.InRange(ReadPeakAt(reader, 0.5), 0.08f, 0.25f);
            Assert.InRange(ReadPeakAt(reader, 2.5), 0.45f, 0.72f);
            Assert.InRange(ReadPeakAt(reader, 4.5), 0.70f, 0.98f);
            Assert.InRange(ReadPeakAt(reader, 0.3), 0.08f, 0.25f);
        }

        var loudness = await new LoudnessAnalyzer(_logger).AnalyzeAsync(opusPath);
        Assert.NotNull(loudness.IntegratedLufs);

        var waveform = await new WaveformAnalyzer().AnalyzeAsync(opusPath);
        Assert.True(waveform.ColumnCount > 200);

        var converter = new AudioConverter(_tags, _logger, _paths);
        var outWav = _workspace.Combine("opus-out.wav");
        var conv = await converter.ConvertAsync(
            new ConversionRequest(opusPath, outWav, new ConversionPreset { Format = ConversionFormat.Wav }, new ConversionEncoderPaths()),
            progress: null);
        Assert.True(conv.Success, conv.Error);
        Assert.InRange(_tags.Read(outWav, includeCover: false).DurationMs, 5800, 6200);
    }

    [Fact]
    public async Task OggVorbis_DecodesSeeksTagsAndConverts()
    {
        var wavPath = CreateSteppedStereoWav(_workspace.Combine("ogg-src.wav"), sampleRate: 44100, [
            (2.0, 440.0, 0.15f),
            (2.0, 660.0, 0.60f),
            (2.0, 880.0, 0.85f),
        ]);
        var oggPath = _workspace.Combine("demo.ogg");
        if (!await TestTools.TryCreateWithFfmpegAsync(wavPath, oggPath, "-c:a", "libvorbis", "-q:a", "5"))
        {
            Assert.Skip("System ffmpeg is not available to generate OGG Vorbis fixture.");
        }

        _tags.Write(oggPath, new TagEditModel
        {
            Title = "Demo OGG Track",
            Artist = "Demo Artist",
            Album = "Demo Album C",
            Year = 2023,
            YearText = "2023-08-01",
            Bpm = 118.4,
            BpmChanged = true,
            NewCoverBytes = TestAudio.CoverBytes(),
            NewCoverMime = "image/png"
        });

        var tagData = _tags.Read(oggPath, includeCover: true);
        Assert.Equal("OGG", tagData.Codec);
        Assert.Equal("Demo OGG Track", tagData.Title);
        Assert.Equal("2023-08-01", tagData.YearText);
        Assert.Equal(118.4, tagData.Bpm);
        Assert.NotNull(tagData.CoverBytes);

        using (var reader = new SharedAudioFileReader(oggPath))
        {
            Assert.Equal("FFmpeg 解码器（Ogg Vorbis）", reader.DecoderName);
            Assert.InRange(ReadPeakAt(reader, 0.5), 0.08f, 0.25f);
            Assert.InRange(ReadPeakAt(reader, 2.5), 0.45f, 0.72f);
            Assert.InRange(ReadPeakAt(reader, 4.5), 0.70f, 0.98f);
            Assert.InRange(ReadPeakAt(reader, 0.2), 0.08f, 0.25f);
        }

        var converter = new AudioConverter(_tags, _logger, _paths);
        var outWav = _workspace.Combine("ogg-out.wav");
        var conv = await converter.ConvertAsync(
            new ConversionRequest(oggPath, outWav, new ConversionPreset { Format = ConversionFormat.Wav }, new ConversionEncoderPaths()),
            progress: null);
        Assert.True(conv.Success, conv.Error);
        Assert.InRange(_tags.Read(outWav, includeCover: false).DurationMs, 5800, 6200);
    }

    [Fact]
    public async Task Ape_DecodesSeeksTagsApev2Adr020AndCueAlbum()
    {
        // Pure synthetic Monkey's Audio v3.99 (3 frames * 73728 = 221184 frames ~= 5.015s @ 44.1kHz stereo)
        var folder = _workspace.CreateFolder("ape-album");
        var apePath = TestAudio.CreateApe(Path.Combine(folder, "album.ape"), totalFrames: 3);

        // 1. APEv2 tag read/write round-trip including detailed YearText, decimal BPM, cover, and custom tag
        var writeModel = new TagEditModel
        {
            Title = "Demo APE Track",
            Artist = "Demo Artist",
            Album = "Demo APE Album",
            AlbumArtist = "Demo Album Artist",
            Composer = "Demo Composer",
            Genre = "Jazz, Electronic",
            Comment = "Demo Note",
            Year = 2022,
            YearText = "2022-11-05",
            TrackNumber = 4,
            DiscNumber = 1,
            Bpm = 128.5,
            BpmChanged = true,
            NewCoverBytes = TestAudio.CoverBytes(),
            NewCoverMime = "image/png"
        };
        _tags.Write(apePath, writeModel);

        // Also seed an extra APEv2 field to verify read + edit + remove
        using (var rawFile = TagLib.File.Create(apePath, TagLib.ReadStyle.None))
        {
            var apeTag = (TagLib.Ape.Tag)rawFile.GetTag(TagLib.TagTypes.Ape, true);
            apeTag.SetValue("ISRC", "US-DEMO-22-00001");
            rawFile.Save();
        }

        var stored = _tags.Read(apePath, includeCover: true);
        Assert.Equal("APE", stored.Codec);
        Assert.Equal("Demo APE Track", stored.Title);
        Assert.Equal("Demo Artist", stored.Artist);
        Assert.Equal("Demo APE Album", stored.Album);
        Assert.Equal("Demo Album Artist", stored.AlbumArtist);
        Assert.Equal("Demo Composer", stored.Composer);
        Assert.Equal("Jazz, Electronic", stored.Genre);
        Assert.Equal(2022, stored.Year);
        Assert.Equal("2022-11-05", stored.YearText);
        Assert.Equal(4, stored.TrackNumber);
        Assert.Equal(1, stored.DiscNumber);
        Assert.Equal(128.5, stored.Bpm);
        Assert.Equal(16, stored.BitsPerSample);
        Assert.NotNull(stored.CoverBytes);
        Assert.Contains(stored.AdditionalTags, e => e.Kind == AdditionalTagKinds.Ape && e.Key == "ISRC" && e.Value == "US-DEMO-22-00001");

        // Edit additional APEv2 tag via TagEditModel
        var editExtra = new TagEditModel
        {
            Title = stored.Title,
            Artist = stored.Artist,
            Album = stored.Album,
            AlbumArtist = stored.AlbumArtist,
            Composer = stored.Composer,
            Genre = stored.Genre,
            Comment = stored.Comment,
            YearChanged = false,
            TrackNumber = stored.TrackNumber,
            DiscNumber = stored.DiscNumber
        };
        editExtra.AdditionalTagChanges.Add(new AudioTagChange(AdditionalTagKinds.Ape, "ISRC", "US-DEMO-22-99999"));
        _tags.Write(apePath, editExtra);
        Assert.Contains(
            _tags.Read(apePath, includeCover: false).AdditionalTags,
            e => e.Kind == AdditionalTagKinds.Ape && e.Key == "ISRC" && e.Value == "US-DEMO-22-99999");

        // 2. Decode full APE + repeated sample-accurate seeks + ADR-020 write-while-open
        using (var reader = new FfmpegAudioReader(apePath))
        {
            Assert.Equal("FFmpeg 解码器（APE）", reader.DecoderName);
            Assert.Equal(44100, reader.WaveFormat.SampleRate);
            Assert.Equal(2, reader.WaveFormat.Channels);
            Assert.Equal(16, reader.SourceBitsPerSample);
            Assert.True(reader.IsLossless);
            Assert.InRange(reader.TotalTime.TotalSeconds, 4.95, 5.10);

            var totalFloats = DrainAll(reader);
            Assert.Equal(3 * 73728 * 2, totalFloats);

            // Seek across APE block boundaries (each block = 1.6718s)
            foreach (var sec in new[] { 2.5, 0.5, 4.2, 0.0, 3.0 })
            {
                reader.CurrentTime = TimeSpan.FromSeconds(sec);
                var buf = new float[8820];
                var read = reader.Read(buf, 0, buf.Length);
                Assert.True(read > 0, $"Expected samples after APE seek to {sec}s.");
            }

            // ADR-020: atomically replace APE on disk while reader holds open handle
            _tags.Write(apePath, new TagEditModel { Title = "Seamless APE", Artist = "Demo Artist" });
            Assert.Equal("Seamless APE", _tags.Read(apePath, includeCover: false).Title);
            reader.CurrentTime = TimeSpan.FromSeconds(1.2);
            var afterWrite = new float[4410];
            Assert.True(reader.Read(afterWrite, 0, afterWrite.Length) > 0);
        }

        // 3. CUE + APE single-file album playback, waveform, and single-track conversion
        var cuePath = Path.Combine(folder, "album.cue");
        await File.WriteAllTextAsync(cuePath, """
            PERFORMER "Demo Artist"
            TITLE "Demo APE CUE Album"
            FILE "album.ape" WAVE
              TRACK 01 AUDIO
                TITLE "Demo Track 01"
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "Demo Track 02"
                INDEX 01 00:02:00
            """);

        var registry = new CueSheetRegistry(_logger);
        var track2 = MediaPath.ComposeCuePath(cuePath, 2);
        using (var seg = AudioReaderFactory.Create(track2, registry))
        {
            Assert.Equal("FFmpeg 解码器（APE）", seg.DecoderName);
            Assert.InRange(seg.TotalTime.TotalSeconds, 2.9, 3.15);
            var segFloats = DrainAll(seg);
            Assert.InRange(segFloats / (44100.0 * 2.0), 2.9, 3.15);
        }

        var converter = new AudioConverter(_tags, _logger, _paths, registry);
        var outTrack2 = Path.Combine(folder, "track02.wav");
        var conv = await converter.ConvertAsync(
            new ConversionRequest(track2, outTrack2, new ConversionPreset { Format = ConversionFormat.Wav, CopyTags = true, CopyCover = false }, new ConversionEncoderPaths()),
            progress: null);
        Assert.True(conv.Success, conv.Error);
        var outTags = _tags.Read(outTrack2, includeCover: false);
        Assert.Equal("Demo Track 02", outTags.Title);
        Assert.InRange(outTags.DurationMs, 2900, 3150);
    }

    [Theory]
    [InlineData("corrupt.flac")]
    [InlineData("corrupt.opus")]
    [InlineData("corrupt.ogg")]
    [InlineData("corrupt.ape")]
    public void CorruptAudioFile_ThrowsWithoutLeakingHandle(string fileName)
    {
        var path = _workspace.Combine(fileName);
        File.WriteAllBytes(path, [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08]);

        Assert.ThrowsAny<Exception>(() => new SharedAudioFileReader(path));

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }

        File.Delete(path);
        Assert.False(File.Exists(path));
    }

    public void Dispose() => _workspace.Dispose();

    private static int DrainAll(ISampleAudioReader reader)
    {
        var buf = new float[16384];
        var total = 0;
        while (true)
        {
            var read = reader.Read(buf, 0, buf.Length);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static float ReadPeakAt(ISampleAudioReader reader, double seconds)
    {
        reader.CurrentTime = TimeSpan.FromSeconds(seconds);
        var buf = new float[Math.Max(1024, (int)(reader.WaveFormat.SampleRate * 0.1) * reader.WaveFormat.Channels)];
        var read = reader.Read(buf, 0, buf.Length);
        Assert.True(read > 0, $"Expected readable samples at {seconds:F2}s.");
        var peak = 0f;
        for (var i = 0; i < read; i++)
        {
            var abs = Math.Abs(buf[i]);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        return peak;
    }

    private static string CreateSteppedStereoWav(
        string path,
        int sampleRate,
        IReadOnlyList<(double Seconds, double FreqHz, float Amplitude)> segments)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var totalFrames = segments.Sum(s => (int)Math.Round(s.Seconds * sampleRate));
        var dataBytes = totalFrames * 4;

        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 4);
        writer.Write((short)4);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);

        foreach (var (seconds, freq, amp) in segments)
        {
            var frames = (int)Math.Round(seconds * sampleRate);
            for (var n = 0; n < frames; n++)
            {
                var sample = (short)Math.Clamp(Math.Sin(2 * Math.PI * freq * n / sampleRate) * amp * short.MaxValue, short.MinValue, short.MaxValue);
                writer.Write(sample);
                writer.Write(sample);
            }
        }

        return path;
    }

    private static string Create24BitStereoWav(string path, int seconds, int sampleRate)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var totalFrames = seconds * sampleRate;
        var dataBytes = totalFrames * 6;

        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 6);
        writer.Write((short)6);
        writer.Write((short)24);
        writer.Write("data"u8);
        writer.Write(dataBytes);

        for (var n = 0; n < totalFrames; n++)
        {
            var value = (int)Math.Round(Math.Sin(2 * Math.PI * 440.0 * n / sampleRate) * 4_000_000.0);
            for (var ch = 0; ch < 2; ch++)
            {
                writer.Write((byte)(value & 0xFF));
                writer.Write((byte)((value >> 8) & 0xFF));
                writer.Write((byte)((value >> 16) & 0xFF));
            }
        }

        return path;
    }
}
