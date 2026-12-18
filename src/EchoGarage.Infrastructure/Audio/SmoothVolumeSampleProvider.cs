using NAudio.Wave;

namespace EchoGarage.Infrastructure.Audio;

/// <summary>
/// 带微淡入 / 微淡出（约 5–10 ms）的浮点样本音量提供器，用于消除播放开始、暂停、
/// 跳转和音量阶跃调节时的咔哒声（de-click）。音频回调线程每帧对所有声道施加同一增益，
/// 避免左右声道相位/包络失衡。
/// </summary>
public sealed class SmoothVolumeSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _rampFrames;
    private readonly ManualResetEventSlim _fadeOutEvent = new(false);
    private float _currentGain;
    private float _targetGain;
    private int _fadeInRequested;
    private int _fadingOut;
    private int _fadeOutCompleted;

    public SmoothVolumeSampleProvider(ISampleProvider source, float initialGain, double rampMilliseconds = 8.0)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _rampFrames = Math.Max(1, (int)Math.Round(
            Math.Max(8000, source.WaveFormat.SampleRate) * Math.Clamp(rampMilliseconds, 1.0, 50.0) / 1000.0));
        _targetGain = float.IsFinite(initialGain) ? Math.Clamp(initialGain, 0f, 1f) : 0f;
        _currentGain = 0f;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public float TargetGain
    {
        get => Volatile.Read(ref _targetGain);
        set
        {
            var clamped = float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;
            Volatile.Write(ref _targetGain, clamped);
        }
    }

    public bool IsFadeOutComplete => Volatile.Read(ref _fadeOutCompleted) != 0;

    /// <summary>请求下次读取从 0 增益微淡入到当前目标音量（用于 Play / Seek 恢复）。</summary>
    public void TriggerFadeIn()
    {
        // 先清零淡出标记并复位淡出完成事件，再置位淡入请求，避免音频线程在两步之间误将淡入当作淡出完成。
        Volatile.Write(ref _fadingOut, 0);
        Volatile.Write(ref _fadeOutCompleted, 0);
        _fadeOutEvent.Reset();
        Volatile.Write(ref _fadeInRequested, 1);
    }

    /// <summary>开始向 0 增益微淡出（用于 Pause / Seek 暂停前消噪）。</summary>
    public void BeginFadeOut()
    {
        Volatile.Write(ref _fadeOutCompleted, 0);
        _fadeOutEvent.Reset();
        Volatile.Write(ref _fadingOut, 1);
    }

    /// <summary>等待淡出完成到零增益；若已完成则立即返回 true。</summary>
    public bool WaitForFadeOut(int timeoutMilliseconds)
    {
        if (IsFadeOutComplete)
        {
            return true;
        }

        return _fadeOutEvent.Wait(Math.Max(0, timeoutMilliseconds));
    }

    public int Read(float[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        if (read <= 0)
        {
            if (Volatile.Read(ref _fadingOut) != 0)
            {
                _currentGain = 0f;
                MarkFadeOutComplete();
            }

            return read;
        }

        if (Interlocked.Exchange(ref _fadeInRequested, 0) != 0)
        {
            _currentGain = 0f;
        }

        var channels = Math.Max(1, WaveFormat.Channels);
        var fadingOut = Volatile.Read(ref _fadingOut) != 0;
        var goal = fadingOut ? 0f : Volatile.Read(ref _targetGain);
        var step = 1f / _rampFrames;

        if (MathF.Abs(_currentGain - goal) < 1e-6f)
        {
            _currentGain = goal;
            if (fadingOut)
            {
                ClearSamples(buffer, offset, read);
                MarkFadeOutComplete();
            }
            else if (_currentGain == 0f)
            {
                ClearSamples(buffer, offset, read);
            }
            else if (_currentGain != 1f)
            {
                for (var i = 0; i < read; i++)
                {
                    buffer[offset + i] *= _currentGain;
                }
            }

            return read;
        }

        var index = 0;
        while (index < read)
        {
            if (_currentGain < goal)
            {
                _currentGain = MathF.Min(goal, _currentGain + step);
            }
            else if (_currentGain > goal)
            {
                _currentGain = MathF.Max(goal, _currentGain - step);
            }

            var frameEnd = Math.Min(read, index + channels);
            var gain = _currentGain;
            for (var i = index; i < frameEnd; i++)
            {
                buffer[offset + i] *= gain;
            }

            index = frameEnd;
        }

        if (fadingOut && MathF.Abs(_currentGain) < 1e-6f)
        {
            _currentGain = 0f;
            MarkFadeOutComplete();
        }

        return read;
    }

    private void MarkFadeOutComplete()
    {
        if (Interlocked.Exchange(ref _fadeOutCompleted, 1) == 0)
        {
            _fadeOutEvent.Set();
        }
    }

    private static void ClearSamples(float[] buffer, int offset, int count)
    {
        for (var i = 0; i < count; i++)
        {
            buffer[offset + i] = 0f;
        }
    }
}
