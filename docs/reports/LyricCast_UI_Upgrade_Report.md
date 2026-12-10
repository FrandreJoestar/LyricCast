# LyricCast Web UI 升级报告（参照 Ruytha/lyric-player）

> 日期：2026-12-10
> 参考项目：<https://github.com/Ruytha/lyric-player>（AGPL-3.0）
> 改动范围：仅 `LyricCast.Server/wwwroot/index.html`（表现层）。**未改** WebSocket 协议、DTO、PlaybackClock、配对/认证、诊断开关。

## 1. 为什么选这个项目而不是直接集成 AMLL

| | Ruytha/lyric-player | @applemusic-like-lyrics/core 0.7.2 |
|---|---|---|
| 形态 | vanilla JS，无框架、无构建 | ESM/CJS 包，需构建，peer 依赖 7 个 `@pixi/*` |
| 体积 | 单文件渲染器（`renderer.js` 840 行 + `spring.js` 140 行） | ESM 318 KB + 依赖 |
| 与 LyricCast 的契合 | 自带 smooth clock / 解析式弹簧 / 逐字前沿扫描，思路可直接借鉴 | 需要适配器 + 构建链 + AGPL 传染组合物 |
| 许可 | AGPL-3.0 | AGPL-3.0-only |

LyricCast 的硬约束是「单文件内嵌进 DLL、手机零联网、零构建」，所以采用**借鉴机制、独立实现**的路线（等价于上一份 AMLL 调查报告里的“方案 B（自研）+ C（CSS）”混合），不引入任何第三方依赖。

> **许可说明**：参考项目为 AGPL-3.0。本实现只借鉴**运动模型与渲染思路**（弹簧闭式解、阶梯级联、距离分档、连续遮罩前沿），代码为独立编写，未逐行复制；因此不构成衍生作品，LyricCast 仍按自身 GPL-3.0 分发。

## 2. 借鉴了什么（对应到代码）

| 机制 | 参考项目实现 | LyricCast 实现 |
|---|---|---|
| 阻尼弹簧 | `src/spring.js` 闭式解 + `solveSpring` | `solveSpring()` / `class Spring`（同思路独立实现，临界阻尼兜底） |
| 逐行独立 Y 弹簧 + 45~50 ms 级联 | `applyLayout()` 里 `delay += STAGGER`，焦点以下 `STAGGER_DECAY` 加速 | `applyLayout()` + `STAGGER = 0.045` + `STAGGER_DECAY = 0.9` |
| 焦点行锚定在 35% | `ALIGN_RATIO = 0.35` | `ALIGN_RATIO = 0.38`（竖屏略低，给顶部信息让位） |
| 距离分档（透明度/缩放/模糊） | `applyDistances()`，已唱过的行再远一档 | `applyTiers()`，6 档 + `--o / --b` 变量 |
| 连续遮罩前沿 | `sweepFront()` + `sweep per word` 的 mask | `sweepFront()` + 逐音节 `--p`（阅读顺序累计宽度，天然支持换行） |
| 同尺寸下的“唱完下沉/未唱暗淡” | 词级 rise / mask | 沿用 `background-clip:text` 渐变，但前沿改为全行连续 |

**没有照搬的部分**：手动手势滚动 / 惯性 / 橡皮筋、间奏点动画、词级 swell/辉光、音乐背景 mesh 渲染。这些留作后续增量。

## 3. 具体改动

### 3.1 滚动：从「整轨 CSS 过渡」改为「每行弹簧」

- 移除 `#track` 的 `transition: transform .55s …` 与整轨 `translate3d`。
- 每行一个 `Spring`，目标位置由 `computeTargets(anchor)` 在**视口坐标**中算出：
  `ys[anchor] = viewH * 0.38 - h/2`，向上/向下按 `h + gap` 逐行推导。
- 只在焦点附近 `NEAR_RANGE = 9` 行内跑弹簧；更远的行直接 `jump()` 定位，并（`d >= 6`）设 `visibility:hidden` 不参与绘制。
- `seek`/切歌/构建/旋转用更软的弹簧或无动画直接落位，避免长距离跳动。

### 3.2 层次：6 档连续推导

```
d:      0     1      2      3      4      5     >=6
opacity 1.0  0.62   0.42   0.28   0.17   0.09   0（且 hidden）
scale   1.0  0.986  0.972（2 档以下统一）
blur    0    0      0.6px  1.2px  1.8px  2.4px  0
```

已唱过的行（`i < anchor`）额外 +1 档，视觉上“退得更远”。模糊只为 2~5 档启用，`filter` 为 0 时写 `none`，避免给 58 行都建滤镜层。

### 3.3 逐字：单条连续前沿

- 构建时一次性测量每个 `span` 的宽度，按**阅读顺序累计**得到逻辑坐标：音节级 `vx / w`，span 级 `off`。
- 每帧算一个前沿 `front`（等价于参考项目的 `sweepFront`：第一个音节从软边完全在左外开始，最后一个到完全在右外结束）。
- 关键：`--p` 与软边宽度 `--g` **必须是同一单位（px）**。写作
  `--p(px) = front - vx - off`，并把 `px` 钳制到 `±(w + g)`：
  - 完全唱过 → `p = w + g`（整段 warm）
  - 完全未唱 → `p = -(w + g)`（整段 dim，且软边落在元素之外，不会出现亮边）
  - 只有紧邻前沿的那一个 span 会落在 `(-g, w)` 区间，形成唯一的软边
- 因此既有“单条连续前沿”的效果，又不会让未唱的字被 `--hot` 染色；换行也正确（用的是阅读顺序坐标，不是视觉 x）。

