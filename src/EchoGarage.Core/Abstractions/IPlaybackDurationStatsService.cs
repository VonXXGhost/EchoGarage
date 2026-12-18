using EchoGarage.Core.Models;

namespace EchoGarage.Core.Abstractions;

/// <summary>
/// 真实播放时长累加抽头：由音频输出链在渲染有效音频帧后调用。
/// 实现必须无锁、无分配、不阻塞，以便在 WASAPI 实时音频回调线程中直接调用。
/// </summary>
public interface IPlaybackDurationSink
{
    /// <summary>记录已真实输出给音频设备的有效音频帧时长（单位：ticks，1 秒 = 10,000,000 ticks）。</summary>
    void RecordRenderedTicks(long ticks);
}

/// <summary>
/// 软件级按日播放时长统计服务：独立于媒体库缓存与软件配置，按本地自然日持久累计真实播放时长。
/// </summary>
public interface IPlaybackDurationStatsService : IPlaybackDurationSink, IDisposable
{
    /// <summary>持久化文件路径（默认 <c>EchoGarageData/data/playback-stats.json</c>）。</summary>
    string StatsFilePath { get; }

    /// <summary>是否启用播放时长记录（与设置项同步，关闭后停止累加且不再写入）。</summary>
    bool IsEnabled { get; set; }

    /// <summary>当前进程是否因诊断模式（如 <c>--screenshot</c> / <c>--play-file</c>）被抑制记录。</summary>
    bool IsSuppressed { get; }

    /// <summary>在后台预热阶段懒加载既有统计文件，不阻塞主窗口启动。</summary>
    Task WarmupAsync(CancellationToken cancellationToken = default);

    /// <summary>结算当前内存增量并返回最新的累计播放时长快照。</summary>
    Task<PlaybackDurationSummary> GetSummaryAsync(CancellationToken cancellationToken = default);

    /// <summary>接收播放器状态切换通知：播放中维持周期结算与 60 s 兜底落盘，暂停 / 停止触发短防抖落盘。</summary>
    void NotifyPlaybackStateChanged(AudioPlaybackState state);

    /// <summary>异步结算并落盘未保存增量。</summary>
    Task FlushAsync(CancellationToken cancellationToken = default);

    /// <summary>退出路径同步结算并原子落盘（不可在退出时 await 的场景使用）。</summary>
    void FlushImmediately();
}
