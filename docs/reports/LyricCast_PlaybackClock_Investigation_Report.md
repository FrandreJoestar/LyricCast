# LyricCast 播放时钟调查与歌词回弹问题根因报告（第一阶段）

> 调查时间：2026-12-09
> 范围：仅做诊断测量，未修改生产代码、未调整 WebSocket 协议、未重构 PlaybackClock。
> 结论先行：**回弹不是 CSS 自动滚动造成的，而是「服务端上报的阶梯状 position + 浏览器 800ms 阈值校准」共同造成的播放时钟反复前后修正。**

---

## 1. 结论摘要（TL;DR）

| 问题 | 结论 |
|---|---|
| position 消息发送频率 | 正常播放约 **1.06 条/秒**（p50 间隔 995ms），叠加宿主事件突发（最短 18ms） |
| 服务端位置是否倒退 | 有小幅倒退（-8 / -13 / -12ms，共 3 次）；更严重的是**周期性 +5.3s 大跳** |
| 浏览器本地预测是否连续 | 本地预测本身连续；**每次收到 position 后反复被校准拉回** |
| 是否发生反向校准 | 是。89 秒内 **60/103 条消息触发 >800ms 的「Seek 式」重锚**，平均偏差 1070.7ms |
| 歌词跳动时行索引是否变化 | 是。真实页面采样 60 秒内**当前行倒退 14 次**（如 13→12 反复） |
| 关闭自动滚动后跳动是否消失 | **否**。滚动冻结后当前行仍倒退 11 次（高亮本身在跳） |
| 关闭时钟校准后跳动是否消失 | **是**。纯本地插值时当前行 **0 次倒退** |
| 35% 收敛是否是主因 | **否**。35% 只在 |偏差|<800ms 时生效（单次约 250ms 修正）；主因是 **800ms 阈值把正常漂移误判成 Seek** |

---

## 2. 测量环境与方法

- 宿主：BetterLyrics 1.3.563.0（MSIX），进程 `BetterLyrics.WinUI3`
- 播放源：`Tools/MediaSessionProbe.exe continuous`（真实 MediaPlayer + 真实 SMTC 会话，180s tone.wav，固定曲目 SUPERPOWER）
- 服务端消息抓取：新增独立诊断工具 `Tools/PlaybackClockDiagnostics/ws-position-logger.mjs`（Node，只读连接，不改生产代码）
- 浏览器时钟复现：`Tools/PlaybackClockDiagnostics/clock-replica.mjs`（把 `wwwroot/index.html` 中 `applyPosition/nowMs/frame` 的算法逐行移植，用抓到的真实消息回放）
- 真实页面采样：`Tools/PlaybackClockDiagnostics/cdp-clock-sample.ps1`（headless Edge + CDP，注入 rAF 采样器，读取 `.line.active` 的 `data-i`、`#track` 的 transform、音节 `--p`）

诊断数据不含设备凭证、配对码或 AccessToken。

---

## 3. 服务端 position 消息频率与进度值

90 秒连续播放共收到 **105 条 position** 消息（另有 1 条 hello）。

### 3.1 消息类型统计

| 类型 | 数量 |
|---|---|
| hello | 1 |
| position | 105 |

播放/歌词/封面消息只在状态变化时发送，连续播放期间为 0，符合预期。

### 3.2 发送间隔（按服务端 `atUnixMs` 差值）

| 指标 | 值 |
|---|---|
| 最小间隔 | 18 ms |
| 平均间隔 | 855.8 ms（被事件突发拉低） |
| 中位数 p50 | 995 ms |
| p95 | 1011 ms |
| p99 | 1012 ms |
| 最大间隔 | 1012 ms |
| seq 缺口/乱序 | 0 |

结论：**主节奏是 1 秒 1 条（插件 `_positionTimer`），但宿主 `CurrentPosition` 事件会额外触发突发消息**，所以整体略高于 1 条/秒。

### 3.3 服务端进度值存在周期性大跳

position 值并不是平滑前行的，而是呈现明显的**阶梯状（staircase）**：

- 前半段（歌曲前 ~90s）：进度在约 3~4 秒内**几乎冻结**（相邻消息 dPos 只有 -13~+19ms），随后一次 **+5.3s 大跳**；周期约 **6.05s**。
- 后半段（歌曲 ~90s 之后）：进度变为平滑的 ~1s 递增（dPos ≈ 1000ms 对齐时间差），仅偶发 +2.3s 追赶。

```
seq  时间         dPos(ms)
 4   12:48:15.8   -2
 5   12:48:16.8   +7
 6   12:48:17.8   -2
 7   12:48:18.3   +5330   ← 大跳
 8   12:48:18.8   +463
 9   12:48:19.8   +266
10   12:48:20.8   +2      ← 又冻结
...
82   12:49:22.8   +992    ← 进入平滑区
83   12:49:23.8   +1005
84   12:49:24.8   +991
```

统计：>800ms 的大跳共 31 次；前半段大跳幅值 5318~5346ms，平均约 5328ms；大跳间隔 6047~6078ms（平均约 6.06s）。服务端真实倒退很小（-8/-13/-12ms，3 次），**主要问题不是倒退，而是「冻结 + 大跳」的阶梯**。

### 3.4 为什么服务端会出现「冻结 + 大跳」

根因在宿主数据源 + 插件的重建逻辑：

