# LyricCast Handoff

> 交接时间：2026-12-13（最近一次更新）
> 当前阶段：前端模块化 S1–S10 完成；播放位置策略改为「自由运行 + 阈值内忽略」并加播放器档案偏移；19 种语言文案补齐；
> 修掉「手动滑动后远处歌词不显示/一直模糊」（§4.10，未提交）。
> 剩余：**真机复测（手机/Pad 需重新配对）**、Ordinary-LRC 降级回归、插件禁用/启用/卸载回归。

---

## 1. 一句话现状

`main` 已推到 `087ddb6`（docs）。当前代码包含：**前端模块化（S1–S10 完成）**、
**播放位置策略改为「自由运行 + 阈值内忽略」并加播放器档案偏移表**、**19 种语言文案补齐**，
以及**未提交的渲染层修复 §4.10**（手动滚动后远处行不显示 / 一直模糊）。
剩下的是**真机复测**（手机/Pad 需重新配对，且需先部署新 DLL）与几项常规回归。

---

## 2. 关键路径

| 项目 | 路径 |
|---|---|
| 工作区 | `E:\GitRepo\LyricCast` |
| 插件工程 | `LyricCast.Plugin\` |
| 网络服务 | `LyricCast.Server\` |
| 测试工具 | `Tools\`（ClientProbe / PairingProbe / LanServerProbe / MediaSessionProbe / Step5Artifacts / PlaybackClockDiagnostics / env-probe） |
| 文档目录 | `docs\`（协议、交接、任务说明在根；阶段报告在 `docs\reports\`；各步任务书在 `docs\steps\`） |
| 协议文档 | `docs\HTTP_API.md`、`docs\WebSocket_Protocol.md` |
| 阶段报告（当前权威） | `docs\reports\LyricCast_Step9_2_Pairing_Report.md` |
| 播放时钟报告 | `docs\reports\LyricCast_PlaybackClock_Investigation_Report.md` |
| 交付产物 | `LyricCast.Plugin\Dist\LyricCast.Plugin.v0.1.0.blp` |
| 宿主插件目录 | `%LOCALAPPDATA%\Packages\37412.BetterLyrics_rd1g0rsrrtxw8\LocalState\plugins\LyricCast.Plugin` |
| 宿主设置 | `%LOCALAPPDATA%\Packages\37412.BetterLyrics_rd1g0rsrrtxw8\LocalState\settings\settings.json` |
| 插件运行数据 | 插件目录下 `config\config.json`、`devices\devices.json`、`lyriccast.log` |

宿主：BetterLyrics 1.3.563.0（MSIX），AUMID `37412.BetterLyrics_rd1g0rsrrtxw8!App`
SDK 引用目录（csproj 内 `HostAppDir`）：`C:\Program Files\WindowsApps\37412.BetterLyrics_1.3.563.0_x64__rd1g0rsrrtxw8\BetterLyrics.WinUI3`

---

## 3. 构建 / 部署 / 重启

```powershell
# 构建（0 错误，警告为既存 CA1416）
dotnet build LyricCast.Plugin\LyricCast.Plugin.csproj -c Release

# 构建测试工具
dotnet build Tools\ClientProbe\ClientProbe.csproj -c Release
dotnet build Tools\PairingProbe\PairingProbe.csproj -c Release
dotnet build Tools\LanServerProbe\LanServerProbe.csproj -c Release
dotnet build Tools\MediaSessionProbe\MediaSessionProbe.csproj -c Release
```

部署到宿主（**必须先停宿主，否则 DLL 被锁**）：

```powershell
Stop-Process -Name BetterLyrics.WinUI3 -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 3

$dst = "$env:LOCALAPPDATA\Packages\37412.BetterLyrics_rd1g0rsrrtxw8\LocalState\plugins\LyricCast.Plugin"
$src = "LyricCast.Plugin\bin\Release\net10.0"
Copy-Item "$src\LyricCast.Plugin.dll","$src\LyricCast.Server.dll","$src\LyricCast.Plugin.deps.json","$src\LyricCast.Plugin.runtimeconfig.json" -Destination $dst -Force
Copy-Item "$src\Langs" -Destination $dst -Recurse -Force

# 校验哈希一致
foreach($f in 'LyricCast.Plugin.dll','LyricCast.Server.dll'){
  "$f same=$((Get-FileHash "$src\$f").Hash -eq (Get-FileHash "$dst\$f").Hash)"
}

