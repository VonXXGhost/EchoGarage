# ADR-036：CUE 单文件专辑支持

- 状态：Accepted（owner 2026-12-12 批准；2026-12-18 修订增补同目录同主干扩展名回退；2026-12-19 修订界定分轨多 FILE 型 CUE 扫描边界并补充元数据字段）
- 日期：2026-12-12（2026-12-18、2026-12-19 修订）
- 关联：ADR-003（文件是唯一真相）、ADR-004（播放列表模型）、ADR-007（文件监听与缓存失效）、
  ADR-009（WASAPI 音频管线）、ADR-010（缓存可用性失效条件）、ADR-015（波形进度条）、
  ADR-017（音频转换）、ADR-020（播放中文件写入）、ADR-021（文件操作）、ADR-028（响度）、
  ADR-034（BPM 测量与缓存）、AGENTS.md §2 / §4 / §5 / §7
- 影响范围：`EchoGarage.Core`（CUE 模型、解析器、路径语法、转换命名与规划）、`EchoGarage.Infrastructure`
  （CUE 缓存、分轨读取器、精确寻址 Media Foundation 读取器、扫描器、波形缓存、转换器、播放列表清理、
  BPM 服务、播放器装配）、`EchoGarage.App`（各处的物理路径解析与限制提示）、单元测试；
  **不新增第三方依赖，不修改 SQLite schema**

## 1. 背景

CUE + 单个无损音频文件（整轨 WAV / FLAC / APE 转换后的 WAV 等）是常见专辑存档形式：`.cue` 描述
每首曲目的起始偏移、标题与艺术家，音频本身是一整段。此前扫描器只认识音频扩展名，因此这类专辑会：

- 只出现一条“整张专辑”的记录，标题取文件名，无法按曲目浏览、排序或加入播放列表；
- 需要用户手动切割文件才能正常使用，违背“文件是唯一真相”的轻量原则。

目标：不复制、不切割原音频，直接按 CUE 分轨扫描、展示、播放、计算波形、支持单轨/批量格式转换，
并让播放计数、评分、本地手动 BPM 等软件状态按分轨保存。

## 2. 决策

### 2.1 曲目标识：CUE 路径 + 分轨号（虚拟存储路径）

数据库、播放列表、缓存与 UI 中，分轨的 `Track.Path` 统一使用两位补零分轨号：

```
<CUE 文件绝对路径>|cue:<两位分轨号>
例：D:\Music\Demo Album\demo.cue|cue:03
```

- `|` 在 Windows 文件名中非法，因此该后缀不可能与真实文件路径冲突；`Path.GetFullPath` 对整串调用安全，
  但 `File.Exists` / `FileInfo` 等必须换成解析后的物理路径或通过 `IMediaResolver.Exists` 判断。
- 新增 `Core/Services/MediaPath`：`IsCuePath`、`ComposeCuePath`（两位补零 `D2`）、`TryParseCuePath`
  （兼容解析非补零写法）、`GetContainerPath`、`Normalize`、`DisplayFileName`（`demo.cue • 03`）。
  `PathUtil` 把该语法视为受支持路径，并在归一化、扩展名显示、目录判断时识别它。
- **不新增数据库列、不改 schema**：`playlist_items.TrackPath`、`track_bpm_cache.Path` 等天然按字符串工作；
  分轨的播放计数、最近播放、评分与本地手动 BPM 因此按“专辑 + 分轨号”独立保存。
- 关键取舍：标识绑定 **CUE 文件路径 + 分轨号**，而不是音频文件偏移。若绑定偏移，用户微调 `INDEX` 后
  播放计数会全部错位；绑定分轨号则同一首曲目保持稳定身份。

### 2.2 元数据来源与映射

`Core/Models/CueSheet`、`CueTrack` + `Core/Services/CueSheetParser`（纯函数，无 IO、无 TagLib）：

- 解析 `REM GENRE` / `REM DATE` / `REM COMMENT` / `REM DISCNUMBER`、`CATALOG`、专辑级 `TITLE` / `PERFORMER`、`FILE "…" WAVE`
  （相对 CUE 所在目录，支持多 FILE、Tab 分隔、带类型词的引号文件名与 UNC 路径）、`TRACK nn AUDIO`
  （自动跳过 `MODE1/2352` 等数据轨并用其起点截断上一音轨）、`TITLE` / `PERFORMER` / `SONGWRITER` /
  `ISRC`、`INDEX 00` / `INDEX 01`、`PREGAP`；时间格式 `mm:ss:ff`（75 帧/秒）与 `mm:ss`。