1. 宿主 `IGsmtcService.CurrentPosition` 来自 Windows SMTC `GetTimelineProperties().Position`，它本身是**离散更新**的（本测试约 6 秒一跳，MediaPlayer 场景）。
2. `LyricCast.Server` 的 `BroadcastPosition` 本来有插值：`position = snapshot.PositionMs + (now - snapshot.PositionAtUnixMs)`。
3. 但 `SnapshotStore.Rebuild()` 每次被调用都会把 `PositionAtUnixMs` 重置为当前时刻、把 `PositionMs` 写回宿主原始值。
4. 插件 `PluginRuntime.OnServicePropertyChanged` 对**任意** `IGsmtcService.PropertyChanged` 都先无条件 `Rebuild()`（包括宿主 `ScrobbledDuration` 每秒 +1s 触发的变化）。
5. 宿主 scrobble 定时器在前半首歌（`TargetScrobbledDuration = 时长/2 = 90s`）里每秒改一次 `ScrobbledDuration`，于是**每秒都把插值锚点重置**，插值失效，广播出去的就是冻结的原始值；90s 后 scrobble 停止，锚点不再被重置，插值恢复，消息才变平滑。

这段证据与数据吻合：实测分界在歌曲开始后约 95s（seq 82 前后，即 scrobble 定时器在宿主确认播放后才启动，90s 阈值 + 约 5s 启动延迟），与 `TargetScrobbledDuration = 时长/2 = 90s` 一致。

---

## 4. 浏览器本地预测 vs 服务端校准偏差

`clock-replica.mjs` 用与 `index.html` 完全一致的算法回放同一批消息：

| 指标（生产逻辑，89s） | 值 |
|---|---|
| position 消息数 | 103（剔除首条锚点） |
| 触发 Seek 式重锚（\|diff\|>800ms） | **60 次（58%）** |
| 消息到达时平均 \|diff\| | **1070.7 ms** |
| 当前行变化次数 | 51 |
| 当前行倒退次数 | **14 次**（最大倒退 1 行） |

典型校准序列（每条消息的 `cur=本地预测`、`target=服务端`、`diff`）：

```
seq=9   pos=31000  cur=31726  target=31000  diff=-726        ← 35% 收敛，拉回约 254ms
seq=10  pos=31002  cur=32482  target=31002  diff=-1480  SEEK ← 误判为 Seek，拉回 1480ms
seq=11  pos=30999  cur=31993  target=30999  diff=-994   SEEK
seq=12  pos=31006  cur=31998  target=31006  diff=-992   SEEK
seq=13  pos=31001  cur=32002  target=31001  diff=-1001  SEEK
seq=14  pos=36319  cur=31597  target=36319  diff=+4722  SEEK ← 下一个 5.3s 大跳
```

**机理**：服务端大跳后浏览器先「向前 Seek」一次；随后服务端位置冻结，浏览器本地预测继续以 1x 前进，约 1 秒后本地预测已领先 >800ms，于是每条消息都被误判成「向后 Seek」，时钟被反复拉回。宏观表现就是**歌词向前 → 突然回弹 → 再向前**。

---

## 5. 35% 收敛是否导致反复前后修正

**35% 收敛不是主因，800ms Seek 阈值才是。**

- 35% 收敛只在 `|diff| <= 800ms` 时生效。数据中它只出现在「大跳后的第一条消息」（diff ≈ -478 ~ -726ms），单次把时钟拉回约 170~254ms，幅度小且方向单一。
- 造成「反复前后修正」的是 `if (Math.abs(diff) > 800) { seek }` 这条分支：冻结期每条消息的 diff 都到 -900 ~ -1500ms，全部触发硬重锚（且每次 `seekScroll = true` 还会重触发滚动定位）。
- 因此：即使保留 35% 收敛，只要去掉 position 消息上的 800ms 硬重锚，回弹就会基本消失；反之，只调 35% 比例无法解决。

---

## 6. 对照测试

### 6.1 关闭时钟校准（只保留本地插值）

用 `clock-replica.mjs … nocal` 模拟「position 消息不再重锚，只更新 isPlaying、暂停时冻结」：

| 指标 | 生产逻辑 | 关闭校准 |
|---|---|---|
| 当前行倒退次数 | 14 | **0** |
| 当前行变化次数 | 51 | 29 |

**结论：关闭时钟校准后回弹消失。**（代价是本地时钟与权威位置的绝对误差会随时间缓慢累积，因此后续修复应采用「平滑微调 + 显式 Seek 事件重锚」，而不是完全关闭校准。）

### 6.2 关闭自动滚动（滚动冻结，高亮照常）

用 `cdp-clock-sample.ps1 -Mode noscroll` 在真实页面注入 CSS 禁用 `#track` 过渡并冻结 transform：

| 指标 | 正常 | 冻结滚动 |
|---|---|---|
| 当前行倒退次数 | 14 | **11** |
| 滚动 transform 变化 | 有（本 headless 视口下 y 保持 0，未放大差异） | 0（冻结） |

**结论：滚动冻结后当前行高亮仍然倒退 11 次。** 说明回弹根因在「当前行索引/时钟」，不在 CSS 滚动动画；CSS `transition:.55s` 只是把行索引的来回跳动渲染成更明显的「回弹」动画，属于放大器而非根因。

（注：首次 noscroll 采样恰逢媒体文件 180s 循环边界发生了 Seek 到 0，数据不可比，已用 `noscroll2` 在无循环边界窗口重测。）

---

## 7. 真实页面逐字/整行证据

本次曲目 SUPERPOWER 命中普通 LRC（`hasWordByWord=false`，58 行），因此页面走整行高亮路径。60s 高频采样观察到：

- 当前行倒退 14 次，倒退模式为 `13→12`、`19→18`、`25→24`、`27→26` 等**相邻行反复横跳**；
- 另有 6 次 `gap`（`line=-1`）闪烁：时钟在行尾边界两侧来回跨越，导致高亮短暂消失又出现。

