# ADR-039：「正在播放」页和弦分析可视化、外置高精度引擎（Tsumugi-Chords + SheetSage2-Refined）一键镜像部署与缓存持久化

- 状态：Accepted（2026-12-19 owner 批准；2026-12-20 批准 Rev.2 多行网格与曲式对齐、Rev.3 升级为 `Tsumugi-Chords + SheetSage2-Refined` 62 品质引擎、和弦节拍自动补全缺失 BPM、缓存上限与显存释放挡位）
- 日期：2026-12-19
- 目标版本：`v1.1.0`（分支 `feat/chord-visualization`）
- 关联：
  - ADR-001（平台与技术栈——批准后增补可选外置高精度和弦引擎说明）
  - ADR-002（分层架构与组合根）
  - ADR-003（文件即真相——批准后增补 `track_chord_cache` 与受保护的 `ManualKeyOverride` 边界）
  - ADR-006（配置与媒体库分离、便携目录——批准后增补 `data\ChordEngine\` 说明）
  - ADR-020（播放中文件共享句柄）
  - ADR-022（网络代理配置复用）
  - ADR-023（播放可视化框架与帧率上限）
  - ADR-024（五套主题与主题令牌）
  - ADR-031（「正在播放」页布局与自适应规则）
  - ADR-034（BPM 离线推理、缓存失效策略与空闲释放范式）
  - ADR-036（CUE 单文件专辑虚拟分轨解码）
  - ADR-037（内置 LGPL FFmpeg 7.1.6 解码器）
  - KB-022（和弦识别业界调研、SheetSage2 架构与镜像安装细节、经典/罗马数字关系大调转换规则）

---

## 0. 决策摘要

1. **高精度优先、不内置轻量模型**：EchoGarage 本体**不打包任何低精度轻量和弦模型**，零新增运行时 NuGet 依赖，发行包体积增量 ≈ 0 MB，启动耗时增量 **0 ms**。通过 `Core/Abstractions/IChordAnalyzer` 解耦，一期提供**外置高精度引擎 `SheetSage2`（基于 `MERT-v2-FullSong` + BART，CC BY-NC 4.0）**，其在接近电子 / J-Pop / Vocaloid 密集编曲风格的 `osu2017` 基准上 Maj/Min 召回达 **90.08%**，并原生一次产出完整和弦（含七和弦、延伸音、斜杠低音转位与局部调性等音拼写）、局部调性与转调区间、以及拍号/强拍小节线。
2. **软件内一键隔离安装 + 完整国内镜像支持**：在「设置 → 播放与音频 → 和弦分析」提供图形化**「一键安装 / 一键卸载」**与下载源切换（**国内镜像源 [默认推荐] / 官方直连 / 自定义镜像 URL**），同时无缝复用现有 `AppSettings.Network` 代理配置。借助免安装单文件 `uv.exe` 在便携目录 `<EchoGarageData>\data\ChordEngine\` 内全自动创建隔离 Python 3.11 + PyTorch CUDA 运行库（内置 CUDA/cuDNN 轮子，**用户无需手动安装 Python 或 NVIDIA CUDA Toolkit**），匿名拉取公开权重（`gated=False`）并自动合并 LoRA 落盘为纯 **BF16 离线权重**（体积减半至 ~1.4 GB、峰值显存 ~2.5–3.5 GB）；不写系统 PATH / 注册表，覆盖更新程序不丢失，删除目录即彻底卸载。
3. **仅限「正在播放」页 & 严格按需分析**：
   - 和弦可视化**仅在「正在播放」页**底部的宽幅可视化卡片（`NowPlayingVizCard`）中提供；播放列表页右侧窄栏保持现状（仅频谱 / 关闭）。
   - **零非必要开销红线**：仅当同时满足 `正在播放页可视化设为和弦` + `当前位于「正在播放」页` + `外置引擎已安装` + `存在当前播放曲目` 时才查缓存并在未命中时触发分析；未开启和弦模式或停留在列表页时 **0 进程 / 0 显存 / 0 内存 / 0 CPU**。
   - **空闲退出 100% 回收显存**：本地常驻 Worker 子进程在分析完成后空闲 **60 秒**（可配置立即释放 / 60 秒 / 300 秒）、切离「正在播放」页、切回频谱图或退出程序时优雅终止，由 Windows 操作系统 100% 回收全部 VRAM 与原生内存。
4. **仅推理和弦 / 调性 / 拍点 + 零外部 FFmpeg 依赖**：
   - Worker 调用 SheetSage2 时显式限制 `prompts=["timestamp", "downbeat_meter", "key", "chord_full"]`，**完全跳过主旋律转录**，将 RTX 3060 12GB 单首 4 分钟曲目的热态耗时从 ~16–32 s 压缩至 **~5–10 s**（命中缓存后 `< 10 ms` 瞬显）。
   - 音频解码由 EchoGarage C# 主程序复用现有 `SharedAudioFileReader`（内置 FFmpeg 7.1.6 + ADR-020 共享句柄 + ADR-036 CUE 分轨支持）完成并输出 24 kHz 单声道 float32 PCM 供 Worker 消费，**不要求用户安装系统级 `ffmpeg.exe`**。
5. **同时展示「经典模式」与「罗马数字（关系大调记级）」**：
   - 界面采用「左侧当前和弦焦点区 + 右侧带真实小节线的横向同步和弦时间轴」布局，每个和弦槽位上下双行**同时展示经典音名（如 `Fmaj7`、`G/B`、`F#m7♭5`）与罗马数字级数（如 `IVmaj7`、`V/VII`、`#IVm7♭5`）**；
   - 数字模式严格按**关系大调记级**（无论局部调性为大调、小调或其他教会调式，统一映射至关系大调主音，例如 A 小调 `Am - F - G - C` 统一记为 `VIm - IV - V - I`）；默认采用日系 / ChordTube 风格大写罗马数字 + 品质后缀（设置可选切换欧美大小写风格），并支持一键切换精简/完整扩展音显示、一键互换经典/罗马上下主次、点击时间轴任意和弦跳转播放、以及点击调性徽标手动校准主调。
