# 架构决策记录索引（ADR Index）

EchoGarage 的每个重要取舍都记录在这里。ADR 一经批准即生效；实现与 ADR 冲突时先讨论，不默默违背。

- 状态说明：`Accepted` = owner 已批准；`Proposed` = 待 owner 批准（放在 `docs/proposals/`，不进入本目录）。
- 变更流程：新增 / 修改 ADR 时先写提案 → owner 同意 → 移入 `docs/adr/` 并更新本索引。
- 编号说明：ADR-011 为已撤回的历史提案编号，未复用，因此编号从 012 顺延；该编号不对应任何文件。
- 2026-11-19 合并整理（owner 指示）：内容相近的修订案与主 ADR 合并，只保留主编号文件：
  ADR-015-A1 / A2 → ADR-015；ADR-021-A1 → ADR-021；ADR-023-A1 → ADR-023；ADR-026 → ADR-016；
  ADR-027 → ADR-025；ADR-029 → ADR-014。被合并编号不再单独维护，仅在新文件“修订记录”中保留追溯说明。

| 编号 | 标题 | 状态 | 日期 | 一句话结论 |
| --- | --- | --- | --- | --- |
| [ADR-001](ADR-001-platform-and-stack.md) | 平台与技术栈 | Accepted | 2026-11-09（2026-11-16 修订主题；2026-11-25 增补 BPM；2026-12-12 改用内置 FFmpeg 解码；2026-12-19 增补外置和弦引擎；2026-12-20 升级 Tsumugi-Chords） | .NET 10 + WPF + NAudio + 内置 Audio-Only LGPL FFmpeg 7.1.6（ADR-037）+ TagLib# + SQLite；支持多主题（ADR-024）；BPM 离线测量按需懒加载 ONNX Runtime DirectML + Beat This! small0（ADR-034）；和弦分析采用零内置权重的外置一键镜像隔离引擎 `Tsumugi-Chords + SheetSage2-Refined`（ADR-039，非和弦零开销） |
| [ADR-002](ADR-002-layered-architecture.md) | 分层架构与组合根 | Accepted | 2026-11-09 | Core / Infrastructure / App 单向依赖，能力经接口暴露，AppHost 统一装配 |
| [ADR-003](ADR-003-files-are-truth.md) | 文件即真相——标签、封面与元数据缓存 | Accepted | 2026-11-09（2026-11-21 补充容量上限；2026-11-25 增补手动 BPM 状态；2026-12-18 增补播放时长账本边界） | 标签 / 时长 / 封面从文件读取，数据库只做缓存；播放计数 / 评分及未落盘手动修正 BPM（ADR-034）等软件状态除外；软件级按日播放时长统计独立存于 `playback-stats.json`（ADR-038）；封面缓存键由 `CoverKeyFactory` 生成；封面缓存内存上限 1 GB（字节 LRU）+ 磁盘上限默认 2 GB，解码尺寸随 DPI |
| [ADR-004](ADR-004-playlist-model.md) | 播放列表模型（普通 / 智能 / 默认） | Accepted | 2026-11-09（2026-12-02 增补 schema v7；2026-12-18 增补 schema v8） | 普通列表存显式条目，智能列表存条件；默认列表由外部打开覆盖；媒体库外条目由 ADR-018 刷新；schema v7 新增 `IX_playlist_items_TrackPath`，schema v8 新增 `IX_tracks_Library_Folder` |
| [ADR-005](ADR-005-playlist-view-layouts.md) | 每个播放列表独立的显示布局与预设 | Accepted | 2026-11-09（2026-12-12 修订内置「默认分组」） | 每个播放列表独立记忆列显示 / 宽度 / 顺序 / 排序，全局预设内置「默认分组 / 标准 / 简洁 / 文件管理」且以「默认分组」为初始默认布局；排序列只需能映射到 `ColumnCatalog`，允许隐藏列排序 |
| [ADR-006](ADR-006-settings-vs-library.md) | 配置与媒体库分离、缓存目录可配置 | Accepted | 2026-11-09（2026-12-18 增补播放时长账本） | `settings.json`、`library.db` 与 `playback-stats.json`（ADR-038）分离；默认便携到 exe 旁 `EchoGarageData`；导出配置不含媒体库内容与播放统计账本 |
| [ADR-007](ADR-007-file-watching.md) | 文件监听与缓存失效 | Accepted | 2026-11-09 | FileSystemWatcher + 去抖，增量比对大小与修改时间；封面失效规则见 ADR-003 |
| [ADR-008](ADR-008-single-instance-default-player.md) | 单实例与默认播放器行为 | Accepted | 2026-11-09 | 命名互斥体 + 管道转发；文件关联是可选、手动、按格式勾选的操作，只写打开方式候选，不覆盖默认处理程序 |
| [ADR-009](ADR-009-wasapi-audio-pipeline.md) | WASAPI 音频管线 | Accepted | 2026-11-09（2026-11-22 修订 §8；2026-12-02 修订 §4；2026-12-12 修订 §1/§7） | 共享模式走混音格式；独占模式按设备格式阶梯重采样，失败临时回退共享（不改写设置并状态栏提示）；解码器为共享句柄的 `SharedAudioFileReader`（WAV/AIFF 原生 + 内置 FFmpeg 7.1.6，ADR-020 / ADR-037） |
| [ADR-010](ADR-010-metadata-cache-invalidation.md) | 媒体库缓存的“可用性”失效条件 | Accepted | 2026-11-11 | 缓存行缺少时长（`DurationMs <= 0`）视为失效并在扫描时重建；启动时自动修复旧缓存 |
| [ADR-012](ADR-012-test-playback-volume.md) | 测试运行时的输出音量 | Accepted | 2026-11-12 | 实际运行并播放音频的测试必须先静音 / 调到最低音量（音量相关测试除外），并使用独立数据目录副本 |
| [ADR-013](ADR-013-secondary-row-info-and-composer.md) | 列表行次要信息与作曲家标签 | Accepted | 2026-11-14（2026-12-12 修订默认布局初始态） | 每列可选次行复合格式（20 个占位符，属性默认关闭、初始「默认分组」预设启用、填格式自动启用）；Composer 标签贯通文件 / 缓存 / 编辑；SQLite schema v2（v3 / v4 见 ADR-014）；两行渲染 |
| [ADR-014](ADR-014-cache-repair-migrations.md) | 缓存修复迁移：schema v3 回填作曲家 / schema v4 Apple 音轨号自愈 | Accepted | 2026-11-14（2026-11-18 并入 schema v4，原 ADR-029） | 统一以 `DurationMs <= 0` = 缓存失效：schema v3 把 `FolderId IS NOT NULL` 的旧行清零回填 Composer；schema v4 把 `.m4a/.mp4/.m4b` 且 `TrackNumber = 0` 的行清零，重读旧式 Apple 音轨号 |
| [ADR-015](ADR-015-waveform-seekbar.md) | 播放进度条的波形视图（Waveform Seek Bar） | Accepted | 2026-11-14（2026-11-16 并入 A1/A2；2026-11-21 修订几何；2026-12-12 修订默认波形） | 进度条默认采用整曲三频段波形（可一键切回滑块，已有配置保留原值）：三层堆叠、动态范围窗口只向下放宽（`MinimumStretchDb` 30 dB）、已播放区 26% 观感（单遍绘制 + 轨道底色覆盖）、每频段一条阶梯折线 `StreamGeometry`、50 列/秒 EGWV 缓存 + LRU、点击 / 拖动跳转 |
| [ADR-016](ADR-016-search-hotkeys-playback-mode.md) | 列表搜索、可配置与全局快捷键、播放模式、年份原文显示、媒体键、播放列表管理与单曲循环 | Accepted | 2026-11-14（2026-11-19 并入原 ADR-026；2026-11-24 批准修订 A1；2026-12-02 增补 SMTC） | 列宽拖拽即时落盘；内联搜索 + Ctrl+F 高级搜索；快捷键可配置且可选全局注册；播放模式三态（顺序 / 随机 / 单曲循环）；年份保留原文 `YearText`（不落库）；媒体键默认控制播放；媒体库 / 播放列表导航右键管理；标点键与小键盘运算符可绑定；音量 ±5% 快捷键与滚轮共用步进；纯 WinRT COM 互操作集成 Windows SMTC |
| [ADR-017](ADR-017-audio-conversion.md) | 音频转换（编码转换） | Accepted | 2026-11-14（2026-11-19 由 ADR-028 修订；2026-11-27 修订文件名清洗与结果窗口） | 预设驱动的转换器：格式 / 输出位置 / 文件名模板 / 高质量重采样 / 标签复制，右键与快捷键触发；响度增益与 SSRC 延迟补偿见 ADR-028；`*` 清洗为 `x`，完成 / 取消提示并入进度窗口结果列表 |
| [ADR-018](ADR-018-track-metadata-refresh.md) | 播放列表外部文件的标签缓存刷新策略 | Accepted | 2026-11-14 | 外部文件缓存行按 `FileSize` + `ModifiedAtUtc` 比对，窗口激活 / 切换来源时后台刷新标签，不阻塞列表加载 |
| [ADR-019](ADR-019-tag-editor-and-cover-conversion.md) | 标签编辑页重设计、额外标签展示、封面 JPG 转换与多文件批量编辑 | Accepted | 2026-11-14（2026-11-15 修订） | `#` 列显示「碟片号.音轨号」；标签编辑改两列表格 + 其他标签可编辑；封面可转 JPG 并限制最大边长；支持多文件批量编辑 |
| [ADR-020](ADR-020-playing-file-write-lock.md) | 播放中文件的标签写入（共享句柄 + 临时副本原子替换） | Accepted | 2026-11-14 | 播放器共享句柄 + 写标签时临时副本 `File.Replace` 原子替换，播放中改标签不再中断播放 |
| [ADR-021](ADR-021-file-operations.md) | 歌曲右键菜单「文件操作」（复制到 / 移动到 / 删除到回收站） | Accepted | 2026-11-15（2026-11-16 并入原 ADR-021-A1） | 级联目标目录（设置页记忆、最多 20 个）+ 同目录重名递增不覆盖 + 回收站删除；移动 / 删除后同步 `tracks` 与 `playlist_items.TrackPath`，删除成功同时清理所有普通播放列表条目 |
| [ADR-022](ADR-022-web-tag-search.md) | Web 搜索标签（第一阶段：Apple Music 日本网页源） | Accepted | 2026-11-15 | 独立三步窗口：Apple Music 网页搜索 / 专辑详情 → 专辑级 + 歌曲级预览与字段勾选 → 音轨号自动匹配 + 拖拽纠正；可配置代理与字段记忆 |
| [ADR-023](ADR-023-playback-visualizer.md) | 右栏「播放可视化」（分段频谱图 + 渲染帧率上限） | Accepted | 2026-11-15（2026-11-16 并入原 ADR-023-A1；2026-11-22 并入独占模式缓冲区 / 格式协商修订） | 右栏只留封面 + 基础信息；下方可切换可视化，第一阶段分段频谱：无锁环形缓冲抽头 + 渲染帧拉取 FFT、几何频段、dBFS 标定 + 斜率补偿 + 弹道、参数全可配置持久化、帧率上限 30/60/120/144/180/不限；独占缓冲 10/20/50/100 ms 逐级回退使回调节奏与共享一致，独占格式协商按设备能力（含 PCM 24-in-32）以 `WasapiOut.OutputWaveFormat` 为准，输出信息区分有效 / 容器位深 |
| [ADR-024](ADR-024-multi-theme-system.md) | 五套主题体系与单配置切换 | Accepted | 2026-11-16 | ThemeKind 五值（PureStudio 默认）+ ThemeCatalog 单一来源；5 个主题字典各 57 个令牌；`视图 → 主题` 中文二级菜单 + 设置页下拉；ThemeKindJsonConverter 兼容旧 Light/Dark；移除旧两主题字典 |
| [ADR-025](ADR-025-tag-normalization-rules.md) | 标签编辑辅助：规范化正则规则与候选值 | Accepted | 2026-11-16（2026-11-19 并入原 ADR-027） | 可配置正则规则批量规范化标签（默认「移除专辑名 EP/Single 后缀」「ISO 日期时间 → 日期」，1 s 超时）；艺术家 / 专辑艺术家 / 作曲家 / 流派候选值从 `library.db` 聚合，前缀 / 包含匹配，不读文件 |
| [ADR-028](ADR-028-loudness-analysis-adjustment.md) | 响度计算与响度调整（LUFS / LRA / True Peak） | Accepted | 2026-11-18（2026-11-19 批准；2026-12-07 修订扫描窗口文案与摘要） | 自研纯 C# 流式响度引擎（BS.1770-5 / EBU R128）：右键多选「响度计算」扫描窗口（不缓存、不写 tag）；单文件「响度调整」只做线性增益输出新文件，目标默认 -10.0 LUFS（设置页可配置）、无损 -1.0 / 有损 -2.0 dBTP 天花板、16-bit TPDF dither；修订 ADR-017 并连带修复 SSRC 重采样前导延迟；扫描窗口副标题精简、结束摘要去掉实时倍速（仅日志） |
| [ADR-030](ADR-030-file-association-tolerant-registration.md) | 文件关联注册的容错与 Windows 11 候选来源 | Accepted | 2026-11-21（修订 ADR-008 §3） | 逐个扩展名容错注册（单条失败不再中止整批）、按格式回报结果、注册表异常写日志；候选来源补充 Windows 11 的 `UserChoice` / `OpenWithProgids` 判定 |
| [ADR-031](ADR-031-now-playing-page-and-cover-glow.md) | 「正在播放」页与封面柔光取色 | Accepted | 2026-11-22 | 顶栏 TAB 切换的平行「正在播放」页：左侧封面 + 元数据 + 标签卡片 + 频谱，右侧播放列表按当前播放顺序快照（不分组、不可排序）；封面柔光用 OKLCH 中位切分取色，无彩/失败回退主题强调色，透明度由主题令牌控制，切歌交叉淡入 |
| [ADR-032](ADR-032-audio-output-device-hotplug.md) | 输出设备热插拔检测与“上次使用的设备”记忆 | Accepted | 2026-11-22（修订 ADR-009 §8） | 专用后台线程 + `IMMNotificationClient` + 250 ms 去抖 + 10 s 兜底轮询；`OutputDeviceId` 只存用户偏好、缺失时回退系统默认且退出不改写、设备恢复后自动切回；播放中切换设备在后台重建输出并从原位置续播，暂停只释放输出、恢复时再重建 |
| [ADR-033](ADR-033-output-volume-memory-and-ceiling.md) | 按输出设备与模式记忆音量，并按模式设置音量上限 | Accepted | 2026-11-22（2026-12-03 修订固定对数曲线） | `Volume` 保留全局回落；`DeviceVolumes` 按“实际端点 ID + 模式”记忆显示音量（无记忆回落全局）；`VolumeCeilings` 按模式设 5%–100% 上限，实际增益固定采用 48 dB 对数感知曲线（0%→0、100%→上限，无开关）；不升 schema，旧配置兼容 |
| [ADR-034](ADR-034-bpm-measurement-and-caching.md) | 「正在播放」页 BPM 测量、ONNX/DirectML 推理、缓存持久化与 Tap 修正 | Accepted | 2026-11-25（2026-11-26 并入分段 BPM 与 schema v6；2026-11-30 增补 10 段上限与渐变段落聚合；2026-12-02 增补规则半速/倍速计入主 BPM 与 100–200 优选） | 「正在播放」页手动「BPM 测量」按钮；ONNX Runtime DirectML GPU 加速 + CPU 回退，内置 `beat_this_small0.onnx`（MIT）并在设置页提供 `final0` 下载安装指引；懒加载 + 60 s 空闲卸载保非 BPM 零影响；SQLite schema v5/v6 新增 `track_bpm_cache` 表（含速度段落明细、渐变起止速度与半速/倍速标记，清空缓存保护手动修正）；默认 1 位小数；标签卡片内联修正含进度条比例可视化 + 明细列表（>10 有效变速段自动隐藏提示；同向连续渐变聚合为一段，整段计一次变速；规则半速/倍速归入主 BPM 不计变速，时长未超一倍时优先取 100–200 BPM 为主速）+ `÷2`/`×2` + OLS Tap 轻点测速 + 可选 ADR-020 无中断写入文件标签（同步修复 M4A `tmpo`） |
| [ADR-035](ADR-035-genre-dictionary.md) | 流派字典（设置项、优先候选与快速收录） | Accepted | 2026-12-09（2026-12-10 批准） | 流派字典存 `settings.json`（≤500 条，大小写原样）；标签页流派候选字典优先、按光标所在逗号分段匹配，只替换当前 token；流派栏 24×24 图标按钮快速收录（默认首字母大写、不强制）；多流派统一半角逗号 + 空格读写，TagLib 兼容旧分号值 |
| [ADR-036](ADR-036-cue-single-file-album.md) | CUE 单文件专辑支持 | Accepted | 2026-12-12（2026-12-12 改用 FFmpeg；2026-12-18 增补同主干扩展名回退；2026-12-19 界定分轨多 FILE 边界） | 虚拟路径 `<cue路径>\|cue:<两位分轨号>` 不改 schema；纯 Core 解析器（含 `REM DISCNUMBER` / `CATALOG`）+ 严格编码评分（UTF-8 / Shift-JIS / GBK）+ 同目录同主干无损优先扩展名回退（`.wav → .flac/.ape` 等）+ 分轨多 FILE 型 CUE（`IsSplitTrackSheet`）直通独立音频不劫持 + `CueSegmentReader` / `FfmpegAudioReader` 精确寻址（支持 FLAC / WAV / APE / ALAC / OGG / Opus 整轨）；支持分轨播放、波形（含离线 `.cue` 失效）、本地手动 BPM 与单轨/批量格式转换（透传 `ISRC` / `CATALOGNUMBER`，防覆盖源整轨）；拦截直接改写整轨的标签/响度/文件操作/M3U8 导出 |
| [ADR-037](ADR-037-ffmpeg-audio-decoder-and-formats.md) | 内置 Audio-Only LGPL FFmpeg 解码器并新增 ALAC / Opus / OGG / APE 支持 | Accepted | 2026-12-12（2026-12-12 批准） | 内置可复现构建的纯 LGPL v2.1 FFmpeg 7.1.6（win-x64，~3.18 MB，零 MinGW 运行库依赖）+ 薄 C-ABI `echogarage_ffmpeg.dll`，经自定义 `AVIOContext` 保持 ADR-020 共享句柄与样本级精确寻址，彻底移除 Windows Media Foundation；新增 ALAC / Opus / OGG / APE 解码、TagLib#（含 APEv2 / ALAC 识别 / 码率与位深补全）、文件关联与 CUE 全链路支持 |
| [ADR-038](ADR-038-playback-duration-stats.md) | 软件级按日真实播放时长统计 | Accepted | 2026-12-18（2026-12-18 批准） | 不区分歌曲，独立存放在 `data\playback-stats.json`（按本地自然日 `yyyy-MM-dd` 记毫秒整数，与 `library.db` / 清空缓存 / 配置导入导出解耦）；挂在 `BufferedAudioSampleProvider` 有效音频帧出口无锁累加（共享/独占统一，排除暂停/跳转/欠载/协商重试/0% 静音与诊断启动），零启动 IO、空闲零唤醒、60 s 周期 + 暂停 1.5 s 防抖 + 跨零点 + 退出同步原子落盘；一期在「设置 → 关于」展示累计时长与开关 |
| [ADR-039](ADR-039-now-playing-chord-visualization.md) | 「正在播放」页和弦分析可视化、外置高精度引擎（Tsumugi-Chords + SheetSage2-Refined）一键镜像部署与缓存持久化 | Accepted | 2026-12-19（2026-12-19 批准；2026-12-20 批准 Rev.2 & Rev.3） | 不内置轻量模型（发行包增量 ≈0 MB、启动 0 ms）；对接无解码器共享 MERT-v2 编码器 + `SheetSage2-Refined` 帧级头（`beat-v7u`/`key-k10`/`section-s3`，9 调式与曲式段落）+ `Tsumugi-Chords`（62 品质 + 任意独立斜杠低音，完整覆盖 Blackadder 增三斜杠和弦，RTX 3060 ~4 s/曲，离线 BF16 ~1.34 GB）；免 `git.exe` 与免手动装 Python/CUDA 的国内镜像一键安装及旧版 PyTorch `.venv` 复用升级（内置 FFmpeg 输出 25.6 kHz 立体声 PCM）；仅限「正在播放」页，默认多行小节网格（段落首小节严格左对齐 + 零分配高帧率渲染），同步展示经典音名与关系大调罗马数字；显存释放 5 挡位（0/1/5/10 分钟/程序关闭前保留，移除下一首预分析）；和弦节拍自动补全缺失 BPM 至 `track_bpm_cache`（零文件改写）；SQLite schema v10 新增 `track_chord_cache`（含 `SectionsJson`）与可配置 LRU 曲目上限（默认 1000 首，保护 `ManualKeyOverride`） |

