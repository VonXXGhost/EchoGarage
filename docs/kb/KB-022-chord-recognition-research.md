# KB-022：自动和弦识别（ACR）技术调研、`SheetSage2` 与 `Tsumugi-Chords + SheetSage2-Refined` 架构剖析、国内镜像部署与罗马数字关系大调记谱规范

- 状态：Accepted（2026-12-19 owner 批准；2026-12-20 增补 `Tsumugi-Chords + SheetSage2-Refined` 62 品质与无解码器帧级管线调研）
- 日期：2026-12-19
- 关联：ADR-039（「正在播放」页和弦可视化与外置高精度引擎）、ADR-001（平台与技术栈）、ADR-022（网络代理）、ADR-023（播放可视化）、ADR-031（「正在播放」页）、ADR-034 / KB-021（BPM 离线推理与镜像/模型管理经验）
- 调研来源：公开 MIR 文献与基准（Jiang et al. ISMIR 2019、Park et al. ISMIR 2019 BTC、McFee et al. ISMIR 2017 CREMA、Akram et al. IEEE TASLP 2026 ChordFormer、Phan et al. arXiv:2602.19778 ChordMini、Jiang et al. arXiv:2610.05336 SheetSage2 / YuE2）；HuggingFace `m-a-p/SheetSage2` 与 `m-a-p/MERT-v2-FullSong` 源码核查；`mwaseemrandhawa/ChordFormer`、`music-x-lab/ISMIR2019-Large-Vocabulary-Chord-Recognition`、`ptnghia-j/ChordMini`、`musetric/chordmini-onnx` 源码与许可证核查；国内镜像源连通性实测（2026-12-19）。

> 本文是调研记录与可直接照抄实现的算法/工程参考笔记；所有示例曲目统一使用 `Demo Track 01`、`Demo Album A`、`Demo Artist` 等 dummy 值，不出现真实歌曲或艺人名称。

---

## 1. 高密度编曲曲风（EDM / J-Pop / Vocaloid）的和弦识别痛点

相比以吉他/钢琴伴奏为主的经典西方流行数据集（如 Isophonics），电子音乐、J-Pop 与 Vocaloid 对自动和弦识别（ACR）提出四重叠加挑战：

1. **强非和声能量遮蔽**：重压缩底鼓/军鼓瞬态、宽频 Supersaw / 失真贝斯、高音区强泛音合成人声（Vocaloid）极易让传统 Chroma 模板匹配误判。
2. **大词汇表与斜杠转位高频出现**：J-Pop / Vocaloid 标志性进行大量依赖七和弦、半减七、减七经过和弦以及低音斜杠转位（例如王道进行 `IV - V - IIIm - VIm`、丸之内进行 `IVmaj7 - III7 - VIm7 - Vm7 - I7`、低音下行 `I - V/VII - VIm - VIm/V - IV - I/III - IIm7 - IV/V`、离调经过 `#IVm7♭5` / `#IVdim7` / `#Vdim7`）。纯 25 类大小三和弦模型（如 AutoChord）或不含低音转位的 170 类模型在听感上存在明显缺口。
3. **快节奏和声切换与拍内抖动**：140–200 BPM 下常见半小节乃至单拍换和弦，纯逐帧预测易受鼓点与旋律经过音干扰产生拍内闪跳，需要强拍/小节级全局序列建模。
4. **结构性转调（転調）频繁**：大量曲目在主歌→副歌或末段副歌出现 +1 / +2 半音移调或关系/平行调切换。数字/级数模式强依赖精准的**局部调性与转调时间点**，单调性假设会令转调后的级数整体偏移。

---

## 2. 2026 年主流本地开源 ACR 模型横向评估