6. **SQLite Schema v9 持久化缓存**：在 `library.db` 新增独立表 `track_chord_cache`（不改 `tracks` 表、不触发重扫，升级 `< 5 ms`），存储和弦段、局部调性段、强拍小节线、引擎版本与受保护的 `ManualKeyOverride`；沿用 ADR-034 防误失效策略（仅改封面/标签、时长差 `≤ 1000 ms` 不失效）；「清空缓存」提供独立清理项并保护手动调性校准；绝不修改音频文件标签。

---

## 1. 背景与现状盘点

| 现有模块 | 现状事实（源码核实） | 本方案衔接点 |
| --- | --- | --- |
| `VisualizationSettings.cs` | 仅有全局 `VisualizerKind { None, Spectrum }`，播放列表右栏与「正在播放」页共用 | 保持 `Kind` 兼容既有右栏，新增 `NowPlayingKind`（`FollowGlobal / Spectrum / Chords / None`）及 `ChordSettings` 嵌套配置 |
| `MainWindow.xaml`（`NowPlayingVizCard`） | `NowPlayingPageRoot` 左侧 `Grid.Row="1"`，宽幅卡片（`MinHeight=120`，矮窗口退至 `60`），仅承载 `SpectrumView` | 卡片内按 `NowPlayingVisualizerMode` 切换 `SpectrumView` / `ChordTimelineView`，右上角提供轻量 `频谱 \| 和弦` 切换胶囊 |
| `SharedAudioFileReader`（ADR-020/036/037） | 共享句柄打开 WAV/AIFF/MP3/M4A/FLAC/WMA/ALAC/Opus/OGG/APE 及 CUE 分轨，输出 float32 | 和弦分析前端复用 `MediaResolver` + `SharedAudioFileReader` 下混 24 kHz 单声道写临时/内存流给 Worker，不中断播放且无需外部 FFmpeg |
| `AppPaths.cs`（ADR-006） | 便携目录 `<exe>\EchoGarageData\data\`（支持 `ECHOGARAGE_DATA_DIR` 重定向），已有 `Models` / `Cache` / `Logs` | 新增 `ChordEngineDirectory = <DataDirectory>\ChordEngine`，隔离存放 `uv.exe`、`.venv` 与合并后的 BF16 模型 |
| `WebTagHttpClientFactory.cs`（ADR-022） | 已有 `NetworkSettings`（`System / Direct / Custom` 代理） | 一键安装下载 `uv` 轮子及向 `uv` / Python 子进程注入 `HTTP_PROXY` / `HTTPS_PROXY` / `NO_PROXY` 时统一复用 |
| `SqliteDatabase.cs` | 当前 `PRAGMA user_version = 8`；`UpdateTrackPathAsync` 同步维护 `track_bpm_cache` | 升至 **schema v9** 新增 `track_chord_cache`；移动 / 删除曲目在同事务中同步维护 |
| `SettingsWindow.xaml` | 已有「播放与音频 → 播放可视化」「媒体库与缓存 → 清空缓存 ▾」「标签与转换 → BPM 测量」 | 「播放与音频」新增和弦可视化与外置引擎安装/镜像/卸载区块；「清空缓存 ▾」新增「清空和弦分析缓存」 |

---

## 2. 外置引擎选型与一键镜像部署设计

### 2.1 依赖、体积与合规声明

| 资产 | 分发方式 | 许可证 | EchoGarage 发行包增量 | 本机安装后磁盘占用 | 启动影响 |
| --- | --- | --- | --- | --- | --- |
| EchoGarage 内置调度脚本 `tools\chord\sheetsage2_worker.py` | 随程序发布（纯文本 ~200 行） | 项目自身许可 | ~8 KB | — | **0 ms** |
| `uv.exe`（从 PyPI 官方 `uv` wheel 提取） | 用户点击「一键安装」时按需下载至 `data\ChordEngine\bin\` | **MIT / Apache-2.0** | **0 MB** | ~35 MB | **0 ms** |
| 隔离 Python 3.11 + PyTorch CUDA (`cu126`) + `transformers` 等 | `uv` 按需安装至 `data\ChordEngine\.venv\` | PSF / BSD-3 / Apache-2.0 | **0 MB** | ~3.0 GB | **0 ms** |
| `m-a-p/SheetSage2` + `m-a-p/MERT-v2-FullSong`（合并为 BF16） | 用户点击「一键安装」并确认协议后从 HF/镜像匿名拉取至 `data\ChordEngine\model\` | **CC BY-NC 4.0（非商用）** | **0 MB** | ~1.4 GB（下载峰值需临时空间 ~5.5 GB，合并后自动清理原始缓存） | **0 ms** |

> **合规红线**：EchoGarage 源码仓库、构建脚本与发布包**严禁包含**任何 `CC BY-NC 4.0` 权重或 PyTorch 二进制；用户点击一键安装前必须在确认卡片中看到清晰的上游出处（`m-a-p/SheetSage2`、`m-a-p/MERT-v2-FullSong`）与非商用（CC BY-NC 4.0）提示。

### 2.2 四阶段一键安装流水线与国内镜像矩阵（已实测可用）

为彻底消除大陆网络环境下 GitHub / PyPI / PyTorch / HuggingFace 访问困难的问题，安装器提供三种预设模式（持久化于 `ChordEngineSettings.MirrorPreset`），并在界面清晰展示当前实际生效的各段 URL，同时支持完全自定义：

| 安装阶段 | 作用与大小 | 官方直连（`Official`） | 国内镜像（`ChinaMirror`，默认推荐） | 自定义（`Custom`） | 失败兜底 |
| --- | --- | --- | --- | --- | --- |
| **1. 获取 `uv.exe`** | 从 PyPI 官方 `uv-*-py3-none-win_amd64.whl`（ZIP）直接解压提取 `uv.exe`（~16 MB），**完全绕开 GitHub Releases** | `https://pypi.org/simple/uv/` | 主：`https://pypi.tuna.tsinghua.edu.cn/simple/uv/`<br>备：`https://mirrors.aliyun.com/pypi/simple/uv/` | 自定义 PyPI Simple URL | 自动切换备选镜像并校验 PE 头与 `uv --version` |
| **2. 隔离 Python 3.11** | `uv python install 3.11`（~20 MB） | `uv` 默认 GitHub 源 | `UV_PYTHON_INSTALL_MIRROR=https://registry.npmmirror.com/-/binary/python-build-standalone` | 自定义 `UV_PYTHON_INSTALL_MIRROR` | 检测目标目录内有效 `python.exe` |
| **3. PyTorch CUDA + 依赖** | `torch==2.8.0+cu126`、`torchaudio==2.8.0+cu126`、`transformers==4.45.2`、`huggingface-hub==0.36.0`、`safetensors==0.5.3`、`numpy`、`scipy`（~2.6 GB） | PyPI：`https://pypi.org/simple`<br>PyTorch：`https://download.pytorch.org/whl/cu126` | PyPI：`https://pypi.tuna.tsinghua.edu.cn/simple`<br>PyTorch 主：`https://mirror.nju.edu.cn/pytorch/whl/cu126`（PEP 503）<br>PyTorch 备：`https://mirrors.aliyun.com/pytorch-wheels/cu126/`（find-links） | 自定义 PyPI / PyTorch 索引 URL | PyTorch 主镜像失败时自动回退备用镜像 |
| **4. 模型下载 + BF16 合并** | 匿名拉取 `m-a-p/SheetSage2`（`229 MB`）+ `m-a-p/MERT-v2-FullSong`（`2.53 GB`），加载合并 LoRA，转 `bfloat16` `save_pretrained` 落盘为离线独立目录（~1.4 GB），随后删除原始 HF 缓存 | `HF_ENDPOINT=https://huggingface.co` | `HF_ENDPOINT=https://hf-mirror.com` | 自定义 `HF_ENDPOINT` | 支持断点续传（`huggingface_hub` 原生分片缓存）；合并成功写入 `manifest.json` 才标记就绪 |

