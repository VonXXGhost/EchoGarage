# ADR-035：流派字典（设置项、优先候选与快速收录）

- 状态：Accepted（owner 2026-12-10 批准）
- 日期：2026-12-09（2026-12-10 批准）
- 关联：ADR-003（文件是唯一真相）、ADR-006（设置与媒体库分离）、ADR-019（标签编辑页）、
  ADR-025（标签规范化规则与候选值）、AGENTS.md §5 / §7
- 影响范围：`EchoGarage.Core` 领域模型与纯逻辑、`EchoGarage.Infrastructure` 设置持久化与标签读写、
  `EchoGarage.App` 设置页与标签属性窗口、单元测试；不新增第三方依赖，不修改 SQLite schema

## 1. 背景

标签编辑页目前对流派（Genre）字段提供媒体库候选值：从其它歌曲读到的流派按频率列出，用户输入时
前缀匹配优先、包含匹配其次。实际使用中仍有两个问题：

1. 用户对流派命名有自己的习惯（例如固定写 `Hardcore`、`Future Bass`、`dnb`）。媒体库里只要有一首歌
   写成别的形式，候选就会混入杂乱值；用户希望有一份**自己的流派字典**，编辑时优先推荐字典内容，
   媒体库候选只作为补充。
2. 新流派通常是在编辑某首歌时临时想到的。若每次都要先去设置页手动录入，流程割裂；用户希望在流派
   栏旁有一个**只显示图标的按钮**，一点就把当前流派收录进字典。

另外，一首歌可能同时属于多个流派。用户要求统一用**半角逗号 + 空格**分隔（`Hardcore, Future Bass, dnb`），
解析（读入、候选、收录）与填充（显示、写回）都遵循这一规则。字典里的英文流派默认首字母大写
（`Hardcore`、`Future Bass`），但**不强制**：用户可以把习惯小写的流派（`dnb`）保留为小写，程序不得
在保存或加载时自动改写已有条目的大小写。

## 2. 决策

### 2.1 存储：设置项而不是数据库表

在 `AppSettings` 中新增：

```csharp
// 流派字典（ADR-035）：用户自定义的流派候选，按用户写法原样保存。
public List<string> GenreDictionary { get; set; } = [];
```

- 放在 `settings.json`，随配置导出 / 导入；不写入 `library.db`，不新增 SQLite schema 版本。
- 理由：字典是**用户配置**而非媒体库事实，符合 ADR-006。条目数量很小（上限 500），无需索引与查询。
- `JsonSettingsService.Normalize` 统一清洗：去首尾空白、折叠内部连续空白、忽略大小写去重、
  限制单条 80 字符与总数 500；**保留用户输入的大小写**。

### 2.2 文本规则：`TagGenreText`（Core）

新增 `src/EchoGarage.Core/Models/TagGenreText.cs`，纯函数、无 WPF / TagLib 依赖：

- `Separator = ", "`；`MaxEntryLength = 80`；`MaxEntries = 500`；
- `Split(string?)`：按 `,`、`;`、`，` 拆分并 trim，丢掉空段；
- `SplitMany(IEnumerable<string?>?)`：把多首歌曲 / 多条候选的流派串展开为一个列表；
- `Join(IEnumerable<string?>?)`：清洗后用 `", "` 连接，按忽略大小写去重；
- `DefaultCase(string?)`：每个英文单词首字母大写，其余字符保持原样；
- `NormalizeEntry` / `NormalizeEntries`：清洗与上限；
- `TryGetTokenAt(text, caret, out GenreToken)`：取光标所在的逗号分段（光标恰好停在逗号上算前一段，
  停在逗号后的空格算下一段）；
- `ReplaceToken(text, caret, value, out newCaret)`：只替换光标所在分段，保留同一输入框里的其它流派，
  统一分隔符；若替换值与已有流派重复（忽略大小写），复用已有项并把光标放到它后面。

`DefaultCase` 只用于“快速加入字典”，已有字典条目与手动输入不会被强制改写——这是“不强制”的实现边界。

### 2.3 候选优先级：字典优先于媒体库

扩展 `TagSuggestionMatcher`：

```csharp
public static IReadOnlyList<string> MatchWithPriority(
    IReadOnlyList<string> primary,
    IReadOnlyList<string> secondary,
    string? input,
    int limit = DefaultLimit)
```

顺序固定为：`primary` 前缀命中 → `primary` 包含命中 → `secondary` 前缀命中 → `secondary` 包含命中；
跨列表忽略大小写去重；`Match` 保留为 `MatchWithPriority(candidates, [], input, limit)` 的兼容入口。

标签属性窗口中：

- 流派字段先 `TryGetTokenAt` 取当前 token，再以 `GenreDictionary` 为 primary、媒体库流派
  （`SplitMany` 展开，兼容旧的分号 / 逗号混写）为 secondary 调用 `MatchWithPriority`；
- 接受候选时用 `ReplaceToken` 只替换当前 token，`dnb, Fut` → `dnb, Future Bass` 不会冲掉前面的值；
- 其它字段仍走原 `Match` 与整值替换；
- 流派候选不依赖 `ITagSuggestionService`：即使媒体库候选不可用，字典仍然生效。

