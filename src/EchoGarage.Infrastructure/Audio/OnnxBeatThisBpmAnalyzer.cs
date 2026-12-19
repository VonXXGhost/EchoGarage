using System.Diagnostics;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace EchoGarage.Infrastructure.Audio;

/// <summary>
/// Beat This!（ISMIR 2024）ONNX 离线 BPM 分析器（ADR-034）：
/// <c>SharedAudioFileReader</c> 共享句柄解码 → 下混单声道并重采样至 22,050 Hz →
/// 纯 C# 128-bin Slaney Log-Mel → 固定 1500 帧（30 s）重叠分块 DirectML/CPU 推理 →
/// 无 DBN 拍点拾取与核密度/截尾均值全局 BPM 聚合。
/// </summary>
public sealed class OnnxBeatThisBpmAnalyzer : IBpmAnalyzer
{
    public const int AnalyzerVersion = 1;
    private const int ChunkFrames = OnnxBeatThisSessionHost.ChunkFrames; // 1500 (30 s)
    private const int BorderFrames = 150;                                // 3.0 s overlap per side
    private const int StepFrames = ChunkFrames - 2 * BorderFrames;       // 1200 (24 s)
    private const int ReadBlockFrames = 16384;

    private readonly BpmModelLocator _locator;
    private readonly Func<BpmSettings> _settingsProvider;
    private readonly IAppLogger _logger;
    private readonly OnnxBeatThisSessionHost _sessionHost;

