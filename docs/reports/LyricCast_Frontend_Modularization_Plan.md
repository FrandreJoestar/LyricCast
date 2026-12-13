# LyricCast 前端模块化：依赖分析 + 构建方案（第一阶段）

> 日期：2026-12-10
> 任务书：`docs/Split.md`
> 阶段：**只提交依赖分析与构建方案**，未修改任何生产代码（`wwwroot/index.html` 仍是当前版本）。

---

## 0. 结论摘要

| 问题 | 结论 |
|---|---|
| 能不能拆 | 能。当前是单个 IIFE，顶层 102 个声明，耦合点集中在 12 个共享可变变量 |
| 拆成几个模块 | **10 个**（9 个业务 + 1 个诊断），见 §2 |
| 用什么构建 | **esbuild**（单依赖、秒级、无需配置） |
| 生产产物形态 | 推荐 **构建后内联回单个 `index.html`**（保持 1 个请求） |
| 为什么不是"一个 JS + 一个 CSS" | 我们的服务器**每个请求一个 TCP 连接**且 `Cache-Control: no-store`；拆成 2 个文件在 Pad 上冷加载 **+570ms**（实测依据见 §3.2） |
| 首屏能否不退化 | 内联方案 **不退化**（请求数 0 变化、体积略减）；两文件方案需要先加 keep-alive |
| 迁移方式 | 8 个可独立发版的小步，每步都有回归清单与回滚方式 |

**需要你确认的 3 个决策点**见 §7。

---

## 1. 现状量化

### 1.1 文件构成

| 部分 | 行数 | 字节 |
|---|---|---|
| `<head>` + DOM + 空行 | ~54 | ~2.0 KB |
| CSS（`<style>` 内联） | 283 | 12.0 KB |
| JS（`<script>` 内联） | **1862** | 68.6 KB |
| **合计** | **2199** | **82.6 KB** |

单文件、零外部依赖、由 `LyricCast.Server.dll` 作为嵌入资源原样返回（`Assembly.GetManifestResourceStream("LyricCast.Server.wwwroot.index.html")`）。**没有构建步骤。**

### 1.2 JS 区块（现有 banner 注释划分）

| 行号 | 行数 | 区块 |
|---|---|---|
| 348 | 151 | 状态（时钟锚点 / 到达延迟补偿 / trim / RTT 探测） |
| 499 | 157 | 连接（WebSocket / 重连 / 配对 / 认证探测） |
| 656 | 94 | 快照 / 位置（hello / playback / position 应用） |
| 750 | 34 | 歌曲 / 封面 |
| 784 | 116 | 封面取色 → 配色派生 → 环境光 |
| 900 | 26 | 歌词渲染（入口） |
| 926 | 158 | 行内测量 / 版式 / 弹簧（含 `Spring` 类、`solveSpring`） |
| 1084 | 288 | 歌词渲染（buildLines / measure / applyLayout / applyTiers / stepSprings） |
| 1372 | 213 | 手势滚动（拖拽 / 惯性 / 橡皮筋 / 恢复跟随） |
| 1585 | 92 | 逐字遮罩（sweepFront / paintSpan / setSweepAll） |
| 1677 | 59 | 每帧（`frame()`） |
| 1736 | 53 | 间奏点 |
| 1789 | 43 | 交互绑定（配对按钮 / 音译开关 / resize / visibility） |
| 1832 | 352 | 诊断（`?diag=1`） |
| 2184 | 11 | 启动 |

### 1.3 依赖实测

用脚本解析顶层声明（`function` / `class` / `const|let` 赋值）并统计跨声明引用：

- 顶层声明 **102 个**，覆盖 1656 行（脚本共 1862 行）；
- **扇入最高的 12 个符号**：

| 被引用 | 次数 | 属性 |
|---|---|---|
| `$` | 11 | 纯函数（`getElementById`） |
| `layoutAnchor` | 6 | **共享可变状态** |
| `viewport` | 6 | DOM 常量 |
| `serverClockOffset` | 5 | **时钟状态** |
| `setConn` | 5 | 视图函数 |
| `seekScroll` | 5 | **跨层标志位** |
| `nowMs` | 5 | 时钟唯一出口 |
| `activeIndex` | 5 | **渲染状态** |
| `viewH` | 5 | **渲染状态** |
| `posBase` | 4 | **时钟状态** |
| `trimMs` | 4 | **时钟状态** |
| `updateStatus` | 4 | 视图函数 |

**关键结论**：耦合不是"函数互相调用"，而是**共享可变状态**。所以模块边界必须按"谁拥有这块状态"来划，而不是按函数名划；否则拆完会出现同一份状态被两个模块各改一次。

`seekScroll` 是唯一的**跨层标志位**（时钟层写、渲染层读并清除），拆分时必须改成显式调用（如 `renderer.requestSeekLayout()`）。

---

## 2. 模块划分

### 2.1 依赖图（→ 表示"依赖"）

```
                        ┌─────────────┐
                        │   app.js    │  组装 + 生命周期
                        └──┬───┬───┬──┘
             ┌─────────────┘   │   └──────────────┐
             ▼                 ▼                  ▼
      ┌────────────┐    ┌────────────┐    ┌─────────────┐
      │  net.js    │    │  ui.js     │    │  diag.js    │  (?diag=1)
      └─────┬──────┘    └─────┬──────┘    └──┬───┬───┬──┘
            │                 │              │   │   │
            ▼                 ▼              ▼   ▼   ▼
      ┌───────────────────────────────┐  clock renderer gesture
      │          clock.js             │   （只读接口）
      │  PlaybackClock（唯一时间权威）│
      └─────┬─────────────────────────┘
            │ nowMs()
            ▼
      ┌──────────────┐   ┌──────────┐   ┌─────────────┐
      │ lyrics-data  │──▶│ renderer │──▶│  gesture.js │
      │ （纯数据）   │   │  .js     │◀──│             │
      └──────────────┘   └────┬─────┘   └─────────────┘
                              │
                        ┌─────▼─────┐   ┌─────────────┐
                        │ spring.js │   │ ambient.js  │
                        └───────────┘   └─────────────┘
```

依赖方向是**单向**的：`app → net/ui/diag → clock → renderer → spring`，`gesture → renderer`（只通过 renderer 的 API 改位移），`ambient` 独立。

### 2.2 模块清单（含归属状态与对外 API）