### 2.4 标签读写：多流派统一为逗号 + 空格

`TagLibTagService`：

- 读取：`var genre = TagGenreText.Join(tag?.Genres);`（替代 `tag?.JoinedGenres`）；
- 写回：`tag.Genres = TagGenreText.Split(edit.Genre).ToArray();`（替代按 `;` 拆分）。

这样文件里的多流派在编辑框中显示为 `Hardcore, Future Bass`，保存后仍写为多个流派值；旧的 `;` 数据
在读取时会被拆开并以逗号形式显示。其它多值字段（艺术家、专辑艺术家、作曲家）保持原有分号语义不变。

### 2.5 设置页 UI

在“设置 → 标签与转换 → 标签规范化”之前新增“流派字典”区块（同页、`SectionLabel + Border` 结构，沿用
设置搜索的分组规则）：

- 列表：只渲染当前页（每页 10 条），每行一个可编辑文本框 + 删除按钮；
- 顶部搜索框按名称筛选（忽略大小写），排序可选“添加顺序 / 名称 A–Z / 名称 Z–A”；
- 底部分页“上一页 / 下一页”与“第 x / y 页”；新增条目后自动清空筛选、切回添加顺序并跳到末页，
  避免新条目落在当前筛选或其它排序页之外；
- 底部输入框 + “添加”按钮，支持一次输入多个（按逗号拆分）；
- 空状态提示、条目计数、重复 / 上限错误提示；
- 行内编辑使用 400ms 防抖保存，新增 / 删除立即保存；条目大小写按用户输入原样保存。

### 2.6 标签属性窗口的快速收录

- 流派行在输入框与多值下拉按钮之间增加一个 24×24 的图标按钮，只显示图标（书本 + 加号），
  样式复用 `ValuePickerButton`，颜色跟随主题前景令牌；
- 点击后取当前输入框中的流派（多值占位 `<多值>` 时取所有选中文件的流派之和），
  逐条 `NormalizeEntry` + `DefaultCase`，忽略大小写去重后追加到 `AppSettings.GenreDictionary`，
  立即 `SaveAsync`；
- 下方状态文本显示“已加入流派字典：……（共 N 条）”，4 秒后自动隐藏；失败时显示错误；
- 未注入 `ISettingsService`（诊断 / 单测场景）时按钮禁用，不影响窗口其它功能。

## 3. 理由

- 字典属于用户偏好，放设置里可随配置迁移，也避免为一个小列表引入数据库表与迁移。
- 只把字典用于**输入辅助**，不自动改写任何文件的流派标签，符合 ADR-003“文件是唯一真相”。
- 只替换光标所在 token，解决多流派输入时“选一个候选冲掉整串”的体验问题。
- 快速收录默认首字母大写降低手动整理成本，同时保留设置页编辑入口，满足“不强制”的要求。

## 4. 后果

- 流派字段的显示与写回从“分号连接”变为“逗号 + 空格”，同一文件重新扫描后显示形式会变化；
  数据库中的 `Genre` 缓存值随之更新（下一次扫描 / 标签写入后）。
- 字典上限 500 条、单条 80 字符；超出部分在保存时被截断，设置页会提示。
- 字典条目不会自动应用给现有歌曲，也不会批量改写文件；用户仍需在标签编辑页确认保存。
- 媒体库候选查询逻辑不变，字典为空时行为与之前一致（除流派分隔符显示形式外）。

## 5. 备选方案

- **数据库表 + 仓储**：查询更快，但字典是配置而非媒体库事实，且需要 schema 迁移与导出逻辑，否决。
- **保存时自动 Title Case 全部字典条目**：实现简单，但会让用户无法保留 `dnb` 等小写习惯，违背需求。
- **自动把字典值套用到所有匹配歌曲**：会静默改写文件标签，违背“文件是唯一真相”，否决。
- **每个字段各配一份字典**：当前只有流派有明确需求，通用化会增加设置页复杂度，暂不采用。

## 6. 测试

- `TagGenreTextTests`：逗号 / 分号 / 全角逗号拆分、`", "` 拼接与去重、默认大小写、清洗与上限、
  光标 token 定位、只替换当前 token、旧分隔符归一化、重复值光标定位。
- `TagSuggestionMatcherTests`：字典候选整体排在媒体库候选之前、primary 包含命中仍优先于 secondary
  前缀命中、跨列表去重、limit。
- `SettingsTests`：`GenreDictionary` 保存 / 重新加载后保持顺序与大小写，并完成清洗与去重。
- 全量测试：1203 通过、1 跳过（缺真实响度样本）、0 失败。

## 7. 实现状态

已在工作区实现，Debug / Release 构建通过；全量测试 1203 通过、1 跳过、0 失败。已在发布版上手动验证：
设置页添加 / 删除条目并持久化、标签页流派候选按“字典优先”展示、多流派只替换光标所在 token、
图标按钮快速收录并写入 `settings.json`。发布版位于 `artifacts/publish/win-x64`（未打包）。
已由 owner 于 2026-12-10 批准并移入 `docs/adr/`，同步更新 `docs/adr/ADR-index.md`。
