using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Cue;

namespace EchoGarage.Infrastructure.Audio;

/// <summary>
/// ADR-015 §6 的波形分析器：SharedAudioFileReader 解码 → 单声道下混 → STFT（2048 / Hann / 10 ms hop）
/// → 三频段 RMS + 总 RMS → 10 ms 包络 → 20 ms 一列 → 逐曲 dB 分位拉伸 → 高度与份额。
/// 纯计算：自己不 Task.Run（由 WaveformService 包在低优先级后台线程里），测试可以直接同步调用。
/// </summary>
public sealed class WaveformAnalyzer : IWaveformAnalyzer
{
    /// <summary>
    /// 算法版本；EGWV 头里记录它，版本变化即触发重算。v2：最终高度窗口的最小显示动态范围
    /// 放宽到 30 dB 且改为向下扩展下界，见 ADR-015（A2 修订）；旧 v1 缓存自动失效并重算。
    /// </summary>
    public const int AnalyzerVersion = 2;

    /// <summary>每次从解码器读取的交错样本数（ADR-015 §6.10 的 4096 块口径，取 4 倍以摊薄调用开销）。</summary>
    private const int ReadBlockFrames = 16384;

    private static readonly float[] HannWindowFloat = BuildHannWindowFloat();
    private const int HalfFftSize = WaveformMath.FftSize / 2;
    private static readonly int[] HalfFftBitReversal = BuildBitReversal(HalfFftSize);
    private static readonly float[] HalfFftTwiddleCos = BuildTwiddleCos(HalfFftSize);
    private static readonly float[] HalfFftTwiddleSin = BuildTwiddleSin(HalfFftSize);
    private static readonly float[] FullFftTwiddleCos = BuildTwiddleCos(WaveformMath.FftSize);
    private static readonly float[] FullFftTwiddleSin = BuildTwiddleSin(WaveformMath.FftSize);

    private readonly int _publishChunkColumns;
    private readonly CueSheetRegistry? _cueSheets;

    /// <param name="publishChunkColumns">
    /// 渐进发布步长（列）。默认 250 列 = 5 s 音频（ADR-015 §6.10）；测试可传更小的值以便观察分段行为，
    /// 它只影响发布节奏，不影响最终结果。
    /// </param>
    /// <param name="cueSheets">CUE 段解析缓存；为 null 时按普通文件分析。</param>
    public WaveformAnalyzer(int publishChunkColumns = WaveformMath.PublishColumns, CueSheetRegistry? cueSheets = null)
    {
        _publishChunkColumns = Math.Max(1, publishChunkColumns);
        _cueSheets = cueSheets;
    }

    public int Version => AnalyzerVersion;

    public Task<WaveformPeaks> AnalyzeAsync(
        string filePath,
        IProgress<WaveformPeaks>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        cancellationToken.ThrowIfCancellationRequested();
        var exists = _cueSheets is not null && MediaPath.IsCuePath(filePath)
            ? _cueSheets.Exists(filePath)
            : File.Exists(filePath);
        if (!exists)
        {
            throw new FileNotFoundException($"音频文件不存在：{filePath}", filePath);
        }

        using var reader = AudioReaderFactory.Create(filePath, _cueSheets);
        return AnalyzeReaderAsync(reader, progress, cancellationToken);
    }