### 3.4 环境光：封面取色

- 封面降采样到 12×12，按 5-bit 色相分桶，取“出现次数 × 饱和度”最高的桶作暖光 `--c1`，整体均值偏冷作 `--c2`。
- 写进 `.haze` 的 CSS 变量，由两层 `radial-gradient` + `::after` 的 26 s 慢速漂移呈现；跨域/解码失败时静默回落到默认暖橙。
- 不引入 WebGL，零依赖。

### 3.5 横屏双栏

```
grid-template-areas: "top stage" / "footer footer"
左栏 34%：封面（min(46%, 240px) 圆形）+ 歌名 + 元信息
右栏：歌词（独立视口，锚点同样按右栏高度计算）
```

断点 `orientation: landscape and min-width: 700px and min-height: 380px`，**不是把竖屏旋转**。

### 3.6 可访问性

`prefers-reduced-motion: reduce` 时：强制 `instant` 落位、关闭模糊与背景漂移、保留原有 transition 关闭规则。

## 4. 实测结果

| 指标 | 结果 | 方法 |
|---|---|---|
| 帧率 | **60.1 fps**（390×844，58 行） | `Tools/PlaybackClockDiagnostics/cdp-ui-check.ps1` |
| 参与模糊的行数 | **6**（此前误设为 56） | 同上 |
| 不参与绘制的行 | 50（`d >= 6`） | 同上 |
| JS 运行时错误 | **0** | 同上（`error` + `unhandledrejection`） |
| 播放时钟残留偏差 | p50 **0.20 ms** / p95 **0.60 ms** / max 0.7 ms | `cdp-diag-dump.ps1` + 45 s |
| 校准步长 | −0.10 … +0.30 ms | 同上 |
| 当前行索引倒退 | **0** | 同上 |
| 到达延迟补偿 | 100 % 生效 | 同上 |

即：**换掉整个运动模型后，上一轮辛苦调好的时钟/补偿没有被破坏**。

逐字路径单独用本地 stub（假 WS 服务，40 行全逐字）验证：`--p` 序列为 `100% / 40.5% / -47.2% / -94.5% / -150%`，证明前沿是**连续**的（负数即软边溢到未到的音节）。

## 5. 复现与验证方法

```powershell
# 截图（竖屏 / 横屏）
pwsh -File Tools\PlaybackClockDiagnostics\cdp-ui-shot.ps1 -Mode portrait  -Out shot.png
pwsh -File Tools\PlaybackClockDiagnostics\cdp-ui-shot.ps1 -Mode landscape -Out shot-ls.png

# 帧率 / 模糊层数 / 隐藏行数 / JS 错误
pwsh -File Tools\PlaybackClockDiagnostics\cdp-ui-check.ps1
```

> 这两个脚本会自动配对一台 `Shot` / `Fps` 测试设备；设备上限（默认 16）满了需要先撤销**测试设备**（不要整批撤销，会误删真机凭证）。

## 6. 第二轮修复（2026-12-10，按用户反馈）

| # | 问题 | 根因 | 修复 |
|---|---|---|---|
| 1 | 未播放的歌词字全是“中间态”（既不像未唱也不像已唱） | `--p` 用百分比、`--g` 用 px，且 `--g` 恒为 12.7px。于是 `--p: 0%` 的未唱音节，渐变前 12.7px 落在 `--hot`（亮奶白）带上，**每个字开头都被染亮一截** | 两者统一为 px；`--p` 由 `front - vx - off` 直接给出并钳制到 `±(w + g)`；`--g` 在测量阶段写一次，不再逐帧写 |
| 2 | 专辑封面不该是圆形 | `.disc{border-radius:50%}` + 中心孔 | 改圆角矩形（竖屏 13px、横屏 `clamp(14px,2vw,22px)`），移除中心孔与 `<i class="hole">` |
| 3 | 配色应跟随封面动态取色 | 只把封面取色用在了背景环境光，文字主色仍是固定暖橙 | 由封面主色派生整套主题色：`--warm`（高饱和）/ `--hot`（近白高光）/ `--dim`（低饱和暗色）/ `--ash` / `--muted`；黑白封面（饱和度 < 0.08）回落到默认暖橙 |
| 4 | 正在播放的行左侧竖线多余 | `.line::before` 装饰条 | 移除该伪元素与行首 18px 内边距 |

回归（45 s，真实宿主）：`|diff|` p50 **0.30 ms** / p95 **0.90 ms** / max 1.2 ms，校准步长 −0.10…+0.30 ms，行索引倒退 **0**；
`cdp-ui-check.ps1`：60 fps、模糊层 8、隐藏行 48、0 运行时错误。

逐字路径用本地 stub 复核：未唱 span 的 `--p` 均 ≤ −(w)，即完全 dim；仅紧邻前沿的 span 落在软边区。

## 7. 遗留与后续可做项

1. **间奏点**（三颗呼吸点）：行间空档 > 阈值时显示，Seek 后从目标时间重开 —— 参考项目与 AMLL 都有，本轮未做。
2. **手势滚动**（拖动 + 惯性 + 橡皮筋 + 3 s 后恢复自动跟随）：真机上“往上翻一下看下面的词”是高频需求。
3. **词级动效**：唱到的词轻微上浮（0.05em）、长音 swell + 辉光。
4. **倍速 / 无逐字源的降级**：当前整行无音节时直接整行高亮，可加“整行从左到右扫一遍”的近似效果。
5. **低端机实测**：60 fps 是本机 headless 数据；真机（尤其旧 iPad / 低端安卓）需要复测，必要时把 `NEAR_RANGE` 调到 6、关闭模糊。