对于 QRC 逐字场景，音节 `--p` 由同一个 `nowMs()` 计算，时钟回退会同样造成音节进度回退；本次未命中 QRC，但机理一致（同一条 `frame()/updateKaraoke()` 路径）。

---

## 8. 根因链（完整）

```
Windows SMTC GetTimelineProperties().Position 离散更新（~6s 一跳）
        ↓
宿主 IGsmtcService.CurrentPosition 呈阶梯状（冻结数秒 → +5.3s 跳）
        ↓
插件 OnServicePropertyChanged 对任何属性变化（含每秒 ScrobbledDuration）都 Rebuild()
        ↓  Rebuild 重置 PositionAtUnixMs，使 BroadcastPosition 的插值失效
服务端把「冻结原始值 + 5.3s 大跳」按 1s 周期广播给浏览器
        ↓
浏览器 applyPosition 用 800ms 阈值判定 Seek
        ↓
冻结期本地预测每领先 >800ms 就被硬拉回一次（每秒一次「向后 Seek」）
        ↓
当前行索引 / 音节进度 / 自动滚动位置反复前后修正 → 可见回弹
```

---

## 9. 修改方案（第二阶段，已实施）

按 fix.md 第二阶段方向分层修复，未改 WebSocket 协议、未改 DTO 字段：

### 9.1 服务端（最小改动，不改协议）

1. `SnapshotStore.Rebuild` 只应在**与播放快照内容相关的属性**变化时被调用；`ScrobbledDuration / IsScrobbled / TargetScrobbledDuration` 等无关属性**不要重建**快照（当前 `OnServicePropertyChanged` 无条件 Rebuild）。
2. `BroadcastPosition` 不应直接广播宿主原始阶梯值。服务端应维护自己的「锚点 + 单调流逝」时钟：
   - 仅在 播放/暂停/恢复/Seek/切歌（`CurrentIsPlaying`、`CurrentSongInfo`、明确的 position 大跳）时重建锚点；
   - 正常播放时 position 心跳用锚点 + 流逝时间计算，而不是依赖每 1s 被重置的快照。
3. 保持「播放中 ~1s 一条、暂停 5s 一条」策略即可，不需要改频率，也不需要改 DTO 字段。

### 9.2 浏览器（不改协议）

4. `applyPosition` 去掉 `|diff| > 800ms 即 Seek` 的硬重锚。position 消息只做**小步平滑校准**（例如把 35% 改为更小的增益，并钳制单次修正上限），或干脆忽略 position 上的位置值、只取 `isPlaying`。
5. Seek/切歌/暂停恢复的硬重锚**只由 `playback`/`state`/`hello` 消息显式触发**（这些消息已携带 `positionMs/positionAtUnixMs/isPlaying` 与歌曲信息）。
6. 若担心普通漂移，可用「>2s 且方向与播放状态一致」作为保守的 seek 判定，并让服务端在真正的 seek 时立即推 `playback` 消息（现有 `CurrentPosition` 大跳事件可转成显式 playback 广播）。

### 9.3 滚动（第四阶段）

7. 把「音节/行高亮更新」与「滚动」彻底解耦：高亮每帧算，滚动只在当前行真正变化、Seek、切歌时触发一次；去掉 position 消息重锚后 `seekScroll` 不应再被普通心跳置位。

---

## 10. 已交付诊断产物

| 文件 | 说明 |
|---|---|
| `Tools/PlaybackClockDiagnostics/ws-position-logger.mjs` | 抓取 WS position 消息（频率/间隔/进度/倒退） |
| `Tools/PlaybackClockDiagnostics/clock-replica.mjs` | 浏览器时钟算法回放（本地预测/校准偏差/行轨迹，prod 与 nocal 两模式） |
| `Tools/PlaybackClockDiagnostics/cdp-clock-sample.ps1` | 真实页面高频采样（当前行/滚动/音节，normal 与 noscroll 两模式） |
| `Tools/PlaybackClockDiagnostics/position-log.csv` | 90s 原始 position 消息 CSV |
| `Tools/PlaybackClockDiagnostics/lyrics-lines.json` | 采样曲目歌词行时间戳 |
| `Tools/PlaybackClockDiagnostics/clock-trajectory-prod.csv` / `clock-trajectory-nocal.csv` | 行轨迹导出 |
| `Tools/PlaybackClockDiagnostics/cdp-clock-sample*.log` | 真实页面采样日志 |
| `Tools/PlaybackClockDiagnostics/cdp-diag-dump.ps1` | 打开 `?diag=1` 页面并自动配对、采样 N 秒后导出 `window.__lcDiag` |
| `Tools/PlaybackClockDiagnostics/analyze-diag.mjs` | 分析 `?diag=1` 导出的 CSV（RTT/OWD、时钟偏移、补偿生效比例、残留偏差分位数） |
| `Tools/PlaybackClockDiagnostics/diag-run{,2,3}.csv` | 三轮 3 分钟诊断数据（逐轮修正前/后） |

---

## 11. 实施与回归结果

### 11.1 修改文件

