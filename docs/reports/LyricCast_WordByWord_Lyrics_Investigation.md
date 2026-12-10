# LyricCast：BetterLyrics 逐字歌词数据获取机制调查报告

- 日期：2026-12-08
- 宿主源码版本：`BetterLyrics` 仓库 `v1.3.563.0`（commit `87028ff2f4cf112ed455d9c240ab39c02b0a5a9d`）
- 已安装宿主：`37412.BetterLyrics 1.3.563.0`
- 本阶段只调查，**未修改任何业务代码**，未实现前端动画

> 证据标注：**【源码】**=阅读宿主/插件源码确认；**【实测】**=在本机真实宿主上运行并取得输出；**【推断】**=基于源码的合理推断；**【未验证】**=本机未执行。

---

## 1. BetterLyrics 原始歌词数据结构

### 1.1 承载对象

原始歌词统一放在 `LyricsCacheItem.Raw`（字符串），不保存为磁盘上的 `.lrc/.yrc` 文件。

```
BetterLyrics.Core/Models/Entities/LyricsCacheItem.cs
  public string? Raw { get; set; }            // 原始歌词文本（LRC/增强LRC/QRC/KRC/TTML）
  public string? Translation { get; set; }    // 翻译原文（也可能合并进 Raw）
  public string? Transliteration { get; set; }// 音译原文（也可能合并进 Raw）
  public LyricsProvider Provider { get; set; }// 来源：QQ / Kugou / Netease / 本地文件 / 插件 / AppleMusic…
  public double? Duration { get; set; }
  public string? Title / Artist / Album
  public string Reference { get; set; }        // 来源链接（如 https://y.qq.com/n/ryqq/songDetail/...）
  public int MatchPercentage { get; set; }
```

- `Provider` 不同的来源**共用同一个 `Raw` 字符串字段**，格式由内容决定，不按来源分模型；解析时用 `StringExtensions.DetectFormat()` 判定格式。
- 支持的格式（`LyricsFormat`）：`Lrc`（含增强 LRC）、`Ttml`、`Qrc`、`Krc`；`Eslrc` 只用于文件保存/Provider 映射，解析时走 LRC 分支。
- **不支持 YRC**：全仓库未出现 YRC 解析/检测分支。

### 1.2 原始数据是否保留

**【源码】**`LyricsContentParser` 只读取 `Raw` 生成 `LyricsData`，**不修改也不清空** `Raw`；`LyricsCacheService.SaveLyricsAsync` 会把 `Raw` 写入 LiteDB。

**【实测】**本机缓存库存在且保留原始文本：

```
文件：%LOCALAPPDATA%\Packages\37412.BetterLyrics_rd1g0rsrrtxw8\LocalCache\lyrics\lyrics-cache.litedb
大小：12,222,464 字节
扫描结果：'[00:' × 17068，'[ti:' × 1250，'[offset:' × 1231，QRC 行格式 '[数字,数字]' × 47219
```

SUPERPOWER 的缓存条目（LiteDB 原始字节中的可见内容）：

```
CacheKey  6B54915E797DED19ACD9E1ADC6D1AA52D2344C35E741B4ED9F57F79964BE1AB8
Provider  QQ
Raw       [ti:SUPERPOWER]
          [ar:Kiss of Life]
          [al:VALORANT Sounds Vol. 1]
          [offset:0]
          [0,928]SUPERPOWER - (0,232)Kiss (232,232)of (465,232)Life(697,232)
          [929,2554]词(929,232)：(1162,232)Cal (1394,232)Scruby/(1626,232)Dabin/…
Reference https://y.qq.com/n/ryqq/songDetail/002B2jUR42LxI5
```

即：**原始歌词文本被保留**，且这首歌的原始格式是 **QRC**（`[行开始,行时长]词(词偏移,词时长)`）。

### 1.3 公开获取路径

**【源码】**`IGsmtcService` 暴露了搜索缓存对象：

```csharp
LyricsData? CurrentLyricsData { get; }              // 已解析结果
LyricsCacheItem? CurrentLyricsSearchResult { get; } // 原始数据 + 来源信息
```

插件侧唯一入口（不使用宿主内部服务重建解析器）：

```csharp
var svc = Ioc.Default.GetService(typeof(IGsmtcService)) as IGsmtcService;
var raw       = svc?.CurrentLyricsSearchResult?.Raw;
var provider  = svc?.CurrentLyricsSearchResult?.Provider;
var reference = svc?.CurrentLyricsSearchResult?.Reference;
```