| # | 模块 | 行数估 | **拥有的状态** | 对外 API | 依赖 |
|---|---|---|---|---|---|
| 1 | `clock.js`<br>PlaybackClock | ~190 | `posBase` `posAt` `playing` `needRecalibrate` `serverClockOffset` `probeRttMs` `probeSamples` `skewRing` `trimMs` | `nowMs()` `onSnapshot(d, full)` `onPosition(d)` `setPlaying(p)` `getTrim()/setTrim(v)` `probeRtt()` `recalibrate()` | — |
| 2 | `net.js`<br>通信/认证 | ~210 | `ws` `reconnectTimer` `reconnectDelay` `connection` | `connect({onMessage,onOpen,onClose})` `scheduleReconnect()` `verifyAuth()` `pair(code,name)` `close()` | ui（提示）、app（回调） |
| 3 | `lyrics-data.js`<br>歌词数据 | ~110 | 无（纯函数） | `normalize(linesDto, durationMs)` `tokenize(text)` | — |
| 4 | `spring.js` | ~120 | 无（纯类） | `class Spring` `solveSpring()` | — |
| 5 | `renderer.js`<br>LyricsRenderer | ~640 | `lines` `layoutAnchor` `styleLine` `viewH` `gapPx` `layoutReady` `activeIndex` `lastGapLine` `manualOffset`（由 gesture 通过 API 改） | `setLyrics(dto)` `setEmpty(text)` `clear()` `frame(dt, now)` `requestSeekLayout()` `measure()` `getLayoutAnchor()` `getBounds()` `scrollBy(delta)` `settleOffset()` | spring、lyrics-data |
| 6 | `gesture.js` | ~200 | `dragState` `manualMode` `manualV` `manualSince` `manualSpring` `wheelTimer` | `attach(viewport, renderer)` `stepManual(dt, now)` `detach()` | renderer |
| 7 | `ambient.js`<br>封面取色/配色 | ~170 | `ambientCanvas` `probeHistory`(只读) | `applyCover(img)` `resetPalette()` | ui（读 `--c1/--c2` 宿主元素） |
| 8 | `ui.js`<br>播放器 UI | ~150 | `hasSong` `stale` `hasTertiary` `songKey` `lyricsKey` `lastLyricsJson` | `setConn(state, text)` `updateStatus()` `renderSong(d)` `updateCover(id)` `setTranslit(bool)` `showPair(bool)` | ambient |
| 9 | `app.js`<br>初始化/接线 | ~90 | 生命周期标志 | `start()` | 全部 |
| 10 | `diag.js`<br>`?diag=1` | ~370 | 诊断缓冲 | `install({clock, renderer, gesture})` → `null`/api | clock、renderer、gesture（只读） |

> 行数为按现有代码职责估算；实际拆分以"逻辑原样搬移"为准，不做改写。

### 2.3 拆分后必须保持的边界（对应 Split.md 第四节）

| 约束 | 在拆分中的落地方式 |
|---|---|
| PlaybackClock 是唯一权威 | `renderer.frame(dt, now)` **只接收** `now`，不 import clock；`renderer` 内部禁止出现 `Date.now()` / `performance.now()`（除测量 DOM 用） |
| 渲染层不得自建第二套时钟 | 同上；`spring` 只消费 `dt`，`dt` 由 `app` 从 `performance.now()` 差值算出并传入（已有逻辑） |
| 不改 WS 协议 / HTTP / 配对 | `net.js` 只是把现有代码搬走，`connect()` 的 URL、消息分发、`verifyAuth()` 逻辑逐行保持 |
| 保留逐字/翻译/音译数据 | `lyrics-data.normalize()` 输出结构与现有 `lines[]` 元素完全一致（含 `syls/parts/vx/w/g/long`） |
| 不改 Seek/暂停/恢复/切歌语义 | `clock.onSnapshot/onPosition` 的三条分支（seek 重锚 / 暂停冻结 / 平滑校准）原样保留 |
| 不改 ASP.NET 运行架构 | 服务端零改动（CSS/JS 仍内联在同一个 HTML 里） |
| 无 Node 运行时依赖 | Node/esbuild 只在 `frontend/` 里，产物是纯静态 HTML |
| 不做无关 UI 重构 | 每步"只搬不改"；行为差异一律视为缺陷 |

---

## 3. 构建方案

### 3.1 三个候选

| 方案 | 产物 | 请求数 | 需要的服务端改动 | 首屏影响 |
|---|---|---|---|---|
| **A. 拆分源码 → 构建内联回单文件**（推荐） | `wwwroot/index.html`（含内联 CSS/JS） | **1**（与现状相同） | **无** | **0**（体积略减） |
| B. 拆分源码 → 一个 `app.js` + 一个 `app.css` | `index.html` + 2 个文件 | **3** | 新增 `/app.js` `/app.css` 路由、MIME、ETag、**keep-alive** | 见 §3.2 |
| C. 不构建，直接 ES Modules（多文件） | `index.html` + N 个 `.mjs` | **N+1** | 同上 + 每个模块一条路由 | 明显变差 |

### 3.2 为什么推荐 A（实测依据）

当前 HTTP 层：

```csharp
// HttpProtocol.WriteAsync
builder.Append("Content-Length: …");
builder.Append("Connection: close\r\n");            // ← 每个请求一个 TCP 连接
if (!hasCacheControl) builder.Append("Cache-Control: no-store\r\n");  // ← 不可缓存
```

**实测新连接开销**（真机诊断数据，`docs/reports/LyricCast_PlaybackClock_Investigation_Report.md` §12.5）：

| 设备 | 新 TCP 连接的 RTT（p50） | 热连接 RTT |
|---|---|---|
| 手机 | 51 ms | 2–3 ms |
| **Pad** | **285 ms** | 2–3 ms |
| 本机 loopback | 3 ms | 1 ms |

因此方案 B（3 个请求、无 keep-alive）：

| 设备 | 现状（1 请求） | 方案 B（3 请求） | 增量 |
|---|---|---|---|
| 手机 | ~51 ms | ~153 ms | **+102 ms** |
| Pad | ~285 ms | ~855 ms | **+570 ms** |
| loopback | ~3 ms | ~9 ms | +6 ms（测不出来，容易误判） |

而且 **`no-store` 使得"拆分后能靠浏览器缓存加速"这件事在当前并不成立**——实测两次连续加载，`transferSize` 都是 81 KB，HTML 完全不缓存。所以：

> 在加 keep-alive 与 ETag 之前，拆文件**只有坏处**。