| 文件 | 改动 |
|---|---|
| `LyricCast.Plugin/Runtime/PluginRuntime.cs` | ① `OnServicePropertyChanged` 白名单化：只处理 `CurrentSongInfo/CurrentLyricsData/CurrentIsPlaying/CurrentPosition/AlbumArtBytes`，忽略 `ScrobbledDuration/IsScrobbled/TargetScrobbledDuration` 等每秒变化属性（根因修复）；② 进度广播统一走 `BroadcastProgress`：与上一条进度相比若跳变超出流逝时间 >1500ms，改发 `playback`（浏览器硬重锚），position 心跳只做平滑校准；③ `state` 广播前对快照做位置投射 |
| `LyricCast.Plugin/Runtime/SnapshotStore.cs` | 新增 `ResolvePosition`：宿主 `CurrentPosition` 会重复上报同一个冻结值，只有切歌或与插值预测偏差 ≥1500ms 的真 Seek 才重锚，其余沿用上一条锚点继续插值（避免服务端位置落后真实播放数秒后又大跳/回退） |
| `LyricCast.Server/Models/Snapshot.cs` | 新增 `PlaybackSnapshot.Project(nowUnixMs)`：把快照位置投射到某一时刻 |
| `LyricCast.Server/LyricCastServer.cs` | `hello` 与 `GET /api/state` 发送前做位置投射（避免连接/重连时快照已过期数秒） |
| `LyricCast.Server/wwwroot/index.html` | ① 播放时钟改用 `performance.now()` 单调时钟；② `applyPosition` 去掉 800ms Seek 阈值，改为「低增益 0.15 + 单次 200ms 上限」平滑校准，仅暂停/恢复/后台恢复/大偏差(>3000ms)硬重锚；③ `applySnapshot` 按位置突变（>1000ms）触发滚动重定位；④ 后台恢复立即拉取权威状态重校准；⑤ 新增 `?diag=1` 只读诊断 |

### 11.2 服务端回归（position-log-after.csv）

修复后 90s 连续播放：

| 指标 | 修复前 | 修复后 |
|---|---|---|
| >800ms 大跳次数 | 31 | 0（最大前跳 1013ms） |
| 最大前跳 | 5345.6 ms | 1013.0 ms |
| 最大倒退 | -13 ms | -322.5 ms（1 次宿主追赶，浏览器侧被 0.15 增益吸收为 ~48ms） |
| 发送间隔 p50 | 995 ms | 997 ms |

服务端 position 由「冻结 + 5.3s 大跳」变为平滑的 ~1s 递增，根因消除。

### 11.3 浏览器回归（真实页面 CDP）

60s 连续播放真实页面采样（`cdp-clock-sample-after.log`）：

| 指标 | 修复前 | 修复后 |
|---|---|---|
| 当前行倒退次数 | 14 | **0** |
| 当前行变化次数 | 51 | 8（单调前进 + 自然行尾 gap） |

行序列变为 `7→8→9→…→15` 的严格单调前进（`-1` 为歌词行间自然 gap）。

### 11.4 Seek 回归

`MediaSessionProbe … seekplan '20:120;35:10;50:65'`：3 次 Seek 全部被服务端识别为 `playback` 消息（`position-log-seek.csv` 中 `playback=3`），浏览器行索引正确跳转并重定位滚动，Seek 之间单调前进，无误判。

### 11.5 真实手机验证

**尚未进行，由用户在真实手机浏览器上验证。** 建议验证：连续播放 3 分钟无回弹、暂停 10s 恢复、连续前后 Seek、浏览器切后台再返回、断开重连。具体操作与数据回收方式见 §12.4。

### 11.6 第二轮：诊断发现的两个服务端缺陷

用 `?diag=1` 诊断跑了 3 轮 3 分钟（同一 MediaSessionProbe 会话、loopback），逐轮修正后：

| 轮次 | 修正 | \|diff\|>50ms | >200ms | >1500ms | 说明 |
|---|---|---|---|---|---|
| run1 | 仅第一阶段修复 | 19 | 11 | 1 | 出现 `-786ms` 宿主位置回退，随后 15s 慢拉回（首步 -118ms）；连接瞬间 `+4614ms` 跳 |
| run2 | + `ResolvePosition` | 3 | 3 | 3 | 回退链消失；仅剩连接瞬间 `+5219ms`（快照过期）与音轨循环 |
| run3 | + `Project` | **1** | **1** | **1** | 仅剩音轨 180s 重播到 0（真实跳转）；其余最大偏差 **6.3ms** |

两个缺陷的成因：

1. **宿主 `CurrentPosition` 重复上报冻结值**（连续数秒不变）。原 `Rebuild` 每次都把 `PositionAtUnixMs` 重置到这个冻结值，插值被反复打回起点 → 服务端位置落后真实播放数秒，随后一次 +5s 大跳；相邻消息又可能报出比插值更低的值 → -786ms 回退。修正：`ResolvePosition` 只在切歌或真正 Seek 时重锚。
2. **`hello` / `GET /api/state` 发送的是“上次重建”的快照**（可能已过期数秒），而浏览器按“到达时刻”锚定，导致连接/重连瞬间位置偏差可达 4~5 秒。修正：发送前 `Project` 到当前时刻。
3. 附带修正：1s 定时器路径原先绕过 Seek 判定，大跳会以 `position` 而非 `playback` 发出；现在统一由 `BroadcastProgress` 判定。

## 12. 时延补偿可行性实测（`?diag=1`）

### 12.1 诊断开关

页面增加只读诊断，仅在 URL 带 `?diag=1` 时启用；**关闭时零开销、不产生任何日志**。不记录设备凭证、配对码或 AccessToken。

启用后页面右下角出现「诊断」按钮，点开显示摘要 JSON，可「下载 CSV」或「复制摘要」。也可在控制台调用 `window.__lcDiag.summary()` / `.toCsv()`。

记录的字段：

| 字段 | 含义 |
|---|---|
| `rttMs` / `owdMs` | 每 15s 一次 `GET /api/state` 的往返时延（取最近 5 次最小值）及单向时延估计 = RTT/2 |
| `skew` | 本地 `Date.now()` − 服务端消息 `atUnixMs` ≈ 时钟偏移 + 单向时延 |
| `synced` | 生产代码的时延补偿是否生效（`0 <= skew < 1200`） |
| `serverPos` / `target` / `localBefore` / `diff` / `step` | 服务端位置、补偿后目标、本地预测、校准前后偏差与实际修正量 |
| `lineIdx` / `lineStart` / `lineEnd` / `remainToEnd` | 当前行索引与距行尾剩余时间 |