- **代理协同**：所有 HTTP 下载与 `uv` / Python 子进程统一按 `AppSettings.Network` 注入代理环境变量：
  - `Direct`：清空 `HTTP_PROXY` / `HTTPS_PROXY` / `ALL_PROXY`；
  - `Custom`：注入归一化后的 `HTTP_PROXY` / `HTTPS_PROXY`；
  - `System`：继承系统/进程环境变量（并从 Windows 系统代理读取兜底）。
- **前置硬件与空间体检**（点击安装前自动运行，不静默踩坑）：
  1. 检测本机是否存在 NVIDIA GPU（经 DXGI / `nvidia-smi` 检查显卡名与显存，推荐 `≥ 6 GB VRAM`，无 NVIDIA 独显或显存 `< 4 GB` 时弹窗明确警示，防止白下载 ~5.5 GB 后纯 CPU 跑不动）；
  2. 检测 `<EchoGarageData>` 所在分区可用磁盘空间（要求 `≥ 8 GB` 临时余量，安装完成后回落至 `~4.5 GB`）；
  3. 支持随时**取消安装**（中止子进程并保留/可选清理半成品临时目录）与**一键卸载**（优雅关闭 Worker 后递归删除 `data\ChordEngine\`）。

---

## 3. 与已生效 ADR 的衔接与计划修订（批准后同步落盘）

本提案经 owner 批准后，将同步做以下最小增量修订（当前不修改 `docs/adr/` 任何文件）：

1. **ADR-001（平台与技术栈）**：新增第 9 条，登记外置可选高精度和弦引擎（按需一键部署至 `data\ChordEngine\`，零内置权重、零启动影响、仅在「正在播放」页启用和弦可视化时拉起）。
2. **ADR-003（文件即真相）**：§2 增补 `track_chord_cache` 派生分析缓存（随「清空缓存」清理）与 `ManualKeyOverride` 软件侧用户状态（受保护，不随「清空缓存」删除；不写音频文件标签）。
3. **ADR-006（配置与媒体库分离、便携目录）**：登记 `<EchoGarageData>\data\ChordEngine\` 为便携隔离运行时目录，导出配置不包含引擎资产与和弦缓存。
4. **ADR-023 & ADR-031（播放可视化与「正在播放」页）**：说明「正在播放」页底部 `NowPlayingVizCard` 支持独立可视化模式（`频谱图 / 和弦进行 / 关闭`），列表页右栏保持既有行为不变。

---

## 4. 详细架构与模块设计

严格遵循 `App → Infrastructure → Core` 单向依赖（ADR-002）；Core 不引用 WPF / NAudio / SQLite / 进程管理：

```text
src/EchoGarage.Core/
  Models/
    Chords.cs                      ChordEvent、KeySegment、DownbeatMarker、ChordAnalysisResult、
                                   ChordAnalysisProgress、ChordCacheEntry、ChordDisplayState、
                                   ChordEngineStatus、ChordEngineInstallProgress、
                                   ChordDisplaySettings、ChordEngineSettings、
                                   ChordMirrorPreset、ChordRomanStyle、ChordPrimaryLine
    VisualizationSettings.cs       + NowPlayingVisualizerKind（FollowGlobal / Spectrum / Chords / None）
                                   + ChordDisplaySettings
    AppSettings.cs                 + ChordEngine: ChordEngineSettings（MirrorPreset、Custom*Urls、
                                     IdleUnloadSeconds=60、PreAnalyzeNextTrack=false）
  Abstractions/
    IChordAnalyzer.cs              EngineId、EngineVersion、AnalyzeAsync、UnloadRuntimeAsync
    IChordEngineManager.cs         GetStatus、ProbeHardware、InstallAsync、UninstallAsync
    IChordCache.cs                 TryGetAsync、SaveAnalysisAsync、SaveManualKeyAsync、
                                   MovePathAsync、DeletePathsAsync、ClearAnalysisAsync、GetStatsAsync
    IChordService.cs               GetCachedStateAsync、AnalyzeAsync、SaveManualKeyAsync、
                                   ClearAnalysisCacheAsync、UnloadRuntimeAsync
  Services/
    ChordSymbolParser.cs           解析 Harte/SheetSage2 标准和弦串（如 "F#:hdim7/3", "G:maj/3", "N"）
                                   为结构化模型（RootPc、Quality、Extensions、BassIntervalPc、IsNoChord）
    ChordClassicFormatter.cs       经典模式格式化（支持完整/精简两档、局部调性等音拼写、常用流行记号）
    ChordRomanNumeralFormatter.cs  罗马数字 + 关系大调记级引擎（支持 7 种调式→关系大调主音映射、
                                   斜杠低音同步转级数如 G/B→V/VII、F/G→IV/V、日系大写/欧美大小写两风格）
    ChordKeyHelper.cs              调性解析、关系大小调换算（如 A:minor ↔ C:major）、调性展示文案、
                                   半音转调差值计算（如 +1 / -2）
    ChordTimelineQuery.cs          纯函数二分查找当前时间点所在和弦、当前调性、当前和弦进度比例、
                                   可见时间窗内和弦块与小节线切片（供 UI 高帧率渲染与单测）
    ChordMirrorCatalog.cs          官方直连 / 国内镜像 / 自定义 URL 归一化与校验（可单测）

