using NAudio.Wave;

namespace EchoGarage.Infrastructure.Audio;

/// <summary>
/// 把 WAVE_FORMAT_EXTENSIBLE 的容器格式换成标准 PCM / float 格式后交给 NAudio 的采样转换器消费。
/// 采样数据布局不变（块对齐必须一致），只改对外声明的格式；读取时向下取整到完整帧，
/// 因为 <see cref="WaveFileReader"/> 会以 “Must read complete blocks” 拒绝非整块的请求
/// （24-bit 立体声 blockAlign=6，采样转换器按 3 字节/采样请很容易落在半个块上）。
/// </summary>
internal sealed class NormalizedWaveStream : WaveStream
{
    private readonly WaveStream _inner;
    private readonly WaveFormat _waveFormat;

    public NormalizedWaveStream(WaveStream inner, WaveFormat waveFormat)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(waveFormat);
        if (waveFormat.BlockAlign != inner.WaveFormat.BlockAlign)
        {
            throw new ArgumentException("规范化格式的块对齐必须与容器一致。", nameof(waveFormat));
        }

        _inner = inner;
        _waveFormat = waveFormat;
    }

    public override WaveFormat WaveFormat => _waveFormat;

    public override long Length => _inner.Length;

    public override long Position
    {
        get => _inner.Position;
        // 跳转目标必须落在完整帧边界上：WaveFileReader 按字节定位，半个帧会让左右声道错位。
        set
        {
            var aligned = value - (value % WaveFormat.BlockAlign);
            _inner.Position = aligned < 0 ? 0 : aligned;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var completeBytes = count - (count % WaveFormat.BlockAlign);
        return completeBytes <= 0 ? 0 : _inner.Read(buffer, offset, completeBytes);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