### 12.2 实测数据（loopback，3 分钟 × 3 轮）

| 指标 | run1 | run2 | run3 |
|---|---|---|---|
| RTT min / p50 / max (ms) | 2.1 / 2.8 / 6.5 | 2.1 / 2.5 / 6.3 | 2.2 / 2.9 / 10.6 |
| 单向时延 OWD (ms) | 1.1 | 1.1 | 1.1 |
| 时钟偏移估计 (ms) | -1.1 | -1.1 | -1.1 |
| 时延补偿生效比例 | 100% | 100% | 100% |
| 残留偏差 signed p50 / p95 (ms) | -0.10 / 0.90 | 0.10 / 0.50 | 0.10 / **1.40** |
| 校准向后退的「回拉」次数 | 5 | 1 | 1（仅音轨循环） |

### 12.3 结论：这个补偿想法是否值得做

1. **稳态歌词滞后 = 单向时延（OWD），不是 RTT。** 浏览器以“到达时刻”为锚点，因此滞后恰好是一个 OWD；若按 RTT 提前，会**超前 2 倍**。
2. **但真机的实际到达延迟远大于 OWD。** 真机实测 OWD 仅 15 ms，而每条 position 消息的真实到达延迟（`skew − 时钟偏移`）中位数约 66 ms、p95 约 345 ms（含服务端序列化/发送队列 + Wi‑Fi + 手机事件循环）。这部分才是可见滞后的主体。
3. **固定提前一个常数几乎无收益**（模拟：85 ms → 70 ms），因为到达延迟本身在 13–492 ms 之间波动。**必须逐条补偿**（模拟：85 ms → 2 ms）。
4. **前提是时钟偏移要先估出来。** 旧实现把 `skew` 直接当延迟并要求 `0 <= skew < 1200`，真机上手机墙钟慢 339 ms，导致补偿生效率只有 0.8 %。
5. 蓝牙耳机输出延迟（150–300 ms）方向相反，属于另一类问题；`?diag=1` 的 `residualDiffMs` 长期接近 0 但用户仍觉得错位时，应优先怀疑它或歌词文件自身偏移。

### 12.4 真机实测结果与修复（2026-12-09 18:16）

真机导出的 CSV：`Tools/PlaybackClockDiagnostics/real-phone-diag.csv`（296 秒连续播放、517 条 position 采样）。

| 指标 | 实测 |
|---|---|
| RTT min / p50 / max | 29.8 / 56.7 / **325.8** ms（Wi‑Fi，存在省电抖动） |
| 单向时延估计（minRTT/2） | 14.9 ms |
| 时钟偏移（skew p50） | **−339 ms**（手机墙钟比电脑慢约 0.34 s） |
| **生产补偿生效比例** | **0.8 %**（517 条里只有 4 条） |
| 残留偏差 \|diff\| p50 / p95 | 41.5 / 251.4 ms |

关键发现：**补偿几乎全程被关闭。** 旧实现把 `skew` 直接当到达延迟，且要求 `0 <= skew < 1200`；
手机墙钟比电脑慢 339 ms 时 `skew ≈ −339`，判定必然失败，`latency` 归零，
于是每条消息都把锚点钉在“发送时刻的位置”上，稳态滞后 = 该消息的到达延迟。

用 `L = diff + 该条消息的隐含到达延迟` 还原真实显示滞后：

| 显示滞后 L | 值 |
|---|---|
| p05 / p50 / p95 | 54 / **85** / 135 ms |
| 范围 | 35 – 211 ms（**始终为正 = 歌词一直偏晚**） |

这解释了真机上“歌词偶尔错位”的观感：不是网络慢（OWD 仅 15 ms），而是**到达延迟没被补偿**。

**用同一份数据做的反事实模拟**（按记录的 serverPos/skew 重放时钟）：

| 方案 | 显示滞后 L p50 | p95 | max |
|---|---|---|---|
| A 现状（补偿关闭） | 85 ms | 136 ms | 175 ms |
| B 固定提前一个 OWD（15 ms） | 70 ms | 121 ms | 161 ms |
| **C 逐条 `skew − 时钟偏移`（已采用）** | **2 ms** | **5 ms** | 98 ms |

结论：**“固定提前多少毫秒”几乎没用（85→70ms）；必须逐条补偿。**

已实施的修复（`wwwroot/index.html`）：

1. 生产代码每 20 s 探测一次 `GET /api/state`，取最近 5 次最小 RTT → `probeRttMs`，`OWD = RTT/2`。
2. 用最近 45 条 position 的 `skew` **低分位 − OWD** 鲁棒估计两端时钟偏移 `serverClockOffset`；
   手机系统校时跳变（与中位数偏差 > 3 s）时重新学习。
3. `applyPosition` 改用 `latency = clamp(skew − serverClockOffset, 0, 1200)`。
   该式与两端墙钟是否对齐无关；学习完成前（前 10 条消息）退回旧逻辑。
4. 诊断代码整体包在 try/catch 里，异常只降级为“无诊断”，绝不影响播放。

**验证（CDP 模拟真机条件：墙钟 −350 ms + 单向 40 ms 时延，130 s）**