src/EchoGarage.Infrastructure/
  Configuration/
    AppPaths.cs                    + ChordEngineDirectory = <DataDirectory>\ChordEngine
  Chords/
    SheetSage2EngineManager.cs     显卡/空间探测、PyPI wheel 提取 uv.exe、uv 建环境、双镜像回退、
                                   HF 镜像下载 + LoRA BF16 合并、manifest.json 完整性校验与一键卸载
    SheetSage2WorkerHost.cs        单飞常驻子进程管理（stdin/stdout JSON-Lines 协议 + 临时 24k PCM 文件/管道、
                                   心跳与阶段进度回报、取消中止、60s 空闲优雅退出 + 强杀兜底）
    SheetSage2ChordAnalyzer.cs     经 MediaResolver / SharedAudioFileReader 解码 24 kHz 单声道 float32
                                   → 调度 SheetSage2WorkerHost → 解析和弦/调性/强拍 → 返回 ChordAnalysisResult
    ChordService.cs                缓存优先 + 单飞去重 + 防误失效判定 + 日志记录
  Data/
    SqliteDatabase.cs              PRAGMA user_version = 9（CREATE TABLE track_chord_cache）
    SqliteChordCache.cs            Dapper 读写 track_chord_cache、路径迁移与清理
    SqliteLibraryRepository.cs     UpdateTrackPathAsync / 删除清理事务同步维护 track_chord_cache

tools/chord/
  sheetsage2_worker.py             轻量本地推理常驻脚本：加载合并后的 BF16 模型、仅跑
                                   prompts=["timestamp","downbeat_meter","key","chord_full"]、
                                   预分配复用 grammar mask 提速、响应 JSON-Lines 请求并回报进度

src/EchoGarage.App/
  AppHost.cs                       唯一装配点：公开 IChordService、IChordEngineManager、IChordCache；
                                   Shutdown 时同步退出 Worker 子进程
  ViewModels/
    MainViewModel.Chords.cs        正在播放页和弦模式状态、懒触发/切歌取消、手调校准、可选预分析下一首
  Views/
    Controls/ChordTimelineView.cs  自定义 FrameworkElement + OnRender（双行经典+罗马数字焦点与横向时间轴、
                                   真实小节线、转调徽标、点击跳转、遵循 FrameRateLimit 与五套主题令牌）
    MainWindow.xaml(.cs)           NowPlayingVizCard 内切换 SpectrumView / ChordTimelineView + 顶栏胶囊控制
    SettingsWindow.xaml(.cs)       「播放与音频」新增和弦可视化与一键镜像安装/卸载区块；
                                   「清空缓存 ▾」新增「清空和弦分析缓存」
  Diagnostics.cs                   新增诊断开关 `--chords <音频文件> <截图.png>`（走注入/缓存验证 UI 渲染）