| 候选模型 / 仓库 | 架构与前端 | 词汇表与转位 | 许可证与权重可用性 | 体积（FP32） | 关键基准（`mir_eval` Maj/Min 等） | 结论 |
| --- | --- | --- | --- | --- | --- | --- |
| **`SheetSage2`** (`m-a-p/SheetSage2`, 2026) | `MERT-v2-FullSong`（24 层 Conformer, 24 kHz Mel）+ LoRA + 6 层 BART 自回归解码 | **33 种丰富品质 + 完整斜杠低音转位**；**原生同出局部调性/转调、强拍/拍号与局部调性等音拼写** | **CC BY-NC 4.0**；HuggingFace 公开免登录（`gated=False`），**不可随软件打包**，适合用户一键自装 | 原始 2.76 GB（合并 BF16 后 **~1.4 GB**） | **osu2017（二次元/J-Pop/电音 142 首）：90.08%**；Chords1217：83.81%；JAAH 爵士：64.50%；osu2017 强拍 F1：92.90%；GiantSteps Key：77.73% | **精度第一首选（采用为外置高精度引擎）** |
| **`ChordFormer`** (`mwaseemrandhawa/ChordFormer`, IEEE TASLP 2026) | 4 层 Conformer（22 kHz `CQTV2` 252 维）+ 6 路结构化头 + XHMM 解码 | ~301 类（`submission`），含转位 + 7/9/11/13/hdim7/dim7/sus | **⚠️ 许可证未明**：仓库无 `LICENSE`，作者已于 2026-09 删除 `cache_data`（Issue #1 待回复） | 单折 73.6 MB（5 折 368 MB） | osu2017：86.55%（5 折）；Chords1217：84.35%；稀有类平均 +6% | 轻量高精度备选（未来可在 `IChordAnalyzer` 下以 DirectML ONNX 扩展） |
| **`ISMIR2019-LVCR`** (`music-x-lab`, 2019) | 4 层 CNN + BiLSTM + 6 路结构化头 + XHMM | 同上 ~301 类（含 RWC-Pop 100 首日系流行训练） | **MIT**（含 5 折权重） | 单折 5.7 MB（5 折 28.7 MB） | Chords1217 ~81–83%；RWC-Pop ~78% | 最合规的轻量转位模型，但精度显著弱于 SheetSage2 |
| **`ChordMini` (`BTC-CL` / `2E1D`)** (`ptnghia-j/ChordMini`, 2026) | 双向 Transformer / 双编码器 + 1,000h 伪标签蒸馏（22 kHz 144 维 CQT） | 170 类扁平词汇（含七和弦，**无斜杠低音转位**） | **MIT**（含 `musetric/chordmini-onnx`） | `2E1D` 17.1 MB；`BTC-CL` 35.9 MB | 超过原版 BTC-ISMIR19，GPU 极速（~20 ms/160s） | 缺少斜杠转位且 93 ms 帧移略粗，不满足高精度诉求 |
| **`CREMA` / `AutoChord` / `Chordino` / `madmom` / `Essentia`** | CNN-GRU / 模板匹配 | AutoChord 仅 25 类；其余较旧 | Chordino GPL / Essentia AGPL / madmom 权重 NC | — | 明显落后 | 许可证或精度不达标，淘汰 |

---

## 3. `SheetSage2` 源码级规格与 RTX 3060（12 GB）性能建模

以下参数均直接核实自 `m-a-p/SheetSage2` 与 `m-a-p/MERT-v2-FullSong` 官方文件：

### 3.1 模型与输入输出规格
- **编码器（`MERT-v2-FullSong`）**：
  - 采样率 `24,000 Hz` 单声道；前端 `Spectrogram(n_fft=2048, hop_length=240, power=2.0) → MelScale(n_mels=128) → AmplitudeToDB → (mel - mel_mean)/mel_std`（内部 buffer 强制 float32）；
  - 3 阶段 `ConvNextBlock` 下采样（`[128, 512, 1024]`，总步幅 960 → **25.0 fps**）+ **24 层 Conformer**（`hidden_size=1024`, `intermediate_size=4096`, `heads=16`, `depthwise_kernel=31`, RoPE + PyTorch SDPA）；
  - 上下文窗口：`window_seconds = 300.0`（5 分钟）；`slice_audio` 将单窗右侧零填充至 300 秒（7,500 帧）；超过 5 分钟自动触发重叠滑窗（默认 `overlap=200s, lookahead=100s`）。