| 指标 | 修复前真机 | 模拟真机（修复后） |
|---|---|---|
| 补偿生效比例 | 0.8 % | **94.2 %**（前 7 s 为学习期） |
| 显示滞后 p50 / p95 / max | 85 / 135 / 211 ms | **1.6 / 6.3 / 9.2 ms**（学习期后；含前 7 s 学习期则 p95 约 70 ms） |
| 单次校准步长 | 最多 −118 ms | **−0.9 … +1.5 ms** |
| 当前行倒退次数 | — | **0**（严格单调 13→49） |
| 实测补偿量 | 0 | 35–47 ms（模拟的单向时延为 40 ms ✓） |

**loopback 回归**：|diff| p50 0.20 ms / p95 0.60 ms（修复前 0.49 / 0.94），无退化。

仍需用户用真机复测一次（步骤见下），预期显示滞后从 ~85 ms 降到 ~10 ms 以内。

### 12.5 真机复测（手机 + Pad）与二次修复

用户在修复后各提交一份真机数据：

| 指标 | 手机（400 条） | Pad（204 条） |
|---|---|---|
| RTT min / p50 / max | 24.5 / 51.1 / 75.9 ms | 29.5 / 62.7 / 214.2 ms |
| 时钟偏移（p10 skew − OWD） | −417 ms | **+3828 ms**（Pad 墙钟快 3.8 s） |
| **补偿生效比例** | **97.8 %**（修复前 0.8 %） | **95.6 %** |
| 显示滞后 p50（全过程） | **0.4 ms** | **−0.3 ms** |
| 稳态 p95（t>15s） | **9.1 ms** | **17.3 ms** |
| 稳态 p99 | 14.7 ms | 44.5 ms |

对比首轮真机（修复前）：p50 **85 ms** → **0.4 ms**，偏差已被消掉。

两份数据的“尾部”来源已定位清楚：

1. **学习期**：补偿需要约 10 条 position 消息（≈10 s）才建立时钟偏移，这期间仍是旧逻辑。手机 9 条、Pad 9 条。
2. **手机 `-9967 ms` 事件（t=5.99s）**：位置 21191 → 2831，属**音轨重启/切歌**的真实跳转，不是时钟回弹。
3. Pad 的 p99 44 ms 来自 Wi‑Fi 抖动（RTT 最大 214 ms）。

据此做了两处收尾修改：

| 修改 | 原因 | 效果（CDP 模拟真机条件验证） |
|---|---|---|
| `?diag=1` 之外，`probeRtt()` 首次响应直接给出时钟偏移初值（`mid − positionAtUnixMs`），并在解析 body **之前**取时刻 | 消除开头 ~10 s 的“学习期”（其间滞后可达 130~200 ms） | 补偿生效率 100 %，首条消息 `diff = −1 ms` |
| `applySnapshot`（`hello`/`state`/`playback`）也做同样的到达延迟补偿 | 快照位置是“发送时刻的位置”，不补偿会在**连接/切歌瞬间**造成一次性滞后（实测 199 ms） | 首条消息滞后 199 ms → **−1 ms** |
| 时钟偏移环阈值 10 → 4 条 | 更快收敛 | 偏移在 ~2 s 内稳定 |

收尾后复测（墙钟 −350 ms + 单向 40 ms 时延，70 s）：

| 指标 | 收尾前 | 收尾后 |
|---|---|---|
| 首条消息 \|diff\| | 199 ms | **1 ms** |
| 全过程 \|diff\| p95 | 138 ms | **27.9 ms** |
| t>10s \|diff\| p50 / p95 | 1.6 / 21.2 ms | **0.7 / 6.3 ms** |
| 单次校准步长 | −1.8 … +30 ms | **−0.7 … +8.0 ms** |

loopback 回归：补偿生效率 100 %，显示滞后 p50 ≈ 0 ms，无回退。

### 12.6 第三轮真机（手机 + Pad）与估计器修正

| 指标 | 手机 | Pad |
|---|---|---|
| 补偿生效比例 | **100 %** | **100 %** |
| 显示滞后 p50 | **0.1 ms** | −0.1 ms |
| 稳态 \|diff\| p95 | **5.8 ms** | 42.0 ms |
| 稳态 \|diff\| max | 24.1 ms | 77.9 ms |
| RTT min / p50 / max | 29.7 / 44.4 / 60.3 ms | **12.5 / 285.7 / 297.0 ms** |
| skew 分布 p10 / p50 | −421 / −382 | **3903 / 3906** |

手机已达到“肉眼不可见”。Pad 暴露了一个**估计器缺陷**：

1. Pad 的 HTTP 探测 RTT 呈**双峰**（13 ms 与 286/297 ms 交替）。原因是服务端每个 HTTP 请求后即关闭连接，
   平板 Wi‑Fi 省电模式下每次重建 TCP 都要付出 200~300 ms 唤醒代价；偶尔一次“热”连接只有 13 ms。
2. 旧实现用 `probeRttMs = min(最近 5 次)` 作为 `OWD`，于是 `OWD` 在 51.5 ms 与 6.3 ms 之间跳变，
   进而让 `offset` 整体平移 ~45 ms —— 实测补偿量在 6 ms ↔ 286 ms 之间振荡（见原始 CSV 的 `latency` 列）。
3. Pad 的 `skew` 高度集中（p10 3903、p50 3906），说明 **WS 入向延迟小而稳定（≈9 ms）**，
   补偿量振荡纯属估计器噪声，不是真实延迟。

修正：**改用往返采样直接估计绝对时钟偏移**（`offset = 本地往返中点 − positionAtUnixMs`），
并优先采用窗口内 **RTT 最小**的那次采样（RTT 越小，`(去程−回程)/2` 误差越小）；
`skew` 低分位仅作为完全拿不到往返采样时的兜底。同时把 reset 条件（系统校时跳变）一并清空采样窗口。