```

---

## 5. Worker 进程通信协议与推理优化细节

### 5.1 为什么用「长驻子进程 + 空闲退出」而不是「每首歌冷启一次 Python」
- 冷启动 Python + `import torch` + 加载 1.4 GB BF16 权重至显存需 **~3–5 秒**；
- 让 `sheetsage2_worker.py` 在「正在播放」页和弦模式活跃期间**常驻**，每首歌只发一条 JSON 命令，RTX 3060 12G 切歌热态推理可稳定在 **~5–10 秒**；
- 收到 `shutdown` 或空闲计时器到期（默认 60 秒）时子进程退出，操作系统立即回收全部显存与内存；若进程意外崩溃，下一次分析自动拉起新实例并记 `[WARN]` 日志。

### 5.2 音频传递与仅和弦解码加速
1. **音频传递（零外部 FFmpeg 依赖）**：
   - C# 侧用 `MediaResolver.OpenAudioReader(path)`（内置 FFmpeg 7.1.6 + CUE 分轨 + 共享句柄）将曲目解码重采样至 24,000 Hz 单声道 float32，写入临时 `.f32` 文件（位于 `data\ChordEngine\tmp\`，读完即删，4 分钟仅 ~23 MB 顺序写 < 15 ms），在请求 JSON 中传路径、采样率与时长；
   - Worker 用 `numpy.fromfile(..., dtype="<f4")` 瞬时读入内存传给 `model.transcribe(waveform, sampling_rate=24000, prompts=["timestamp", "downbeat_meter", "key", "chord_full"], ...)`。
2. **仅和弦/调性/拍点 + BF16 优化**：
   - 关闭主旋律（`melody_full` / `melody_vocal`），单首 4 分钟曲目输出 token 从 ~4,000–5,120 锐减至 ~1,000–2,000；
   - 模型在安装阶段已完成 LoRA 合并与 `bfloat16` 保存（保留 `MERT2MelFrontend` 内部 buffer 为 float32，与官方 `_apply` 行为一致）；
   - 预分配并复用 `allowed` 布尔掩码张量，减少每步解码小张量分配；
   - 每生成 64 个 token 通过 stdout 回报一次真实进度（`{"type":"progress","stage":"decoding","fraction":0.62}`），UI 进度条平滑推进；收到取消请求（或 stdin 关闭）时在下一解码步立即中断，避免切歌后 GPU 空转浪费算力。

---

## 6. 经典模式 + 罗马数字（关系大调记级）核心乐理口径

### 6.1 关系大调基准映射（`ChordKeyHelper`）

SheetSage2 局部调性涵盖 12 主音 × 7 调式（`major / dorian / phrygian / lydian / mixolydian / minor / locrian`），每个调式对应其在关系大调音阶中的半音偏移 `MODE_STARTS = [0, 2, 4, 5, 7, 9, 11]`：

$$\text{RelativeMajorPc} = (\text{KeyRootPc} - \text{ModeStart} + 12) \bmod 12$$

- 示例：`A:minor`（9 − 9 = 0）→ **C 大调基准**；`C#:minor`（1 − 9 + 12 = 4）→ **E 大调基准**；`D:dorian`（2 − 2 = 0）→ **C 大调基准**；
- 顶栏展示局部调性时同时给出可读标签（如小调显示 `A Minor (C Major 基准)`，大调显示 `C Major`），兼顾乐理准确性与级数直觉。

### 6.2 12 半音到罗马数字与斜杠低音转换（`ChordRomanNumeralFormatter`）

记当前关系大调主音为 $T$，和弦根音相对半音差 $\Delta = (\text{RootPc} - T + 12) \bmod 12$：

| $\Delta$（半音） | 0 | 1 | 2 | 3 | 4 | 5 | 6 | 7 | 8 | 9 | 10 | 11 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| **罗马级数（主表）** | `I` | `♭II` | `II` | `♭III` | `III` | `IV` | `#IV` / `♭V` | `V` | `#V` / `♭VI` | `VI` | `♭VII` | `VII` |

- **三全音（$\Delta=6$）与增五/降六（$\Delta=8$）的语境消歧**：
  - $\Delta=6$：为 `dim / dim7 / hdim7 / m7♭5` 时写 **`#IV`**（如 J-Pop 经典 `#IVm7♭5`、`#IVdim7`）；为大三/属七且后接 `IV` 或下行至 `V` 时依和弦品质选取 `#IV` / `♭V`；
  - $\Delta=8$：为 `dim / dim7`（常见 `V` 到 `VI` 经过和弦，如 `G#dim7 → Am`）写 **`#V`**；为大三/大七/属七（同主音借用 `♭VI`）写 **`♭VI`**。
- **斜杠低音同步转为罗马级数**：
  - 经典 `G/B`（C 调）→ **`V/VII`**；`F/G` → **`IV/V`**；`C/E` → **`I/III`**；`Am/G` → **`VIm/V`**；`E7/G#` → **`III7/#V`**。
- **大小写两种风格（设置可选，默认日系/ChordTube 风格）**：
  - **日系 / ChordTube 风格（默认）**：罗马数字统一大写 + 品质后缀，如 `I`、`IIm7`、`IIIm7`、`IVmaj7`、`V`、`VIm7`、`#IVm7♭5`；
  - **欧美学院风格（可选）**：小三/减/半减用小写，如 `I`、`ii7`、`iii7`、`IVmaj7`、`V`、`vi7`、`#ivø7`。
- **完整 / 精简模式（纯展示切换，零重算）**：
  - **完整（默认）**：保留 7/9/11/13/add9/sus/转位，如 `Fmaj9`、`G7sus4`、`E7/G#`；
  - **精简**：将 9/11/13 折叠至基础七和弦或三和弦（`maj9 → maj7`、`min9 → m7`、`13 → 7`、`add9 → 三和弦`），保留 `maj7 / m7 / 7 / m7♭5 / dim7 / sus4` 与核心斜杠低音，适合快速抓主干进行。

---

## 7. 数据库 Schema（v9）与缓存失效策略

### 7.1 SQLite Schema v9 迁移（`SqliteDatabase.cs`）

```sql
CREATE TABLE IF NOT EXISTS track_chord_cache (
    Path              TEXT NOT NULL COLLATE NOCASE PRIMARY KEY,
    FileSize          INTEGER NOT NULL,
    ModifiedAtUtc     TEXT NOT NULL,
    DurationMs        INTEGER NOT NULL,        -- 区分“仅改其它标签”与“音频内容被替换”
    EngineId          TEXT NOT NULL,           -- 如 "sheetsage2-bf16"
    EngineVersion     INTEGER NOT NULL,        -- 算法/格式化协议版本
    ChordsJson        TEXT NOT NULL,           -- 紧凑 JSON：[{s, e, c}]（毫秒起止 + 规范和弦串）
    KeySegmentsJson   TEXT NOT NULL,           -- 局部调性区间：[{s, e, k}]
    DownbeatsJson     TEXT NULL,               -- 强拍/拍号小节线：[{t, n, d}]
    ManualKeyOverride TEXT NULL,               -- 用户手动锁定主调（受保护，清空缓存不删）
    UpdatedAtUtc      TEXT NOT NULL
);
PRAGMA user_version = 9;
```