- **适配器与解码器（`SheetSage2`）**：
  - 注入在 MERT-v2 注意力投影上的 LoRA（`rank=64, alpha=128`），加载后自动合并到骨干权重中；调用 `save_pretrained` 后可保存为独立的合并模型，不再依赖原始 `MERT-v2-FullSong` 缓存；
  - 6 层 `BartDecoder`（`hidden_size=512`, `ffn=2048`, `heads=8`, `vocab_size=31678`，词嵌入与输出投影共享权重，约 42M 参数），推理时使用 `PromptGrammarState` 语法掩码约束贪婪解码与 `use_cache=True` KV-Cache。
- **关键提速入口——任务 Prompt 裁剪**：
  - 默认 `FULL_TASK_PROMPTS = ("timestamp", "downbeat_meter", "structure", "key", "chord_full", "melody_full")` 会生成大量人声+乐器旋律音符（4 分钟歌常达 3,500–5,120 tokens）；
  - 仅传 **`prompts=["timestamp", "downbeat_meter", "key", "chord_full"]`** 即可完全跳过旋律生成，输出 token 降为约 **1,000–2,000**，同时完整保留高精度和弦、局部调性/转调、局部等音拼写修正与拍号/强拍小节线！

### 3.2 RTX 3060（12 GB，Ampere `sm_86`）耗时与显存估算（4 分钟单窗曲目）
- 硬件基准：BF16 Tensor Core 峰值 **51 TFLOPS**，显存带宽 **360 GB/s**，原生支持 PyTorch SDPA FlashAttention。
- **编码器（300 s = 7,500 帧，~15 TFLOPs）**：BF16 + SDPA 约 **0.8 – 1.5 s**。
- **解码器（仅 `chord_full + key + downbeat_meter`，约 1,000–2,000 tokens）**：PyTorch 逐 token 解码（含 KV-Cache + 语法掩码，预分配掩码并转纯 BF16 权重后约 3–5 ms/token）约 **4 – 9 s**。
- **热态单曲总耗时**：**~5 – 10 s**（首次冷启动加载合并 BF16 模型约 +2–4 s；超过 5 分钟双窗曲目约 10–20 s；命中 SQLite 缓存 `< 10 ms`）。
- **峰值显存**：纯 BF16 合并权重约 **1.4 GB**，推理激活与 KV-Cache 约 1–2 GB，总峰值 **~2.5 – 3.5 GB VRAM**（12 GB 显存极充裕；6 GB / 8 GB NVIDIA 显卡同样可稳定运行）。

### 3.3 为什么不将 SheetSage2 硬转 DirectML ONNX
1. **无长序列 FlashAttention 融合**：7,500 帧 × 16 头注意力矩阵在 DirectML 下显式物化单层即达 1.8 GB（FP16）/ 3.6 GB（FP32），速度慢且易触发 DX12 TDR；
2. **动态 KV-Cache 静态图复杂度极高**：DirectML 遇到变动长度会反复重编译 Compute Shader，需大改自回归解码图并在 C# 重写整套 `SheetSage2Tokenizer`、语法状态机与滑窗拼接；
3. **合规与分发**：权重为 `CC BY-NC 4.0`，由用户本机直接从官方 HuggingFace（或用户选择的镜像）拉取原版权重最合规。

---

## 4. 一键隔离安装与国内镜像链条（2026-12-19 实测验证）