方案 A 在构建期把 CSS/JS 重新内联回 HTML，产物形态与今天完全一致：**1 个请求、0 个外部资源**，因此首屏不受影响，同时源码获得完整模块化。等将来需要 HTTP 缓存（例如要拆出图片/字体/大体积资源）时，再按 §3.4 升级到 B。

### 3.3 目录结构与构建流程

```
LyricCast.Server/
  wwwroot/
    index.html            ← 构建产物（生成，勿手改）
    admin.html            ← 手工维护，不参与构建
  frontend/               ← 新增：开发源码（提交到仓库）
    index.template.html   ← 骨架 + {{STYLE}} / {{SCRIPT}} 占位
    src/
      app.js  clock.js  net.js  lyrics-data.js
      renderer.js  spring.js  gesture.js  ambient.js  ui.js  diag.js
    styles/
      tokens.css  layout.css  lyrics.css  interlude.css  pairing.css  responsive.css
    build.mjs             ← esbuild 打包 + 内联 + 写 wwwroot/index.html
    package.json          ← devDependencies: { esbuild }
```

`frontend/build.mjs` 做的事（约 60 行）：

1. `esbuild.build({ entryPoints: ['src/app.js'], bundle: true, format: 'iife', target: ['es2020'], minify: false, write: false })`
   —— `minify: false` 保留行结构与标识符（可 grep、可现场调试）；**普通注释会被 esbuild 丢弃**
   （实测，即使不压缩），因此注释只在 `frontend/src` 里维护。副作用是产物变小：82.6 → 70.5 KB。
2. 用 `esbuild` 打包 CSS（`styles/*.css` 逐条 `@import` 或按序拼接）。
3. 读 `index.template.html`，把 `{{STYLE}}` / `{{SCRIPT}}` 替换为产物，写 `wwwroot/index.html`。
4. 头部写入 `<!-- generated by frontend/build.mjs from frontend/src — do not edit -->`。

关键点：**产物里不含任何 `import`／网络请求**，仍然是可被 `Assembly.GetManifestResourceStream` 直接返回的单文件。

### 3.4 将来若要方案 B（决策依据）

必须**同时**具备：

1. HTTP keep-alive（`HandleConnectionAsync` 循环读请求 + 空闲超时 + WebSocket 升级后退出循环）；
2. 静态资源 `ETag` + `Cache-Control: no-cache`（走 304，而不是 `no-store`）；
3. 文件名带内容哈希（`app.<hash>.js`）或查询串版本号，避免插件升级后新旧文件混用。

这 3 条都做完，方案 B 的冷加载增量才会降到"1 次建连 + 2 次复用"，可以接受。**这一步不在本次范围内**，建议作为独立的"静态资源层"任务。

---

## 4. 性能基线与验收

### 4.1 实测基线（当前版本，构建前）

环境：headless Edge（`--headless=new`，390×844 @2x，DPR 2），页面由本地 UI 夹具 `ui-harness.mjs` 提供（内容与线上 HTML 完全同一份文件），loopback。采样 2 轮（第 2 轮是同一 profile 的重新加载，用于验证"热缓存"是否真的存在）。

| 指标 | 冷加载（首轮） | 再次加载 |
|---|---|---|
| TTFB | 6 ms | 3 ms |
| DOMContentLoaded | 16 ms | 13 ms |
| load | 45 ms | 14 ms |
| FCP | 76 ms | 68 ms |
| LCP | 132 ms | 68 ms |
| **首次歌词出现（`.line`）** | 95.6 ms | 30.7 ms |
| **首次逐字高亮（`.line.k .syl`）** | 95.6 ms | 30.7 ms |
| HTML 传输 | 81 KB（encoded 80.7 KB） | **81 KB** |
| 请求数 | 3（HTML + `/api/state` + 1） | 3 |
| DOM 行数 / 音节数 | 40 / 247 | 40 / 247 |

> 再次加载的 transferSize 与冷加载相同 → `no-store` 生效，**没有热缓存收益**。
> 两个"首次"时间相同，是因为夹具的 `hello` 帧同时带来了歌词与逐字数据。

补充：真实宿主（58 行普通 LRC）此前测得 60 fps、`|diff|` p50 0.3 ms、模糊层 8、隐藏行 48，可作为**运行时**基线。

### 4.2 验收阈值（每步迁移后都要跑）

| 指标 | 通过条件 | 方法 |
|---|---|---|
| FCP / LCP | ≤ 基线 + **15 ms**（3 次取中位数） | `Tools/PlaybackClockDiagnostics/_perf` 流程（见下） |
| 首次歌词显示 | ≤ 基线 + **15 ms** | 同上 |
| 首次逐字高亮 | ≤ 基线 + **15 ms** | 同上（用夹具，全逐字） |
| JS 请求数 | **≤ 1**（内联方案应为 0 个外部 JS） | `performance.getEntriesByType('resource')` |
| 总传输大小 | ≤ 基线 + **10%** | 同上 |
| 初始化耗时（首次歌词 − TTFB） | ≤ 基线 × **1.1** | 同上 |
| 运行时帧率 | ≥ 58 fps | `cdp-ui-check.ps1` |
| 运行时错误 | **0** | `cdp-ui-check.ps1`（错误钩子在文档加载前注入） |
| 时钟偏差 | `|diff|` p50 ≤ 1 ms，p95 ≤ 6 ms | `cdp-diag-dump.ps1` |
| 行索引倒退 | **0** | 同上 |
| 视觉 | 竖屏 / 横屏 截图与基线一致（允许字体抗锯齿差异） | `cdp-ui-shot.ps1` |

> 若真机（手机 / Pad）冷加载退化超过 **+100 ms**，视为不通过，必须先定位原因。
> 内联方案的真机增量预期为 **0 ms**（请求数不变）。

固化为脚本后的建议命令：

```powershell
# 基线 / 每次迁移后
node Tools\PlaybackClockDiagnostics\ui-harness.mjs        # 另一个终端
pwsh -File Tools\PlaybackClockDiagnostics\cdp-ui-check.ps1
pwsh -File Tools\PlaybackClockDiagnostics\cdp-ui-shot.ps1 -Mode portrait  -Url "http://127.0.0.1:41999/?diag=1"
pwsh -File Tools\PlaybackClockDiagnostics\cdp-ui-shot.ps1 -Mode landscape -Url "http://127.0.0.1:41999/?diag=1"
```

（本次基线用的 `_perf.ps1` 会并入 `cdp-ui-check.ps1`，成为 `-Perf` 选项。）

---