注意：
- `CurrentLyricsSearchResult` 可能为 `null`（加载中/未找到）；
- 它是可变 `ObservableObject`，`Raw` 在搜索阶段写入；读取时只取字符串引用，不要长期持有对象；
- `Raw` 也可能是加密/私有格式（尤其 KRC 来源），**不建议 LyricCast 自己再解析**（本阶段约束也明确不允许）。

**【未验证】**通过插件代码实际读取 `CurrentLyricsSearchResult.Raw`（本轮只验证了它能从源码路径到达，未在真实插件里调用）。

---

## 2. `LyricsData` 与 `LyricsLine` 完整结构

### 2.1 `LyricsData`

```csharp
public class LyricsData
{
    public List<LyricsLine> LyricsLines { get; set; } = [];
    public LanguageTag? LanguageTag { get; set; }        // 按原文自动检测（NLanguageTag 类型）
    public LyricsProvider? Provider { get; set; }
    public bool HasProvider => Provider != null;
    public bool IsProviderSameAsOriginal { get; set; }
    public LyricsTrackType TrackType { get; set; }       // Original / Translation / Transliteration
    public string WrappedPrimaryText { get; }            // 计算属性：所有行原文用换行拼接
    public bool IsWordByWord { get; }                    // 计算属性：任意一行 IsPrimaryHasRealSyllableInfo
}
```

### 2.2 `LyricsLine : BaseLyrics`

```csharp
public class BaseLyrics
{
    public int StartMs { get; set; }          // 毫秒，绝对时间（相对歌曲开头）
    public int? EndMs { get; set; }           // 毫秒，可为 null（解析后会被补全）
    public int DurationMs { get; }            // Math.Max((EndMs ?? 0) - StartMs, 0)
    public string Text { get; set; } = "";
    public int Length { get; }                // Text.Length
    public int StartIndex { get; set; }       // 在整行文本中的字符起始下标
    public int EndIndex { get; }              // StartIndex + Length - 1
}

public class LyricsLine : BaseLyrics
{
    public new int StartIndex = 0;            // 注意：这是 public 字段，不是属性
    public List<BaseLyrics> PrimarySyllables { get; set; } = [];   // 原文逐字/逐词
    public List<BaseLyrics> SecondarySyllables { get; set; } = []; // 翻译逐字（全仓库未赋值）
    public List<BaseLyrics> TertiarySyllables { get; set; } = [];  // 音译逐字（全仓库未赋值）
    public List<BaseLyrics> PrimaryChars { get; }                  // 派生：逐字符（通常为空，见下）
    public List<BaseLyrics> SecondaryChars { get; private set; } = [];
    public List<BaseLyrics> TertiaryChars { get; private set; } = [];
    public string PrimaryText { get; set; } = "";
    public string SecondaryText { get; set; } = "";
    public string TertiaryText { get; set; } = "";
    public new string Text => PrimaryText;
    public bool IsPrimaryHasRealSyllableInfo { get; set; } = false; // 是否“真实”逐字
    public string AgentId { get; set; } = "";                       // TTML 演唱者/角色
}
```

要点：

- `PrimaryChars` 在构造函数里根据 `PrimarySyllables` 生成，但所有解析器都是“先 new `LyricsLine`，再赋值 `PrimarySyllables`”，因此 **`PrimaryChars` 实际通常为空**，且全仓库无外部使用。
- `SecondarySyllables` / `TertiarySyllables` 只有声明，**全仓库没有任何赋值点**（已用全局搜索确认），因此翻译/音译没有逐字时间。
- `LyricsLine.StartIndex` 是字段，若直接用 `System.Text.Json` 序列化会被默认忽略（见第 7 节）。

---

## 3. 逐字歌词的具体模型及字段

逐字数据统一使用 `BaseLyrics`（与行共用同一类型）：

| 字段 | 类型 | 含义 |
|---|---|---|
| `StartMs` | `int` | 该字/词的起始时间，毫秒 |
| `EndMs` | `int?` | 该字/词的结束时间，毫秒 |
| `DurationMs` | `int`（计算） | `EndMs - StartMs`，负数归零 |
| `Text` | `string` | 字/词文本（可能包含标点、空格） |
| `StartIndex` | `int` | 在整行 `PrimaryText` 中的字符起始下标 |
| `EndIndex` | `int`（计算） | `StartIndex + Text.Length - 1` |

`LyricsLine.PrimarySyllables` 即逐字列表；`LyricsData.IsWordByWord` 与 `LyricsLine.IsPrimaryHasRealSyllableInfo` 用于区分“真实逐字”与“按行时间平均推算”。