| 指标 | 修正前（Pad） | 修正后（同条件 CDP 模拟） |
|---|---|---|
| 补偿量波动 | 6 … 286 ms | **0 … 15 ms**（稳定） |
| 稳态 \|diff\| p95 | 42.0 ms | 11.9 ms |
| 单次校准步长 | — | −1.0 … +2.8 ms |

loopback 回归：`|diff|` p50 0.30 ms / p95 0.50 ms，补偿量 1–2 ms，无回退。

### 12.7 手动微调（`trimMs`）

即使时钟与网络都对齐，仍可能因为**蓝牙音频输出延迟（150–300 ms）**或**显示/个人偏好**产生观感偏差，
而客户端无法测出这类延迟。因此新增手动偏移：

- 范围 −500 … +500 ms，正值 = 歌词**提前**，负值 = 歌词**延后**；存 `localStorage['lc.trim']`，刷新后保留；
- 入口：`?diag=1` → 右下角「诊断」→ 「歌词偏移」旁的 `−50 / −10 / +10 / +50 / 复位`；
- 改动立即生效（整体平移当前位置锚点），切歌/Seek/重连后依然生效。

> 判方向的口诀：**歌词比声音早** → 用负值（延后）；**歌词比声音晚** → 用正值（提前）。

### 12.8 真实手机验证步骤（需要用户执行）

1. 手机先配对（正常流程），以后地址栏直接输入：`http://<电脑IP>:41234/?diag=1`
2. 播放一首歌，**连续播放 3 分钟**（尽量用出问题时的那首歌/网络环境）；期间可做：暂停 10s 再恢复、向前/向后 Seek 各一次、切后台 5s 再回来。
3. 点右下角「诊断」→「下载 CSV」（或「复制摘要」）。
4. 把 CSV 放到 `Tools/PlaybackClockDiagnostics/` 下，然后运行：

```powershell
cd Tools\PlaybackClockDiagnostics
node analyze-diag.mjs lyriccast-diag-XXXX.csv
```

输出会直接给出 RTT / OWD、时钟偏移、补偿生效比例、残留偏差分位数，以及判定（良好 / 轻微 / 明显）。

重点看两个数：
- `production compensation active ratio` —— 若 < 100%，说明手机墙钟与电脑偏差超出 1.2s，生产代码的时延补偿被静默关闭（此时稳态滞后 ≈ OWD）。
- `RTT max` —— 若远大于 `RTT p50`（比如 p50 5ms、max 250ms），说明 Wi‑Fi 省电抖动明显，才值得上自适应补偿。

---

## 12.9 第六轮：改为「自由运行 + 阈值内忽略」（对齐宿主策略）

### 为什么改

用户提出一个关键反问：**BetterLyrics 自己的歌词显示不延迟，为什么只有我们的插件延迟？**

读宿主源码（`NowPlayingCanvas.xaml.cs` / `MediaSourceProviderInfo.cs`）后确认：**差异在策略，不在数据源**。

```csharp
// 宿主每帧自己往前走
private void UpdatePlaybackState(TimeSpan elapsedTime)
    => if (CurrentIsPlaying) ApplySongPosition(_songPosition + elapsedTime);

// 收到权威位置：只有偏差超过阈值才对齐，否则忽略
public void Receive(CurrentPositionChangedMessage m) {
    var diff = Math.Abs(_songPosition.TotalMilliseconds - m.Value.TotalMilliseconds);
    var th = CurrentMediaSourceProviderInfo?.TimelineSyncThreshold ?? 0;
    if (diff >= th) ApplySongPosition(m.Value);
}
```

| 播放器 | `TimelineSyncThreshold` | `PositionOffset` |
|---|---|---|
| Apple Music | 1000 ms | 1000 ms |
| 其它（含网易云） | **300 ms** | 0 |

即宿主的歌词进度是**自由运行的 1× 时钟**，上报值只做粗校准。而我们原来的实现是
「宿主给新值就采纳 / 中等偏差 45% 收敛」，等于**持续跟随**上报值。

### 本轮实测（重要）

在宿主里加临时埋点，记录每次 `CurrentPosition` **变化**时的 `宿主 − 我们预测`：

| 观察 | 结果 |
|---|---|
| MediaPlayer（`MediaSessionProbe`）30 秒内的位置变化次数 | **3 次**（约每 10 秒一次） |
| 每次变化的偏差 | **≤ 21 ms**（`-21 / 0 / 0`），其余为 seek/切歌 |

结论：
1. **宿主上报的位置本身是准确的**（与 1× 自由运行吻合），之前的「网易云上报滞后」表述不准确；
2. 真正的特点是**采样极稀疏**（MediaPlayer ~10s，网易云据观测 ~1s）——所以必须自由运行；
3. 我们无法在本地用 MediaPlayer 复现用户实测的 470ms（它的时间线比网易云稀疏得多），
   该项仍需真机判定。

### 已实施

| 项 | 内容 |
|---|---|
| 新设置 | `PositionFollowThresholdMs`（默认 **400**，范围 0–3000，步进 50；**0 = 恢复旧的总是跟随**） |
| 策略 | `|宿主 − 预测| < 阈值` → **不跟随**，继续自由运行；`≥ 阈值` → 按 45% 平滑纠偏；`≥1500` → 按 seek 一步重锚 |
| 保留 | 切歌后前 3 条硬对齐、暂停冻结在自身位置、`PositionOffsetMs` 手动兜底 |
| 日志 | `[pos] 忽略跟随` 每 60 次打印一条（约 1 分钟，用于观察量化相位）；`[pos] 纠偏` 仅在真正纠偏时打印 |