### 4.1 为什么无需用户安装 Python 与 NVIDIA CUDA Toolkit
- **无需装 CUDA Toolkit / cuDNN**：PyTorch `torch==2.8.0+cu126` Windows wheel 内已打包 `cudart` / `cublas` / `cudnn` 运行库，仅依赖正常的 NVIDIA 显卡驱动；
- **无需装全局 Python**：使用单文件 Rust 工具 **`uv.exe`**（MIT / Apache-2.0），通过 `uv python install 3.11` 与 `uv venv` 在便携目录 `<EchoGarageData>\data\ChordEngine\` 内建立完全自包含的虚拟环境。

### 4.2 实测可用的四段国内镜像（直连无代理 200 OK）

| 阶段 | 资产 | 官方直连 | 国内镜像（2026-12-19 实测 200 OK） | 关键技术细节 |
| --- | --- | --- | --- | --- |
| 1 | `uv.exe` 引导器 | `https://pypi.org/simple/uv/` | 主：`https://pypi.tuna.tsinghua.edu.cn/simple/uv/`<br>备：`https://mirrors.aliyun.com/pypi/simple/uv/` | 解析 PEP 503 页面匹配 `uv-*-py3-none-win_amd64.whl`，作为标准 ZIP 解压其中的 `*.data/scripts/uv.exe`，**彻底规避 GitHub Releases 限流/不可达** |
| 2 | 独立 Python 3.11 | `uv` 默认 | `UV_PYTHON_INSTALL_MIRROR=https://registry.npmmirror.com/-/binary/python-build-standalone` | 自动落盘到 `data\ChordEngine\python\`（设 `UV_PYTHON_INSTALL_DIR` 保便携隔离） |
| 3 | PyTorch `cu126` + 依赖 | PyPI：`https://pypi.org/simple`<br>PyTorch：`https://download.pytorch.org/whl/cu126` | PyPI：`https://pypi.tuna.tsinghua.edu.cn/simple`<br>PyTorch 主：`https://mirror.nju.edu.cn/pytorch/whl/cu126`（含 `torch` & `torchaudio` `2.8.0+cu126` `cp311-win_amd64`）<br>PyTorch 备：`https://mirrors.aliyun.com/pytorch-wheels/cu126/`（find-links 模式） | 同时固定 `UV_CACHE_DIR` 到 `data\ChordEngine\tmp\uv-cache`，安装完成立即删除以释放 ~2.5 GB 临时缓存 |
| 4 | SheetSage2 + MERT-v2 权重 | `HF_ENDPOINT=https://huggingface.co` | `HF_ENDPOINT=https://hf-mirror.com` | 两个仓库均已验证 `gated=False` 匿名可拉；设置 `HF_HOME=data\ChordEngine\tmp\hf-cache`，合并 LoRA 转 BF16 `save_pretrained` 后清理 `hf-cache` |

> **实测注意点**：`hf-mirror.com` 对缺失合法 `User-Agent` 的 `HEAD` 请求可能返回 429，使用标准 `huggingface_hub` 客户端（或 `User-Agent: huggingface_hub/0.36.0`）`GET` 请求返回 `200 OK`。

---

## 5. 经典音名与罗马数字（关系大调记级）转换规格

### 5.1 33 种和弦品质标准化映射（`ChordSymbolParser` & `ChordClassicFormatter`）

SheetSage2 `chord_spelling_sheetsage2.py` 输出的 Harte 格式和弦（如 `F:maj7`、`G:maj/3`、`F#:hdim7`、`C:sus4(b7)`、`D:min(9)`）映射规则：

| Harte 品质 | 完整模式经典后缀 | 精简模式经典后缀 | 示例（根音 C） |
| --- | --- | --- | --- |
| `maj` | （空） | （空） | `C` |
| `min` | `m` | `m` | `Cm` |
| `7` / `maj7` / `min7` / `minmaj7` | `7` / `maj7` / `m7` / `m(maj7)` | 同左 | `C7` / `Cmaj7` / `Cm7` |
| `hdim7` / `dim7` / `dim` / `aug` | `m7♭5` / `dim7` / `dim` / `aug` | 同左 | `Cm7♭5` / `Cdim7` |
| `sus4` / `sus2` / `sus4(b7)` / `sus4(b7,9)` | `sus4` / `sus2` / `7sus4` / `9sus4` | `sus4` / `sus2` / `7sus4` / `7sus4` | `C7sus4` |
| `maj6` / `min6` / `maj6(9)` / `min6(9)` | `6` / `m6` / `6/9` / `m6/9` | `6` / `m6` / `6` / `m6` | `C6` |
| `maj(9)` / `min(9)` | `add9` / `madd9` | （空） / `m` | `Cadd9` → `C` |
| `9` / `maj9` / `min9` | `9` / `maj9` / `m9` | `7` / `maj7` / `m7` | `Cmaj9` → `Cmaj7` |
| `7(b9)` / `7(#9)` / `11` / `13` / `maj13` / `min11` / `min13` | `7♭9` / `7#9` / `11` / `13` / `maj13` / `m11` / `m13` | `7` / `7` / `7` / `7` / `maj7` / `m7` / `m7` | `C13` → `C7` |
| 斜杠低音 `/<interval>` | `/<低音音名>`（按局部调性拼写） | 保留斜杠低音 | `G:maj/3` → `G/B`；`F:maj/2` → `F/G` |
| `N` / `X` | `N.C.`（或 `—`） | `N.C.` | 无和弦段落 |