> 底层 QRC/KRC 解析由 NuGet 包 `Lyricify.Lyrics` 完成（`QrcParser.Parse` / `KrcParser.Parse`），BetterLyrics 只读取 `SyllableLineInfo.Syllables[i].StartTime/EndTime/Text`。

---

## 4. 逐字时间戳的单位和含义

- **单位：毫秒（int）**。来源均为毫秒后直接赋值，未做秒→毫秒换算：
  - QRC/KRC：`StartMs = syllable.StartTime`、`EndMs = syllable.EndTime`；
  - TTML：`StartMs = (int)word.StartTime`（解析器输出 `uint` 毫秒）；
  - LRC：`min * 60_000 + sec * 1000 + ms`（ms 补齐 3 位）。
- **基准：歌曲开头（绝对时间）**，不是相对行首。QRC 原文中的 `(0,232)` 是“相对行首的偏移/时长”，但 `QrcParser` 已换算成绝对毫秒。
- **开始/结束：两者都有**。模型中 `EndMs` 可空；`LyricsContentParser.EnsureSyllables()` 会在交付前补全：
  - 非最后一个音节：`EndMs = 下一音节.StartMs`；
  - 最后一个音节：`min(StartMs + 1000, 下一行.StartMs)`；
  - 只有行时间的歌词：按字符数平均分配，生成推定音节（但 `IsPrimaryHasRealSyllableInfo` 仍为 `false`）。
- 行级 `EndMs` 由 `EnsureEndMs()` 补全（最后一行用歌曲总时长）。

---

## 5. 是否可以直接通过 `CurrentLyricsData` 获取

**可以，但只有“原文”的逐字数据。**

| 数据 | 是否可得 | 说明 |
|---|---|---|
| 原文逐字（真实） | ✅ | QRC/KRC/TTML(word)/增强 LRC 会置 `IsPrimaryHasRealSyllableInfo=true` |
| 原文逐字（推定） | ⚠️ | 普通 LRC 会生成平均音节，但 flag=false，客户端应视为“无逐字” |
| 翻译逐字 | ❌ | `SecondarySyllables` 从未赋值；只有 `SecondaryText` 整行文本 |
| 音译逐字 | ❌ | 同上；只有 `TertiaryText` |
| 行开始/结束 | ✅ | `StartMs` / `EndMs` |
| 背景和声/角色 | ✅ 行级 | TTML 背景行作为独立 `LyricsLine`，带 `AgentId` |

### 逐字缺失的情形（源码确认）

1. **普通 LRC**（只有 `[mm:ss.xx]`）：无真实逐字，只有平均推算；
2. **TTML 行级时间**（`itunes:timing="Line"`）：无 word span，`IsPrimaryHasRealSyllableInfo=false`；
3. **增强 LRC 边界情况**：一行只有 1 个 `<mm:ss.xx>` 片段时，会走“普通 LRC”分支，`<...>` 标记甚至可能残留在 `PrimaryText` 中（未做专门处理）；
4. **翻译/音译轨道**：无论原始来源是否有逐字，合并到原文时只复制整行文本；
5. **加载/未找到占位符**：单行伪歌词（加载占位符甚至 `IsPrimaryHasRealSyllableInfo=true`，但状态是 `Loading`，不含真实歌曲逐字）。

---

## 6. 数据流与关键代码位置

```
歌词源（QQ/Kugou/Netease/本地文件/插件/AppleMusic）
   ↓  LyricsSearchService.SearchSmartlyAsync
LyricsCacheItem.Raw（原始文本，写入 lyrics-cache.litedb）
   ↓  LyricsContentParser.ParseAsync → PreParseAsync → DetectFormat
ParseLrc / ParseQrcKrc / ParseTtml
   ↓  生成 LyricsData（原文 + 逐字 PrimarySyllables）
EnsureSyllables() / EnsureEndMs()（补全 EndMs、为无逐字行生成推定音节）
   ↓
GsmtcServiceBase.CurrentLyricsData（[ObservableProperty]，变更发 CurrentLyricsDataChangedMessage）
   ↓
LyricCast: IGsmtcService.CurrentLyricsData → SnapshotStore → PlaybackSnapshot(LyricsDto)
   ↓
HTTP /api/state、WebSocket "hello"/"lyrics"
```

关键文件：

