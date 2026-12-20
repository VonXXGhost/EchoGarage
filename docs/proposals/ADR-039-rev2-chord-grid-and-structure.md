# 提案：ADR-039（Rev.2 修订）— 多行小节网格、曲式段落对齐与高帧率渲染

- **状态**：Proposed（2026-12-20，待 owner 审阅批准后合并入 [ADR-039](../adr/ADR-039-now-playing-chord-visualization.md)）
- **关联 ADR**：[ADR-039](../adr/ADR-039-now-playing-chord-visualization.md)、[ADR-023](../adr/ADR-023-playback-visualizer.md)

## 背景与实机反馈

v1.1.0 首次实机验收（RTX 3060 12 GB，4 分 15 秒曲目约 28 秒完成分析）验证了 SheetSage2 识别精度，但暴露了两个体验问题：

1. **信息密度过低**：单行横向滚动条把 200–300 DIP 高度浪费在单个极高的和弦条上，一屏只能看 6–8 个和弦，且短和弦（< 32 px）曾漏掉下方罗马数字。
2. **滚动帧率偏低**：原实现依赖 200 ms `DispatcherTimer` 硬重置锚点 + 每帧重复创建 `FormattedText`/`Pen`/`PushOpacity`/`RectangleGeometry` + 对滚动坐标调用 `SnapX`，导致视觉掉帧与 5 Hz 轻微顿挫。

## 修订决策

### 1. 启用 SheetSage2 原生 `structure` 曲式识别（Schema v10）

- 推理 `prompts` 扩展为 `["timestamp", "downbeat_meter", "structure", "key", "chord_full"]`（仍跳过 `melody_full`，每首歌仅增约 10–25 个段落 token，耗时增量 < 0.2 秒）。
- `SqliteDatabase` 新增 `PRAGMA user_version = 10` 迁移：`ALTER TABLE track_chord_cache ADD COLUMN SectionsJson TEXT NULL;`，向后兼容旧库并完整保留用户 `ManualKeyOverride`。
- `SheetSage2EngineManager.EngineVersion` 由 `1` 升至 `2`，已有 v1 缓存行在下次播放时自动升级补齐段落标注。

### 2. 默认改用 ChordTube 风格多行小节网格（保留单行时间轴可切换）

- 新增纯 Core 构建器 `ChordMeasureGridBuilder`：
  - 按真实强拍切分音乐小节（支持曲首「弱起」与中途变拍号），过滤 ≤ 80 ms 跨小节边缘抖动；
  - 将 `structure` 曲式段落边界对齐到最近强拍，**保证每个段落（前奏 / 主歌 / 导歌 / 副歌 / 桥段 / 间奏 / 尾奏）及每次转调的首小节严格在新行第 1 列左对齐**；
  - 跨小节延续和弦以括号弱化显示（如 `(Am7) / (VIm7)`）；
  - 每行自适应 4 / 3 / 2 小节，常规窗口同屏可见 12–16 个完整小节（24–40 个和弦），支持滚轮自由浏览全曲与「回到当前」一键恢复跟随。
- `ChordDisplaySettings.LayoutMode` 默认 `MeasureGrid`，同时保留 `Timeline` 单行横向滚动模式供一键切换。

### 3. 高帧率零分配渲染管线

- 接入实时音频时钟 `LivePositionProvider`（读取 `IPlaybackEngine.Position`）+ `Stopwatch` 单调平滑锁相环（PLL），彻底消除 200 ms 定时器的 5 Hz 顿挫。
- 彻底移除逐帧 `PushOpacity`、逐块圆角 `PushClip` 与逐帧 `new FormattedText` / `new Pen` / `new Typeface` 分配；改为预计算冻结画刷/画笔、预格式化小节网格与有界 `FormattedText` 缓存，并在单行滚动中取消对动态坐标的整数像素取整，使稳态绘制耗时降至亚毫秒级并跑满显示器原生刷新率（受 `FrameRateLimit` 约束）。
- 额外修正：经过减七和弦（`#Idim7` / `#IIdim7`）级数拼写、后台预分析 `CancellationTokenSource` 释放竞态、Worker 启动超时误吞为静默取消。
