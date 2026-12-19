# 提案区（Pending proposals）

本目录只放**尚未获得 owner 批准**的 ADR / KB 提案；已批准文档在 `docs/adr/`、`docs/kb/`。

## 流程

1. 在本目录新建 `ADR-xxx-*.md` 或 `KB-xxx-*.md`：写清背景、决策、理由、后果与备选方案。
2. 在会话里向 owner 说明变更点与理由。
3. owner 明确同意后，把文件移动到 `docs/adr/`（并更新 `docs/adr/ADR-index.md`）或 `docs/kb/`；提案文件不保留副本。
4. 未经同意，不得直接修改 `docs/adr/` 与 `docs/kb/` 中已生效的文档。

## 当前状态

- 当前没有待批准的提案。

2026-12-19 批准的 ADR-039（「正在播放」页和弦分析可视化、外置高精度引擎 SheetSage2 一键镜像部署与缓存持久化）与 KB-022（ACR 技术调研、SheetSage2 架构剖析、国内镜像部署与罗马数字关系大调记谱规范）已移入 `docs/adr/ADR-039-now-playing-chord-visualization.md` 与 `docs/kb/KB-022-chord-recognition-research.md`（同步补充 ADR-001 / ADR-003 / ADR-006 / ADR-023 / ADR-031 并更新索引），提案文件已删除。

2026-12-19 批准的 ADR-036 修订（分轨多 FILE 型 CUE 的扫描边界与 `REM DISCNUMBER` / `CATALOG` 补充）已并入
`docs/adr/ADR-036-cue-single-file-album.md` 并更新 `docs/adr/ADR-index.md`，提案文件已删除。

2026-12-18 批准的 ADR-038（软件级按日真实播放时长统计）已移入 `docs/adr/ADR-038-playback-duration-stats.md`
（同步补充 ADR-003 / ADR-006 数据边界说明并更新 `docs/adr/ADR-index.md`），提案文件已删除。

2026-12-12 批准的 ADR-037（内置 Audio-Only LGPL FFmpeg 7.1.6 解码器并新增 ALAC / Opus / OGG / APE 支持）已移入
`docs/adr/ADR-037-ffmpeg-audio-decoder-and-formats.md`（同步修订 ADR-001 / ADR-009 / ADR-017 / ADR-020 / ADR-036 与 KB-001），
同日批准的 ADR-015 修订（首次启动默认进度条改为波形视图）已并入 `docs/adr/ADR-015-waveform-seekbar.md`，
同步更新 `docs/adr/ADR-index.md`，提案文件已删除。

2026-12-12 批准的 ADR-005 / ADR-013 修订（内置「默认分组」预设并设为初始默认布局）已并入
`docs/adr/ADR-005-playlist-view-layouts.md` 与 `docs/adr/ADR-013-secondary-row-info-and-composer.md`，
同步更新 `docs/adr/ADR-index.md`，提案文件已删除。
2026-12-12 批准的 ADR-036（CUE 单文件专辑支持）已移入 `docs/adr/ADR-036-cue-single-file-album.md`（状态 Accepted）
并更新 `docs/adr/ADR-index.md`，提案文件已删除。
2026-12-10 批准的 ADR-035（流派字典）已移入 `docs/adr/ADR-035-genre-dictionary.md`（状态 Accepted）
并更新 `docs/adr/ADR-index.md`，提案文件已删除。
2026-12-02 批准的 ADR-034 增补（规则半速/倍速计入主 BPM 与 `100–200 BPM` 主速优选）已并入
`docs/adr/ADR-034-bpm-measurement-and-caching.md`（§10）并更新 `docs/adr/ADR-index.md`，提案文件已删除。
2026-11-26 批准的 ADR-034 增补（变速曲目分段 BPM 识别、SQLite schema v6 与进度条比例可视化）已并入
`docs/adr/ADR-034-bpm-measurement-and-caching.md`（§10），提案文件已删除。
2026-11-25 批准的 ADR-034（「正在播放」页 BPM 测量、ONNX/DirectML 推理、缓存持久化与 Tap 修正）与 KB-021
（BPM 调研、Beat This! 管线、OLS Tap 测速与标签规范）已移入 `docs/adr/ADR-034-bpm-measurement-and-caching.md`
与 `docs/kb/KB-021-bpm-estimation-research.md`（同步修订 ADR-001 / ADR-003 并更新索引），提案文件已删除。
2026-11-24 批准的 ADR-016 修订 A1（标点键捕获与音量快捷键）已并入
`docs/adr/ADR-016-search-hotkeys-playback-mode.md`（§5.1 / §5.2 / §5.4），提案文件已删除。
2026-11-22 批准的 ADR-023 修订（独占模式输出缓冲区、格式协商与可视化回调节奏）已按页首合并规则
并入 `docs/adr/ADR-023-playback-visualizer.md`（§18），提案文件已删除。
2026-11-22 批准的 ADR-032（输出设备热插拔检测与“上次使用的设备”记忆）已移入
`docs/adr/ADR-032-audio-output-device-hotplug.md`；同日批准的 ADR-033（按输出设备与模式记忆音量、
按模式设置音量上限）已移入 `docs/adr/ADR-033-output-volume-memory-and-ceiling.md`。
2026-11-21 批准的提案已分别并入 `docs/adr/ADR-030-…`、`docs/adr/ADR-003-files-are-truth.md`、
`docs/adr/ADR-015-waveform-seekbar.md` 与 `docs/kb/KB-008-grouped-cover-and-layout-persistence.md`。

历史提案的批准 / 撤回记录见 `docs/adr/ADR-index.md` 文末的“批准记录”，本文件不再逐条重复。
