# ADR-034 增补提案：规则半速 / 倍速段落计入主 BPM 与 100–200 BPM 主速优选

- 状态：Proposed（待 owner 批准后并入 `docs/adr/ADR-034-bpm-measurement-and-caching.md` §10 并更新 `docs/adr/ADR-index.md`）
- 日期：2026-12-01（2026-12-02 增补倍速归属与 `100–200 BPM` 优选区间）
- 关联：
  - [ADR-034](../adr/ADR-034-bpm-measurement-and-caching.md)（特别是 §10 的 2026-11-26 与 2026-11-30 分段 BPM 规则）

---

## 1. 背景

现代流行、日系流行（J-Pop）、电子与摇滚曲目普遍在主歌、过门或副歌间使用**半速 / 倍速律动切换（Half-Time / Double-Time Feel）**——例如 `186.0 BPM` 与 `93.0 BPM`、`140.0 BPM` 与 `70.0 BPM` 交替出现，本质上踩在同一节拍网格上。

按照 ADR-034 §10 现有规则（`仅 1 段视为恒速；2–10 段展示完整明细；> 10 段隐藏明细`），只要节拍模型在不同乐段分别输出半频与全频拍点，分段器就会将恒速曲目误判为多段变速（例如 `5段变速`），且仅凭时长谁更长选主速时，常会把 `93 BPM` 选为主速而忽略日系/现代流行音乐主要集中在 `100–200 BPM` 的听感习惯。

---

## 2. 决策变更点

### 2.1 规则半速与规则倍速的统一定义（`BpmFormatter`）

- 仅针对**非渐变（恒定）段落**判断；渐变段落（`IsGradual == true`）不视为规则半速或倍速。
- **规则半速（`IsRegularHalfTime`）**：将段落 BPM 翻倍（`2 × segmentBpm`）后，若与主 BPM 的绝对差 `< 3.0 BPM` 或相对差 `< 3%`（与同速合并容差 `AreTemposSimilar` 一致），判定为主 BPM 的规则半速。
- **规则倍速（`IsRegularDoubleTime`）**：与 `IsRegularHalfTime` 严格对称（即 `IsRegularHalfTime(primaryBpm, segmentBpm)`）。
- **`FormatRelativeTempoRelation`**：统一复用 `IsRegularHalfTime` / `IsRegularDoubleTime`，确保详情徽标与变速判定完全同口径。

### 2.2 主 BPM 家族选取与 `100–200 BPM` 优选裁决（`TempoSegmentAnalyzer`）

1. **倍频/半频家族聚合**：将所有恒定段落按同速容差聚类为速度组；每个速度组汇总自身与所有规则半速/倍速伙伴组的得分（时长 × 置信度权重），选出总得分最高的主速家族（若单段渐变段落得分胜过全部恒速家族，则仍以该渐变段为主且不归属半速/倍速）。
2. **家族内主 BPM 裁决（`100–200 BPM` 优先）**：
   - 在胜出家族内部，先找出累计时长最长的速度组 `longest`。
   - 若 `longest` 已落在 `100–200 BPM` 区间（`PreferredMainBpmMin = 100.0`、`PreferredMainBpmMax = 200.0`），直接取 `longest` 为主 BPM。
   - 若 `longest` 不在 `100–200 BPM` 区间，检查家族中是否存在落在 `100–200 BPM` 区间的半速/倍速伙伴 `partner`：
     - **当 `longest` 时长未超过 `partner` 时长一倍以上（即 `longestDuration <= 2 × partnerDuration`）**：优先取 `100–200 BPM` 区间内的 `partner` 为主 BPM（例如 `93 BPM` 占 90s、`186 BPM` 占 50s 时，主 BPM 取 `186.0`，`93.0` 标为半速；`220 BPM` 占 70s、`110 BPM` 占 50s 时，主 BPM 取 `110.0`，`220.0` 标为倍速）。
     - **当 `longest` 时长超过 `partner` 时长一倍以上（`> 2×`）**：仍以时长明显占优的 `longest` 为主 BPM，伙伴段标为规则半速或规则倍速。
3. **主 BPM 与置信度对齐（`BeatThisPostProcessor`）**：当存在规则半速/倍速段落且家族裁决出的主 BPM 与原始全局 KDE 峰值不同时，整体主 BPM 对齐为家族主 BPM，并将规则半速与规则倍速拍点一并计入全局置信度的有效内点。
4. **有效变速段落计数（`DetectedSegmentCount`）**：
   - 将主 BPM 及其规则半速、规则倍速恒定段落视作同一主速等价类，相邻同等价类段落合并计数：
     - 仅含主 BPM 与规则半速/倍速（含频繁交替）：`DetectedSegmentCount = 1`，`IsVariableTempo = false`；
     - 同时存在真实变速与规则半速/倍速（如 `140 → 70(半速) → 140 → 165` 或 `70 → 140(倍速) → 70 → 105`）：同家族连续段合并计为 1 段，`DetectedSegmentCount = 2`，`IsVariableTempo = true`。
   - `TooManyTempoChanges` 上限保护仍基于 `DetectedSegmentCount > 10`（`MaxDisplaySegments`）；物理明细渲染上限为 `MaxDisplayDetailSegments = 30`。

### 2.3 数据模型、缓存持久化与 UI 展示

- **`BpmSegment` 扩展**：新增可选布尔属性 `IsHalfTime` 与 `IsDoubleTime`（派生 `[JsonIgnore] bool IsOctaveVariant => IsHalfTime || IsDoubleTime`），随现有 `SegmentsJson` 持久化，**无需 SQLite schema 升级**（保持 `PRAGMA user_version = 6`）。旧缓存反序列化默认均为 `false`，向后兼容；旧缓存不自动重测，重新点击「BPM 测量」即可刷新。
- **缓存与解析（`SqliteBpmCache` / `BpmResolver`）**：只要 `DetectedSegmentCount <= MaxDisplaySegments` 且物理段落明细在 `2..MaxDisplayDetailSegments` 内，即使 `IsVariableTempo == false`（恒速但含半速/倍速明细）也持久化并返回 `Segments`。
- **UI 呈现**：
  - 「正在播放」标签卡片仅在 `IsVariableTempoSuspected == true` 时显示变速角标，段数取 `DetectedSegmentCount`（恒速含半速/倍速不显示 `N段变速` 角标）。
  - BPM 详情浮层与悬停提示保留完整时间轴色条与明细列表，规则半速/倍速行分别显示「半速」/「倍速」徽标及说明提示；表头按需展示 `恒速 · 含 N 段半速 / M 段倍速` 或 `共 K 段 · 另含 …`。

---

## 3. 验证结果

- `BpmCoreTests`：覆盖纯半速（`140 ↔ 70`）、纯倍速（`70 ↔ 140` 超过一倍时长）、`93/186` 与 `220/110` 在时长未超一倍时的 `100–200 BPM` 优选、半速/倍速混合真实变速计数、12 段高频交替不触发变速过多、非规则慢段（`140 → 62 → 140`）仍判变速、`BpmFormatter` 对称判定与 `BpmResolver` 恒速明细保留。
- `BpmInfrastructureTests`：覆盖 SQLite `IsHalfTime` / `IsDoubleTime` 恒速明细往返持久化与 `beat_this_small0.onnx` 端到端测试（全部采用合成测试信号与 dummy 路径）。