    internal Task<WaveformPeaks> AnalyzeReaderAsync(
        ISampleAudioReader reader,
        IProgress<WaveformPeaks>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        cancellationToken.ThrowIfCancellationRequested();

        var sampleRate = reader.WaveFormat.SampleRate;
        var channels = Math.Max(1, reader.WaveFormat.Channels);
        // 高采样率（>= 88.2 kHz，如 96 / 192 / 352.8 / 384 kHz）按 2^k 整数倍抽取到 44.1–48 kHz 区间：
        // 波形三频段上界为 16 kHz，抽取后既保留完整 20–200 Hz 低频分辨率、杜绝 >204.8 kHz 跳帧漏采样，
        // 又能把 Hi-Res 波形计算量压低 2–8 倍；44.1 / 48 kHz 抽取因子为 1，结果与旧口径逐位对齐。
        var decimation = ComputeDecimationFactor(sampleRate);
        var effectiveRate = sampleRate / decimation;
        var hop = WaveformMath.HopSize(effectiveRate);
        var duration = reader.TotalTime;
        var hasKnownDuration = duration > TimeSpan.Zero;

        int frameCount;
        int columnCapacity;
        if (hasKnownDuration)
        {
            // 总列数由时长推算（缓存与渐进快照的 ColumnCount 必须一开始就稳定）。
            var totalEffectiveSamples = (long)Math.Round(duration.TotalSeconds * effectiveRate);
            frameCount = totalEffectiveSamples < WaveformMath.FftSize
                ? 0
                : (int)((totalEffectiveSamples - WaveformMath.FftSize) / hop) + 1;
            columnCapacity = WaveformMath.ColumnCountForFrames(frameCount);

            if (columnCapacity == 0)
            {
                // 短于一个 FFT 窗口（46 ms）：没有可绘制的列，直接给出完成的空快照。
                var empty = WaveformPeaks.Empty(duration, sampleRate);
                progress?.Report(empty);
                return Task.FromResult(empty);
            }
        }
        else
        {
            // 容器未声明时长（TotalTime <= 0）：动态扩容缓冲，解码结束后按实际采样帧反算时长与列数。
            frameCount = int.MaxValue;
            columnCapacity = 0;
        }

        // 始终允许动态扩容：无 Xing 头 VBR MP3 / 原始 ADTS AAC 的容器估算时长可能明显偏短，
        // 必须解码到物理 EOF 并在结尾以真实时长收口，避免波形被提前截断缓存。
        var state = new AnalysisState(
            reportedSampleRate: sampleRate,
            fftSampleRate: effectiveRate,
            hasKnownDuration ? columnCapacity : 256,
            duration,
            growable: true);
        var window = HannWindowFloat;
        var maxDecimatedPerBlock = (ReadBlockFrames / decimation) + 2;
        var work = new float[WaveformMath.FftSize + maxDecimatedPerBlock];
        var interleaved = new float[ReadBlockFrames * channels];

        var buffered = 0;
        var skipFrames = 0;
        var framesDone = 0;
        var totalDecodedFrames = 0L;
        var decimatorAcc = 0f;
        var decimatorCount = 0;
        var nextPublish = _publishChunkColumns;
        // 渐进快照一律用固定窗口（−48…0 dB）：上限锁在 0 dBFS，已发布的列不会因为后续内容更响
        // 而整体变矮 / 变高，波形在生成过程中只会向右延伸（owner 2026-11-14 反馈）。
        var (streamingFloorDb, streamingCeilingDb) = WaveformMath.StreamingWindow();

        while (true)
        {
            var read = reader.Read(interleaved, 0, interleaved.Length);
            if (read <= 0)
            {
                break;
            }

            var framesRead = read / channels;
            if (framesRead <= 0)
            {
                break;
            }

            totalDecodedFrames += framesRead;

            if (decimation == 1)
            {
                var inputStart = 0;
                if (skipFrames > 0)
                {
                    var toSkip = Math.Min(skipFrames, framesRead);
                    skipFrames -= toSkip;
                    inputStart = toSkip;
                }

                var copyFrames = framesRead - inputStart;
                if (copyFrames > 0)
                {
                    if (channels == 1)
                    {
                        Array.Copy(interleaved, inputStart, work, buffered, copyFrames);
                    }
                    else if (channels == 2)
                    {
                        var srcIdx = inputStart * 2;
                        for (var frame = 0; frame < copyFrames; frame++, srcIdx += 2)
                        {
                            work[buffered + frame] = (interleaved[srcIdx] + interleaved[srcIdx + 1]) * 0.5f;
                        }
                    }
                    else
                    {
                        var invChannels = 1f / channels;
                        for (var frame = 0; frame < copyFrames; frame++)
                        {
                            var sum = 0f;
                            var baseIndex = (inputStart + frame) * channels;
                            for (var channel = 0; channel < channels; channel++)
                            {
                                sum += interleaved[baseIndex + channel];
                            }

                            work[buffered + frame] = sum * invChannels;
                        }
                    }

                    buffered += copyFrames;
                }
            }
            else
            {
                var invDecimation = 1f / decimation;
                var invChannels = 1f / channels;
                for (var frame = 0; frame < framesRead; frame++)
                {
                    float mono;
                    if (channels == 1)
                    {
                        mono = interleaved[frame];
                    }
                    else if (channels == 2)
                    {
                        var baseIdx = frame * 2;
                        mono = (interleaved[baseIdx] + interleaved[baseIdx + 1]) * 0.5f;
                    }
                    else
                    {
                        var sum = 0f;
                        var baseIdx = frame * channels;
                        for (var channel = 0; channel < channels; channel++)
                        {
                            sum += interleaved[baseIdx + channel];
                        }

                        mono = sum * invChannels;
                    }

                    decimatorAcc += mono;
                    decimatorCount++;
                    if (decimatorCount == decimation)
                    {
                        var decimatedSample = decimatorAcc * invDecimation;
                        decimatorAcc = 0f;
                        decimatorCount = 0;
                        if (skipFrames > 0)
                        {
                            skipFrames--;
                        }
                        else
                        {
                            work[buffered++] = decimatedSample;
                        }
                    }
                }
            }

            var cursor = 0;
            var publishDue = false;
            while (buffered - cursor >= WaveformMath.FftSize)
            {
                state.AddFrame(work.AsSpan(cursor, WaveformMath.FftSize), window);
                framesDone++;
                cursor += hop;

                if (framesDone % WaveformMath.CancelCheckFrames == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (!hasKnownDuration || state.Columns < nextPublish || state.Columns >= columnCapacity)
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();

                progress?.Report(state.CreateSnapshot(state.Columns, streamingFloorDb, streamingCeilingDb, columnCountOverride: columnCapacity));
                nextPublish += _publishChunkColumns;
                publishDue = true;
            }

            // 每个读入块仅在结尾做一次极小尾段搬移（< FftSize）；若 hop >= FftSize，
            // 直接清零 buffered 并用 skipFrames 跳过多余采样，彻底避免负长度拷贝。
            if (cursor >= buffered)
            {
                skipFrames += cursor - buffered;
                buffered = 0;
            }
            else if (cursor > 0)
            {
                var remaining = buffered - cursor;
                Array.Copy(work, cursor, work, 0, remaining);
                buffered = remaining;
            }

            if (publishDue)
            {
                // 每段结束让出线程时间片，保持播放解码优先（ADR-015 §6.10），同时留在当前低优先级线程上。
                Thread.Yield();
            }
        }

        // 奇数帧时最后一列只有一帧，仍需收尾。
        state.FlushPartialColumn();

        var decodedDuration = totalDecodedFrames > 0 && sampleRate > 0
            ? TimeSpan.FromSeconds((double)totalDecodedFrames / sampleRate)
            : TimeSpan.Zero;
        if (!hasKnownDuration)
        {
            if (state.Columns == 0)
            {
                var empty = WaveformPeaks.Empty(decodedDuration, sampleRate);
                progress?.Report(empty);
                return Task.FromResult(empty);
            }

            var resolvedWindow = WaveformMath.StretchWindow(state.CollectDecibels(state.Columns));
            var resolvedFinal = state.CreateSnapshot(
                state.Columns,
                resolvedWindow.FloorDb,
                resolvedWindow.CeilingDb,
                columnCountOverride: state.Columns,
                durationOverride: decodedDuration);
            progress?.Report(resolvedFinal);
            return Task.FromResult(resolvedFinal);
        }

        // 若实际解码显著超出容器估算时长（如无 Xing 头 VBR MP3），以真实列数与真实时长输出完整波形。
        var exceededEstimate = state.Columns > columnCapacity;
        var finalColumns = exceededEstimate ? state.Columns : columnCapacity;
        var finalDuration = exceededEstimate && decodedDuration > duration ? decodedDuration : duration;

        // 完成时用全曲 p5 / p99.5 重算所有高度并发布最终快照（owner 2026-11-14 的归一化策略：
        // 分析过程中锁死窗口、零重排，只在分析完成时做这一次整曲归一化）。这也是
        // “分块分析与整曲分析逐字节一致”的保证：最终结果不依赖此前发布过哪些前缀快照。
        var finalWindow = WaveformMath.StretchWindow(state.CollectDecibels(state.Columns));
        var final = state.CreateSnapshot(
            finalColumns,
            finalWindow.FloorDb,
            finalWindow.CeilingDb,
            columnCountOverride: finalColumns,
            durationOverride: finalDuration);
        progress?.Report(final);
        return Task.FromResult(final);
    }

    internal static int ComputeDecimationFactor(int sampleRate)
    {
        var factor = 1;
        while (sampleRate >= 88200 && (sampleRate / (factor * 2)) >= 44100)
        {
            factor *= 2;
        }

        return factor;
    }

    private static float[] BuildHannWindowFloat()
    {
        var source = WaveformMath.CreateHannWindow();
        var result = new float[source.Length];
        for (var i = 0; i < source.Length; i++)
        {
            result[i] = (float)source[i];
        }

        return result;
    }

    private static int[] BuildBitReversal(int n)
    {
        var bits = (int)Math.Log2(n);
        var table = new int[n];
        for (var i = 0; i < n; i++)
        {
            var x = i;
            var rev = 0;
            for (var b = 0; b < bits; b++)
            {
                rev = (rev << 1) | (x & 1);
                x >>= 1;
            }

            table[i] = rev;
        }

        return table;
    }

    private static float[] BuildTwiddleCos(int n)
    {
        var cos = new float[n / 2];
        for (var k = 0; k < cos.Length; k++)
        {
            cos[k] = (float)Math.Cos(-2.0 * Math.PI * k / n);
        }

        return cos;
    }

    private static float[] BuildTwiddleSin(int n)
    {
        var sin = new float[n / 2];
        for (var k = 0; k < sin.Length; k++)
        {
            sin[k] = (float)Math.Sin(-2.0 * Math.PI * k / n);
        }

        return sin;
    }

    /// <summary>一次分析的累加状态（只在分析线程上访问）。</summary>
    private sealed class AnalysisState
    {
        private readonly int _reportedSampleRate;
        private readonly int _fftSampleRate;
        private readonly TimeSpan _duration;
        private readonly bool _growable;
        private readonly int _nyquist;
        private readonly int _lowFrom, _lowTo;
        private readonly int _midFrom, _midTo;
        private readonly int _highFrom, _highTo;
        private readonly double _parsevalDenominator;
        private readonly float[] _halfRe = new float[HalfFftSize];
        private readonly float[] _halfIm = new float[HalfFftSize];
        private readonly float[] _magSq = new float[HalfFftSize + 1];
        private double[] _columnRms;
        private byte[] _lowShare;
        private byte[] _midShare;
        private byte[] _highShare;

        private double _envTotal, _envLow, _envMid, _envHigh;
        private double _columnEnvelopeSum;
        private double _columnRawSquareSum;
        private double _columnLowSquareSum, _columnMidSquareSum, _columnHighSquareSum;
        private int _framesInColumn;

        public AnalysisState(int reportedSampleRate, int fftSampleRate, int capacity, TimeSpan duration, bool growable)
        {
            _reportedSampleRate = reportedSampleRate;
            _fftSampleRate = fftSampleRate;
            _duration = duration;
            _growable = growable;
            _nyquist = WaveformMath.FftSize / 2;
            Capacity = Math.Max(1, capacity);
            _columnRms = new double[Capacity];

            // 未填充的列（解码比 TotalTime 短时）按静音处理，份额是中性值，保证缓存里的
            // low+mid+high == 255 恒成立。
            _lowShare = new byte[Capacity];
            _midShare = new byte[Capacity];
            _highShare = new byte[Capacity];
            Array.Fill(_lowShare, WaveformMath.SilentShare);
            Array.Fill(_midShare, WaveformMath.SilentShare);
            Array.Fill(_highShare, WaveformMath.SilentShare);

            _lowFrom = BinAtOrAbove(WaveformMath.LowBandMinHz);
            _lowTo = BinBelow(WaveformMath.LowCrossoverHz);
            _midFrom = _lowTo + 1;
            _midTo = BinBelow(WaveformMath.HighCrossoverHz);
            _highFrom = _midTo + 1;
            _highTo = Math.Min(_nyquist, (int)Math.Floor(WaveformMath.HighBandMaxHz * WaveformMath.FftSize / _fftSampleRate));
            // 自研预计算基-2 实数 FFT 为未归一化前向 DFT，ADR-015 §6.3 的 Parseval 折算 MS_b = P_b / (N²·mean(w²))。
            _parsevalDenominator = WaveformMath.HannMeanSquare * WaveformMath.FftSize * WaveformMath.FftSize;
        }

        public int Capacity { get; private set; }

        /// <summary>已完成（或收尾）的列数。</summary>
        public int Columns { get; private set; }

        /// <summary>处理一帧 10 ms 音频：加窗 → N/2 复数打包实数 FFT → 三频段 RMS → 包络 → 攒列。</summary>
        public void AddFrame(ReadOnlySpan<float> samples, ReadOnlySpan<float> window)
        {
            var re = _halfRe;
            var im = _halfIm;
            var bitRev = HalfFftBitReversal;
            // 把 2048 点实数打包成 1024 点复数 z[m] = x[2m] + i·x[2m+1]，计算量减半且与 2048 点复数 FFT 数学等价。
            for (var m = 0; m < HalfFftSize; m++)
            {
                var rev = bitRev[m];
                var idx = m << 1;
                re[rev] = samples[idx] * window[idx];
                im[rev] = samples[idx + 1] * window[idx + 1];
            }

            var twCos = HalfFftTwiddleCos;
            var twSin = HalfFftTwiddleSin;
            for (var size = 2; size <= HalfFftSize; size <<= 1)
            {
                var half = size >> 1;
                var step = HalfFftSize / size;
                for (var start = 0; start < HalfFftSize; start += size)
                {
                    var twIdx = 0;
                    for (var k = 0; k < half; k++)
                    {
                        var wr = twCos[twIdx];
                        var wi = twSin[twIdx];
                        twIdx += step;

                        var even = start + k;
                        var odd = even + half;
                        var oRe = re[odd];
                        var oIm = im[odd];
                        var tr = wr * oRe - wi * oIm;
                        var ti = wr * oIm + wi * oRe;

                        re[odd] = re[even] - tr;
                        im[odd] = im[even] - ti;
                        re[even] += tr;
                        im[even] += ti;
                    }
                }
            }

            // 解包实数正频率幅度平方 |X[k]|²（k = 0..1024）。
            var magSq = _magSq;
            var dcRe = re[0] + im[0];
            var nyqRe = re[0] - im[0];
            magSq[0] = dcRe * dcRe;
            magSq[HalfFftSize] = nyqRe * nyqRe;

            var fullCos = FullFftTwiddleCos;
            var fullSin = FullFftTwiddleSin;
            const int quarter = HalfFftSize / 2;
            for (var k = 1; k < quarter; k++)
            {
                var nk = HalfFftSize - k;
                var r1 = re[k];
                var i1 = im[k];
                var r2 = re[nk];
                var i2 = im[nk];

                var eRe = 0.5f * (r1 + r2);
                var eIm = 0.5f * (i1 - i2);
                var oRe = 0.5f * (i1 + i2);
                var oIm = 0.5f * (r2 - r1);

                var wr = fullCos[k];
                var wi = fullSin[k];
                var tRe = wr * oRe - wi * oIm;
                var tIm = wr * oIm + wi * oRe;

                var xkRe = eRe + tRe;
                var xkIm = eIm + tIm;
                magSq[k] = xkRe * xkRe + xkIm * xkIm;

                var xnkRe = eRe - tRe;
                var xnkIm = tIm - eIm;
                magSq[nk] = xnkRe * xnkRe + xnkIm * xnkIm;
            }

            // k = N/4 特殊点：e = (re[q], 0), o = (im[q], 0), W = (0, -1) => X[q] = re[q] - i·im[q]
            var qRe = re[quarter];
            var qIm = im[quarter];
            magSq[quarter] = qRe * qRe + qIm * qIm;

            var lowRms = Rms(_lowFrom, _lowTo);
            var midRms = Rms(_midFrom, _midTo);
            var highRms = Rms(_highFrom, _highTo);
            // 总 RMS 按 ADR-015 §6.3 只合并三个频段（忽略 20 Hz 以下与 16 kHz 以上）。
            var totalRms = Math.Sqrt(lowRms * lowRms + midRms * midRms + highRms * highRms);

            _envTotal = WaveformMath.UpdateEnvelope(_envTotal, totalRms);
            _envLow = WaveformMath.UpdateEnvelope(_envLow, lowRms);
            _envMid = WaveformMath.UpdateEnvelope(_envMid, midRms);
            _envHigh = WaveformMath.UpdateEnvelope(_envHigh, highRms);

            _columnEnvelopeSum += _envTotal;
            _columnRawSquareSum += totalRms * totalRms;
            _columnLowSquareSum += _envLow * _envLow;
            _columnMidSquareSum += _envMid * _envMid;
            _columnHighSquareSum += _envHigh * _envHigh;
            _framesInColumn++;

            if (_framesInColumn >= WaveformMath.FramesPerColumn)
            {
                CompleteColumn();
            }
        }

        /// <summary>把不足两帧的最后一列也落下来（奇数帧文件）。</summary>
        public void FlushPartialColumn()
        {
            if (_framesInColumn > 0)
            {
                CompleteColumn();
            }
        }

        private void CompleteColumn()
        {
            var frames = _framesInColumn;
            var rawRms = Math.Sqrt(_columnRawSquareSum / frames);
            var envRms = _columnEnvelopeSum / frames;
            var lowRms = Math.Sqrt(_columnLowSquareSum / frames);
            var midRms = Math.Sqrt(_columnMidSquareSum / frames);
            var highRms = Math.Sqrt(_columnHighSquareSum / frames);

            if (Columns >= Capacity && _growable)
            {
                GrowCapacity();
            }

            // 索引越界保护：帧数推算比实际多时忽略多余列。
            if (Columns < Capacity)
            {
                // 静音列直接存 0：既得到高度 0，也让它不参与分位拉伸（否则长静音会把 p5 拉到 −100 dB）。
                _columnRms[Columns] = WaveformMath.IsSilent(rawRms) ? 0.0 : envRms;
                var shares = WaveformMath.IsSilent(rawRms)
                    ? (Low: WaveformMath.SilentShare, Mid: WaveformMath.SilentShare, High: WaveformMath.SilentShare)
                    : WaveformMath.QuantizeShares(lowRms, midRms, highRms);
                _lowShare[Columns] = shares.Low;
                _midShare[Columns] = shares.Mid;
                _highShare[Columns] = shares.High;
                Columns++;
            }

            _framesInColumn = 0;
            _columnEnvelopeSum = 0;
            _columnRawSquareSum = 0;
            _columnLowSquareSum = 0;
            _columnMidSquareSum = 0;
            _columnHighSquareSum = 0;
        }

        private void GrowCapacity()
        {
            var oldCapacity = Capacity;
            var newCapacity = (int)Math.Min(Array.MaxLength, Math.Max((long)oldCapacity * 2, oldCapacity + 256L));
            Array.Resize(ref _columnRms, newCapacity);
            Array.Resize(ref _lowShare, newCapacity);
            Array.Resize(ref _midShare, newCapacity);
            Array.Resize(ref _highShare, newCapacity);
            Array.Fill(_lowShare, WaveformMath.SilentShare, oldCapacity, newCapacity - oldCapacity);
            Array.Fill(_midShare, WaveformMath.SilentShare, oldCapacity, newCapacity - oldCapacity);
            Array.Fill(_highShare, WaveformMath.SilentShare, oldCapacity, newCapacity - oldCapacity);
            Capacity = newCapacity;
        }

        /// <summary>收集前 <paramref name="count"/> 列里非静音列的 dB（供分位拉伸）。</summary>
        public double[] CollectDecibels(int count) =>
            WaveformMath.CollectNonSilentDecibels(_columnRms.AsSpan(0, Math.Clamp(count, 0, Capacity)));

        /// <summary>构造一个不可变快照；数组按 <paramref name="validCount"/> 截断复制。</summary>
        public WaveformPeaks CreateSnapshot(
            int validCount,
            double floorDb,
            double ceilingDb,
            int? columnCountOverride = null,
            TimeSpan? durationOverride = null)
        {
            var targetCapacity = columnCountOverride ?? Capacity;
            var count = Math.Clamp(validCount, 0, Math.Min(Capacity, targetCapacity));
            return new WaveformPeaks
            {
                ColumnsPerSecond = WaveformMath.ColumnsPerSecond,
                ColumnCount = targetCapacity,
                ValidCount = count,
                Duration = durationOverride ?? _duration,
                SampleRate = _reportedSampleRate,
                FloorDb = floorDb,
                CeilingDb = ceilingDb,
                Height = WaveformMath.BuildHeights(_columnRms.AsSpan(0, count), floorDb, ceilingDb),
                Low = _lowShare.AsSpan(0, count).ToArray(),
                Mid = _midShare.AsSpan(0, count).ToArray(),
                High = _highShare.AsSpan(0, count).ToArray(),
            };
        }

        /// <summary>两个频段边界之间（闭区间）的 Parseval 折算 RMS。</summary>
        private double Rms(int from, int to)
        {
            if (from > to)
            {
                return 0.0;
            }

            double power = 0.0;
            var magSq = _magSq;
            for (var k = from; k <= to; k++)
            {
                // DC 与 Nyquist 不镜像，权重 1；其余 bin 的正负频率各占一半，权重 2。
                power += (double)magSq[k] * (k == 0 || k == _nyquist ? 1.0 : 2.0);
            }

            return Math.Sqrt(power / _parsevalDenominator);
        }

        /// <summary>频率 ≥ <paramref name="hz"/> 的第一个 bin（至少为 1，DC 不参与频段）。</summary>
        private int BinAtOrAbove(double hz) =>
            Math.Clamp(
                (int)Math.Ceiling(hz * WaveformMath.FftSize / _fftSampleRate),
                1,
                _nyquist);

        /// <summary>频率严格小于 <paramref name="hz"/> 的最后一个 bin。</summary>
        private int BinBelow(double hz) =>
            Math.Clamp(
                (int)Math.Ceiling(hz * WaveformMath.FftSize / _fftSampleRate) - 1,
                0,
                _nyquist);
    }
}