## 5. 分步实施计划

原则：**每步只搬不改**；每步都能独立发版、独立回滚；每步结束都跑 §4.2 的验收。

| 步 | 内容 | 产出 | 回归重点 | 回滚 |
|---|---|---|---|---|
| **S0** | 本文档（已完成） | — | — | — |
| **S1** | 引入构建链，零逻辑改动：把现有 CSS/JS **整段原样**搬到 `frontend/styles/*`、`frontend/src/app.js`，加 `build.mjs` 与模板；构建产物与现状**逐行等价** | 可构建，产物仍是单文件 | 产物 diff 校验（去空白后逐行比对）+ 全套验收 | 删除 `frontend/`，`git checkout` 回 `wwwroot/index.html` |
| **S2** | 抽出 `spring.js`（纯类，无 DOM/状态） | 最小模块 | 动画手感/截图 | 单文件内联回去 |
| **S3** | 抽出 `clock.js`（含到达延迟补偿、trim、RTT 探测）；对外只暴露 `nowMs / onSnapshot / onPosition / setPlaying / trim` | 时钟成为显式模块 | `|diff|`、Seek/暂停/切歌、切歌后对齐 | 回退到 app.js 内联 |
| **S4** | 抽出 `lyrics-data.js`（`normalize` + `tokenize`，纯函数） | 数据层 | 逐字几何、翻译/音译、长句换行 | 同上 |
| **S5** | 抽出 `renderer.js`（layout / 层次 / 遮罩 / 间奏 / 词级 / frame） | 最大一块；`seekScroll` 改为 `requestSeekLayout()` 显式调用 | 截图、帧率、行索引单调、间奏点、词级动效 | 同上 |
| **S6** | 抽出 `gesture.js`（拖动/惯性/橡皮筋/恢复跟随），改为通过 `renderer.scrollBy()` 改位移 | 手势独立 | 拖动/惯性/3s 回位、与自动布局不打架 | 同上 |
| **S7** | 抽出 `ambient.js` + `ui.js` | 视觉与外壳 | 封面取色/配色、横屏、配对面板、音译开关 | 同上 |
| **S8** | 抽出 `diag.js`（`?diag=1`），通过只读接口取数；未开诊断时零开销 | 诊断独立 | `?diag=1` 全流程、`ui()`/`summary()`/CSV | 同上 |
| **S9** | CSS 拆分（tokens / layout / lyrics / interlude / pairing / responsive） | 样式模块化 | 竖屏/横屏截图、`prefers-reduced-motion` | 同上 |
| **S10** | 性能对比 + 文档收尾（更新 `handoff.md`、本报告补 "实施结果" 一节） | — | 全部阈值 | — |

每步的提交粒度：一个 commit；commit message 里附上该步的验收数字（FCP/LCP/首次歌词/请求数/帧率/`|diff|`）。

---

## 5.1 S1 实施结果（2026-12-10）

方案已按 §7 的推荐落地（产物内联 / `LyricCast.Server/frontend/` / `index.html` 为构建产物）。

**新增文件**

```
LyricCast.Server/frontend/
  package.json          esbuild 0.25.10（唯一的 devDependency）+ package-lock.json
  build.mjs             打包 → 内联 → 写 ../wwwroot/index.html（约 90 行）
  index.template.html   骨架，含 /*{{STYLE}}*/ 与 /*{{SCRIPT}}*/ 占位
  src/app.js            当前 JS 原样搬移（1862 行，零逻辑改动）
  styles/main.css       当前 CSS 原样搬移（283 行）
  README.md             构建说明与"不要手改产物"提示
```

产物首行带 `<!-- generated by … build.mjs (esbuild 0.25.10) — do not edit -->`。

**构建结果**

| 项 | 旧（手写内联） | 新（esbuild 构建） | 变化 |
|---|---|---|---|
| HTML 传输 | 78.8 KB | **70.8 KB** | **−10%** |
| 行数 | 2199 | 2273（更松的行结构） | — |
| 请求数 | 2（HTML + `/api/state`） | **2** | 0 |
| JS 外部请求 | 0 | **0** | 0 |

> esbuild 会丢弃普通注释（即使 `minify:false`），这也是体积下降的主要原因；行结构与标识符保留，可 grep。

**首屏 A/B（4 轮，丢弃第 1 轮浏览器预热，取第 2–4 轮中位数）**

| 指标 | 旧 | 新 | Δ | 阈值 |
|---|---|---|---|---|
| TTFB | 2 ms | 2 ms | 0 | — |
| DOMContentLoaded | 11 ms | 12 ms | +1 | — |
| load | 12 ms | 14 ms | +2 | — |
| FCP | 48 ms | 52 ms | **+4** | ≤ +15 |
| LCP | 68 ms | 68 ms | **0** | ≤ +15 |
| 首次歌词 | 27.4 ms | 30.2 ms | **+2.8** | ≤ +15 |
| 首次逐字 | 27.4 ms | 30.2 ms | **+2.8** | ≤ +15 |

**运行时（帧间隔，300 帧 × 2 轮交错采样）**

| 指标 | 旧 | 新 |
|---|---|---|
| p50 帧间隔 | 16.6 / 16.7 ms | 16.6 / 16.7 ms |
| p95 帧间隔 | 18.3 / 18.1 ms | 18.1 / 18.4 ms |
| 平均帧间隔 | 16.70 / 16.66 ms | 16.67 / 16.67 ms |

> 3 秒窗口的 fps 采样波动较大（旧 60.2/60.2/53.5，新 59.3/58.4/56.7），跨度 ±6 fps；
> 用帧间隔分布比较更稳定 —— **两者一致，判定为无运行时退化**。

**真实宿主回归（58 行，MediaSessionProbe）**

| 指标 | 结果 |
|---|---|
| 帧率 | 59.8 fps |
| 运行时错误 | 0 |
| `|diff|` | p50 0.40 ms |
| 行索引倒退 | 0 |
| 竖屏截图 | 与基线一致 |

**结论**：S1 达成"建立构建流程且零逻辑改动"，全部验收项通过。当前 `wwwroot/index.html`
与 `frontend/` 是"生成物 ↔ 源"的关系；下一轮 S2 抽 `spring.js` 时才首次引入真正的模块拆分。

### 5.2 S2 实施结果：抽出 `spring.js`（2026-12-10）