| 文件 | 位置/作用 |
|---|---|
| `BetterLyrics.Core/Models/Lyrics/LyricsData.cs` | L7-36：`LyricsLines`、`IsWordByWord` |
| `BetterLyrics.Core/Models/Lyrics/LyricsLine.cs` | L11-31 逐字符派生；L33-49 逐字列表与 flag |
| `BetterLyrics.Core/Models/Lyrics/BaseLyrics.cs` | L3-14：时间字段定义 |
| `BetterLyrics.Core/Models/Entities/LyricsCacheItem.cs` | L35-45：`Raw/Translation/Transliteration` |
| `BetterLyrics.Core/Implementations/Services/LyricsSearchService/LyricsSearchService.cs` | L820-863：写入 `Raw`；L658/815 插件/本地来源 |
| `BetterLyrics.Core/Implementations/Services/LyricsCacheService.cs` | L47-83：`Raw` 持久化到 LiteDB |
| `BetterLyrics.Core/Helpers/PathHelper.cs` | L54、L80：`LocalCache/lyrics/lyrics-cache.litedb` |
| `BetterLyrics.Core/Helpers/Lyrics/ContentParser/LyricsContentParser.cs` | L38-77 预处理；L391-460 `EnsureSyllables`；L360-386 `EnsureEndMs` |
| `…/ContentParser/LyricsContentParser.Lrc.cs` | L15-125：增强 LRC 逐字（`<>`）与普通 LRC |
| `…/ContentParser/LyricsContentParser.QrcKrc.cs` | L10-64：QRC/KRC → `BaseLyrics`（StartMs/EndMs） |
| `…/ContentParser/LyricsContentParser.Ttml.cs` + `Ttml/TtmlLyricsAdapter.cs` | L11-73 / L7-26：TTML word → 逐字 |
| `BetterLyrics.Core/Implementations/Services/GsmtcService/GsmtcServiceBase.LyricsUpdater.cs` | L24-116：解析 → `CurrentLyricsData` |
| `BetterLyrics.Core/Interfaces/Services/IGsmtcService.cs` | L34 `CurrentLyricsData`；L43 `CurrentLyricsSearchResult` |
| `LyricCast.Server/Models/Snapshot.cs` | L22-32：`SyllableDto`、`LyricLineDto` |
| `LyricCast.Plugin/Runtime/SnapshotStore.cs` | L181-210：宿主 → DTO 的逐字映射 |

### 实测数据（真实宿主，`GET /api/state`）

```
song=SUPERPOWER  lyrics.state=3(Ready)  lines=58  state 响应大小=28,236 字节
wordByWordLines=58 / 58
totalSyllables=315
首行前几个音节：
  startMs=545  endMs=742  text="SUPERPOWER ("
  startMs=742  endMs=917  text="VCT2024全球冠军赛主题曲) - "
  startMs=917  endMs=1121 text="无畏契约/쥴리 ("
  startMs=1121 endMs=1313 text="KISS "
  startMs=1313 endMs=1498 text="OF "
```

对应原始数据为 QQ 的 QRC（见 1.2），说明“逐字时间戳在解析阶段产生并进入 `CurrentLyricsData`”这一链路**已实测打通**。

---

## 7. 当前 LyricCast 是否已经传输逐字数据

### 7.1 结论

**已经传输原文逐字数据**，但：

- 仅当 `IsPrimaryHasRealSyllableInfo=true` 时才输出 `primarySyllables`；
- DTO 只有 `primarySyllables`，没有翻译/音译逐字字段；
- 内置页面 `index.html` **尚未使用**逐字数据（当前是整行高亮 + 自动滚动），前端动画按本阶段要求未实现。

DTO 定义：

```csharp
public sealed record SyllableDto(double StartMs, double EndMs, string Text);

public sealed record LyricLineDto(
    double StartMs, double? EndMs,
    string Primary, string? Secondary, string? Tertiary,
    bool HasWordByWord,
    IReadOnlyList<SyllableDto>? PrimarySyllables);
```