## 相关长期知识（KB）

实现细节与踩坑记录在 `docs/kb/`（同样需要 owner 批准后写入）。2026-11-19 同样做了合并：只保留以下编号文件，被合并编号的内容已并入并在文末“修订记录”中注明来源。

- [KB-001](../kb/KB-001-naudio-decode-matrix.md) 音频解码、标签读取与交互行为笔记（并入原 KB-005 TagLib# 笔记、KB-007 扫描读取标签与进度条点击）
- [KB-002](../kb/KB-002-sandbox-dev-environment.md) 受限开发环境（DSH 沙箱）下的构建与测试
- [KB-003](../kb/KB-003-wpf-dark-theme-pitfalls.md) WPF 深色主题实现中的坑
- [KB-004](../kb/KB-004-performance-baseline.md) 性能基线与列表切换优化（并入原 KB-016 列表切换增量渲染）
- [KB-006](../kb/KB-006-theme-system.md) 主题系统与五主题令牌手册（附两主题历史；并入原 KB-015 令牌清单）
- [KB-008](../kb/KB-008-grouped-cover-and-layout-persistence.md) 分组列表布局与封面 / 滚动交互（并入原 KB-009、KB-010、KB-011、KB-012；2026-11-21 补充 §3.5 分组封面可见窗口上限、§4.5 按 DPI 解码）
- [KB-014](../kb/KB-014-header-pinning-and-toolbar-refresh.md) 表头固定、来源布局记忆与顶栏 / 图标（并入原 KB-013）
- [KB-017](../kb/KB-017-cover-viewer.md) 封面大图浏览窗口（双击「正在播放」封面放大）
- [KB-018](../kb/KB-018-tag-normalization-ui.md) 标签规范化 UI（设置页规则管理 / 右键批量 / 标签属性窗口快捷处理）
- [KB-019](../kb/KB-019-loudness-measurement.md) 响度测量算法（LUFS / LRA / True Peak）：K 加权系数、门限、真峰值过采样、实现与验证笔记
- [KB-020](../kb/KB-020-now-playing-cover-crossfade.md) “正在播放”封面交叉淡入过渡（保留旧图 + 200ms 交叉淡入；替代 KB-008 §5 原加载态描述）
- [KB-021](../kb/KB-021-bpm-estimation-research.md) 歌曲 BPM 精确测量：业界调研、Beat This! ONNX/DirectML 管线、OLS Tap 测速与跨格式 TagLib# 规范
- [KB-022](../kb/KB-022-chord-recognition-research.md) 自动和弦识别（ACR）技术调研、`SheetSage2` 与 `Tsumugi-Chords + SheetSage2-Refined` 架构剖析、国内镜像部署与罗马数字关系大调记谱规范