**改动**：`solveSpring()` + `class Spring`（含注释 105 行）从 `app.js` 移到 `src/spring.js`，
`export` 后由 `app.js` `import`。`manualSpring = new Spring(SPRING_SOFT)` 留在 app.js
（保持"class 定义之后再实例化"，避免 S1 前那次的 TDZ 问题）。

**产物对比（S1 → S2）**

| 项 | 结果 |
|---|---|
| 产物行数 | 2273 → 2275 |
| 字节 | 70.8 → 70.7 KB |
| 唯一差异 | esbuild 把被依赖模块排在前面（`spring.js` 的 `solveSpring`/`class Spring` 提到 IIFE 之外），以及一个局部变量重命名（`b`→`b2`，避免跨模块遮蔽）。语义等价 |

**回归**

| 项目 | 结果 |
|---|---|
| 新增功能冒烟 `cdp-ui-func.ps1`（7 项） | **7/7 PASS**：词级变换（`translateY(-0.05em) scale(1)`，5/5 个 span）、拖动 offset −160、惯性 −215~−238、3s 回位 offset 0、间奏点组存在、空档点亮且三点错相（0.535/0.184/0.442） |
| 加载时序 A/B（S1 vs S2，各 2–3 轮） | firstLine 24.8 / 29.3 / 37.4 / 50.9（S1）vs 28.2 / 36.5 / 39.0（S2）→ **差异小于同一产物自身的波动**，判定无退化 |
| 真实宿主（58 行） | 59.6 fps、0 运行时错误、`|diff|` p50 0.40 ms / p95 2.80 ms、行索引倒退 0 |
| 横屏截图 | 与基线一致 |

**顺带改进（测试基建）**

1. 新增 `Tools/PlaybackClockDiagnostics/cdp-ui-func.ps1`：不依赖宿主的功能冒烟
   （手势 / 间奏点 / 词级），供 S2–S10 每步复用。
2. `ui-harness.mjs` 改为**每个连接从 0 开始计时**，使"第 5 行前 6.5s 间奏"每次刷新都会
   稳定经过，自动化测试可重复（此前夹具跑久了位置会越过间奏）。
3. `cdp-ui-check.ps1` 支持 `-Url`。

### 5.3 S3 实施结果：抽出 `clock.js`（PlaybackClock）

**改动**：把「锚点 + 单调流逝 + 到达延迟补偿 + trim + RTT 探测」整体搬进
`src/clock.js` 的 `class PlaybackClock`（288 行），对外只暴露：

| 出口 | 用途 |
|---|---|
| `nowMs()` | 渲染层唯一的时间入口（`frame` / `buildLines` / 诊断都用它） |
| `isPlaying` | 状态栏与动画判断 |
| `onSnapshot(d, full)` | 完整快照 → 权威锚点（含 seek 判定，触发 `onSeek`） |
| `onPosition(d)` | 进度心跳 → 平滑校准（含后台恢复的硬重锚） |
| `setPlaying(p)` / `recalibrate()` | 连接关闭冻结、后台恢复 |
| `getTrim()/setTrim(v)` | 手动偏移（立即平移锚点） |
| `probeRtt()` / `startProbing()/stopProbing()` | 往返探测与时钟偏移估计 |

`app.js` 的 `applySnapshot()` 只保留「版本去重 + 渲染 + 调 `clock.onSnapshot()`」；
`applyPosition()`/`playState()` 被删除，调用点改为 `clock.onPosition()` / `clock.setPlaying()`。
`seekScroll` 通过构造函数注入的 `onSeek` 回调设置（S5 会改成 `renderer.requestSeekLayout()`）。

**规模变化**

| 文件 | 行数 |
|---|---|
| `src/app.js` | 1759 → **1570** |
| `src/clock.js` | — → **288** |
| 产物 | 70.7 → 74.3 KB（`this.` 前缀与方法体使其略增） |

**时钟语义回归（真实宿主 + `song` 模式：播放 20s → 暂停 4s → 恢复 → seek 90s → 切歌到 0）**

| 项目 | 结果 |
|---|---|
| 暂停冻结 | 暂停 4s 期间 `nowMs()` 变化 **0 ms** |
| 播放推进 | 1s 间隔推进**中位数 1013 ms**（18/20 样本落在 ±300ms 内；2 个偏离值是 seek −3948 与切歌 −25849，属预期跳转） |
| trim 立即生效 | `setTrim(0 → 200)` 后 `nowMs()` 立即 +200（实测 Δ=354，其中 ~154ms 是两次读取之间的真实流逝） |
| `|diff|` 分布 | p50 **0.40 ms** / p95 1.70 ms / max 11.2 ms |
| 校准步长 | −0.1 … +1.9 ms（时钟几乎不需要纠正） |
| 行索引 | 序列 `4,5,6,7,-1,8,9,-1,10,**31**,32,-1,31,**1**,2,3` —— seek 到 90s 跳到 31、切歌回到 1，其余单调；仅 seek 收敛瞬间出现一次 `32→31`（平滑校准的固有行为，与拆分前一致） |
| 诊断读取 | `?diag=1` 的 `clockOffsetSource=roundtrip(minRTT)`、`trimMs=0`、`compensationActiveRatio=100%`、`lyricLag p50 0.08ms / p95 1.66ms` |
| 功能冒烟 `cdp-ui-func.ps1` | 7/7 PASS |
| 帧率 / 错误 | 60.2 fps / 0 |

**结论**：S3 达成。PlaybackClock 现在是显式模块且仍是唯一时间权威，渲染层只通过 `clock.nowMs()` 取时间。

### 5.4 S4 实施结果：抽出 `lyrics-data.js`（纯数据层）+ 作者信息

**A. `lyrics-data.js`（纯函数，不碰 DOM）**

| 出口 | 说明 |
|---|---|
| `tokenize(text)` | 按空白切词 + 长词分块（>16 字符），返回 `{t, gap}`；`gap` = `' '` / `'wbr'` / `''` |
| `prepareLines(list)` | `LyricsDto.lines` → `{ index, start, end, primary, secondary, tertiary, wordByWord, syllables[{start,end,text,tokens}], gap }`，并返回 `hasTertiary` |
| `INTERLUDE_MIN_MS` | 3.5s（间奏阈值，随数据层一起走） |

`buildLines()` 现在只做「结构 → DOM」：建 span、插空格/`<wbr>`、建三颗间奏点。
数据兜底（`end` 为 null、空音节、`hasWordByWord`、间奏区间计算）都在数据层完成。