**回归（MediaPlayer，60s）**：`|diff|` p50 **0.30 ms** / p95 0.70 ms / max 1.3 ms；
校准步长 −0.1…+0.4 ms；行索引倒退 0；`[pos]` 仅出现 1 次 seek 重锚与 1 条 `忽略跟随(偏差=3ms)`。

### 真机复测结果（2026-12-13）

用户实测：客户端 `trim` 取 **+250~300ms** 时观感正常。结合前面的机制分析，这说明
**网易云上报的位置稳定落后约 275ms**（固定相位，不随时间增长）。

这恰好解释了宿主的"无感"：它的 `TimelineSyncThreshold` 默认 **300ms**，而偏差约 275ms
**刚好低于阈值** → 宿主永远不跟随 → 它自由运行、与真实播放对齐。我们则在切歌/Seek 时
**硬锚到宿主值**，于是把这 275ms 的相位继承了下来，之后又被"阈值内忽略"冻结住。

### 顺带修掉的一个缺陷：偏移量会被跟随逻辑吃掉

`Rebuild` 里 `PositionOffsetMs` 是加在 `ResolvePosition` **之后**的，所以
`_current.PositionMs` 含偏移，而 `ResolvePosition` 里的 `predicted` 由它推导 ——
于是 `delta = 宿主 − (预测 + 偏移)`，偏移越大越会被判成"漂移"并逐步纠回。

修复：在 `ResolvePosition` 内先把偏移减掉（`previousHostAligned = previous.PositionMs − offset`），
所有比较与返回都在**宿主坐标系**，偏移只在 `Rebuild` 出口叠加一次。

验证（`PositionOffsetMs=275`，MediaPlayer 35s）：`[pos]` 无 `纠偏`/`忽略跟随` 刷屏；
`/api/state` 位置平滑推进（35.108 → 37.228 → 39.366s，1× 无回退）。

### 结论与建议

| 场景 | 做法 |
|---|---|
| 网易云（实测 −275ms 相位） | 插件设置 `PositionOffsetMs = 275`（服务端、所有设备共享），客户端 `trim` 复位为 0 |
| 其它播放器 | 默认 0；如观感偏晚，用同法测一个值 |
| 想完全自动 | 需要把 SMTC 会话/应用标识加进 DTO（协议增量），再维护「网易云 = +275」之类的默认表（宿主对 Apple Music 就是这么做的：1000ms 阈值 + 1000ms 偏移） |

### 播放器档案表（参照宿主）

宿主对 Apple Music 硬编码 `TimelineSyncThreshold=1000 / PositionOffset=1000`，其它 300/0。
我们沿用同一思路，并补上网易云的实测值。**不需要改协议**——插件可以直接读
`IGsmtcService.CurrentMediaSourceProviderInfo.Provider`，用宿主的 `PlayerIdHelper` 分类。

| 播放源（`PlayerIdHelper`） | 默认偏移 | 备注 |
|---|---|---|
| Apple Music | **+1000 ms** | 与宿主一致 |
| 网易云家族（`cloudmusic.exe` / LyricEase / HyPlayer） | **+275 ms** | 本轮真机实测 |
| QQ 音乐 / LX Music / BetterLyrics 内置 | 0 | 未实测；LX 走内存读取，位置精确 |
| 其它 / 无法识别 | 0 | — |

设置项：

| 设置 | 默认 | 说明 |
|---|---|---|
| `UseSourceProfile` | **true** | 按上表自动套用；关闭则全部按 0 |
| `PositionOffsetMs` | 0 | **手动微调**，叠加在档案偏移之上 |
| `PositionFollowThresholdMs` | 400 | 实际阈值 = 该值 **+ |档案偏移|**（否则偏移会被跟随判定纠回去） |

识别是**实时**的：切到其它播放器会自动切换档案。日志：`[pos] 播放器档案 <name> offset=<n>ms`。

实测（本机，同一进程内切换播放源）：

```
13:48:02 [pos] 播放器档案 netease offset=275ms   ← 真实网易云会话
13:48:13 [pos] 播放器档案 unknown offset=0ms     ← 切到探针（MediaPlayer）
```

### 仍待真机确认

用户此前实测需要 **+470ms** 手动手前移，但该测量早于几项修复（80ms 的 `LOOKAHEAD` 误用、
行间距公式、`has-translit` 顺序）。**请把客户端 `trim` 复位为 0 后重新判断**：

- 若已对齐 → 说明之前是上述缺陷叠加，无需偏移；
- 若仍需固定偏移 → 用 `PositionOffsetMs`（服务端、所有设备共享）而不是每台设备调 trim；
- 若偏差随时间增长 → 不是本次的问题，需要另做长窗口速率测量。

## 13. 遗留问题

1. 本次为普通 LRC 整行高亮路径；QRC 逐字回弹需用命中 QRC 的曲目复测（机理相同：音节 `--p` 与行索引同源 `nowMs()`）。
2. 本次用 MediaSessionProbe（MediaPlayer）制造 SMTC 会话；不同真实播放器 SMTC 位置刷新粒度不同，建议真机复测时同步抓一份 position CSV 对照阶梯幅值。
3. 服务端 Seek 阈值 1500ms / 浏览器兜底阈值 3000ms / 滚动重定位阈值 1000ms 为经验值，若真机出现极端漂移可微调。
4. 浏览器 `latency` 补偿仅在两端时钟差 <1.2s 时生效；真机若存在秒级时钟偏移，第二阶段后续可改为基于消息序列/往返时延的偏差估计。
5. `OnSongInfoPropertyChanged` 仍会对任意 SongInfo 属性重建快照（会重置一次位置锚点），虽非常态每秒触发，后续可一并白名单化。