## 批准记录（摘要）

> 完整决策内容以各 ADR / KB 正文为准，这里只保留时间线与关键变更。

- 2026-11-09：owner 批准首批 ADR / KB，并要求 ADR-001 增加“多套主题、先做白色基底亮色主题”、ADR-008 文件关联必须可选且不自动注册。
- 2026-11-11：批准 ADR-010、KB-006、KB-007；ADR-011 撤回，分组封面尺寸改以 KB-008 记录（不做 ADR）。
- 2026-11-12：新增 ADR-012（测试输出音量与独立数据目录）；同日修复分组列表滚动条卡顿并归档 KB-011 / KB-012。
- 2026-11-14：批准 ADR-013 / ADR-014（schema v3）/ ADR-015 / ADR-016 / ADR-017 / ADR-018 / ADR-019 / ADR-020 与 KB-013 / KB-014；确定界面不再展示评分与播放次数等动态统计。
- 2026-11-15：批准 ADR-021（文件操作）与 ADR-023（播放可视化）；同日实现完成并发布验收版本。
- 2026-11-16：批准 ADR-024（五主题）、ADR-015-A1 / A2、ADR-021-A1、ADR-023-A1、ADR-025 与 KB-015 / KB-016 / KB-017 / KB-018；主题名称中文化，五套波形配色改为低饱和体系。
- 2026-11-17：批准 ADR-026（年份原文 / 快捷键捕获与媒体键 / 播放列表管理 / 单曲循环）与 ADR-027（标签候选值）；新增「文件修改时间」排序与列。
- 2026-11-18：批准 ADR-029（schema v4 Apple 旧式音轨号缓存自愈）。
- 2026-11-19：批准 ADR-028（响度计算与调整）与 KB-019；同日按 owner 要求做文档整理：合并修订案（见页首说明）、精简提案区、更新 README / AGENTS 与界面截图。
- 2026-11-20：批准 KB-020（“正在播放”封面交叉淡入过渡），并据此修订 KB-008 §5。
- 2026-11-21：批准 ADR-030（文件关联容错注册，修订 ADR-008 §3）、ADR-003 补充（封面缓存内存 1 GB / 磁盘 2 GB 上限）与 ADR-015 修订（4K 波形几何与已播放区单遍绘制），以及 KB-008 §3.5 / §4.5 补充；同日完成 4K/160 Hz 波形帧率修复（10.0 → 148.7 fps）与分组滚动内存回归修复（3,011 → 341 MB）。
- 2026-11-22：批准 ADR-031（「正在播放」页与封面柔光取色：OKLCH 中位切分取色、主题令牌化柔光、右侧播放列表同序快照）。
- 2026-11-22：批准 ADR-032（输出设备热插拔检测与“上次使用的设备”记忆：端点通知 + 兜底轮询自动刷新设备列表、偏好设备缺失回退默认且不被覆盖、播放中切换立即后台重建续播；修订 ADR-009 §8）。
- 2026-11-22：批准 ADR-033（按输出设备与模式记忆音量、按模式设置音量上限：`DeviceVolumes` 按实际端点 ID + 模式记忆、无记忆回落全局 `Volume`；`VolumeCeilings` 共享 / 独占独立，实际增益 = 显示音量 × 上限，滑块 100% 即上限；不升 schema，旧配置行为不变）。
- 2026-11-22：批准 ADR-023 修订（独占模式输出缓冲区 10/20/50/100 ms 逐级回退，修正 §4.3 关于独占回调周期的结论；独占格式协商按源采样率优先、支持 PCM 24-in-32，避免 16-bit 降级；输出信息以 `WasapiOut.OutputWaveFormat` 为准并区分有效位深 / 容器位深）。
- 2026-11-24：批准 ADR-016 修订 A1（标点键捕获与音量 ±5% 快捷键）；已并入 ADR-016 §5.1 / §5.2 / §5.4，提案文件已删除。
- 2026-11-25：批准 ADR-034（「正在播放」页 BPM 测量、ONNX Runtime DirectML GPU 加速 + CPU 回退、内置 `beat_this_small0.onnx` + 设置页 `final0` 下载安装指引、懒加载与空闲卸载保非 BPM 零性能影响、SQLite schema v5 `track_bpm_cache` 表、默认 1 位小数、`÷2`/`×2` + Tap 轻点测速与可选无中断写文件标签）与 KB-021；同步修订 ADR-001（第 8 条）与 ADR-003（§2 未落盘手动修正 BPM 状态说明）。
- 2026-11-26：批准 ADR-034 增补（变速曲目分段 BPM 识别 `TempoSegmentAnalyzer`、SQLite schema v6 分段缓存列、进度条比例可视化 + 明细列表与 `> 5` 段隐藏保护）与 KB-021 §3.2/§3.4 实测参数修订；增补已并入 ADR-034 §10，提案文件已删除。
- 2026-11-30：批准 ADR-034 增补（变速段落上限 5→10 段、渐变段落聚合为一次变速、渐变段以起止速度展示与 JSON 兼容处理）；增补已并入 ADR-034 §10，`2–5` 段旧规则标注为已被取代，提案文件已删除。
- 2026-12-02：批准 ADR-034 增补（规则半速 / 倍速归入主 BPM 家族、不计入整体变速判断与变速段落计数，详情列表保留半速/倍速提示；较长速度未超过半速/倍速伙伴一倍以上时优先取 `100–200 BPM` 为主速；`BpmSegment` 新增 `IsHalfTime` / `IsDoubleTime` 且不升 schema）；增补已并入 ADR-034 §10，提案文件已删除。
- 2026-11-27：按 owner 要求修订 ADR-017：文件名清洗中 `*` 单独映射为 `x`（其余非法字符仍为 `_`）；转换完成 / 取消提示并入进度窗口，列表逐行展示 `源文件 → 转换后文件名` 与状态，不再弹完成 / 失败对话框。
- 2026-12-02：修订 ADR-009 §4：独占模式所有候选格式失败时临时回退共享模式（不改写用户独占设置），记录 `Warn` 日志并通过状态栏提示，仅共享回退也失败时报错。
- 2026-12-02：增补 ADR-004（经 owner 批准）：SQLite schema v7 为 `playlist_items(TrackPath)` 新增索引 `IX_playlist_items_TrackPath`，加速按路径清理与改名同步。
- 2026-12-02：增补 ADR-016 §5.5（纯 WinRT COM 互操作集成 Windows SMTC，零新增依赖）与 ADR-033（可选对数音量曲线 `VolumeCurve`，保留模式上限语义与配置向后兼容）。
- 2026-12-03：按 owner 指示修订 ADR-033：音量调整固定采用 48 dB 对数感知曲线，移除 `VolumeCurve` 设置项与线性曲线分支（旧配置文件中的 `"volumeCurve"` 字段静默忽略并在保存时清理）。
- 2026-12-07：按 owner 指示修订 ADR-028：扫描窗口副标题精简为「EBU R128 / BS.1770 响度测量」，结束摘要去掉「平均 x 倍实时」（仅日志保留），界面不再单独提示「结果仅本次有效」；同一处补充文件级并行度 2–4 的实际口径。
- 2026-12-10：批准 ADR-035（流派字典：`settings.json` 存储、字典优先候选与光标 token 匹配、图标快速收录、多流派统一半角逗号 + 空格读写）；同日将设置导航「文件与转换」「网络与标签」合并为「标签与转换」，并同步更新 ADR-025 / ADR-028 / KB-018 中的入口名称。
- 2026-12-12：批准 ADR-036（CUE 单文件专辑支持：虚拟存储路径 `<cue路径>|cue:<两位分轨号>`、不改 SQLite schema、无新依赖；纯 Core 解析器与严格编码识别、扫描/批量导入去重、播放列表清理与监听适配、`AccurateMediaFoundationReader` 精确寻址修复 FLAC+CUE 播放与波形错位、`FileWaveformCache` 离线 `.cue` 失效，以及单轨/批量格式转换与防覆盖保护）。
- 2026-12-12：批准 ADR-005 / ADR-013 修订（内置「默认分组」预设并设为初始默认布局：按 `AlbumArtist` 升序分组、时间列右固定、标题/艺术家/时间启用次要信息 `{genre}` / `{composer}` / `{bitrate}/{sampleRate}`；内置预设扩充为「默认分组 / 标准 / 简洁 / 文件管理」且受 `ViewLayoutFactory.IsBuiltInPreset` 统一保护；「列与布局」对话框内应用预设同步应用列固定与排序；兼容旧配置不覆盖既有 `LibraryLayout`）。
- 2026-12-12：批准 ADR-037（内置 Audio-Only LGPL v2.1 FFmpeg 7.1.6 动态库 + `echogarage_ffmpeg.dll` 取代 Windows Media Foundation，移除 `AccurateMediaFoundationReader`，新增 ALAC / Opus / OGG / APE 全链路解码、标签与 CUE 支持；同步修订 ADR-001 / ADR-009 / ADR-017 / ADR-020 / ADR-036 与 KB-001）与 ADR-015 修订（首次启动默认进度条由滑块改为波形视图，兼容既有配置）。
- 2026-12-18：批准增补 ADR-004（SQLite schema v8 新增 `IX_tracks_Library_Folder ON tracks(IsInLibrary, IsMissing, FolderId)` 复合索引，加速文件夹曲目查询与计数）与 ADR-036 修订（CUE 声明的音频文件缺失时按无损优先顺序自动回退匹配同目录同名主干的受支持音频文件，并同步适配扫描、去重与文件监听）。
- 2026-12-18：批准 ADR-038（软件级按日真实播放时长统计：独立 `data\playback-stats.json` 按本地自然日毫秒记账，共享/独占统一在 `BufferedAudioSampleProvider` 有效帧出口无锁累加，零启动 IO、60 s 周期 + 暂停 1.5 s 防抖 + 跨零点 + 退出同步原子落盘，一期在「设置 → 关于」展示累计值与开关）；同步补充 ADR-003 与 ADR-006 数据边界说明。
- 2026-12-19：批准 ADR-036 修订（界定分轨多 FILE 型 CUE 的扫描边界：`CueSheet.IsSplitTrackSheet` 为 `true` 时扫描、批量导入与 `FindCueSheetsForAudio` 跳过虚拟展开并直通真实独立音频文件，保留多碟整轨 CUE 与历史虚拟路径解析兼容；同步补充 `REM DISCNUMBER`、`CATALOG` 解析及转换时 `ISRC` / `CATALOGNUMBER` 透传）；已并入 `docs/adr/ADR-036-cue-single-file-album.md`，提案文件已删除。
- 2026-12-19：批准 ADR-039（「正在播放」页和弦分析可视化、外置高精度 `SheetSage2` 一键镜像部署与 SQLite v9 `track_chord_cache` 缓存，经典 + 关系大调罗马数字双显，仅限「正在播放」页且严格按需拉起/空闲退出释放显存）与 KB-022；同步补充 ADR-001 / ADR-003 / ADR-006 / ADR-023 / ADR-031 交叉说明并更新索引，提案文件已删除。
- 2026-12-20：批准 ADR-039 Rev.2 & Rev.3 修订（多行小节网格 + 曲式段落首小节左对齐 + SQLite v10 `SectionsJson` + 零分配高帧率渲染；外置引擎由原版 `SheetSage2` 升级为 `Tsumugi-Chords + SheetSage2-Refined` 无解码器 62 品质 + 独立低音 + 9 调式管线，免 `git.exe` HTTP ZIP 部署与旧版 PyTorch `.venv` 复用升级；移除下一首预分析、显存释放扩展 5 挡位含程序关闭前保留、由 `beat-v7u` 自动补全缺失 BPM 至 `track_bpm_cache` 不改写文件标签、新增和弦缓存 LRU 曲目上限）并同步增补 ADR-001 与 KB-022，两份提案文件已合并删除。