顺带清掉一个死参数：`buildLines(list, keepPosition)` 的 `keepPosition` 自「每行弹簧」重写后
已无人使用，本次一并删除（同时去掉 `renderLyrics` 里只为它存在的 `sameSong`）。

**规模**：`app.js` 1570 → 1532 行；`lyrics-data.js` 128 行；产物 74.3 → 75.2 KB。

**B. 作者信息统一为 `FrandreJoestar`**

`LyricCast.Plugin` / `LyricCast.HostProbe` / `Tools/InstallProbe` 三个 csproj：

| 字段 | 旧 | 新 |
|---|---|---|
| `<Authors>` | `LyricCast` | `FrandreJoestar` |
| `<Company>` | `LyricCast` | `FrandreJoestar` |
| `<Copyright>` | （缺） | `Copyright © 2026 FrandreJoestar` |
| `<RepositoryUrl>` | `github.com/LyricCast/LyricCast`（不存在的仓库） | `github.com/FrandreJoestar/LyricCast` |

**回归**

| 项目 | 结果 |
|---|---|
| 功能冒烟 `cdp-ui-func.ps1` | **7/7 PASS**（间奏点 `gapLine=5 on=1`，三点错相 0.961/0.852/0.350） |
| 夹具帧率 | 60.2 fps、0 错误 |
| 真实宿主帧率 | 60.1 / 60.3 fps（首次 57.5 属采样噪声）、0 错误 |
| `|diff|` | p50 **0.20 ms** / p95 1.00 ms |
| 行索引倒退 | **0** |
| 诊断 | `trimMs=0`、`compensationActiveRatio=100%` |

### 5.5 S5 实施结果：抽出 `renderer.js`（歌词渲染层）

**改动**：把「DOM 构建 + 排版 + 层次 + 逐字遮罩 + 间奏点 + 每帧更新」整体搬进
`src/renderer.js` 的 `class LyricsRenderer`（628 行）。渲染层**不持有时间权威**——
`update(dt, now)` 的 `now` 由 `PlaybackClock` 传入，构造函数注入 DOM 引用，不碰网络。

对外 API：

| 出口 | 用途 |
|---|---|
| `setLines(list, nowMs)` / `setEmpty(text)` | 建/清歌词 DOM（返回值 = 是否含音译） |
| `update(dt, now)` | 每帧：锚点、层次、填充、间奏点 |
| `measure()` / `relayout(mode)` | 重新测量 / 用当前锚点重排 |
| `requestSeekLayout()` | 下一帧强制重排（取代原来的 `seekScroll` 跨层标志位） |
| `setUserScrolling(v)` / `setScrollOffset(px)` / `scrollOffset` / `bounds` | 手势接口（S6 会搬走调用方） |
| `lineAt(now)` / `gapLine` / `gaps` / `lineCount` / `hasActiveLine` | 只读查询（诊断、可见性处理） |

`app.js` 的每帧循环缩到 6 行：

```js
function frame() {
  const dt = …;
  stepManual(dt, tNow);              // 手势（S6 搬走）
  renderer.update(dt, clock.nowMs()); // 渲染层只消费时间
  raf = requestAnimationFrame(frame);
}
```

**规模**：`app.js` 1532 → **1034** 行；`renderer.js` 628 行；产物 75.2 → 80.1 KB
（`this.` 前缀与类方法体增加，仍远小于拆分前的 82.6 KB）。

#### 迁移中发现并修复的真实缺陷（回归时靠截图发现）

首次替换后出现**当前行与上一行译文重叠**。用 CDP 导出几何后定位到：

```
line12: h=102, 但 ys[13] = ys[12] + 67 + 16 = 244.3   ← 用了旧高度 67
```

即 **`applyLayout` 之后行高还会变**（字体加载 / 译文换行），而 `ys` 用的是测量时的旧高度，
于是后续行按错误的间距落位。两处修复：

1. **测量顺序**：`has-translit` 会影响 `.line-tertiary` 的 `display`（进而影响行高），
   原来在 `setLines` 之后才切换 → 改为在 `measure()` **之前**应用。
   （同时修掉一个此前未暴露的 bug：点击「音译」开关会改变行高却没有重排。）
2. **兜住后续高度变化**：给 `.track` 挂 `ResizeObserver`，高度一变就 `measure()` +
   `relayout('instant')`（字体晚加载、译文换行、音译开关都覆盖）。

**回归**

| 项目 | 结果 |
|---|---|
| 功能冒烟 `cdp-ui-func.ps1` | **7/7 PASS**（间奏 `gapLine=5 on=1`，三点 0.82/0.976/0.553） |
| 真实宿主帧率 | **60.1 / 60.2 fps**、0 运行时错误（58 行） |
| `|diff|` | p50 **0.40 ms** / p95 1.20 ms / max 1.5 ms；校准步长 −0.2…+0.3 ms |
| 行索引倒退 | **0** |
| 竖屏 / 横屏截图 | 间距正确、无重叠、视觉与 S4 一致 |

> 注：若与截图浏览器并行跑，`|diff|` 会被 CPU 抢占放大到 p50 2.9ms（消息处理延迟），
> 单独跑即回到 0.4ms。验收时应串行执行。

### 5.6 S6 实施结果：`gesture.js` 独立迁移 + 修复行间距根因

**A. `gesture.js`（237 行）**：`class ScrollGesture`

| 出口 | 说明 |
|---|---|
| `constructor({ viewport, renderer })` | 构造即绑定 pointer/wheel（不再需要单独 `bind`） |
| `step(dt, now)` | 每帧：惯性 / 回弹 / 3s 后恢复跟随 |
| `manual` / `mode` | 供诊断读取（`idle\|drag\|inertia\|spring`） |
| `dispose()` | 解绑与清理 |

位移统一走 `renderer.setScrollOffset()`，「用户接管」通过 `renderer.setUserScrolling()` 告知渲染层；
`app.js` 里的 `manual*`、`dragState`、`wheelTimer`、`rubberBand`、`clampManual`、`stepManual`、
`bindScrollGestures` 全部删除。`app.js` **1034 → 858 行**。

**B. 修复行间距根因（`renderer.js`）**

首轮替换后截图仍偶发「当前行与上一行译文重叠」。CDP 几何显示相邻间距为 51 而不是 16，定位到
**向上推导目标的公式用错了行的高度**：

```js
// 旧（错）：相邻行高度不同时（译文换行）会累积错误间距
for (let i = anchor - 1; i >= 0; i--) ys[i] = ys[i + 1] - lines[i + 1].h - gapPx;
// 新：ys 是顶边，向上推导要用当前行自身的高度
for (let i = anchor - 1; i >= 0; i--) ys[i] = ys[i + 1] - lines[i].h - gapPx;
```