- 元数据补全（2026-12-19 修订）：扫描入库时将 `REM DISCNUMBER` 填充到 `Track.DiscNumber`；单轨/批量格式转换时将 `ISRC` 与 `CATALOG`（`CATALOGNUMBER`）透传至输出文件标签。
- 分轨结束时间 = 同一 FILE 内下一分轨的起点（缺失/重复 `INDEX 01` 时封顶不泄漏到整轨末尾）；
  最后一个分轨为“到音频结尾”。
- 缺省值：专辑名取 CUE 的 `TITLE`，没有则取 CUE 文件名；艺术家回退专辑 `PERFORMER`；流派 / 年份取 REM；
  没有 `INDEX 01` 时回退 `INDEX 00` / 同 FILE 上一分轨游标。
- 编码：`Infrastructure/Cue/CueSheetRegistry` 处理 BOM / 严格 UTF-8 / UTF-16；非 UTF-8 使用
  `DecoderFallback.ExceptionFallback` 严格尝试 Shift-JIS（932）与 GBK（936），两者皆可解时按假名 /
  半角片假名 / 汉字分布评分择优（避免 GBK 中文误解为 Shift-JIS 乱码），再回退 Big5（950）与
  Windows-1252；瞬时 IO 占用异常不写入负缓存。
- 音频物理文件解析与扩展名回退（2026-12-18 修订）：优先精确匹配 CUE 中 `FILE` 声明的路径；当声明文件不存在时（例如常见 EAC / CUETools 抓轨 CUE 仍保留 `FILE "Demo Album A.wav" WAVE` 而音频已转存为 `Demo Album A.flac` / `.ape`），`CueSheetRegistry.ResolveAudioPath` 按**无损优先**顺序（`.flac` → `.ape` → `.wav` → `.m4a` → `.aiff` → `.aif` → `.opus` → `.ogg` → `.mp3` → `.aac` → `.wma` → `.mp4`）在同目录匹配同名主干的受支持音频文件，并将实际路径写入 `ResolvedCueTrack.AudioPath`；仅在精确路径与回退均不存在时判定缺失并记 `Warn`。
- 时长 / 码率 / 采样率 / 声道：由 `TagLib`（或回退 FFmpeg）读取解析后的实际音频文件（按文件大小 + 修改时间缓存探测结果），
  分轨时长 = `End - Start`；读取失败则该分轨不进入索引（并记 `Warn`）。
- 封面仍走现有 `CoverKeyFactory`（专辑艺术家 + 专辑 → 整张共享），`CoverRequest` 传入**音频物理路径**，
  因此内嵌 / 同目录 `cover.jpg` 等规则不变。

### 2.3 扫描、导入与监听

`LibraryScanner` 在扫描目录前先展开 `*.cue`：

1. **分轨多 FILE 型 CUE 扫描边界（2026-12-19 修订）**：
   EAC / CUETools / XLD 等抓轨工具在分轨抓取模式下常附带一份多 `FILE` 且每个 `FILE` 仅含 1 条 `TRACK` 的伴随 `.cue`。
   `CueSheet.IsSplitTrackSheet` 在不同 `FILE` 数量 ≥ 2 且没有任何单个 `FILE` 包含 ≥ 2 条音轨（大小写不敏感去重）时返回 `true`；
   `LibraryScanner.ExpandScanItems` 与 `IndexFilesAsync` 遇到此类 `.cue` 时跳过虚拟分轨展开，直接将真实独立音频文件按普通曲目入库，
   避免把可编辑的独立文件降级为只读虚拟轨、覆盖完整内嵌标签或因重命名导致断链；
   `CueSheetRegistry.FindCueSheetsForAudio` 同样跳过 `IsSplitTrackSheet == true` 的 `.cue`，避免独立文件变更误触发 CUE 扫描。
   单文件整轨 CUE 或混合多碟整轨 CUE（至少一个 `FILE` 含 ≥ 2 条音轨）的 `IsSplitTrackSheet` 为 `false`，仍按下方规则展开；
   `CueSheetParser.Parse` 与 `CueSheetRegistry.TryLoad` / `TryResolve` 保留完整多 `FILE` 语法解析能力以兼容历史虚拟路径。