映射（[SnapshotStore.cs](file:///e:/GitRepo/LyricCast/LyricCast.Plugin/Runtime/SnapshotStore.cs#L181-L205)）：

```csharp
var hasWordByWord = line.IsPrimaryHasRealSyllableInfo && line.PrimarySyllables.Count > 0;
…
list.Add(new SyllableDto(syllable.StartMs, syllable.EndMs ?? syllable.StartMs, syllable.Text ?? ""));
```

### 7.2 已识别的细节问题（不是阻断项）

1. `syllable.EndMs ?? syllable.StartMs`：若宿主未补全 `EndMs`，会得到 0 时长。当前宿主 `EnsureSyllables` 会补全，所以实测未触发；建议改为回退到下一音节/行尾。
2. `LyricLineDto` 未携带 `StartIndex`：按“音节文本顺序拼接 = 整行文本”实现没问题，但若客户端想按字符下标对整行文本做渐变（而不是逐段渲染），缺少精确对齐信息；TTML 加入空格连接时更明显。
3. 28 KB/次的歌词消息（315 音节）在局域网可接受；无压缩，无分片。

### 7.3 直接序列化宿主模型的可行性

**【源码】**不推荐直接序列化 `LyricsData/LyricsLine`（当前实现也是 DTO 映射，正确）：

- `LyricsData.LanguageTag` 是 `NLanguageTag.LanguageTag` 外部类型，序列化结果不稳定且无必要；
- `LyricsLine.StartIndex` 是 **public 字段**，`System.Text.Json` 默认不序列化字段（会静默丢失）；
- `PrimaryChars/SecondaryChars/TertiaryChars`、`WrappedPrimaryText` 会把同一文本再输出一份甚至多份；
- 列表是可变的 `List<>`，序列化期间可能被宿主修改（快照不可变语义被破坏）；
- 未发现引用环（父→行→音节单向），但“能序列化”不等于“应该序列化”。

---

## 8. 推荐的最小改动方案

> 结论：**原文 Karaoke 所需的逐字数据已经具备，后端可以不改**；若要更稳，只做 1–2 处小修。

### 方案 A（推荐，改动最小）

1. 后端保持现状，仅在 `SyllableDto` 映射中修正时长回退：
   ```csharp
   var end = syllable.EndMs
             ?? (next is null ? line.EndMs ?? syllable.StartMs : next.StartMs);
   ```
2. 前端（下一阶段）按以下规则渲染：
   - `line.hasWordByWord == true` 且 `primarySyllables` 非空 → 逐字 Karaoke；
   - 否则退化为整行高亮；
   - `lyrics.matchesCurrentSong == false` → 视为 stale，不清空但标记；
   - 用 `position` 消息的 `atUnixMs` 插值，按音节 `startMs/endMs` 计算每个字的进度。
3. 不需要新增 HTTP/WS 字段；不传输 `Raw`（体积大、格式/加密不统一）。

### 方案 B（可选增强，向后兼容）

- `SyllableDto` 增加 `int StartIndex`（宿主 `BaseLyrics.StartIndex` 已有），供“整行文本 + 渐变遮罩”型前端精确对齐；
- `LyricsDto` 增加 `bool HasWordByWord`（聚合），减少客户端遍历判断；
- 两项都是新增字段，旧客户端可忽略。

### 明确不做

- 不新增 `secondarySyllables/tertiarySyllables`（宿主从不填充，永远是空数组，属于伪需求）；
- 不让 LyricCast 重新获取/解析歌词（违反“优先使用现有能力”的约束，也会与宿主的翻译/音译设置产生分叉）；
- 不通过 `Raw` 在客户端二次解析（格式多、KRC 可能加密、与宿主解析结果可能不一致）。

---

## 9. 结论摘要（按问题编号）

1. **原始结构**：`LyricsCacheItem.Raw` 字符串 + `Provider/Translation/Transliteration/Duration/Reference`；持久化在 `LocalCache\lyrics\lyrics-cache.litedb`。
2. **`LyricsData`**：`LyricsLines`、`LanguageTag`、`Provider`、`TrackType`、`IsWordByWord` 等；**`LyricsLine`**：行时间 + 原文/翻译/音译文本 + 三组音节列表 + `IsPrimaryHasRealSyllableInfo`。
3. **逐字模型**：`BaseLyrics`（`StartMs/EndMs/Text/StartIndex`），存放在 `LyricsLine.PrimarySyllables`。
4. **时间单位**：毫秒，绝对时间（相对歌曲开头），有开始和结束；`EndMs` 可空但交付前会被补全。
5. **可直接获取**：原文逐字可以；翻译/音译逐字不可以（宿主没有），只有整行文本。
6. **原始数据可得**：`IGsmtcService.CurrentLyricsSearchResult.Raw`（公开接口），且已持久化；不建议自行解析。
7. **LyricCast 现状**：已传输原文逐字（实测 58 行/315 音节），未传输翻译/音译逐字；内置页面暂未使用逐字渲染。
8. **最小改动**：修正 `EndMs` 回退；前端按 `hasWordByWord` 选择 Karaoke/整行高亮；可选增加 `StartIndex`。
9. **关键源码**：见第 6 节表格。