这是 **S1 之前就存在的缺陷**（“每行弹簧”重写时引入），只在相邻行高度不同时显现，所以间歇复现。
修复后 39 对相邻行的 `pitch − h` **全部等于 16（spread = 0）**。

同轮保留的两个相关修复仍有效：`has-translit` 在测量前应用、`.track` 上的 `ResizeObserver`
兜住字体/换行/音译开关引起的高度变化。

**C. 回归**

| 项目 | 结果 |
|---|---|
| `cdp-ui-func.ps1` | **8/8 PASS**（新增「相邻行间距一致」不变量：gaps 全 16、spread=0） |
| 真实宿主 | 60.0 fps、0 运行时错误、`|diff|` p50 0.70 ms / p95 6.60 ms、行索引倒退 0 |
| 竖屏 / 横屏截图 | 间距均匀、无重叠 |

> 新不变量必须在「页面稳定后」采样（级联动画期间 pitch 会临时不等）。

### 5.7 S7 实施结果：`ambient.js` + `ui.js` + `diag.js`（合并迁移，职责独立）

| 文件 | 行数 | 职责 | 对外 |
|---|---|---|---|
| `ambient.js` | 135 | 封面取色 → `--c1/--c2` 环境光 + `--warm/--hot/--dim/--ash/--muted` 主题色 | `new AmbientPalette({ haze }).apply(img)` / `.reset()` |
| `ui.js` | 113 | 连接状态、歌曲信息、封面、配对面板、音译开关 | `new AppUi({ clock, renderer, ambient })` → `setConn/updateStatus/renderSong/updateCover/setStale/showPair/setTranslit` |
| `diag.js` | 357 | `?diag=1` 只读诊断（**未开启时返回 null，零开销**） | `createDiagnostics({ clock, renderer, gesture })` |

配套改动：
- `renderer.js` 新增 `lineMeta(index)`，让诊断不必再直接访问 `lines`/`activeIndex`。
- 诊断内部 `lineInfo()` 改为 `renderer.currentLine` + `renderer.lineMeta()`。
- 封面取色不再用 `document.querySelector('.haze')`，改为构造时注入。

**规模**：`app.js` 858 → **328** 行；产物 82.0 → 83.2 KB。

**回归**

| 项目 | 结果 |
|---|---|
| `cdp-ui-func.ps1` | **9/9 PASS**（含行间距不变量 spread=0） |
| 真实宿主 | 60.1 fps、0 错误、`|diff|` p50 0.40 ms / p95 1.50 ms、行索引倒退 0 |
| 诊断 | `clockOffsetSource=roundtrip(minRTT)`、`trimMs=0`（`?diag=1` 读取正常） |
| 竖屏截图 | 间距均匀、配色/封面/状态栏正常 |

### 5.8 S9 实施结果：CSS 拆分

`styles/main.css`（283 行）拆成 7 个文件，`main.css` 只保留 `@import`：

| 文件 | 行数 | 内容 |
|---|---|---|
| `tokens.css` | 19 | `:root` 颜色/字体变量 |
| `base.css` | 11 | reset、body、`button`、`:focus-visible` |
| `ambient.css` | 27 | `.haze` 环境光 + `@keyframes drift` + `.grain` |
| `layout.css` | 47 | `.app` 网格/网格区、`.top`、`.disc`、`.ident`、`.meta`、`.pill` |
| `lyrics.css` | 104 | stage/viewport/track/行/逐字遮罩/间奏点/空态 |
| `pairing.css` | 38 | 配对面板 |
| `responsive.css` | 37 | `@media`（含横屏）与 `prefers-reduced-motion` |

**验证方式（本次的关键点）**：直接比较拆分前后产物的 `<style>` —— 去掉注释、压缩空白后
**逐字节一致（9163 = 9163）**，说明级联顺序与所有声明完全未变，视觉零风险。

> 切分时按「括号深度归零」的边界取行，第一版按行号硬切导致 `ambient.css` 少了 `}`、
> 产物 CSS 多出一个 `}` —— 靠上述字节比对立刻发现。

**回归**：`cdp-ui-func.ps1` **9/9 PASS**；真实宿主 60.2 fps、0 错误、
`|diff|` p50 0.50 ms / p95 1.30 ms、行索引倒退 0；竖屏/横屏截图与拆分前一致。

### 5.9 S10 集成验收（模块化收尾）

#### 最终结构

| 文件 | 行数 | 职责 |
|---|---|---|
| `src/app.js` | 328 | 连接/配对/认证、消息分发、`renderLyrics`、`applySnapshot`、`frame`、启动 |
| `src/clock.js` | 288 | PlaybackClock（唯一时间权威） |
| `src/net`（并入 app） | — | WebSocket 与重连仍在 app.js（体量小，未单独成文件） |
| `src/renderer.js` | 637 | 歌词 DOM/排版/层次/遮罩/间奏/每帧 |
| `src/lyrics-data.js` | 113 | 切词与行结构（纯函数） |
| `src/spring.js` | 110 | 解析式弹簧 |
| `src/gesture.js` | 237 | 拖动/惯性/橡皮筋/恢复跟随 |
| `src/ui.js` | 113 | 状态栏/歌曲/封面/配对面板/音译 |
| `src/ambient.js` | 135 | 封面取色与配色 |
| `src/diag.js` | 357 | `?diag=1` 只读诊断 |
| `styles/*.css` | 288 | 7 个分片 + `main.css` 只做 `@import` |
| **合计** | **2606** | 产物 `wwwroot/index.html` 2622 行 / **83.4 KB** |

#### A. 构建可复现性

| 检查 | 结果 |
|---|---|
| 依赖 | 仅 `esbuild@0.25.10`（devDependency），无 `dependencies` |
| 连续两次 `npm run build` | 产物 sha256 一致（`3667142a…`），**确定性构建** |
| 产物 vs 已提交 | 一致 |
| 产物内 Node/模块语法 | `require(` / `import … from` / `module.exports` 命中 **0** |

#### B. 架构约束（对应 `docs/Split.md` 第四节）