### 5.2 关系大调罗马数字转换规则（`ChordRomanNumeralFormatter`）

1. **计算关系大调主音**：将局部调性 `(KeyRootPc, Mode)` 按 `MODE_STARTS = {major:0, dorian:2, phrygian:4, lydian:5, mixolydian:7, minor:9, locrian:11}` 映射为 `RelativeMajorPc = (KeyRootPc - ModeStart + 12) % 12`。
2. **根音与低音均转相对半音差**：
   - 根音差 $\Delta_r = (\text{RootPc} - \text{RelativeMajorPc} + 12) \bmod 12$；
   - 若存在斜杠低音（Harte 相对根音音程转为绝对音级 `BassPc`），同步求 $\Delta_b = (\text{BassPc} - \text{RelativeMajorPc} + 12) \bmod 12$，并将低音级数以斜杠拼接（例如 `V/VII`、`IV/V`、`I/III`、`VIm/V`、`III7/#V`）。
3. **半音级数与品质结合（示例：C 大调 / A 小调关系大调）**：

| 经典和弦 | 日系 / ChordTube 风格（默认） | 欧美学院风格（可选） | 典型乐理语境 |
| --- | --- | --- | --- |
| `Fmaj7` | `IVmaj7` | `IVmaj7` | 王道/丸之内起始 |
| `G/B` | `V/VII` | `V/vii` | 属和弦第一转位 |
| `Em7` | `IIIm7` | `iii7` | 中音七和弦 |
| `Am7` | `VIm7` | `vi7` | 关系小调主和弦 |
| `F/G` | `IV/V` | `IV/V` | 流行乐经典属挂留替代 |
| `E7/G#` | `III7/#V` | `III7/#v` | 指向 VIm 的副属转位 |
| `F#m7♭5` | `#IVm7♭5` | `#ivø7` | 上行经过半减七 |
| `G#dim7` | `#Vdim7` | `#v°7` | V→VIm 半音经过减七 |
| `Fm` / `B♭` / `A♭` | `IVm` / `♭VII` / `♭VI` | `iv` / `♭VII` / `♭VI` | 同主音小调借用 |

---

## 6. 参考资料

- Junyan Jiang et al., *"SheetSage2: Coherent Lead-Sheet Transcription with Synthetic Supervision"*, arXiv:2610.05336 (2026), HuggingFace: <https://huggingface.co/m-a-p/SheetSage2>
- MERT-v2-FullSong (YuE2 family): <https://huggingface.co/m-a-p/MERT-v2-FullSong>
- Muhammad Waseem Akram et al., *"ChordFormer: A Conformer-Based Architecture for Large-Vocabulary Audio Chord Recognition"*, IEEE TASLP Vol. 34, pp. 581–595 (2026), arXiv:2502.11840
- Nghia Phan et al., *"Enhancing Automatic Chord Recognition via Pseudo-Labeling and Knowledge Distillation"* (ChordMini), arXiv:2602.19778 (2026)
- Junyan Jiang et al., *"Large-Vocabulary Chord Transcription via Chord Structure Decomposition"*, ISMIR 2019: <https://github.com/music-x-lab/ISMIR2019-Large-Vocabulary-Chord-Recognition>
- Astral `uv` Python package & standalone Python manager (MIT / Apache-2.0): <https://docs.astral.sh/uv/>
- `anime-song/SheetSage2-Refined` (MIT code, CC BY-NC 4.0 weights): <https://github.com/anime-song/SheetSage2-Refined> / <https://huggingface.co/anime-song/SheetSage2-Refined>
- `anime-song/Tsumugi-Chords` (MIT code, CC BY-NC 4.0 weights): <https://github.com/anime-song/Tsumugi-Chords> / <https://huggingface.co/anime-song/Tsumugi-Chords>