- 升级耗时 `< 5 ms`，不影响现有 `tracks` / `playlists` / `track_bpm_cache` 表；
- 体积估算：单首 4 分钟曲目约 150–300 个和弦事件 + 100–160 条小节线，紧凑 JSON 仅 **~10–18 KB**，缓存 5,000 首歌曲仅 ~70 MB；
- **防误失效规则**：与 ADR-034 一致——`FileSize` / `ModifiedAtUtc` 相同直接命中；变化但 `|NewDurationMs - CachedDurationMs| ≤ 1000 ms` 视为仅改封面/标签，保留缓存并刷新戳记；时长变化 `> 1000 ms` 或 `EngineId` / `EngineVersion` 不匹配时失效自动结果，同时保留 `ManualKeyOverride`；
- **文件操作同步（ADR-021）**：文件移动/重命名在 `UpdateTrackPathAsync` 同事务迁移 `track_chord_cache.Path`，删除到回收站同步清理对应行；
- **清空缓存**：设置页「媒体库与缓存 → 清空缓存 ▾」新增 `清空和弦分析缓存（N 首，保留手动调性）`；无 `ManualKeyOverride` 的行直接删除，有手动调性的行仅清空分析列。

---

## 8. 「正在播放」页与设置页 UI 交互规范

所有界面颜色严格绑定五套主题令牌（ADR-024），不新增硬编码色值。

### 8.1 「正在播放」页 `NowPlayingVizCard`
- **顶栏（28 DIP 高）**：
  - 左侧：当前局部调性徽标（如 `Key: E♭ Major` / `C Minor (E♭ 基准)`）+ 若有转调显示轻量角标（如 `转调 ×1`，Tooltip 列出所有转调时间点与调名）；点击调性徽标弹出轻量浮层支持**手动校准/锁定主调**或恢复自动识别；
  - 右侧：精简按钮组 `[完整/精简]` `[经典⇅罗马]` 以及模式切换胶囊 `[频谱 | 和弦]`（选择立即持久化到 `Settings.Visualization.NowPlayingKind`）。
- **主体区**：
  - **常规高度（卡片高度 ≥ 110 DIP）**：左侧固定 ~160 DIP 为「当前和弦焦点区」（主行 26–30pt 粗体、次行 15–17pt 半粗体、底部细条显示当前和弦剩余进度）；右侧自适应为 `ChordTimelineView` 横向时间轴（垂直小节线 + 和弦块上下双行展示 + 过去淡化 + 当前 `AccentSoftBrush` / `AccentBrush` 高亮 + 未来至少 4–6 个和弦提前预览 + 转调竖向标记 `↗ E Maj (+1)`；点击任意和弦块直接跳转播放）；
  - **矮窗口自适应（`NowPlayingVizCard.MinHeight = 60`）**：自动切换紧凑单行带（隐藏顶栏额外按钮，仅保留焦点和弦 + 紧凑横向条），确保 980×600 最小窗口绝不裁切；
  - **三种引导/加载态**：
    1. 未安装引擎：居中温和提示「尚未安装高精度和弦引擎（SheetSage2，需 NVIDIA 独显）」+ `[前往设置一键安装]` 按钮；
    2. 首次分析中：卡片内显示进度条与实时阶段（`解码音频 → 启动引擎 → 编码特征 → 解析和弦 64%`）+ `[取消]`，音频播放与切歌完全不受阻；
    3. 分析失败 / 仅纯噪音无和弦：卡片内温和提示原因与 `[重试]` 按钮，写 `[WARN]`/`[ERROR]` 日志，绝不弹打断性错误框。

### 8.2 设置页「播放与音频 → 和弦分析」区块
- `「正在播放」页可视化`：`跟随上方全局设置（默认） / 分段频谱图 / 和弦进行 / 关闭`；
- `和弦显示设置`：
  - 主行优先：`经典音名优先（默认） / 罗马数字优先`；
  - 罗马数字风格：`日系 / ChordTube 风格（IIm7 · VIm7，默认） / 欧美大小写风格（ii7 · vi7）`；
  - 和弦粒度：`完整（含扩展音与转位，默认） / 精简`；
- `外置高精度引擎（SheetSage2）`：
  - 状态摘要：显卡检测结果（如 `检测到 NVIDIA GeForce RTX 3060 (12 GB)` 或 `未检测到 NVIDIA 独显`）、安装状态与实占磁盘空间；
  - 下载源模式：`国内镜像（推荐：清华 PyPI / npmmirror / 南大 PyTorch / hf-mirror） / 官方直连 / 自定义镜像`（选「自定义」时展开 4 项镜像 URL 输入框，并提示「自动沿用标签与转换中的网络代理设置」）；
  - 操作按钮：`一键安装引擎与模型`（安装中变为 `取消安装` + 阶段进度条 + 实时日志折叠查看）、`验证引擎`、`打开引擎目录`、`一键卸载`；
  - 资源回收：`空闲自动退出子进程释放显存`（`立即释放 / 60 秒[默认] / 300 秒`）；
  - 预分析开关：`「正在播放」页和弦模式下自动后台预分析播放列表下一首`（默认关闭）。

---

## 9. 测试与验收计划（批准后实施阶段执行）

### 9.1 Core 单元测试（纯逻辑，零 GPU / Python / 网络依赖）
1. **`ChordSymbolParserTests`**：覆盖 SheetSage2 全部 33 种品质、斜杠转位（`G:maj/3`、`F:maj/2`、`E:7/3`、`A:min/b7`）、`N` / `X` 与异常输入容错。
2. **`ChordClassicFormatterTests`**：完整模式 vs 精简模式、升降号按局部调性等音拼写一致性。
3. **`ChordRomanNumeralFormatterTests`**：覆盖 12 个大调 + 全部 7 种教会调式到关系大调基准映射（重点验证 `A:minor → C:major`、`C#:minor → E:major`）、斜杠低音转级数（`G/B → V/VII`、`F/G → IV/V`、`E7/G# → III7/#V`）、`#IVm7♭5` / `#Vdim7` / `♭VI` / `♭VII` 语境消歧、日系大写与欧美大小写双风格切换。
4. **`ChordTimelineQueryTests`**：二分查找当前和弦与局部调性、跨转调边界、无和弦区间 `N`、边界时间点（0 s、曲末）。
5. **`ChordMirrorCatalogTests` & `ChordSettingsTests`**：官方/国内/自定义镜像 URL 归一化、代理组合规则、旧 `settings.json` 无和弦字段向后兼容。

