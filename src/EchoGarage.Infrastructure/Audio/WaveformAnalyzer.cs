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
    private static readonly int[] FftBitReversal = BuildBitReversal(WaveformMath.FftSize);
    private static readonly float[] FftTwiddleCos = BuildTwiddleCos(WaveformMath.FftSize);
    private static readonly float[] FftTwiddleSin = BuildTwiddleSin(WaveformMath.FftSize);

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
        var hop = WaveformMath.HopSize(sampleRate);
        var duration = reader.TotalTime;
        var hasKnownDuration = duration > TimeSpan.Zero;

        int frameCount;
        int columnCapacity;
        if (hasKnownDuration)
        {
            // 总列数由时长推算（缓存与渐进快照的 ColumnCount 必须一开始就稳定）。
            var totalSamples = (long)Math.Round(duration.TotalSeconds * sampleRate);
            frameCount = totalSamples < WaveformMath.FftSize
                ? 0
                : (int)((totalSamples - WaveformMath.FftSize) / hop) + 1;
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

        var state = new AnalysisState(
            sampleRate,
            hasKnownDuration ? columnCapacity : 256,
            duration,
            growable: !hasKnownDuration);
        var window = HannWindowFloat;
        var work = new float[WaveformMath.FftSize + ReadBlockFrames];
        var interleaved = new float[ReadBlockFrames * channels];

        var buffered = 0;
        var skipFrames = 0;
        var framesDone = 0;
        var totalDecodedFrames = 0L;
        var nextPublish = _publishChunkColumns;
        // 渐进快照一律用固定窗口（−48…0 dB）：上限锁在 0 dBFS，已发布的列不会因为后续内容更响
        // 而整体变矮 / 变高，波形在生成过程中只会向右延伸（owner 2026-11-14 反馈）。
        var (streamingFloorDb, streamingCeilingDb) = WaveformMath.StreamingWindow();

        while (!hasKnownDuration || framesDone < frameCount)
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

            var cursor = 0;
            var publishDue = false;
            while (buffered - cursor >= WaveformMath.FftSize && (!hasKnownDuration || framesDone < frameCount))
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

                progress?.Report(state.CreateSnapshot(state.Columns, streamingFloorDb, streamingCeilingDb));
                nextPublish += _publishChunkColumns;
                publishDue = true;
            }

            // 每个读入块仅在结尾做一次极小尾段搬移（< FftSize）；若 hop >= FftSize（> 204.8 kHz），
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

        if (!hasKnownDuration)
        {
            var resolvedDuration = totalDecodedFrames > 0 && sampleRate > 0
                ? TimeSpan.FromSeconds((double)totalDecodedFrames / sampleRate)
                : TimeSpan.Zero;
            if (state.Columns == 0)
            {
                var empty = WaveformPeaks.Empty(resolvedDuration, sampleRate);
                progress?.Report(empty);
                return Task.FromResult(empty);
            }

            var resolvedWindow = WaveformMath.StretchWindow(state.CollectDecibels(state.Columns));
            var resolvedFinal = state.CreateSnapshot(
                state.Columns,
                resolvedWindow.FloorDb,
                resolvedWindow.CeilingDb,
                columnCountOverride: state.Columns,
                durationOverride: resolvedDuration);
            progress?.Report(resolvedFinal);
            return Task.FromResult(resolvedFinal);
        }

        // 完成时用全曲 p5 / p99.5 重算所有高度并发布最终快照（owner 2026-11-14 的归一化策略：
        // 分析过程中锁死窗口、零重排，只在分析完成时做这一次整曲归一化）。这也是
        // “分块分析与整曲分析逐字节一致”的保证：最终结果不依赖此前发布过哪些前缀快照。
        var finalWindow = WaveformMath.StretchWindow(state.CollectDecibels(state.Columns));
        var final = state.CreateSnapshot(columnCapacity, finalWindow.FloorDb, finalWindow.CeilingDb);
        progress?.Report(final);
        return Task.FromResult(final);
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
        private readonly int _sampleRate;
        private readonly TimeSpan _duration;
        private readonly bool _growable;
        private readonly int _nyquist;
        private readonly int _lowFrom, _lowTo;
        private readonly int _midFrom, _midTo;
        private readonly int _highFrom, _highTo;
        private readonly double _parsevalDenominator;
        private readonly float[] _re = new float[WaveformMath.FftSize];
        private readonly float[] _im = new float[WaveformMath.FftSize];
        private double[] _columnRms;
        private byte[] _lowShare;
        private byte[] _midShare;
        private byte[] _highShare;

        private double _envTotal, _envLow, _envMid, _envHigh;
        private double _columnEnvelopeSum;
        private double _columnRawSquareSum;
        private double _columnLowSquareSum, _columnMidSquareSum, _columnHighSquareSum;
        private int _framesInColumn;

        public AnalysisState(int sampleRate, int capacity, TimeSpan duration, bool growable)
        {
            _sampleRate = sampleRate;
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
            _highTo = Math.Min(_nyquist, (int)Math.Floor(WaveformMath.HighBandMaxHz * WaveformMath.FftSize / sampleRate));
            // 自研预计算基-2 FFT 为未归一化前向 DFT，ADR-015 §6.3 的 Parseval 折算 MS_b = P_b / (N²·mean(w²))。
            _parsevalDenominator = WaveformMath.HannMeanSquare * WaveformMath.FftSize * WaveformMath.FftSize;
        }

        public int Capacity { get; private set; }

        /// <summary>已完成（或收尾）的列数。</summary>
        public int Columns { get; private set; }

        /// <summary>处理一帧 10 ms 音频：加窗 → 预计算基-2 FFT → 三频段 RMS → 包络 → 攒列。</summary>
        public void AddFrame(ReadOnlySpan<float> samples, ReadOnlySpan<float> window)
        {
            var re = _re;
            var im = _im;
            var bitRev = FftBitReversal;
            for (var i = 0; i < WaveformMath.FftSize; i++)
            {
                var rev = bitRev[i];
                re[rev] = samples[i] * window[i];
                im[rev] = 0f;
            }

            // 第一级（size=2）：虚部全 0，wr=1, wi=0，省去无意义乘法。
            for (var i = 0; i < WaveformMath.FftSize; i += 2)
            {
                var a = re[i];
                var b = re[i + 1];
                re[i] = a + b;
                re[i + 1] = a - b;
            }

            var twCos = FftTwiddleCos;
            var twSin = FftTwiddleSin;
            for (var size = 4; size <= WaveformMath.FftSize; size <<= 1)
            {
                var half = size >> 1;
                var step = WaveformMath.FftSize / size;
                for (var start = 0; start < WaveformMath.FftSize; start += size)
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
                SampleRate = _sampleRate,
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
            for (var k = from; k <= to; k++)
            {
                var r = _re[k];
                var im = _im[k];
                var magnitude = (double)r * r + (double)im * im;
                // DC 与 Nyquist 不镜像，权重 1；其余 bin 的正负频率各占一半，权重 2。
                power += magnitude * (k == 0 || k == _nyquist ? 1.0 : 2.0);
            }

            return Math.Sqrt(power / _parsevalDenominator);
        }

        /// <summary>频率 ≥ <paramref name="hz"/> 的第一个 bin（至少为 1，DC 不参与频段）。</summary>
        private int BinAtOrAbove(double hz) =>
            Math.Clamp(
                (int)Math.Ceiling(hz * WaveformMath.FftSize / _sampleRate),
                1,
                _nyquist);

        /// <summary>频率严格小于 <paramref name="hz"/> 的最后一个 bin。</summary>
        private int BinBelow(double hz) =>
            Math.Clamp(
                (int)Math.Ceiling(hz * WaveformMath.FftSize / _sampleRate) - 1,
                0,
                _nyquist);
    }
}