2. 对非分轨型 CUE（`IsSplitTrackSheet == false`），解析成功后为该 CUE 的每一分轨生成 `Track`（`Path` 为虚拟路径，`FolderId` 指向 CUE 所在媒体库文件夹）；
3. 被该 CUE 引用的音频文件**不再单独入库**；`IndexFilesAsync` 批量导入（拖入目录 / 命令行打开 / M3U8 导入）
   同样先展开 `.cue` 并过滤同批被覆盖的整轨音频；若 CUE 解析失败，则按普通音频文件入库，避免整张专辑消失；
4. 增量判断复用既有规则：分轨缓存行的文件戳取 `.cue` 与所引用音频两者的 `ModifiedAtUtc` 较大者、
   `FileSize` 取音频文件大小，并对通过文件戳校验的 CUE 分轨追加时长与元数据比对，避免旧时间戳 `.cue`
   覆盖时漏扫；
5. 每张 CUE 的分轨数量、分轨号变化会导致旧行在新一轮扫描中标记为 missing；`SqlitePlaylistRepository`
   的失效条目清理通过 `IMediaResolver.Exists` 判断，保留有效分轨。

`FileSystemWatcher` 收到 CUE 变更时，失效该 CUE 的注册表缓存与分轨波形缓存，并重扫所在文件夹；
收到被 CUE 引用的音频变更（含同目录、子目录引用以及经同主干扩展名回退命中的物理音频文件，包括其被删除/移走的瞬间）时，同样经 `FindCueSheetsForAudio` 识别并重扫 CUE 所在文件夹，确保扫描与批量导入均不把回退音频重复索引为独立音轨。

### 2.4 播放、波形与单轨格式转换

- **分轨播放**：`Infrastructure/Audio/CueSegmentReader` 实现 `ISampleAudioReader`（`WaveFormat` /
  `TotalTime` / `CurrentTime` / `Read` / `Dispose`），内部包住 `SharedAudioFileReader`；`WasapiAudioPlayer`
  与 `WaveformAnalyzer` 均经由 `AudioReaderFactory` 创建读取器。
- **统一精确寻址解码（2026-12-12 按 ADR-037 修订）**：初版曾新增 `AccurateMediaFoundationReader` 绕过 Windows MF
  FLAC 的首次 seek 忽略与 `SEEKTABLE` 偏移；2026-12-12 起已彻底移除 `AccurateMediaFoundationReader`，统一由内置
  Audio-Only LGPL FFmpeg 7.1.6（`FfmpegAudioReader`）提供样本级精确寻址，同时一并支持 **CUE + APE / ALAC / OGG / Opus**
  单文件专辑的分轨播放、波形与单轨格式转换（`CueSheetRegistry.GetProbe` 支持在 TagLib 缺失时回退 FFmpeg 探测）。
- **波形缓存**：`FileWaveformCache` 通过 `WaveformSourceStamp` 校验音频文件、`.cue` 文件与分轨起止区间，
  离线或外部修改 `.cue` 时自动失效重算。
- **单轨/批量格式转换**：`MediaDecoder.OpenSegment` 按分轨精确样本数解码导出（保留原生位深与 float32 精度）；
  `AudioConverter` 写入 CUE 分轨元数据并复制内嵌或同目录封面；`ConversionNaming` 与 `ConversionPlanner`
  把 `SourceFolder` 解析到 `.cue` 目录、`%filename%` 展开为 `<cue名> - <分轨号>`，且双重保护绝不覆盖源整轨音频。

### 2.5 功能边界

分轨是“整段音频 + 时间窗口”，以下直接修改/操作原整轨文件的动作必须显式拦截并提示：

| 功能 | 行为 |
| --- | --- |
| 标签编辑 / 标签规范化 / Web 标签 / 封面编辑 | 提示“CUE 单文件专辑的…属于整张专辑，暂不支持按分轨修改” |
| 响度计算与响度调整 | 跳过 CUE 分轨；全部为 CUE 时提示后不执行 |
| 文件操作（复制 / 移动 / 删除） | 提示在资源管理器中处理整张专辑 |
| M3U8 导出 | 跳过 CUE 分轨并在状态栏说明跳过数量；全部为 CUE 时不导出 |
| BPM 测量 | 不测量（状态栏提示）；手动 BPM 仅写本地缓存、不写回音频文件 |
| 默认播放器文件关联 | 不注册 `.cue`，避免抢占用户已有的 CUE 关联程序 |