---

## 7. 2026-12-20 增补：`Tsumugi-Chords + SheetSage2-Refined` 无解码器 62 品质管线

### 7.1 原版 `SheetSage2` 词表上限核查
直接核对 `m-a-p/SheetSage2` 的 `tokenization_sheetsage2.py` 证实：原版 `chord_full` 实际仅支持 15 种基础品质，且仅 5 种品质（`maj / min / maj7 / min7 / 7`）含斜杠低音 token，`aug` 不支持 `/bass` 转位，也缺少 `aug7 / augM7 / 7♭5 / 9 / 11 / 13` 等变化延伸音，导致日系流行中常见的 Blackadder 增三斜杠和弦（例如 `Daug/E`、`Eaug/F#`）在语法掩码下被迫退化为 `Em7♭5` 等近似和弦。

### 7.2 路线 B 共享编码器 + 62 品质架构要点
- **共享 MERT-v2 编码器（单次前向，24 kHz 单声道）**：加载 `anime-song/SheetSage2-Refined` 的 `sheetsage2/model.safetensors`（安装时裁除 `decoder.*` 并将非前端 `encoder.*` 转为 BF16，保留 `encoder.frontend.*` 为 FP32，盘占由 ~2.71 GB 缩至 ~1.18 GB）；一次前向同时供 `beat-v7u`（节拍 / 强拍 / 逐小节拍号，中位拍点误差 2.2 ms）、`melody-m4` + `chord-detail-c3` + `key-k10`（12 主音 × 9 调式，新增 `harmonic_minor` 与 `phrygian_dominant`）与 `section-s3`（曲式段落对齐）复用。
- **`Tsumugi-Chords` 细粒度识别（25.6 kHz 立体声）**：16.9M 参数立体声 HCQT 音符骨干 + 和弦读取头 + `numba` 半马尔可夫解码器（权重仅 ~68 MB），以 `beat-v7u` 节拍/强拍与 `key-k10` 调性作为条件特征，输出 62 种品质 × 12 根音 × 任意独立斜杠低音。
- **性能与精度**：RTX 3060 12 GB 单首 4 分钟曲目总耗时由 ~28 s 降至 **~4 s**（6–7× 提速）；公开 95 首基准（以日系流行 / 动画歌曲为主）：Root `82.1% → 90.1%`、Tetrads `67.8% → 82.2%`、含延伸音音级 `58.6% → 74.5%`、斜杠低音精确命中 `36.6% → 63.5%`。
- **工程避坑记录**：
  1. Windows 下 `soundfile` 不支持 M4A/AAC/APE/CUE：由 C# 侧 `AudioReaderFactory` 解码重采样为 25.6 kHz 立体声 float32 PCM 直接传给 Worker；
  2. `tsumugi_chords/semi_crf.py` 依赖 `@numba.njit(cache=True)` 且 `extended_beats` 假设 `len(beats) >= 2`：需将 `NUMBA_CACHE_DIR` 固定至 `data\ChordEngine\.numba-cache` 保持便携隔离，并在极短/无鼓点音轨少于 2 拍时为解码器提供 120 BPM 兜底网格；
  3. 仅在 `torch.cuda.is_bf16_supported()` 为真（Ampere+）时对共享编码器启用 BF16 权重，确保旧显卡安全回落 FP32；
  4. 国内网络直连 `raw.githubusercontent.com` 易超时，而 `api.github.com/repos/.../zipball/main`（附 `User-Agent`）与 `codeload.github.com` 归档下载无需本机安装 `git.exe` 即可直接解压纯 Python 包至 `.venv\Lib\site-packages\`；
  5. `beat-v7u` 拍点天然具备高精度节拍与折返消歧能力，可直接经 `BeatThisPostProcessor.EstimateGlobalBpmFromBeatTimes` 自动补全无 BPM 曲目的本地 `track_bpm_cache`（零文件改写）。
