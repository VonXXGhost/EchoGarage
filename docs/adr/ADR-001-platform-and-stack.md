# ADR-001：平台与技术栈

- 状态：已批准（Accepted，2026-11-09，owner；2026-11-16 修订主题条目；2026-11-25 增补 BPM 离线分析依赖；2026-12-12 按 ADR-037 改用内置 Audio-Only LGPL FFmpeg 解码；2026-12-19 按 ADR-039 增补外置可选和弦引擎；2026-12-20 按 ADR-039 Rev.3 升级为 `Tsumugi-Chords + SheetSage2-Refined`）
- 日期：2026-11-09
- 决策者：owner
- 记录者：agent

## 背景

需要一个只面向 Windows 的本地音乐播放器，要求启动快、能读写真实音频标签、支持共享与 WASAPI 独占输出，
并且方便长期迭代。候选方案包括 Electron/Tauri + Web Audio、C# + WPF、C# + WinUI 3。

## 决策

1. 运行时：.NET 10，目标 `net10.0-windows`，仅 x64。
2. UI：WPF（不用第三方 UI 框架，自绘主题）。
3. **主题**：支持多套 UI 风格，主题以独立 `ResourceDictionary` 提供，控件用 `DynamicResource`
   引用颜色令牌，可在运行时切换并持久化到配置。
   - v0.1 提供五套（ADR-024）：纯净极简白（Pure Studio，默认浅色）、温润纸感白、极简冰青白、
     午夜黑胶、深海蓝灰；后两套为深色主题。
   - 后续新增主题只需增加一个主题字典并在设置/视图菜单中暴露，不改控件代码。
4. 音频：输出管线采用 NAudio 2.2（`WasapiOut` / `WdlResamplingSampleProvider`）+ WAV/AIFF 原生读取器；其余所有格式（FLAC / MP3 / AAC / ALAC / M4A / Opus / Ogg Vorbis / APE / WMA 等）统一采用内置精简版 **Audio-Only LGPL v2.1 FFmpeg 7.1.6**（`tools\ffmpeg\` + `echogarage_ffmpeg.dll`，约 3.18 MB，零 MinGW 运行库依赖，见 ADR-037），彻底脱离 Windows Media Foundation。
5. 标签：TagLib#（NuGet 包 `TagLibSharp` 2.3）。
6. 数据：SQLite（`Microsoft.Data.Sqlite`）+ Dapper，WAL 模式。
7. 测试：xUnit v3（进程内 runner）。
8. 离线音频分析（BPM，ADR-034，2026-11-25 增补）：`Microsoft.ML.OnnxRuntime.DirectML`（MIT）+ 内置
   `beat_this_small0.onnx`（MIT，~10.5 MB；设置页提供可选高精度 `beat_this_final0.onnx` 的下载安装指引）。
   仅在用户手动触发「BPM 测量」时后台懒加载，支持 DirectX 12 GPU 加速并自动回退 CPU，空闲后自动
   `Dispose()` 释放显存与原生内存；**不介入启动路径与常规播放链路**，对非 BPM 场景保持零性能影响。
9. 离线和弦分析（外置可选，ADR-039，2026-12-19 增补，2026-12-20 升级 Rev.3）：本体**不内置任何轻量和弦模型**、零新增运行时
   NuGet 依赖与发行包体积增量；提供「设置 → 播放 → 和弦分析与外置引擎」一键隔离镜像部署的外置高精度引擎
   （本地按需拉起的 `Tsumugi-Chords + SheetSage2-Refined` Python/PyTorch CUDA 隔离 Worker，落盘 `<EchoGarageData>\data\ChordEngine\`，
   推理代码为 MIT 经 HTTP ZIP 提取免 `git.exe`，上游权重为 CC BY-NC 4.0、绝不随软件分发）。仅在「正在播放」页启用和弦可视化时触发，支持 0/1/5/10 分钟空闲自动退出或程序关闭前保留（退出时经 Job Object 100% 回收显存），启动期零接触。

## 理由

- WPF 在 Windows 上成熟、启动开销可控、DataGrid 虚拟化足够支撑数万行列表；相比 WinUI 3 不需要额外打包/部署复杂度。
- WPF 的 `ResourceDictionary` + `DynamicResource` 天然适合“多主题、热切换”，不需要引入第三方主题库。
- NAudio 直接封装 WASAPI，支持共享与独占两种 `AudioClientShareMode`；`AudioFileReader` 借助 Media Foundation 覆盖 FLAC/AAC/M4A，配合 WDL 重采样可统一到设备格式。
- TagLib# 是目前 .NET 生态里对各格式标签支持最完整的库（ID3v2、Xiph、Apple、ASF、WAV/RIFF 内嵌 ID3）。
- SQLite 单文件、零部署，Dapper 让查询保持可控（智能播放列表需要动态 SQL）。

## 后果

- 只能在 Windows 运行；跨平台需要重写 UI 与音频层。
- 2026-12-12（ADR-037）起解码不再依赖系统 Media Foundation，精简版 Windows / Windows N / 跨版本 Win10/11 行为一致；发布包随 `tools\ffmpeg\` 附带约 3.18 MB 的纯 LGPL v2.1 FFmpeg 共享库与许可文本（延迟加载，零启动开销）。
- 多主题意味着每套主题都要维护完整的颜色令牌；新增主题时必须同时检查浅色 / 深色下的文本对比度、边框与图标可见性。

## 备选方案

- **Tauri/Electron**：跨平台与 UI 灵活，但 WASAPI 独占、标签读写需要额外原生插件，启动与内存开销更大。
- **LibVLC / BASS**：解码能力更强，但体积、许可证与“只保留必要功能”的目标不符。