    public OnnxBeatThisBpmAnalyzer(
        BpmModelLocator locator,
        Func<BpmSettings> settingsProvider,
        IAppLogger logger)
    {
        _locator = locator ?? throw new ArgumentNullException(nameof(locator));
        _settingsProvider = settingsProvider ?? throw new ArgumentNullException(nameof(settingsProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _sessionHost = new OnnxBeatThisSessionHost(logger);
    }

    public string AlgorithmId
    {
        get
        {
            var settings = _settingsProvider();
            var status = _locator.GetStatus(settings.PreferredModel);
            return FormatAlgorithmId(status.EffectiveModel);
        }
    }

    public int Version => AnalyzerVersion;

    internal bool IsRuntimeLoaded => _sessionHost.IsLoaded;

    public BpmModelStatus GetModelStatus() => _locator.GetStatus(_settingsProvider().PreferredModel);

    public void UnloadRuntime() => _sessionHost.Unload();

    public void Dispose() => _sessionHost.Dispose();

    public Task<BpmAnalysisResult> AnalyzeAsync(
        string filePath,
        IProgress<BpmAnalysisProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        return Task.Factory.StartNew(() =>
        {
            var previousPriority = Thread.CurrentThread.Priority;
            try
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                return AnalyzeCore(filePath, progress, cancellationToken);
            }
            finally
            {
                try
                {
                    Thread.CurrentThread.Priority = previousPriority;
                }
                catch
                {
                    // Ignore thread priority restore failures.
                }
            }
        }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private BpmAnalysisResult AnalyzeCore(
        string filePath,
        IProgress<BpmAnalysisProgress>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(filePath))
        {
            throw new BpmAnalysisException(filePath, $"音频文件不存在：{filePath}");
        }

        var settings = BpmSettings.Normalize(_settingsProvider());
        var resolved = _locator.ResolveForInference(settings.PreferredModel);
        if (resolved is null)
        {
            throw new BpmAnalysisException(
                filePath,
                $"未找到 BPM 分析模型文件（{BpmFormatter.Small0FileName}），请确认程序目录下存在 tools\\models\\{BpmFormatter.Small0FileName}。");
        }

        var (actualKind, modelPath) = resolved.Value;
        var algorithmId = FormatAlgorithmId(actualKind);
        var stopwatch = Stopwatch.StartNew();

        // 流式 30 秒滑窗（解码 → 128-bin Log-Mel → 1500 帧重叠分块推理）：
        // 不再一次性把整首曲目解码进巨型 LOH 数组或同时保留整曲 Mel 谱，1 小时混音轨峰值内存恒定 < 4 MB。
        progress?.Report(new BpmAnalysisProgress(0.02, "解码音频"));
        var allBeatLogits = new List<float>(ChunkFrames);
        var executionProvider = "CPU";
        var hasInferred = false;

        try
        {
            using var reader = new SharedAudioFileReader(filePath);
            ISampleProvider monoProvider = reader.WaveFormat.Channels switch
            {
                1 => reader,
                2 => new StereoToMonoSampleProvider(reader) { LeftVolume = 0.5f, RightVolume = 0.5f },
                _ => new MultiChannelToMonoProvider(reader)
            };

            ISampleProvider resampled = monoProvider.WaveFormat.SampleRate == MelSpectrogramMath.SampleRate
                ? monoProvider
                : new WdlResamplingSampleProvider(monoProvider, MelSpectrogramMath.SampleRate);

            var estimatedSeconds = reader.TotalTime.TotalSeconds;
            var estimatedTotalFrames = estimatedSeconds > 0
                ? Math.Max(ChunkFrames, (int)Math.Ceiling(estimatedSeconds * MelSpectrogramMath.SampleRate / MelSpectrogramMath.HopLength))
                : ChunkFrames * 6;

            // 单块 1500 帧所需跨度为 1499 * 441 + 1024 = 662,083 样本（~2.65 MB）；留足左侧 FftSize 反射余量。
            const int maxChunkSampleSpan = (ChunkFrames - 1) * MelSpectrogramMath.HopLength + MelSpectrogramMath.FftSize * 2;
            var windowBuffer = new float[maxChunkSampleSpan + ReadBlockFrames];
            long windowGlobalStart = 0;
            var windowLength = 0;
            long totalSamplesRead = 0;
            var endOfStream = false;

            var chunkBuffer = new float[ChunkFrames * MelSpectrogramMath.NumMels];
            var fftRe = new double[MelSpectrogramMath.FftSize];
            var fftIm = new double[MelSpectrogramMath.FftSize];
            var fftMag = new double[MelSpectrogramMath.NumFreqBins];

            var chunkStartFrame = 0;
            var chunkIndex = 0;

            // 先读满至少 3 秒以确认音频长度足以可靠测速。
            var minReliableSamples = MelSpectrogramMath.SampleRate * 3;
            while (!endOfStream && totalSamplesRead < minReliableSamples)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var space = windowBuffer.Length - windowLength;
                var toRead = Math.Min(ReadBlockFrames, space);
                var read = resampled.Read(windowBuffer, windowLength, toRead);
                if (read <= 0)
                {
                    endOfStream = true;
                    break;
                }

                windowLength += read;
                totalSamplesRead += read;
            }

            if (totalSamplesRead < minReliableSamples)
            {
                stopwatch.Stop();
                return new BpmAnalysisResult(
                    0, 0, [], false, algorithmId, AnalyzerVersion, _sessionHost.CurrentExecutionProvider,
                    stopwatch.Elapsed, IsReliable: false, Note: "音频时长短于 3 秒，无法可靠测量 BPM。");
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // 确保滑动窗口覆盖当前块第 (ChunkFrames - 1) 帧的右半 FFT 窗口（+ HalfFft）。
                var neededGlobalEnd = (long)(chunkStartFrame + ChunkFrames - 1) * MelSpectrogramMath.HopLength + MelSpectrogramMath.HalfFft;
                while (!endOfStream && windowGlobalStart + windowLength < neededGlobalEnd)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var space = windowBuffer.Length - windowLength;
                    if (space <= 0)
                    {
                        break;
                    }

                    var toRead = Math.Min(ReadBlockFrames, space);
                    var read = resampled.Read(windowBuffer, windowLength, toRead);
                    if (read <= 0)
                    {
                        endOfStream = true;
                        break;
                    }

                    windowLength += read;
                    totalSamplesRead += read;
                }

                // 推算当前已知总帧数（EOF 后即精确总帧数）。
                var totalKnownFrames = endOfStream
                    ? ComputeFrameCountLong(totalSamplesRead)
                    : Math.Max(chunkStartFrame + ChunkFrames, ComputeFrameCountLong(totalSamplesRead));
                var validFrames = (int)Math.Clamp(totalKnownFrames - chunkStartFrame, 0, ChunkFrames);
                if (validFrames <= 0)
                {
                    break;
                }

                if (chunkIndex == 0)
                {
                    progress?.Report(new BpmAnalysisProgress(0.18, _sessionHost.IsLoaded ? "分析节拍" : "初始化推理引擎"));
                }

                MelSpectrogramMath.ComputeWindowSlice(
                    windowBuffer.AsSpan(0, windowLength),
                    windowGlobalStart,
                    totalSamplesRead,
                    endOfStream,
                    chunkStartFrame,
                    validFrames,
                    chunkBuffer,
                    fftRe,
                    fftIm,
                    fftMag,
                    cancellationToken);

                var validFloats = validFrames * MelSpectrogramMath.NumMels;
                if (validFloats < chunkBuffer.Length)
                {
                    Array.Clear(chunkBuffer, validFloats, chunkBuffer.Length - validFloats);
                }

                var (chunkLogits, ep) = _sessionHost.RunChunk(modelPath, settings.UseGpuAcceleration, chunkBuffer);
                hasInferred = true;
                executionProvider = ep;

                var isLastChunk = endOfStream && (chunkStartFrame + ChunkFrames >= totalKnownFrames);
                var copyFrom = chunkIndex == 0 ? 0 : BorderFrames;
                var copyTo = isLastChunk
                    ? validFrames
                    : Math.Min(validFrames, ChunkFrames - BorderFrames);

                var requiredLength = chunkStartFrame + copyTo;
                while (allBeatLogits.Count < requiredLength)
                {
                    allBeatLogits.Add(0f);
                }

                for (var f = copyFrom; f < copyTo; f++)
                {
                    allBeatLogits[chunkStartFrame + f] = chunkLogits[f];
                }

                var progressFraction = estimatedTotalFrames > 0
                    ? Math.Clamp(0.20 + 0.74 * (chunkStartFrame + validFrames) / estimatedTotalFrames, 0.20, 0.94)
                    : 0.60;
                progress?.Report(new BpmAnalysisProgress(progressFraction, $"分析节拍（{executionProvider}）"));
                Thread.Yield();

                if (isLastChunk)
                {
                    break;
                }

                chunkStartFrame += StepFrames;
                chunkIndex++;

                // 丢弃后续块及反射边界不再需要的左侧旧样本（保留 FftSize 余量确保尾块 reflect 不越界）。
                var keepGlobalStart = Math.Max(0L, (long)chunkStartFrame * MelSpectrogramMath.HopLength - MelSpectrogramMath.FftSize);
                if (keepGlobalStart > windowGlobalStart)
                {
                    var drop = (int)Math.Min(windowLength, keepGlobalStart - windowGlobalStart);
                    var remaining = windowLength - drop;
                    if (remaining > 0)
                    {
                        Array.Copy(windowBuffer, drop, windowBuffer, 0, remaining);
                    }

                    windowGlobalStart += drop;
                    windowLength = remaining;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (BpmAnalysisException)
        {
            throw;
        }
        catch (Exception ex) when (!hasInferred)
        {
            _logger.Warn($"BPM decode/feature failed for {filePath}: {ex.Message}");
            throw new BpmAnalysisException(filePath, $"无法解码音频文件“{Path.GetFileName(filePath)}”：{ex.Message}", ex);
        }
        catch (Exception ex)
        {
            _logger.Warn($"BPM ONNX inference failed for {filePath} (model={modelPath}): {ex.Message}");
            throw new BpmAnalysisException(
                filePath,
                $"BPM 模型推理失败（{Path.GetFileName(modelPath)}）：{ex.Message}",
                ex);
        }
        finally
        {
            if (hasInferred)
            {
                _sessionHost.NotifyAnalysisFinished(settings.IdleUnloadSeconds);
            }
        }

        // 4. 拍点拾取与全局 BPM 聚合
        progress?.Report(new BpmAnalysisProgress(0.96, "计算节拍"));
        var estimation = BeatThisPostProcessor.EstimateGlobalBpm(allBeatLogits.ToArray());
        stopwatch.Stop();

        var result = new BpmAnalysisResult(
            Bpm: estimation.Bpm,
            Confidence: estimation.Confidence,
            Candidates: estimation.Candidates,
            IsVariableTempoSuspected: estimation.IsVariableTempoSuspected,
            AlgorithmId: algorithmId,
            AlgorithmVersion: AnalyzerVersion,
            ExecutionProvider: executionProvider,
            Elapsed: stopwatch.Elapsed,
            IsReliable: estimation.IsReliable,
            Note: estimation.Note)
        {
            Segments = estimation.Segments,
            DetectedSegmentCount = estimation.DetectedSegmentCount,
            TooManyTempoChanges = estimation.TooManyTempoChanges
        };

        progress?.Report(new BpmAnalysisProgress(1.0, "完成"));
        _logger.Info(
            $"BPM analyzed: path={filePath}, model={algorithmId}, ep={executionProvider}, " +
            $"bpm={(result.IsReliable ? result.Bpm.ToString("0.0") : "unreliable")}, " +
            $"confidence={result.Confidence:0.00}, variable={result.IsVariableTempoSuspected}, " +
            $"segments={result.DetectedSegmentCount}{(result.TooManyTempoChanges ? " (too-many)" : string.Empty)}, " +
            $"peaks={estimation.PeakCount}, elapsedMs={stopwatch.ElapsedMilliseconds}.");
        return result;
    }

    private static int ComputeFrameCountLong(long sampleCount)
    {
        if (sampleCount <= 0)
        {
            return 0;
        }

        var frames = 1L + sampleCount / MelSpectrogramMath.HopLength;
        return (int)Math.Min(int.MaxValue, frames);
    }

    private static string FormatAlgorithmId(BpmModelKind kind) => kind switch
    {
        BpmModelKind.Final0 => "beat-this-final0-onnx",
        _ => "beat-this-small0-onnx"
    };

    private sealed class MultiChannelToMonoProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _channels;
        private float[] _sourceBuffer = [];

        public MultiChannelToMonoProvider(ISampleProvider source)
        {
            _source = source;
            _channels = Math.Max(1, source.WaveFormat.Channels);
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            var needed = count * _channels;
            if (_sourceBuffer.Length < needed)
            {
                _sourceBuffer = new float[needed];
            }

            var read = _source.Read(_sourceBuffer, 0, needed);
            var frames = read / _channels;
            var inv = 1.0f / _channels;
            for (var i = 0; i < frames; i++)
            {
                var sum = 0.0f;
                var baseIdx = i * _channels;
                for (var c = 0; c < _channels; c++)
                {
                    sum += _sourceBuffer[baseIdx + c];
                }

                buffer[offset + i] = sum * inv;
            }

            return frames;
        }
    }
}