播放、暂停、跳转、播放队列、封面、歌词式“正在播放”信息、播放计数、评分、波形进度条以及**单轨/批量音频格式转换**均按分轨正常工作。

## 3. 后果

- 单文件专辑无需切割即可按曲目浏览、播放、计算波形与单轨转换；CUE 修改后分轨身份不变，播放计数不会错位。
- 数据库无迁移、无新依赖；解析器纯 Core、可单测；CUE 缓存、分轨读取器与精确寻址 MF 读取器在 Infrastructure。
- 代价：每张 CUE 需要一次解析与 TagLib 探测（按文件戳缓存）；UI 与仓储各处必须区分“存储路径”与
  “物理路径”，已集中经 `IMediaResolver` / `MediaPath` 处理。
- 已知限制：CUE 引用的音频缺失时，分轨会按 missing 规则显示为不可播放；CUE 内 `INDEX 00` 仅用于
  展示预间隙起点，播放、波形与转换均从 `INDEX 01` 开始。
- 分轨多 FILE 型 CUE 兼容（2026-12-19 修订）：若媒体库此前存在分轨 CUE 产生的虚拟条目，下次扫描所在文件夹时会将其标记为 missing 并把真实独立音频正常入库（无破坏性迁移）；未新增配置开关，也不禁止解析多 `FILE` 语法，以保留对“多碟整轨合并在同一 `.cue`”（如 `Demo Album Disc 1.flac` / `Demo Album Disc 2.flac`）的支持。

## 4. 备选方案

1. **扫描时把音频切割成多个临时文件**：实现简单但违背“文件是唯一真相”，占用双倍空间、CUE 一改即失效。
2. **数据库新增 `cue_sheet` / `cue_track` 表**：模型更“正规”，但需要 schema v8 迁移、改动仓储与播放列表
   关联，收益仅是查询方便；当前虚拟路径方案无需迁移。
3. **以音频文件路径 + 起点偏移作为标识**：偏移一变身份就变，播放计数 / 评分丢失，已否决。
4. **让 TagLib / 播放器直接识别 CUE**：TagLib 不解析 CUE，NAudio 也没有分轨读取器；仍需自研解析与读取层。

## 5. 开放问题

- 是否需要在后续版本支持“编辑 CUE 内分轨标签”（写回 `.cue` 文本）？本次只读。
- `.cue` 同目录的 `cover.jpg` / `folder.jpg` 已由现有封面规则覆盖；是否支持 CUE 内 `REM COVER` 之类扩展？
- APE 已随 ADR-037 纳入原生支持并打通 CUE+APE 播放、波形与单轨转换；WavPack（`.wv`）等小众整轨格式未来如需支持可在现有 FFmpeg 基础上按需开放扩展名与标签验证。

## 6. 实施与验证

- 新增 `CueSheetTests`（解析、多 FILE、Tab/引号类型词/UNC 路径/数据轨过滤/缺失 INDEX、GBK 与 Shift-JIS 编码识别、
  虚拟路径、扫描展开/增量/旧时间戳 `.cue` 覆盖/CUE 删除/音频替换/损坏回退、批量导入去重与两位数排序、
  播放列表失效条目清理保留有效分轨、波形离线修改失效、BPM 本地手动缓存与写回拦截、父子目录 CUE 查找、
  分轨读取器完整边界与跳转、单轨格式转换 WAV/FLAC + 标签封面复制 + 防覆盖源整轨保护、
  FLAC+CUE 首次精确寻址 / 波形对应 / 单轨转换端到端回归）共 29 项；
  全量测试 1,244 项通过（1 项因缺少真实样本跳过）。
- 实测样例验证：WAV+CUE 扫描 / 跳转 / 波形缓存命中，以及 FLAC+CUE 多轨直接双击播放、波形对应与单轨格式转换。
- 2026-12-19 修订验证：`DeepAuditFixRegressionTests.LibraryScanner_SplitTrackMultiFileCue_IndexesStandaloneAudioInsteadOfHijacking` 覆盖分轨多 FILE CUE（如 `01. Demo Track 01.flac`、`02. Demo Track 02.flac`）直通物理音频且监听器不误绑；`DeepAuditFixRegressionTests.CueSheetParser_ParsesRemDiscNumberAndCatalog` 覆盖 `REM DISCNUMBER` 与 `CATALOG` 解析。
- 发布目录不含运行时数据；验证使用独立 `ECHOGARAGE_DATA_DIR` 副本（AGENTS.md §3）。
