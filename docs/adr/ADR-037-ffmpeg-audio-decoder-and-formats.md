# ADR-037：内置 Audio-Only LGPL FFmpeg 解码器并新增 ALAC / Opus / OGG / APE 支持

- 状态：已批准（Accepted，2026-12-12，owner）
- 日期：2026-12-12
- 关联与修订对象：
  - 修订 `ADR-001`（平台与技术栈：解码引擎由 Media Foundation 改为内置 Audio-Only LGPL FFmpeg 7.1.6）
  - 修订 `ADR-009`（WASAPI 音频管线：解码器与后台预热）
  - 修订 `ADR-017`（音频转换：解码来源由 Media Foundation 改为 FFmpeg，保留外部编码器）
  - 修订 `ADR-020`（播放中文件写入：通过自定义 `AVIOContext` 保持共享句柄）
  - 修订 `ADR-036`（CUE 单文件专辑：移除 `AccurateMediaFoundationReader`，由 `FfmpegAudioReader` 提供跨格式统一精确寻址并覆盖 CUE+APE 等格式）
  - 修订 `KB-001`（解码矩阵、设备预热与 TagLib# 格式差异）

## 1. 背景

EchoGarage 此前仅 WAV / AIFF 使用 NAudio 原生读取器，其余所有格式（FLAC / MP3 / AAC / M4A / WMA 等）均通过 Windows Media Foundation（MF）解码。随着 CUE 单文件专辑（ADR-036）与跨机验收推进，依赖系统 MF 暴露出难以根治的维护与兼容成本：

1. **跨 Windows 版本的黑盒差异**：Windows 10/11 的 `mfflac.dll` 存在首次 `ReadSample` 前忽略 `SetCurrentPosition`、`SEEKTABLE` 关键帧回退偏移（最长约 10 s）、以及 Windows 10 上在 `MFCreateMFByteStreamOnStream` 重复寻址导致死锁等缺陷；为绕开这些问题，`AccurateMediaFoundationReader.cs` 曾膨胀至 685 行手写 COM 互操作。
2. **精简版 / 特殊系统缺失编解码器**：Windows N/KN、精简版 LTSC、受限 COM 环境缺少内置 MF 编解码器时无法解码播放。
3. **源信息丢失与格式受限**：MF 解码路径无法可靠获取无损源位深（`SourceBitsPerSample = 0`）与多声道扬声器掩码；ALAC 在系统 MF 上兼容性不稳定；Opus / Ogg Vorbis / Monkey's Audio（APE，亦是 CUE 常见整轨格式）无法播放。

## 2. 决策

### 2.1 引入进程内 Audio-Only LGPL v2.1 FFmpeg 动态库 + 薄 C-ABI 桥接库

