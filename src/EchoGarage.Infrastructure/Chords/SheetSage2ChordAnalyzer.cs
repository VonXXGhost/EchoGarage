using System.Runtime.InteropServices;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Audio;
using EchoGarage.Infrastructure.Configuration;
using EchoGarage.Infrastructure.Cue;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace EchoGarage.Infrastructure.Chords;

/// <summary>
/// SheetSage2 本地和弦分析器（ADR-039）：
/// 复用 <see cref="AudioReaderFactory"/>（内置 LGPL FFmpeg 7.1.6 + ADR-020 共享句柄 + ADR-036 CUE 分轨）
/// 在低优先级线程下混并重采样至 24,000 Hz 单声道 float32 PCM，交由 <see cref="SheetSage2WorkerHost"/> 完成推理，
/// 彻底免去系统级 <c>ffmpeg.exe</c> 依赖。
/// </summary>
public sealed class SheetSage2ChordAnalyzer : IChordAnalyzer
{
    public const int TargetSampleRate = 24000;
    private const int ReadChunkSamples = 32768;

    private readonly AppPaths _paths;
    private readonly SheetSage2WorkerHost _workerHost;
    private readonly CueSheetRegistry? _cueSheets;
    private readonly IAppLogger _logger;

    public SheetSage2ChordAnalyzer(
        AppPaths paths,
        SheetSage2WorkerHost workerHost,
        IAppLogger logger,
        CueSheetRegistry? cueSheets = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _workerHost = workerHost ?? throw new ArgumentNullException(nameof(workerHost));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _cueSheets = cueSheets;
    }

    public string EngineId => SheetSage2EngineManager.EngineId;
    public int EngineVersion => SheetSage2EngineManager.EngineVersion;

    public async Task<ChordAnalysisResult> AnalyzeAsync(
        string filePath,
        IProgress<ChordAnalysisProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        cancellationToken.ThrowIfCancellationRequested();

        var exists = _cueSheets is not null && MediaPath.IsCuePath(filePath)
            ? _cueSheets.Exists(filePath)
            : File.Exists(filePath);
        if (!exists)
        {
            throw new ChordAnalysisException(filePath, $"音频文件不存在：{filePath}");
        }

        var tmpDir = Path.Combine(_paths.ChordEngineDirectory, "tmp");
        Directory.CreateDirectory(tmpDir);
        var pcmPath = Path.Combine(tmpDir, $"pcm-{Guid.NewGuid():N}.f32");

        try
        {
            progress?.Report(new ChordAnalysisProgress(0.02, "正在解码音频（24 kHz）…"));
            await DecodeToMono24kPcmAsync(filePath, pcmPath, cancellationToken).ConfigureAwait(false);
            return await _workerHost.AnalyzePcmFileAsync(pcmPath, TargetSampleRate, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (File.Exists(pcmPath))
                {
                    File.Delete(pcmPath);
                }
            }
            catch
            {
                // Best effort temp cleanup.
            }
        }
    }

    public Task UnloadRuntimeAsync(CancellationToken cancellationToken = default) =>
        _workerHost.UnloadAsync(cancellationToken);

    public void Dispose() => _workerHost.Dispose();

    private Task DecodeToMono24kPcmAsync(string filePath, string pcmPath, CancellationToken cancellationToken)
    {
        return Task.Factory.StartNew(() =>
        {
            var previousPriority = Thread.CurrentThread.Priority;
            try
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                using var reader = AudioReaderFactory.Create(filePath, _cueSheets);
                ISampleProvider mono = new ArithmeticMeanMonoSampleProvider(reader);
                ISampleProvider resampled = mono.WaveFormat.SampleRate == TargetSampleRate
                    ? mono
                    : new WdlResamplingSampleProvider(mono, TargetSampleRate);

                using var output = new FileStream(pcmPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
                var sampleBuffer = new float[ReadChunkSamples];
                var byteBuffer = new byte[ReadChunkSamples * sizeof(float)];
                int read;
                while ((read = resampled.Read(sampleBuffer, 0, sampleBuffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var bytes = read * sizeof(float);
                    MemoryMarshal.AsBytes(sampleBuffer.AsSpan(0, read)).CopyTo(byteBuffer);
                    output.Write(byteBuffer, 0, bytes);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Warn($"Chord audio decode failed for {filePath}: {ex.Message}");
                throw new ChordAnalysisException(filePath, $"解码音频失败：{ex.Message}", ex);
            }
            finally
            {
                try
                {
                    Thread.CurrentThread.Priority = previousPriority;
                }
                catch
                {
                    // Ignore priority restore failure.
                }
            }
        }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>算术平均多声道下混，与 Python <c>waveform.mean(dim=0)</c> 严格对齐。</summary>
    private sealed class ArithmeticMeanMonoSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _channels;
        private float[] _scratch = [];

        public ArithmeticMeanMonoSampleProvider(ISampleProvider source)
        {
            _source = source;
            _channels = Math.Max(1, source.WaveFormat.Channels);
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            if (_channels == 1)
            {
                return _source.Read(buffer, offset, count);
            }

            var needed = count * _channels;
            if (_scratch.Length < needed)
            {
                _scratch = new float[needed];
            }

            var read = _source.Read(_scratch, 0, needed);
            var frames = read / _channels;
            var inv = 1f / _channels;
            for (var i = 0; i < frames; i++)
            {
                var sum = 0f;
                var baseIdx = i * _channels;
                for (var ch = 0; ch < _channels; ch++)
                {
                    sum += _scratch[baseIdx + ch];
                }

                buffer[offset + i] = sum * inv;
            }

            return frames;
        }
    }
}