### 9.2 Infrastructure 集成测试
1. **`SqliteChordCacheTests`**：全新建库 + 从 schema v8 旧库迁移至 v9；读写往返；改标签不失效、时长变化失效；清空缓存保留 `ManualKeyOverride`；`UpdateTrackPathAsync` 迁移与删除清理。
2. **`SheetSage2WorkerHostTests`**：使用轻量伪脚本验证 JSON-Lines 协议、进度回报、取消中止、空闲自动退出、崩溃重启与代理/镜像环境变量注入（不依赖真实 PyTorch/GPU）。
3. **`ChordServiceTests`**：单飞去重、切歌取消、CUE 虚拟分轨路径解码与缓存命中。

### 9.3 实机与 Release 验收（遵循 ADR-012）
- 独立 `ECHOGARAGE_DATA_DIR` 副本 + 静音输出：
  - 未开启和弦模式：验证冷启动耗时 ~0.9 s 零退化、进程列表无 Python/uv 进程、VRAM 增量 0 MB；
  - 国内镜像一键安装全链路验证（无手动装 Python/CUDA）与一键卸载零残留验证；
  - RTX 3060 12G 实机对电子 / J-Pop / Vocaloid 典型曲目验证：单曲热态耗时、峰值显存、空闲 60 秒后进程退出显存归零、经典 + 罗马数字（关系大调）+ 转调 + 小节线同步视觉与点击跳转、以及 5 套主题 + 980×600 窗口截图检查（所有文档记录脱敏为 `Demo Track 01..N`）；
  - Release 发布构建输出至 `artifacts/publish/win-x64/`，确保目录内零 `EchoGarageData` 污染且版本号为 `1.1.0`。

---

## 10. 风险与缓解

| 风险 | 影响 | 缓解措施 |
| --- | --- | --- |
| **公开镜像短期波动或路径变更** | 国内镜像一键安装某步失败 | 关键阶段内置主/备双镜像自动回退（PyPI 清华→阿里云，PyTorch 南大→阿里云）；同时提供「自定义镜像 URL」与复用全局代理，不把用户锁死在硬编码单源 |
| **用户磁盘空间不足或中途断网** | 安装中途失败留下数 GB 半成品 | 安装前强制检查 ≥ 8 GB 可用空间；HF 下载原生支持断点续传；取消/失败后保留可恢复提示并提供一键清理半成品目录 |
| **无 NVIDIA 独显 / 显存过小** | 纯 CPU 跑 MERT-v2 极慢（单曲数分钟） | 安装前主动探测 GPU 与显存并显著警告；`IChordAnalyzer` 接口保留未来接入 DirectML ONNX 模型（如 ChordFormer）的能力 |
| **首次未缓存切歌有 ~5–10 s 等待** | 切歌瞬间看不到和弦 | 命中缓存 `< 10 ms` 瞬显；首次分析卡片内显示柔和进度不中断播放；提供可选「自动预分析下一首」与列表右键批量预分析 |
| **Worker 子进程异常挂起或未退出** | 残留占显存 | Windows Job Object 绑定（主进程崩溃时 OS 自动杀子进程）+ 60 秒空闲超时自动关闭 + `AppHost.Shutdown()` 强制清理 |
| **极少数无调性 / 实验电子曲目调性抖动** | 罗马数字基准频繁跳变 | 顶栏调性徽标支持一键手动锁定主调，结果受保护持久化于 `ManualKeyOverride` |

---

## 11. 修订记录（2026-12-20 owner 批准：Rev.2 & Rev.3）

### 11.1 Rev.2：多行小节网格、曲式段落对齐与零分配高帧率渲染（SQLite Schema v10）

- **曲式段落与 Schema v10**：`SqliteDatabase` 新增 `PRAGMA user_version = 10` 迁移（`ALTER TABLE track_chord_cache ADD COLUMN SectionsJson TEXT NULL;`），向后兼容旧库并完整保留用户 `ManualKeyOverride`。
- **默认布局改用多行小节网格（`ChordLayoutMode.MeasureGrid`）**：
  - `ChordMeasureGridBuilder` 按真实强拍切分小节（支持曲首弱起与中途变拍号），过滤 ≤ 80 ms 跨小节边缘抖动；
  - 将曲式段落（前奏 / 主歌 / 导歌 / 副歌 / 桥段 / 间奏 / 尾奏）边界吸附至最近强拍，**保证每个曲式段落与每次转调的首小节严格在新行第 1 列左对齐**；跨小节延续和弦以括号弱化显示；
  - 每行自适应 4 / 3 / 2 小节，支持滚轮与拖拽滚动条自由浏览全曲（含暂停态）与「回到当前」一键恢复跟随；保留 `Timeline` 单行横向滚动模式供切换。
- **零分配高帧率渲染管线**：接入实时音频时钟 `LivePositionProvider` + `Stopwatch` 平滑锁相环（暂停或播放时钟停滞时立即止步，避免锯齿回弹），移除逐帧 `FormattedText` / `Pen` / `PushOpacity` 分配并烘焙静态小节网格 `DrawingGroup`，稳态绘制耗时降至亚毫秒级。
- **经过减七和弦级数拼写**：补充 `#Idim7` / `#IIdim7` / `#IVdim7` / `#Vdim7` 经过减七与借用降音级（`♭II` / `♭III` / `♭VI` / `♭VII`）的乐理消歧。