# 启动宿主
Start-Process "explorer.exe" -ArgumentList 'shell:AppsFolder\37412.BetterLyrics_rd1g0rsrrtxw8!App'
```

验证服务是否起来：

```powershell
Get-NetTCPConnection -LocalPort 41234 -State Listen
Invoke-WebRequest http://127.0.0.1:41234/admin -UseBasicParsing | Select-Object StatusCode
```

重建 `.blp`（4 个程序文件 + 19 个 `Langs/*.json`，共 23 条目）：

```powershell
$stage = Join-Path $env:TEMP "lc-blp-stage"; Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue; New-Item -ItemType Directory $stage | Out-Null
$src = "LyricCast.Plugin\bin\Release\net10.0"
Copy-Item "$src\LyricCast.Plugin.dll","$src\LyricCast.Plugin.deps.json","$src\LyricCast.Plugin.runtimeconfig.json","$src\LyricCast.Server.dll" -Destination $stage
Copy-Item "$src\Langs" -Destination $stage -Recurse
$out = "LyricCast.Plugin\Dist\LyricCast.Plugin.v0.1.0.blp"; Remove-Item $out -Force -ErrorAction SilentlyContinue
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $out, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Remove-Item $stage -Recurse -Force
```

> HTML 是 `LyricCast.Server.dll` 的嵌入资源（`wwwroot\index.html`、`wwwroot\admin.html`），`.blp` 不需要单独带 `wwwroot`。

---

## 4. 认证架构（当前实现）

```
手机浏览器
  POST /api/pair {code, deviceName}
    → 200 + Set-Cookie: lyriccast_device=<43 字符 Base64Url>; HttpOnly; SameSite=Lax; Path=/; Max-Age=2592000
  GET /api/state  /api/cover  /ws   → 设备 Cookie
```

| 凭证 | 载体 | 生命周期 | 存储 |
|---|---|---|---|
| 配对码 | `/admin` 页面显示，用户手输 | 180 秒、一次性、8 位（32 字符集，无 0/1/I/O） | 仅内存 |
| 设备凭证 | `lyriccast_device` Cookie | 30 天，不滑动续期，可撤销 | 服务端只存 SHA-256 摘要 |
| 旧 AccessToken | `Authorization: Bearer` 或 `lyriccast_token` Cookie | 过渡期 | `config/config.json` |

关键实现：

- 统一认证入口：`LyricCast.Server\Auth\AuthService.cs`
- 配对码状态机/限速/原子消费：`Auth\PairingCodeManager.cs`
- 设备记录/摘要校验/原子落盘：`Auth\DeviceStore.cs`
- 路由、管理接口、撤销关连接：`LyricCastServer.cs`
- 手机页面：`wwwroot\index.html`
- 管理页面：`wwwroot\admin.html`
- 设置页入口：`Plugin.cs` 的 `ActionSettingDef` → 打开 `http://127.0.0.1:<port>/admin`

管理接口边界：

- 仅回环；`/api/admin/*` 还要求 `X-LyricCast-Admin: 1`；每分钟 120 次限速
- 全局 Host / Origin 校验同样作用于管理请求
- 安全头：CSP（含 `frame-ancestors 'none'`）、`X-Frame-Options: DENY`、`no-store`、`no-referrer`、`nosniff`
- **回环不是管理员身份认证**，本机其他进程仍可访问（页面已写明）

---

## 4.5 播放时钟与歌词回弹修复（2026-12-09）

问题：真机歌词偶发回弹（向前→突然后退→再向前）。完整调查与数据见 `docs\reports\LyricCast_PlaybackClock_Investigation_Report.md`。

已改文件（均已构建/部署/loopback 回归通过）：

| 文件 | 关键改动 |
|---|---|
| `LyricCast.Plugin/Runtime/PluginRuntime.cs` | ① 宿主属性白名单化（忽略每秒变化的 `ScrobbledDuration` 等）；② 进度统一走 `BroadcastProgress`，跳变 >1500ms 改发 `playback`；③ `state` 广播前投射快照位置 |
| `LyricCast.Plugin/Runtime/SnapshotStore.cs` | `ResolvePosition`：宿主冻结值不再重置锚点，只有切歌/真 Seek 才重锚 |
| `LyricCast.Server/Models/Snapshot.cs` | `PlaybackSnapshot.Project(nowUnixMs)` |
| `LyricCast.Server/LyricCastServer.cs` | `hello` 与 `GET /api/state` 投射到当前时刻 |
| `LyricCast.Server/wwwroot/index.html` | 单调时钟 `performance.now()`；去掉 800ms Seek 阈值改低增益平滑校准；`?diag=1` 只读诊断；**逐条到达延迟补偿**（`skew − 时钟偏移`，每 20s 探一次 RTT 估计 OWD） |

WebSocket 协议与 DTO 字段**未改动**。`.blp` 已重建（23 条目）。

回归数据（loopback，70s）：残留偏差 p50 0.20ms / p95 0.60ms；|diff|>200ms 的事件从 11 次降到 1 次（仅音轨循环）；Seek 全部走 `playback` 消息。

真机实测：手机 `real-phone-diag.csv`（修复前，墙钟慢 339ms → 补偿生效率 **0.8%**，显示滞后 p50 **85ms**）；修复后 `real-phone-diag2.csv`（手机，生效率 **97.8%**，滞后 p50 0.4ms / 稳态 p95 9.1ms）与 `real-pad-diag.csv`（Pad，墙钟快 3828ms，生效率 **95.6%**，稳态 p95 17.3ms）。
收尾修复：① 首次 HTTP 探测直接给时钟偏移初值（消除开头 ~10s 学习期）；② `applySnapshot` 同样补偿到达延迟（消除连接/切歌瞬间 199ms 滞后）；③ 时钟偏移改用**往返最小 RTT 采样**估计（旧的低分位法在 Pad 上被双峰 RTT 带偏，补偿量在 6~286ms 间振荡）；④ 新增手动微调 `trimMs`（−500…+500ms，存 `localStorage['lc.trim']`，入口在 `?diag=1` 面板），用于抵消蓝牙音频延迟。
真机第三轮：手机 100% 生效、滞后 p50 0.1ms / p95 5.8ms；Pad 生效 100%、滞后 p50 −0.1ms / p95 42ms（振荡已修，观感待用户用 trim 确认）。
修复后按真机条件模拟（墙钟 −350ms + 单向 40ms）：补偿生效率 **94%**（前 7s 为学习期），显示滞后 p50 **1.6ms** / p95 6.3ms，无回退、行索引严格单调。

调试开关：`http://<host>:41234/?diag=1`，右下角「诊断」按钮可导出 CSV；分析用 `Tools\PlaybackClockDiagnostics\analyze-diag.mjs`。
复现真机条件：`Tools\PlaybackClockDiagnostics\cdp-diag-phone-sim.ps1 -ClockSkewMs -350 -NetLatencyMs 40`。

---

## 4.6 Web UI 升级（2026-12-10，参照 Ruytha/lyric-player）

只改表现层 `LyricCast.Server/wwwroot/index.html`，**未动**协议 / DTO / PlaybackClock / 配对 / 诊断。详见 `docs/reports/LyricCast_UI_Upgrade_Report.md`。

- 滚动：整轨 CSS 过渡 → **每行一个解析式阻尼弹簧**（闭式解、与帧率无关），焦点切换时 45 ms 阶梯级联
- 层次：6 档 `--o / --b`（透明度 / 模糊），已唱过的行再多退一档；`d >= 6` 直接 `visibility:hidden`
- 逐字：由“每词各自一条渐变”改为**单条连续前沿**扫描整行（按阅读顺序累计宽度，换行仍正确）；`--p / --g` 统一用 px 并钳制到 `±(w+g)`
- 背景：封面 → 12×12 采样 → 两个主色写入 `.haze` 的 `--c1/--c2`，26 s 慢速漂移（纯 canvas 2D）
- 配色：由封面主色派生 `--warm/--hot/--dim/--ash/--muted`（黑白封面回落默认暖橙）
- 封面改为圆角矩形（不再是唱片）；移除当前行左侧竖线
- 手势滚动：拖动（1:1 + 橡皮筋）/ 惯性 / 3 s 后恢复自动跟随
- 间奏点：空档 ≥3.5 s 时在后一行上方显示三颗呼吸点，相位由绝对时间推导（Seek 自动重开）
- 词级动效：唱到的词上浮 0.05em；音节 ≥620 ms 时做 swell
- 新增本地 UI 夹具 `Tools/PlaybackClockDiagnostics/ui-harness.mjs`（假 WS 服务，全逐字 + 长间奏），
  配合 `cdp-ui-shot.ps1 -Url ...` 可在不依赖宿主的情况下验证渲染层
- 修 `LOOKAHEAD_MS` 误用于当前行（每次换行提前 80ms）与空档中行尾停半亮
- 新增插件设置 **`PositionOffsetMs`**（−2000…2000，正值=提前，立即生效）：手动兜底偏移，
  服务端统一应用，所有设备共享；客户端 `trimMs` 可叠加
- 新增插件设置 **`PositionFollowThresholdMs`**（默认 400，0=总是跟随）：阈值内**自由运行**、
  只在大偏差时纠偏。原因是宿主（BetterLyrics）自己的歌词视图就是「自由运行 + 阈值内忽略」
  （非 Apple Music 默认 300ms）；实测 MediaPlayer 的 `CurrentPosition` 约 **10s 才更新一次**
  且与 1× 自由运行的偏差 **≤21ms**，所以「持续跟随上报值」既无必要也会引入量化相位偏差。
  真机复测：用户需 +250~300ms → 判定为网易云上报位置**固定落后约 275ms**
  （恰好低于宿主的 300ms 阈值，所以宿主"无感"）。已在本机 `config.json` 设为
  `PositionOffsetMs = 275`；**客户端 `trim` 必须复位为 0**，否则会叠加成 ~550ms 提前
- 顺带修复：`PositionOffsetMs` 原先会被 `ResolvePosition` 的跟随判定当成漂移逐步纠回
  （`_current.PositionMs` 含偏移 → `predicted` 也含偏移）。现在比较统一在「宿主坐标系」，
  偏移只在 `Rebuild` 出口叠加一次
- **播放器档案表**（`Runtime/SourceProfile.cs`，参照宿主）：Apple Music +1000ms、
  网易云家族 +275ms、其它 0；设置 `UseSourceProfile` 默认开、`PositionOffsetMs` 变为
  叠加其上的手动微调；实际跟随阈值 = `PositionFollowThresholdMs + |档案偏移|`。
  识别实时生效（读 `CurrentMediaSourceProviderInfo.Provider` + 宿主的 `PlayerIdHelper`），
  **未改协议**。日志：`[pos] 播放器档案 <name> offset=<n>ms`
- 新增设置的三条文案已补进 **全部 19 个 `Langs/*.json`**（此前只有 `SettingTextFallbacks` 里的英文兜底，
  所以设置页显示英文）。**踩坑**：`Langs` 是 `PreserveNewest` 随构建复制到 `bin` 的，
  改完语言文件必须 `dotnet build` 再部署，否则拷过去的是旧文件
- 横屏：`orientation: landscape` 双栏（左封面信息 / 右歌词），不是旋转竖屏
- `prefers-reduced-motion` 直接落位、关模糊与漂移

实测：60.1 fps / 模糊层 6 / 隐藏行 50 / 0 运行时错误；播放时钟残留偏差 p50 0.20 ms、p95 0.60 ms，行索引倒退 0。

新增工具：`Tools/PlaybackClockDiagnostics/cdp-ui-shot.ps1`（竖/横屏截图）、`cdp-ui-check.ps1`（帧率+模糊层+错误）。

---

## 4.7 切歌后固定滞后修复（2026-12-10，已真机验证）

真机（网易云）现象：切歌后固定滞后约 470ms，手动 seek 一次即永久恢复。

根因：`SnapshotStore.ResolvePosition` 的粘滞规则「宿主前进也不重锚」，导致切歌瞬间
锚到错误的起点（宿主常报 0 或旧值）后，误差被永久冻结；470ms < 1500ms 的 seek 阈值，
永远不会自愈。

修复：冻结才插值；宿主给出新值即校正 —— seek（≥1500ms）一步重锚、切歌后前 3 条采样
直接硬对齐、偏差 <40ms 直接采用、其余按 45% 收敛（单次 ≤150ms）。
新增 `[pos] seek 重锚 / 切歌对齐 / 收敛` 三类日志。

回归（60s 正常播放）：`|diff|` p50 0.30ms / p95 4.30ms，校准步长 −0.8…+0.7ms，行索引倒退 0；
正常播放期间无 `[pos]` 事件（不刷屏）。

**待办**：真机复测前先把 `trimMs` 复位为 0（否则会变成提前 470ms）。

---

## 4.8 前端模块化 S1–S10（2026-12-10，已完成）

`LyricCast.Server/wwwroot/index.html` 改为**构建产物**，源码在 `LyricCast.Server/frontend/`：

```powershell
cd LyricCast.Server\frontend
npm ci            # 只有 esbuild 一个 devDependency
npm run build     # → ../wwwroot/index.html（单文件，内联 CSS/JS）
```

- 产物仍是**一个 HTML、零外部资源**（服务端零改动、DLL 仍内嵌单个 `index.html`）。
- 选内联而非 `app.js`+`app.css`：服务器每请求一个 TCP 连接且 `no-store`，
  实测新连接 RTT 手机 51ms / Pad 285ms，拆 3 个请求会让 Pad 冷加载 +570ms。
- 实测 A/B：传输 78.8 → 70.8 KB（−10%），请求数不变 2；FCP 48→52ms、LCP 68→68ms、
  首次歌词 27.4→30.2ms（均在 +15ms 阈值内）；帧间隔 p50/p95/mean 完全一致。
- 注意：esbuild 会丢弃普通注释，注释只在 `frontend/src` 维护；**不要手改 `wwwroot/index.html`**。
- **S2 已完成**：`src/spring.js`（`solveSpring` + `class Spring`，105 行）独立成模块，
  产物 70.7 KB，7/7 功能冒烟通过，真实宿主 59.6fps / `|diff|` p50 0.40ms / 0 倒退。
- 新增 `Tools/PlaybackClockDiagnostics/cdp-ui-func.ps1`：不依赖宿主的功能冒烟（手势/间奏/词级）；
  `ui-harness.mjs` 改为每连接从 0 计时，间奏场景可重复。
- **S3 已完成**：`src/clock.js`（`class PlaybackClock`，288 行）独立成模块，对外只暴露
  `nowMs / isPlaying / onSnapshot / onPosition / setPlaying / recalibrate / getTrim / setTrim /
  probeRtt / startProbing / stopProbing`。app.js 1759 → 1570 行。
  语义回归：暂停 4s 内 `nowMs` 变化 **0ms**、播放推进中位 1013ms/s、trim 立即生效、
  `|diff|` p50 0.40ms、seek/切歌跳转符合预期、60.2fps、0 错误。
- **S4 已完成**：`src/lyrics-data.js`（128 行，`tokenize` / `prepareLines` / `INTERLUDE_MIN_MS`），
  纯数据层；`buildLines` 只做 DOM。app.js 1570 → 1532 行。7/7 冒烟通过、
  真实宿主 60.1/60.3fps、`|diff|` p50 0.20ms、0 倒退。
- 三个 csproj 的 `Authors`/`Company`/`Copyright` 统一为 **FrandreJoestar**，
  `RepositoryUrl` 修正为 `github.com/FrandreJoestar/LyricCast`。
- **S5 已完成**：`src/renderer.js`（`class LyricsRenderer`，607 行）承载歌词 DOM/排版/层次/
  逐字遮罩/间奏点/每帧更新，**不持有时钟**（`update(dt, now)` 由 app 传入）。
  `seekScroll` 跨层标志位已换成 `renderer.requestSeekLayout()`。app.js 1532 → 1032 行。
  迁移中发现并修复「行高在 applyLayout 之后才稳定 → 后续行错位」：① `has-translit`
  改到测量前应用；② `.track` 加 ResizeObserver 兜住字体/换行/音译开关引起的高度变化
  （顺带修掉「点音译开关不重排」的旧 bug）。
  回归：7/7 冒烟、60.1/60.2fps、`|diff|` p50 0.40ms、0 倒退、竖/横屏截图一致。
- **S6 已完成**：`src/gesture.js`（`class ScrollGesture`，237 行）承载拖动/惯性/橡皮筋/
  3s 恢复跟随，位移统一走 `renderer.setScrollOffset`；app.js 1034 → 858 行。
  同轮修复**行间距根因**：`computeTargets` 向上推导时用了 `lines[i+1].h` 而非 `lines[i].h`，
  相邻行高度不同时（译文换行）会累积错误间距 → 间歇性重叠（S1 之前就存在的老 bug）。
  修复后相邻行 `pitch − h` 全部等于 gapPx（spread = 0）。
  `cdp-ui-func.ps1` 新增「相邻行间距一致」不变量检查，8/8 PASS。
- **S7 已完成**（合并迁移、职责独立）：`src/ambient.js`（135 行，封面取色/配色）、
  `src/ui.js`（113 行，状态栏/歌曲/封面/配对面板/音译）、`src/diag.js`（357 行，`?diag=1`，
  未开启返回 null）。renderer 新增 `lineMeta()`，诊断不再直接读 `lines`/`activeIndex`。
  app.js **858 → 328 行**。回归：cdp-ui-func 9/9、60.1fps、`|diff|` p50 0.40ms、0 倒退。
- **S9 已完成**：CSS 拆为 `styles/{tokens,base,ambient,layout,lyrics,pairing,responsive}.css`，
  `main.css` 只做 `@import`；产物 `<style>` 去注释压空白后**逐字节一致（9163 = 9163）**。
- **S10 已完成（模块化收尾）**：
  - 结构：`src/` 9 个文件 + `styles/` 8 个文件，共 2606 行；产物 2622 行 / 83.4 KB
  - 构建：仅 `esbuild@0.25.10`（dev），连续两次构建 sha256 一致；产物无 import/require
  - 约束：`renderer/lyrics-data` 无 `Date.now/performance.now`；`git diff c24c5e0..HEAD`
    未触及 `LyricCast.Server/*.cs`、`Auth/*`、插件逻辑、协议文档
  - 性能 A/B：传输 78.8 → 83.7 KB（+6.2%，阈值 +10%）；请求数不变；首次歌词 34.4/37.5 → 23.0/30.0 ms
  - 真机：9/9 冒烟、60.1fps、0 错误、`|diff|` p50 0.10ms、seek/切歌行序列符合预期
  - **改页面请改 `LyricCast.Server/frontend/`，`wwwroot/index.html` 是构建产物**

---

## 4.9 本次工作总览（2026-12-10 ~ 12-13）

按主题归档，细节见对应报告：

| 主题 | 关键点 | 文档 |
|---|---|---|
| **前端模块化 S1–S10** | 源码拆到 `LyricCast.Server/frontend/`（9 个 JS + 8 个 CSS），esbuild 打包后**仍内联成单个 `index.html`**（保持 1 个请求）；`wwwroot/index.html` 是产物 | `docs/reports/LyricCast_Frontend_Modularization_Plan.md` §5 |
| **歌词回弹 / 时钟** | 服务端属性白名单、`ResolvePosition` 位置连续性、`Project()`、逐条到达延迟补偿、`?diag=1` 诊断、客户端 trim | `docs/reports/LyricCast_PlaybackClock_Investigation_Report.md` |
| **位置跟随策略** | 改为「**自由运行 + 阈值内忽略**」（对齐宿主 `NowPlayingCanvas` 的做法），新增 `PositionFollowThresholdMs`（默认 400，0=总是跟随） | 同上 §12.9 |
| **播放器档案偏移** | 按 `PlayerIdHelper` 分类自动偏移：Apple Music +1000ms、**网易云 +275ms（实测）**、其它 0；`UseSourceProfile` 默认开，`PositionOffsetMs` 作为叠加微调 | 同上 §12.9 |
| **i18n** | 新增设置的三条文案补齐到 19 个 `Langs/*.json` | 提交 `6c86d99` |

**改页面的入口**：`LyricCast.Server/frontend/`（`npm ci && npm run build` → 覆盖 `wwwroot/index.html`）。
`Langs` 随构建复制到 `bin`，**改完必须重新 `dotnet build` 再部署**。

**本机当前配置**（`plugins/LyricCast.Plugin/config/config.json`，未入库）：
`PositionOffsetMs=0`、`UseSourceProfile=true`（即网易云走档案 +275ms）。

---

## 4.10 手动滚动后远处歌词不显示（2026-12-13，前端 bug 修复）

真机现象：手指手动上下滑动后，滑到屏幕里的**靠前/靠后的歌词仍然模糊、甚至完全不显示**（看着像“没加载”）。
数据全在客户端，与协议 / 服务端 / 时钟无关。

根因（两个，都在 `frontend/src/renderer.js`）：

1. `setScrollOffset` → `_invalidateNear()` 只把**焦点行 ±11 行**标记 `needsWrite`，所以手动位移只重写了
   附近行的 transform；远处行仍带着旧的 `manualOffset`，被“落在了原地”（所以滑过去看到的是旧的/空的）。
2. 层次（`--o` 透明度 / `--b` 模糊 / `visibility:hidden`）用的是**行索引到播放行的距离**，
   而且只在播放行变化时才重算。滚到 d≥2 的行就是模糊、d≥6 直接隐藏 → 永远看不清。

修复：

- `setScrollOffset` 改用 `scrollDirty` 标记：位移变化的那一帧**整轨所有行**重写 transform（`stepSprings`）。
- 新增 `_tierLine(base)`：平时返回播放行；手动滚动（`manualOffset≠0`）时返回**视觉焦点行**
  （屏幕上最靠近 38% 关键线的那一行，用 `spring.value + manualOffset + h/2` 算），
  并用 `TIER_HYST = 0.25` 行距做迟滞，避免相邻行之间来回跳。
- `applyTiers` 从「`posLine` 变化时」改为「焦点行变化时」触发（`tierAnchor`），
  与「已播完」填充的 `styleLine` 解耦。
- CSS：`.viewport.manual .line{transition-duration:.12s}`——手动滚动时层次跟着手指走，
  不再是 0.45s 的淡入/去模糊（滑过去看到“还在模糊”的另一个原因）。

验证（本地夹具 + headless Edge，不依赖宿主）：

```powershell
node Tools\PlaybackClockDiagnostics\ui-harness.mjs   # 假 WS 服务:41999
pwsh -NoProfile -File Tools\PlaybackClockDiagnostics\cdp-ui-scroll.ps1
```

新增回归脚本 `Tools/PlaybackClockDiagnostics/cdp-ui-scroll.ps1`（16 项）：滚轮向后 / 手指拖动向前 /
惯性滑动三种场景下，断言「可读区内没有 hidden 行、没有 opacity<0.09 的行、焦点行 opacity≥0.95 且无 blur」
以及停手后回到自动跟随。修复前 5 项 FAIL，修复后 **16/16 PASS**。
回归：`cdp-ui-func.ps1` 9/9 PASS（含行间距 spread=0）、`cdp-ui-check.ps1` 60.1fps / 模糊层 6 / 0 错误；
拖动期间实测帧间隔 p50 16.7ms、p95 16.8ms（整轨每帧写 transform 没有代价问题）。

产物已重新构建（`npm run build` → `wwwroot/index.html` 85.3 KB），`dotnet build -c Release` 0 错误；
**需停宿主 → 复制 DLL → 重启宿主后才生效**（HTML 内嵌在 `LyricCast.Server.dll` 里）。

---

## 5. 已验证（可复述）

- `Tools/PairingProbe`：52/52 PASS（P1–P9、D1–D9、A1–A8、W1–W8；含 6 并发只成功 1 个、损坏文件保留、管理限速、过期设备重启后仍无效）
- `Tools/LanServerProbe`（已改为新认证模型）：插件服务相关用例全部 PASS；仅 3 条 **HttpListener** 失败属本机 URL ACL 环境限制，与本项目服务无关
- 真实宿主：
  - 未认证 `/api/state` → 401；`?token=` → 401；设备 Cookie → 200
  - `/admin` 安全头齐全；管理接口缺自定义头 → 403
  - 配对 → 200 + 43 字符 Cookie；`ClientProbe --pair` 4 个 WS 客户端 + 每秒 HTTP 轮询全 200
  - `--churn 20` → 20/20 成功
  - 切歌（Jealousy → SUPERPOWER）、逐字高亮、seek：46 次 DOM 采样 `aheadFilled=0`、`behindUnfilled=0`
  - 撤销 3 台设备 → 全部 401；宿主重启后设备仍有效
  - 部署 DLL 哈希与 Release 构建一致
- CDP 手机尺寸流程（**无头 Chromium 模拟，不是真机**）：
  - 首访显示配对面板 → 配对后 48 行 → 刷新保持 → 撤销后回落配对

证据截图：`Tools\Step5Artifacts\step9-phone-pairing.png`、`step9-phone-connected.png`、`step9-admin-1280x800.png`

---

## 6. 未完成 / 下一步

按优先级：

1. **真实手机/Pad 测试（用户负责，未验证）**
   - ⚠️ 受测试影响，插件目录 `devices/devices.json` 中的真机凭证已被清理，**需要重新配对**
     （`http://127.0.0.1:41234/admin` 取 8 位配对码）
   - 客户端 `?diag=1` 面板里的「歌词偏移」需**复位为 0**（现在由播放器档案自动给网易云 +275ms）
   - 首次访问配对、刷新保持、关闭浏览器重开仍有效、撤销后回落配对
   - 不要用 CDP 结果替代真机结论
   - **歌词回弹 / 时延诊断**：手机打开 `http://<IP>:41234/?diag=1` 连续播放 3 分钟 → 导出 CSV → `node Tools\PlaybackClockDiagnostics\analyze-diag.mjs <csv>`；重点看 `compensation active ratio` 与 `RTT max`（步骤见报告 §12.4）
2. **普通 LRC 降级回归**
   - Step 8 验证过；本轮未重复。若需复测：临时把宿主 `settings.json` 的歌词源限制为只返回普通 LRC 的 Provider，测完恢复（Step 8 报告有记录），或直接确认 `hasWordByWord=false` 时页面按行高亮
3. **插件禁用 / 启用 / 卸载回归**
   - 本轮未重复（托盘窗口无 UIAutomation 可访问控件，设置窗口需手动操作）
   - Step 8 已用 A–G 7 种场景验证同一停止/卸载代码路径；Step 9.2 对 `StopAsync` 仅新增 `_pairing.Clear()`
   - 若要重测：设置页禁用 → 启用 → 直接卸载；观察 UI 是否卡死、端口是否释放、`devices.json` 是否保留
4. **通过设置页文件选择器安装 `.blp`**
   - WinUI 文件选择器无法脚本点击，仍未自动化；`.blp` 本身已通过解压校验
5. **旧 AccessToken 移除（后续阶段）**
   - 条件：手机端全部使用设备 Cookie；无客户端依赖 `/?token=` 迁移
   - 动作：删除 `AuthService` 的 Legacy 分支与首页 302 入口

---

## 7. 测试工具用法

```powershell
# 配对码在管理接口读取（不需要登录，只要回环 + 自定义头）
$h = @{ 'X-LyricCast-Admin' = '1' }
$p = Invoke-RestMethod "http://127.0.0.1:41234/api/admin/pairing/regenerate" -Method Post -Headers $h

# 新设备配对 + 4 个 WS 客户端 + 每秒 HTTP 轮询
dotnet Tools\ClientProbe\bin\Release\net10.0\ClientProbe.dll 127.0.0.1:41234 --pair $p.code 12 4

# 旧令牌模式（从插件配置读取，避免令牌进命令行历史）
$cfg = "$env:LOCALAPPDATA\Packages\37412.BetterLyrics_rd1g0rsrrtxw8\LocalState\plugins\LyricCast.Plugin\config\config.json"
dotnet Tools\ClientProbe\bin\Release\net10.0\ClientProbe.dll 127.0.0.1:41234 --config $cfg 2 1 --churn 20

# 安全矩阵（独立临时端口，不依赖宿主）
dotnet Tools\PairingProbe\bin\Release\net10.0\PairingProbe.dll
dotnet Tools\LanServerProbe\bin\Release\net10.0\LanServerProbe.dll

# 创建真实 SMTC 会话 + seek 时间线（连续播放）
& "Tools\MediaSessionProbe\bin\Release\net10.0-windows10.0.26100.0\MediaSessionProbe.exe" continuous song "SUPERPOWER" "VALORANT / KISS OF LIFE / 段宜恩" seekplan "20:120;35:10;50:65"
```

CDP 脚本必须用 PowerShell 7（`pwsh`），且先 `regenerate` 配对码：

```powershell
pwsh -NoProfile -File Tools\Step5Artifacts\cdp-pairing-check.ps1
```

---

## 8. 已知坑

1. **DLL 被锁**：宿主运行时无法覆盖插件目录 DLL；必须 `Stop-Process -Name BetterLyrics.WinUI3` 后再复制。
2. **宿主进程名**：`BetterLyrics.WinUI3`（不是 `BetterLyrics`）。
3. **端口**：默认 41234；旧进程可能占用，先确认 `Get-NetTCPConnection -LocalPort 41234 -State Listen`。
4. **配对码 180 秒**：宿主启动后过一会儿就变 `Expired`；测试前先 `regenerate`。
5. **旧 `?token=` 不能再用于 API/WS**：只做首页 302 迁移；测试认证请用设备 Cookie 或 `Authorization: Bearer`。
6. **CDP 脚本**：`cdp-mobile-shot.ps1` 等使用 PowerShell 7 语法，必须 `pwsh`；`cdp-pairing-check.ps1` 依赖页面同源管理接口读取配对码。
7. **探针数据目录**：`LanServerProbe` / `PairingProbe` 使用临时目录，避免污染 `Path.GetTempPath()\lyriccast-server`；`Step5SecurityProbe` 每次运行会创建并清理自己的临时目录。
8. **HttpListener 探针失败**：`wildcard(+)` / `lan-ip` 启动被拒与 `AcceptWebSocketAsync` 阻塞是本机环境问题，忽略即可，不要误判为服务回归。
9. **不要提交**：`config/config.json`、`devices/devices.json`、`*.log`、`BetterLyrics/`、`LyricCast/`（已在 `.gitignore`）。

---

## 9. Git 状态

- 远程：`https://github.com/FrandreJoestar/LyricCast.git`
- 分支：`main`，最新提交 **`6c86d99`**（i18n），工作区干净、与 origin 同步
- 近期提交轨迹：`4aa9e8b` S6 → `c7bff13` S5 → `f24a804` S7 → `ac5f0a8` S9 → `2db77fb` S10 →
  `8ee7834` 自由运行策略 → `38f2887` 偏移不被吃掉 → `06fd6af` 播放器档案 → `6c86d99` i18n
- 已排除：上游 `BetterLyrics/`、旧原型 `LyricCast/`、`bin/obj`、日志、配置与设备文件、
  `frontend/node_modules`

---

## 10. 读代码顺序建议

1. `docs/reports/LyricCast_Step9_2_Pairing_Report.md`（现状 + 安全边界 + 未完成项）
2. `docs/reports/LyricCast_PlaybackClock_Investigation_Report.md`（歌词回弹 / 播放时钟 / 时延补偿）
3. `docs/HTTP_API.md`、`docs/WebSocket_Protocol.md`
4. `LyricCast.Server/LyricCastServer.cs`（路由、管理接口、WS 握手、撤销）
5. `LyricCast.Server/Auth/*.cs`（配对码、设备存储、统一认证）
6. `LyricCast.Server/wwwroot/index.html`（配对面板、校验、重连、播放时钟、诊断）
7. `LyricCast.Plugin/Plugin.cs`、`Runtime/PluginRuntime.cs`、`Runtime/SnapshotStore.cs`（设置页 Action、服务生命周期、快照与位置锚点）
8. `docs/reports/LyricCast_Step8_Bugfix_Report.md`（卸载死锁、Seek 状态修复、资源键问题）