- 采用 **FFmpeg 7.1.6**（纯 LGPL v2.1 配置：不启用 `--enable-gpl` / `--enable-version3` / `--enable-nonfree`，不链接任何外部编解码器库，仅启用 FFmpeg 原生 LGPL 音频解封装器、解析器、解码器与 `libswresample`）。
- 通过仓库内可复现 Docker 脚本（`scripts/build-ffmpeg.ps1` + `native/ffmpeg-bridge/Dockerfile`）交叉编译 win-x64 共享库，启用 `--enable-w32threads --disable-pthreads` 并静态链接 `libgcc` / `libwinpthread`，确保运行期**零 MinGW 运行库 DLL 依赖**（经 `objdump` 验证仅依赖 Windows 系统 `KERNEL32` / `bcrypt` / UCRT）。
- 新增薄 C-ABI 桥接库 `echogarage_ffmpeg.dll`（源码位于 `native/ffmpeg-bridge/eg_ffmpeg_bridge.c`），动态链接上述 4 个 FFmpeg 共享库，避免 C# 侧手写脆弱的 FFmpeg 内部结构体偏移声明，同时严格满足 LGPL v2.1“用户可替换 FFmpeg DLL”要求。
- 产物随 `tools\ffmpeg\` 分发（总计约 **3.18 MB**，含 26 KB `LICENSE.LGPLv2.1.txt` 与 `README.txt`）：
  - `avutil-59.dll`（1,031 KB）
  - `swresample-5.dll`（123 KB）
  - `avcodec-61.dll`（1,398 KB）
  - `avformat-61.dll`（649 KB）
  - `echogarage_ffmpeg.dll`（23 KB）
- **延迟加载，不拖慢启动**：`FfmpegNative` 仅在首次解码或后台预热（窗口显示之后）时按依赖拓扑顺序显式加载 `tools\ffmpeg\` 中的 DLL，不进入主窗口启动关键路径。

### 2.2 统一解码层、彻底移除 Windows Media Foundation

- 新增 `FfmpegNative` 与 `FfmpegAudioReader`：
  - 使用 C# `FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)` 打开文件，通过 `[UnmanagedCallersOnly]` 静态回调挂接到 FFmpeg 的自定义 `AVIOContext`（`AVFMT_FLAG_CUSTOM_IO`），**100% 兼容 ADR-020（播放中不中断修改标签并原子替换）**；
  - 保留源采样率与源声道布局，由 `libswresample` 统一输出交错 32-bit float，同时准确回报无损源位深（如 16 / 24-bit FLAC / ALAC / APE）与原生 `KSAUDIO_SPEAKER_*` 声道掩码；
  - 样本级精确寻址：按流 `time_base` 与 `best_effort_timestamp` 裁剪前置 preroll 帧；对有损 MDCT 编码（MP3 / AAC / Vorbis / WMA）额外回退 ~100 ms 预热解码器状态（Opus 由解封装器自动应用 RFC 6716 预卷）；若某文件缺少索引导致定位过冲，自动回退从头解码跳过至目标帧；
  - 「音频信息」窗口按真实解码器名称展示（如 `FFmpeg 解码器（FLAC）`、`FFmpeg 解码器（ALAC）`、`FFmpeg 解码器（Opus）`、`FFmpeg 解码器（APE）`）。
- `SharedAudioFileReader` 与 `MediaDecoder`：
  - `.wav` / `.aiff` / `.aif` 继续走 NAudio 原生读取器（含 `ExtensibleFormatNormalizer`）；
  - 其余全部格式统一走 `FfmpegAudioReader`。
- **删除 `AccurateMediaFoundationReader.cs`**，移除 `WasapiAudioPlayer.Warmup()` 中的 `MediaFoundationApi.Startup()`（改为后台记录 FFmpeg 版本并预热 WASAPI 端点）。

### 2.3 新增 ALAC / Opus / Ogg Vorbis / Monkey's Audio (APE) 全链路支持

- **扫描、导入与文件关联**：
  - `PathUtil.SupportedExtensions`、`FileAssociationService.AudioExtensions`、`DialogService.PickAudioFiles()` 新增 `.ogg`、`.opus`、`.ape`（ALAC 复用现有 `.m4a` / `.mp4`）。
- **标签读写（TagLib# 2.3.0）**：
  - **ALAC**：`TagLibTagService.DetectCodec` 优先检查 `file.Properties.Codecs` 识别 `alac`，准确显示为 `ALAC`（不再误标为 `AAC`）；当 TagLib 未回报码率或无损位深时，码率按文件体积/时长估算、位深在详情读取时由 `FfmpegAudioReader.TryProbe` 补全。
  - **Opus / Ogg Vorbis**：映射默认标签块为 `TagLib.TagTypes.Xiph`，完整支持标准字段、详细年份 `DATE`、小数 BPM、内嵌封面与额外标签；Opus 码率缺失时同样按体积/时长估算。
  - **APE（Monkey's Audio）**：新增 `AdditionalTagKinds.Ape`，映射默认标签块为 `TagLib.TagTypes.Ape`，完整支持 APEv2 基础标签、详细年份 `Year`/`Date`、小数 `BPM`、内嵌封面与额外文本标签读写，并支持 ADR-020 播放中改标签。
- **CUE / 波形 / 响度 / 转换 / BPM**：
  - `CueSheetRegistry.GetProbe` 使用 `Average | PictureLazy` 并在 TagLib 探测缺失时回退 `FfmpegAudioReader.TryProbe`，完整支持 **CUE + APE / ALAC / OGG / Opus** 单文件专辑的扫描、分轨播放、波形与单轨格式转换。

## 3. 影响、体积与许可

- **发布包体积**：`tools\ffmpeg\` 净增约 **3.20 MB**（发布目录从 62.98 MB 增至 66.18 MB，约 +5%），远小于通用 FFmpeg 发行包（40–80 MB）。
- **启动性能**：懒加载 + 后台预热（实测预热含 FFmpeg 加载 + WASAPI 端点仅 29–30 ms），主窗口启动路径零新增同步 IO，并去除了首次 MF/COM 初始化开销。
- **许可合规**：严格遵守 GNU LGPL v2.1——仅使用未修改的 FFmpeg 7.1.6 LGPL 源码构建动态库、随包附带 `tools\ffmpeg\LICENSE.LGPLv2.1.txt` 与源码/构建说明（`tools\ffmpeg\README.txt`、`tools\README.txt`）、采用动态链接以支持用户自行替换 FFmpeg DLL。
- **数据库与配置兼容**：不修改 SQLite schema，不新增不兼容配置项；CUE 波形缓存盐值升至 `0x43554533L` 以自然刷新旧解码器生成的 CUE 波形缓存。

## 4. 备选方案

- **继续维护 `AccurateMediaFoundationReader`**：每次 Windows 小版本或新编码变体都可能触发新的 COM/MF 黑盒坑，且无法解决精简系统与 APE/Opus/OGG/ALAC 兼容问题。
- **调用 `ffmpeg.exe` 子进程**：外部进程直接打开文件路径会破坏 ADR-020 原子替换，stdin 管道又无法可靠寻址，且每次 Seek 延迟高、体积大。
- **按格式拼装轻量解码器（`libFLAC` + `NLayer` + `NVorbis` + `Concentus` + MF）**：体积更小（~1 MB），但仍无法覆盖 APE / ALAC / WMA 且 M4A 仍依赖系统 MF，多套解码器寻址与维护分散。

## 5. 实施与验证（2026-12-12）

- 已完成 `native/ffmpeg-bridge/`、`scripts/build-ffmpeg.ps1`、`tools/ffmpeg/`、`FfmpegNative`、`FfmpegAudioReader`、`SharedAudioFileReader`、`MediaDecoder`、`TagLibTagService`、`CueSheetRegistry`、`PathUtil`、`FileAssociationService`、`DialogService` 实现，并删除 `AccurateMediaFoundationReader.cs`。
- 新增 `FfmpegDecoderTests`（覆盖 24-bit FLAC、MP3 重复寻址、ALAC M4A、Opus、OGG Vorbis、纯合成 Monkey's Audio APE、APEv2 全字段与额外标签、ADR-020 播放中改标签、CUE+APE 单轨播放/转换与损坏文件句柄防泄漏）；全量测试 1,266 项中通过 1,265 项（1 项因缺少可选 `.scratch` 样本跳过）、0 失败；构建 0 警告 0 错误。
- 发布版（`artifacts/publish/win-x64/`，不含 `EchoGarageData`）经独立 `ECHOGARAGE_DATA_DIR` 静音冒烟验证，正常加载 FFmpeg 7.1.6 并播放/绘制 ALAC / Opus / OGG 波形与实时频谱。