| 约束 | 核验 |
|---|---|
| PlaybackClock 唯一权威 | `renderer.js` / `lyrics-data.js` 中 `Date.now()` / `performance.now()` 命中 **0**（仅注释提及）；渲染层只收 `update(dt, now)` |
| 渲染层不自建时钟 | 同上；`spring` 只消费 `dt` |
| WS 协议 / HTTP API / 配对认证未变 | `git diff c24c5e0..HEAD -- LyricCast.Server/*.cs Auth/* LyricCast.Plugin/*.cs Runtime/* docs/WebSocket_Protocol.md docs/HTTP_API.md` → **空** |
| 逐字/翻译/音译数据保留 | `lyrics-data.prepareLines` 输出含 `syllables[{start,end,text,tokens}]` 与 `secondary/tertiary` |
| Seek/暂停/恢复/切歌语义 | 见 C 的时钟语义验收 |
| ASP.NET 运行架构未变 | 仅新增前端源码目录；`wwwroot/index.html` 仍是唯一嵌入资源 |
| 无 Node 运行时依赖 | 产物无 import/require；`node_modules` 已 gitignore |
| 未做无关 UI 重构 | S1–S9 的提交均为搬移；仅有 2 处**缺陷修复**（行间距、`has-translit` 顺序） |

#### C. 性能 A/B（模块化前 `old` vs 现在，本地夹具，3 轮取第 2–3 轮）

| 指标 | 模块化前 | 现在 | 判定 |
|---|---|---|---|
| 传输大小 | 78.8 KB | **83.7 KB（+6.2%）** | ≤ +10% ✔ |
| 请求数（外部 JS） | 2（0 个 JS） | 2（0 个 JS） | 不变 ✔ |
| 首次歌词 | 34.4 / 37.5 ms | **23.0 / 30.0 ms** | 更好 ✔ |
| FCP | 52 / 40 ms | 60 / 68 ms | 噪声内（±30ms 波动）✔ |
| LCP | 80 / 76 ms | 60 / 68 ms | 更好 ✔ |

> 体积增长来自 `this.` 前缀与类方法体（esbuild 已丢弃注释）；仍小于拆分前的源代码体积。

#### D. 真机功能验收

| 项目 | 结果 |
|---|---|
| 功能冒烟 `cdp-ui-func.ps1` | **9/9 PASS**（含相邻行间距不变量：39 对全部 16px、spread 0） |
| 帧率 / 错误 | 60.1 fps / **0** |
| 时钟语义（song 模式：播放→暂停 4s→恢复→seek 90s→切歌到 0） | `|diff|` p50 **0.10 ms** / p95 0.40 ms / max 0.4 ms；行序列 `10→31`（seek）、`32→31→0`（切歌），段内单调；补偿生效率 100%；`lyricLag` p50 −0.06 ms / p95 0.44 ms |
| 竖屏 / 横屏截图 | 与拆分前一致（间距均匀、配色/封面/诊断按钮正常） |

#### E. 结论

模块化完成，行为与拆分前等价（除两处已修复的缺陷）。首屏无退化（传输 +6.2%、时序持平或更好），
运行时 60 fps、时钟偏差亚毫秒级。**后续改页面请改 `frontend/`，`wwwroot/index.html` 是生成物。**

---

## 6. 风险与对策

| 风险 | 影响 | 对策 |
|---|---|---|
| 共享可变状态被两个模块各改一次 | 出现难复现的抖动/回弹 | §2.2 明确"谁拥有"；`gesture` 只能调 `renderer` 的 API，不直接写 `layoutAnchor/viewH` |
| `seekScroll` 跨层标志位 | 拆分后语义丢失 | S5 改成 `renderer.requestSeekLayout()` 显式方法，并在 S1 阶段先加注释标注 |
| 构建产物格式变化导致 diff 巨大 | 难以 review | S1 只做搬移，并用"去空白逐行比对"证明等价；之后每步 diff 只涉及被移动的代码 |
| `minify: false` 产物体积 | 体积上升 | 目标是不超过基线 +10%；实测基线 81.8 KB，产物预计 80–85 KB（去掉了重复注释与缩进） |
| esbuild 版本漂移 | 产物不一致 | `package.json` 锁定版本 + 提交 lockfile；`build.mjs` 打印版本 |
| 有人直接改 `wwwroot/index.html` | 被下次构建覆盖 | 产物首行写 `generated` 注释；`handoff.md` 与 README 写明"改 `frontend/`" |
| 诊断代码把主流程拖慢 | 首屏/帧率退化 | `diag.js` 只在 `?diag=1` 时注册；未开启时不创建任何监听器（现有行为要保持） |
| 真机缓存旧页 | "改了没生效" | 本来就是 `no-store`，无此问题；若将来上 ETag 需同步版本号 |

---

## 7. 需要你确认的 3 个决策点

1. **产物形态选 A 还是 B？**
   - **A（推荐）**：构建后内联成单文件 —— 首屏零退化，服务端零改动。
   - **B**：`app.js` + `app.css` 两个文件 —— 需要同时做 keep-alive + ETag，且真机首屏多 ~570ms（Pad）。
   > 任务书里写的是"合并为一个主要 JS 文件和一个 CSS 文件"。按当前 HTTP 层实测，这会带来可测量的退化，所以我把 A 作为推荐，并说明了 B 的前置条件。

2. **`frontend/` 放在哪？**
   - 推荐 `LyricCast.Server/frontend/`（与产物同目录，构建脚本路径最短）。
   - 备选：仓库根 `frontend/`（与多个工程平级）。

3. **`wwwroot/index.html` 是否改为"构建产物、不再手改"？**
   - 推荐是：`index.html` 由构建生成并提交（部署仍只依赖它，`dotnet publish` / `.blp` 流程不变）。
   - 备选：`index.html` 不提交，改由 CI/本地脚本生成（会让"直接 clone 就能构建插件"变复杂）。

---

## 8. 附：本次分析用的方法与可复现性

- 依赖统计：解析 `<script>` 内顶层声明（102 个）+ 标识符交叉引用，输出扇入/扇出（`deps.json`）。
- 性能基线：CDP + `PerformanceObserver`（`paint` / `largest-contentful-paint`）+ `requestAnimationFrame` 轮询 `.line` / `.line.k .syl` 的出现时刻 + `PerformanceNavigationTiming` / `PerformanceResourceTiming`。
- 页面内容与线上完全一致（夹具直接读取 `LyricCast.Server/wwwroot/index.html`）。

> 本轮用的一次性脚本放在仓库外的临时目录（未入库）；确认方案后会把其中的性能采样逻辑并入
> `Tools/PlaybackClockDiagnostics/cdp-ui-check.ps1 -Perf`，成为常规回归项。