### 11.2 Rev.3：外置引擎升级为 `Tsumugi-Chords + SheetSage2-Refined`（取代原版自回归 `SheetSage2`）

实机验收表明原版 `m-a-p/SheetSage2` 的 `chord_full` 词表仅含 15 种基础品质且 `aug` 不支持斜杠低音转位（无法识别日系流行高频出现的 Blackadder 增三斜杠和弦，如 `Daug/E`、`Eaug/F#`），且自回归逐 token 解码在 RTX 3060 12 GB 上单曲需 ~28 秒。经 owner 批准切换至路线 B：

1. **无解码器共享编码器 + 62 品质和弦识别**：
   - 采用开源组合 `anime-song/SheetSage2-Refined`（代码 MIT，权重 CC BY-NC 4.0）与 `anime-song/Tsumugi-Chords`（代码 MIT，权重 CC BY-NC 4.0），彻底跳过自回归 BART 解码器：
     - **单次共享 MERT-v2 编码（24 kHz 单声道）**驱动 5 个轻量帧级头：`beat-v7u`（节拍 / 强拍 / 逐小节拍号）、`melody-m4` + `chord-detail-c3` + `key-k10`（12 主音 × 9 调式，新增 `harmonic_minor` 与 `phrygian_dominant`）、`section-s3`（曲式段落对齐）；
     - **Tsumugi-Chords（16.9M，25.6 kHz 立体声 HCQT + `numba` 半马尔可夫解码器）**输出 **62 种和弦品质 × 12 根音 × 任意独立斜杠低音**（完整支持 `aug`、Blackadder `aug/bass`、`aug7`、`augM7`、`5`、`-5`、`7-5`、`m7-5(b9)`、`69`/`m69` 与复合延伸音）。
   - 安装阶段仅拉取所需文件，裁剪 `sheetsage2/model.safetensors` 中无用的 `decoder.*` 并将非前端 `encoder.*` 转为 BF16（保持 `encoder.frontend.*` 为 FP32），离线模型总占约 **~1.34 GB**；4 分钟单曲 RTX 3060 12 GB 耗时由 ~28 秒降至 **~4 秒**。
   - `EngineId` 升级为 `"tsumugi-chords"`、`EngineVersion = 1`（复用 Schema v10 无需改表，旧 `sheetsage2-bf16` 缓存按需自动升级并保留 `ManualKeyOverride`）。
2. **Core 62 品质与 9 调式格式化**：
   - `ChordSymbolParser`、`ChordClassicFormatter` 与 `ChordRomanNumeralFormatter` 补齐全部 62 种品质（流行简写与 Harte `mir_eval` 双解析）及 9 种调式关系大调映射；精简模式按 20 个基础品质家族折叠延伸音，始终保留 `aug / aug7 / augM7 / m7♭5 / dim7 / 7♭5 / 5 / sus` 与全部斜杠低音；Blackadder 增三斜杠低音支持 `#IV` 语境拼写（如 C 大调 `Eaug/F# → IIIaug/#IV`）。
3. **无 Git 依赖部署、旧版就地升级与立体声解码**：
   - `SheetSage2ChordAnalyzer` 由内置 FFmpeg/NAudio 解码输出 **25.6 kHz 立体声 float32 PCM**（彻底绕开 Windows `soundfile` 格式限制）；
   - `SheetSage2EngineManager` 通过 HTTP 归档 ZIP 提取 `sheetsage2_refined` 与 `tsumugi_chords` 纯 Python 包（无需本机安装 `git.exe`），并在 `--mode check-env` 中区分 `torch_ready` 与 `ready`：从旧版 `SheetSage2` 升级时自动复用已有 2.6 GB PyTorch CUDA `.venv`，仅增量补装轻量依赖与新模型；`NUMBA_CACHE_DIR` 固定至 `data\ChordEngine\.numba-cache`；
   - 不做自动镜像/代理静默回退，严格尊重用户配置的 `HF_ENDPOINT` 与代理设置。
4. **生命周期、BPM 联动与缓存上限收敛（取代原 §0/§8.2 预分析与 3 挡释放口径）**：
   - **移除下一首后台预分析**：单曲推理已压缩至 ~4 秒，移除 `PreAnalyzeNextTrack` 设置项与后台预分析任务（旧配置中残留字段静默忽略）。
   - **显存空闲释放 5 挡位**：提供 `0`（分析完立即退出释放）、`60`（空闲 1 分钟后退出，默认）、`300`（空闲 5 分钟后退出）、`600`（空闲 10 分钟后退出）与 `KeepUntilExit = -1`（程序关闭前都保留，不因空闲或切换可视化释放；退出或卸载时经 Job Object 100% 回收）；设置页调整后通过 `SheetSage2WorkerHost.RefreshIdlePolicy()` 即时生效。
   - **和弦节拍自动补全缺失 BPM（零文件改写）**：Worker 附带返回 `beat-v7u` 亚帧精修逐拍列表 `beats`（命中旧缓存时由已存 `Downbeats` 推导），复用 `BeatThisPostProcessor.EstimateGlobalBpmFromBeatTimes` / `EstimateGlobalBpmFromDownbeats` 聚合全局 BPM、候选与变速段落；仅在目标曲目当前无任何 BPM（无文件标签、无手动值、无已有测量缓存）时写入 `track_bpm_cache`（模型标注 `SheetSage2-Refined (beat-v7u)`），绝不覆盖已有 BPM，也不修改音频文件标签。
   - **和弦分析缓存上限**：新增 `AppSettings.ChordCacheLimitCount`（默认 `1000` 首，`0` 为不限；提供 `200 / 500 / 1000 / 2000 / 5000 首 / 不限制`），写入后、启动预热与调整上限时按 `UpdatedAtUtc` LRU 裁剪最久未使用的分析记录，含 `ManualKeyOverride` 的行仅清空分析列以保护手动调性校准。
