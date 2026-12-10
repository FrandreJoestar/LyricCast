# LyricCast × AMLL：UI 与渲染架构调查报告

> 调查日期：2026-12-10
> 阶段：**只调查，不改代码**（未安装 AMLL、未修改 `index.html`、未改协议/DTO/PlaybackClock）
> 任务书：`docs/AMLL.md`
> 参考：AMLL（apple-music-like-lyrics）`@applemusic-like-lyrics/core@0.7.2`

## 0. 事实来源与可信度声明

本报告的 AMLL 结论**全部来自实抓资料**，不是凭记忆：

| 资料 | 取得方式 | 版本/摘要 |
|---|---|---|
| `@applemusic-like-lyrics/core` 包元数据 | `registry.npmjs.org` | 最新 **0.7.2**（2026-11-21 发布），**AGPL-3.0-only**，unpacked 2,092,793 B，共 38 个历史版本 |
| 类型定义 `amll-core.d.mts` | unpkg | 93,365 B，API 签名逐条核对 |
| 运行时入口 `amll-core.mjs` | unpkg | 318,746 B，含 11 条顶层 `import`（其中 7 条为 `@pixi/*`） |
| 样式 `dist/style.css` | unpkg | 6,653 B，暴露 8 个 `--amll-lp-*` 变量 |
| 官方指南 `packages/docs/src/content/docs/guides/component/{sequence,seeking,styling}.md` | raw.githubusercontent | 时序、跳转、样式三篇全文 |
| 仓库元信息 | GitHub API | `amll-dev/applemusic-like-lyrics`，AGPL-3.0，2,241 stars，210 forks，main 最后推送 2026-11-28 |
| 仓库包结构 | GitHub API | `core / docs / lyric / playground / react / react-full / ttml / vue` |

**未验证（本阶段受“不得安装 AMLL”约束）**：打包并树摇后的最终产物体积、`MeshGradientRenderer` 是否真的不依赖 PixiJS、低端手机上的 WebGL2 帧率。这些在报告中单独标注为“需实测”。

---

## 1. 当前 `index.html` 的 UI 结构分析

`LyricCast.Server/wwwroot/index.html`：**54,785 B / 1,443 行**（CSS 9,920 B，JS 41,432 B），单文件、零外部依赖、零构建步骤，由 `LyricCast.Server.dll` 作为嵌入资源直接返回。

### 1.1 DOM 结构

```
body[data-conn=on|off|connecting]
├── .haze                     径向暖光 + 冷调底光（radial-gradient）
├── .grain                    内联 SVG 噪点，mix-blend-mode: overlay, opacity .05
├── .app                      grid: auto / 1fr / auto
│   ├── header.top            .disc(封面圆形+中心孔) .ident(.title/.meta) .pill(音译开关)
│   ├── main.stage            position:relative, overflow:hidden
│   │   ├── .viewport         上下 mask-image 渐变遮罩
│   │   │   └── .track        唯一被 transform 平移的容器
│   │   │       └── .line × N  .line-primary(.syl × M) / .line-secondary / .line-tertiary
│   │   └── .empty            等待播放 / 加载中 / 未找到
│   └── footer.footer         .signal(连接指示灯) + #status(role=status, aria-live)
└── .pair                     配对遮罩面板（.card / #code / #pair / #deviceName）
```

- 主题变量 12 个（`--ink / --text / --dim / --ash / --warm / --hot / --muted / --hair` + 3 组字体栈）。
- 断点 4 个：`min-height:760px`、`max-height:520px`、`min-width:820px`、`prefers-reduced-motion`。
- **没有横屏专用布局**：只有 `min-width:820px` 加宽内边距，本质仍是竖屏单列。

### 1.2 歌词渲染实现（现状核心）

| 关注点 | 现实现 | 关键代码 |
|---|---|---|
| 当前播放位置 | 自有 PlaybackClock：`posBase + (performance.now() - posAt)` | `nowMs()` |
| 逐字高亮 | 每个音节一个 `<span class="syl">`，用 `background-image: linear-gradient(90deg, warm 0..var(--p), hot ..var(--p)+var(--g), dim ...)` + `background-clip:text` 实现“遮罩推进” | `.line.k .syl`、`setSylProgress()` |
| 逐字进度 | 每帧按 `(now - start) / duration` 计算，仅当变化 >0.002 才写 CSS 变量 | `updateKaraoke()` |
| 行级状态 | `syncOrder()` 用缓存键 `posLine|gap`，只在**行索引变化时**批量写整首歌的音节（避免每帧写全量） | `frame()` |
| 当前行定位 | 二分查找最后一个 `start <= now` 的行 | `lastStarted()` |
| 滚动 | `#track` 的 `transform: translate3d(0, y, 0)`，`y = vh*0.40 - offsetTop - h/2`；CSS `transition: transform .55s cubic-bezier(.22,.61,.36,1)` | `scrollToLine()` |
| 滚动触发 | ①`setActive()` 换行时（仅播放中）②`seekScroll` 标志（切歌/Seek/建行/回前台） | `frame()` 尾部 |
| 长文本换行 | 音节文本按空白切词，>16 字符再切块，空格放 `<span>` 之外、块间插 `<wbr>` | `tokenize()` |
| 翻译/音译 | `.line-secondary`（翻译）/ `.line-tertiary`（音译，`body.show-translit` 控制显隐，`localStorage` 记忆） | — |
| 陈旧歌词 | `stage.stale` 降透明度 | `renderLyrics()` |
| 诊断 | `?diag=1` 只读诊断 + 手动 `trimMs`（±500ms，`localStorage['lc.trim']`） | `buildDiag()` |

### 1.3 现状的优点

1. **零依赖、单文件、由 DLL 内嵌**：手机端无需联网取任何 JS/CSS，这对局域网离线场景是硬要求。
2. **每帧只改 CSS 变量**，不重建 DOM；逐字进度用 GPU 合成的渐变裁剪，开销很低。
3. **滚动与高亮已解耦**（上一轮修复）：正常播放期间不会每帧重启 `transition`。
4. **时钟单一权威**，且已经处理到达延迟补偿、Seek 重锚、后台恢复重校准。

### 1.4 与 AMLL 观感的差距（问题清单）

| 差距 | 现状 | AMLL 效果 |
|---|---|---|
| 行层级过渡 | 只有 3 档（`.active` / `.near` / 其余），`opacity` 线性过渡 | 按“距焦点行距”连续推导透明度、缩放、模糊档位 |
| 行位移节奏 | 单一 `transform` 过渡，所有行同时以同一曲线移动 | 逐行递增延迟的阶梯位移；纵向弹簧参数按相邻行时间间隔自适应 |
| 逐字遮罩 | 渐变宽度固定 12px（`--g`） | `setWordFadeWidth`（0.5 = iPad 手感，1 = Android 手感），且随字号缩放 |
| 间奏 | 无 | 间奏点（三点呼吸）动画 |
| 背景 | 静态 radial-gradient + 噪点 | 动态 mesh 渐变，低音驱动流动，封面取色生成调色板 |
| 横屏 | 单列拉伸 | 双栏（左封面信息 / 右歌词） |
| 背景人声/对唱 | 无（DTO 未暴露） | `isBG` / `isDuet`（背景行显示、对唱右对齐） |

---

## 2. AMLL 的设计与技术特点

### 2.1 定位（官方原文）

> “歌词组件只负责歌词视图本身，**不负责音频播放**。因此**宿主环境（也就是你的代码）需要管理音频播放**，并把音频播放状态与 AMLL 的组件状态桥接起来。”

这一点与 LyricCast 的现状**天然一致**：我们已经有自己的 PlaybackClock，AMLL 只是“渲染器”。

### 2.2 核心 API（逐条取自 `amll-core.d.mts` 0.7.2）

```ts
// 构造与挂载
const player = new LyricPlayer();          // 导出名 LyricPlayer 实为 DomLyricPlayer 的别名
host.appendChild(player.getElement());
player.dispose();

// 数据与配置
player.setLyricLines(lines: LyricLine[], initialTime?: number): void;
player.setOptimizeOptions(options: OptimizeLyricOptions): void;
player.updateLyricProcessConfig(config: LyricDataConfig): void;   // 批量更新，避免多次重建视图

// 时间推进（两个不同职责）
player.setCurrentTime(time: number, isSeek?: boolean): void;      // 只更新内部进度，不触发动画
player.update(delta?: number): void;                              // 逐帧应用动画

// 演出状态
player.pause(): void;   // 暂停间奏点等“演出”，并显示背景歌词
player.resume(): void;

// 表现调参
player.setEnableSpring(enable?: boolean);      // 弹簧动画；关闭则回退 CSS transition
player.setLinePosYSpringParams(params?);       // 纵向弹簧：重量/弹力/阻力
player.setLineScaleSpringParams(params?);
player.setWordFadeWidth(value?: number);       // 逐字渐变宽度，以主文字字号为单位，默认 0.5
player.setEnableScale(enable?: boolean);       // 非选中行轻微缩小
player.setEnableBlur(enable: boolean);
player.setHidePassedLines(hide: boolean);
player.setAlignPosition(alignPosition: number);
player.setAlignAnchor(alignAnchor: LayoutAlignAnchor);
player.setAlwaysPostpositionBackground(enable: boolean);
player.setEnableAutoSeekDetection(enable?: boolean);
player.resetScroll(targetOffset?: number);
player.getCurrentTime(): number;
player.getBottomLineElement(): HTMLElement;    // 底栏插槽，可塞自定义元素
```

另有导出：`MAX_FRAME_DELTA`（帧间隔上限）、`MaskObsceneWordsMode`、`LyricLineRenderMode`、`LayoutAlignAnchor`、`spring`、以及一整套调色板/色彩空间工具（`buildColorHistogram`、`createAutoPalette`、`createKMeansPalette`、`createOctTreePalette`、`createThemeColor`、`rgbToLab/oklab…`）。

### 2.3 时序契约（官方 `sequence.md`）

标准接入顺序：

```ts
const currentTime = Math.round(audio.currentTime * 1000);   // 毫秒整数
player.setOptimizeOptions({});
player.setLyricLines(lines, currentTime);
player.setCurrentTime(currentTime, true);
player.update(0);
```

- **单位是毫秒**，且“应为整数”，非有限值会被静默忽略。
- 播放中要**持续推送**进度，并**每帧调用 `update()`**。
- `setLyricLines` 传入后**不得再修改数组内对象**。
- `pause()` / `resume()` 由宿主的 play/pause 事件驱动。

### 2.4 跳转判定（官方 `seeking.md`）——对 LyricCast 最关键的一节

AMLL 把每次 `setCurrentTime` 分成「正常推进」与「跳转」两类，并**默认自动推导**：

| 判定条件 | 结论 |
|---|---|
| 进度**倒退**（无论幅度多小） | **无条件**判为跳转 |
| 进度前进明显超过应有的推进量 | 判为跳转 |
| 进度前进**慢于**真实时间（如延迟、<1 倍速） | **不**判为跳转 |
| **推送间隔超过约 1.2 秒** | **每一次推送都会被判为跳转** |

跳转帧会切换成另一套行为（官方表格）：

| 行为 | 正常播放 | 跳转 |
|---|---|---|
| 逐字遮罩 | 只为刚进入的行对齐一次 | 所有高亮行遮罩对齐到目标时间 |
| 动画延迟 | 逐行递增（阶梯位移） | 所有行同时位移 |
| 纵向弹簧 | 按相邻行时间间隔动态调整 | 固定较慢参数 |
| 间奏点动画 | 继续播放 | 从目标时间重新开始 |
| 用户滚动位置 | 保留 | 清除并恢复自动对齐 |

并且明确：“**跳转是逐帧推导的瞬时状态**，只在发生跳转的那一帧成立”，宿主不需要维护持续的 seek 状态。

> 另有重要限制：**AMLL 不支持倍速播放**，逐字遮罩恒以 1 倍速推进。LyricCast 的 SMTC 进度恒为 1 倍速，不受影响。

### 2.5 样式定制（官方 `styling.md`）

- 内部使用 CSS Module，类名被包装成 `_lyricLine_1266s_1` 形式，**不能靠类名覆盖**。
- 官方用 `data-amll-role` 标记主要元素，且承诺长期稳定：

| `data-amll-role` | 元素 |
|---|---|
| `line-wrapper` | 歌词行组容器 |
| `line` | 歌词行 |
| `main` | 主行 |
| `translation` | 翻译行 |
| `romanization` | 音译行 |
| `interlude-dot-container` / `interlude-dot` | 间奏点 |
| `bottom-line-wrapper` / `bottom-line` | 底栏 |

- 可调 CSS 变量共 8 个：`--amll-lp-width`、`--amll-lp-color`、`--amll-lp-font-size`、`--amll-lp-line-padding-x`、`--amll-lp-line-width-aspect`、`--amll-lp-bg-line-scale`、`--amll-lp-bottom-line-font-size`、`--amll-lp-hover-bg-color`。

### 2.6 背景渲染

```ts
const bg = BackgroundRender.new(MeshGradientRenderer);  // 或 PixiRenderer / TitaniumRenderer
document.body.appendChild(bg.getElement());             // 返回 <canvas>
await bg.setAlbum(imgOrUrl, isVideo);
bg.setFlowSpeed(speed); bg.setLowFreqVolume(v); bg.setHasLyric(b);
bg.setRenderScale(s); bg.setFPS(fps); bg.setStaticMode(b);
bg.pause(); bg.resume();
```

四种渲染后端：`MeshGradientRenderer`、`TitaniumRenderer`、`PixiRenderer`、`IsolationRenderer`（包装器）。配合调色板 API 可从封面图提取主色生成渐变。

### 2.7 体积、依赖与分发形态

| 项 | 值 |
|---|---|
| 包体积（解压） | 2,092,793 B |
| ESM 入口 | 318,746 B（单文件，但依赖 11 条顶层 `import`） |
| 运行时依赖 | `gl-matrix@4.0.0-beta.2`、`bezier-easing@^3.0.1`、`@ungap/structured-clone@^1.3.3` |
| peerDependencies | 7 个 `@pixi/*` 包（`app/core/sprite/display/filter-blur/filter-bulge-pinch/filter-color-matrix`） |
| 分发格式 | 仅 ESM + CJS，**无 UMD/IIFE**，无 `<script>` 直接可用版本 |

> **需实测**：ESM 入口存在 7 条顶层 `@pixi/*` 静态 import，因此不经树摇地整包引入会把 PixiJS 一并带入（估计 +数百 KB~1MB）。这些 import 是否只被 `PixiRenderer` 使用、能否被 tree-shake 掉，必须在真正打包后测量。

---

## 3. 两者数据模型对照

### 3.1 字段映射

| LyricCast DTO | AMLL | 说明 |
|---|---|---|
| `LyricLineDto.startMs` (double) | `LyricLine.startTime` (number, ms) | 直接对应 |
| `LyricLineDto.endMs` (double \| **null**) | `LyricLine.endTime` (number, ms) | **null 必须补值**，否则违反 AMLL 校验 |
| `LyricLineDto.primary` (string) | 由 `words[]` 拼接而成 | 整行高亮时构造单 `word` |
| `LyricLineDto.primarySyllables[]` | `LyricLine.words[]` | 逐字时一一对应 |
| `SyllableDto.startMs / endMs` | `LyricWord.startTime / endTime` | 对应 |
| `SyllableDto.text` | `LyricWord.word` | 对应 |
| `LyricLineDto.secondary` | `LyricLine.translatedLyric` | 翻译 |
| `LyricLineDto.tertiary` | `LyricLine.romanLyric` | 音译（对应页面 `body.show-translit`） |
| `LyricLineDto.hasWordByWord` | `words.length > 1` 即视为逐字 | AMLL 用数据形态表达，无布尔开关 |
| — | `isBG` / `isDuet` | **LyricCast 未提供**，只能填 `false` |
| — | `LyricWord.romanWord` / `ruby` / `obscene` | 未提供，留空 |
| `LyricsDto.state / songKey / matchesCurrentSong` | 无对应 | 由 LyricCast 自己消费（`stale` 判断等） |

### 3.2 兼容性结论与坑

**结构上高度兼容**（都是“行 → 词/音节 + 翻译 + 音译 + 起止毫秒”），可以直接写适配器，**不需要重新解析 QRC/LRC**（时间戳已由服务端 `SyllableMapping.Map` 归一化）。

但 `setLyricLines` 会**主动抛异常**（官方文档明示）：

- 时间戳不是有限非负数 → `TypeError`
- 任一“行/词/注音”的开始时间晚于结束时间 → `RangeError`

因此适配器必须做防御性归一化，这是与现状最大的差异（当前页面是自己算的，脏数据只会画歪，不会抛错）：

1. `endMs === null` → 回退为「下一行 `startMs`」或 `startMs + 估算时长`（建议 4s，并按 `durationMs` 截断）。
2. `endTime < startTime` → 夹成 `startTime`（AMLL 允许 0 长度，但不允许负）。
3. 时间戳非有限值（NaN/Infinity）→ 丢弃该音节或退化为整行。
4. 保证 `startTime` 单调不减（排序），避免“行顺序与时间不符”。
5. 空 `words` → 补一个覆盖整行的 `word`（AMLL 要求 `words` 非空）。
6. 数组与对象**在传给 AMLL 之后不得再修改**（官方要求）；我们现有的 `lastLyricsJson` 去重缓存可以直接复用，每次 `lyrics` 消息构造**新数组**。

### 3.3 适配器设计（如需接入）

```js
// 伪代码，本阶段不实现
function toAmlLines(lyricLines, durationMs) {
  const out = [];
  for (let i = 0; i < lyricLines.length; i++) {
    const l = lyricLines[i];
    const start = clampMs(l.startMs);
    let end = Number.isFinite(l.endMs) ? l.endMs
            : (lyricLines[i + 1] ? lyricLines[i + 1].startMs : start + 4000);
    end = Math.max(start, Math.min(end, durationMs || end));

    const words = (l.hasWordByWord && l.primarySyllables?.length)
      ? l.primarySyllables.map(s => ({
          startTime: clampMs(s.startMs),
          endTime: Math.max(clampMs(s.startMs), Number.isFinite(s.endMs) ? s.endMs : clampMs(s.startMs)),
          word: s.text || ''
        })).filter(w => w.word)
      : [{ startTime: start, endTime: end, word: l.primary || '' }];

    out.push({
      words: words.length ? words : [{ startTime: start, endTime: end, word: l.primary || '' }],
      translatedLyric: l.secondary || '',
      romanLyric: l.tertiary || '',
      startTime: start,
      endTime: end,
      isBG: false,      // DTO 未提供
      isDuet: false
    });
  }
  return out;
}
```

> 注意：现有页面的 `tokenize()`（按空白切词 + 16 字符切块 + `<wbr>`）是**排版层**的换行策略。AMLL 自行排版，因此接入后这套逻辑要移除；若不接入（方案 B/C），则应保留并升级。

---

## 4. 三种集成方案比较

### 方案 A：直接集成 AMLL Core

用 `LyricPlayer` + 可选 `BackgroundRender`，页面变成“薄壳 + 适配器 + 时钟桥接”。

- 需要**构建步骤**：现有页面是 DLL 内嵌单文件、零构建；AMLL 只有 ESM/CJS 且带 7 个 Pixi peer 依赖，必须用 esbuild/rollup 预打包成 IIFE，再作为嵌入资源打进 `LyricCast.Server.dll`。
- 观感上限最高（阶梯位移、弹簧、遮罩渐变、间奏点、背景渐变全部现成）。
- 定制受限于 `data-amll-role` + 8 个 CSS 变量；现有审美术语（暖橙 `--warm`、噪点、细竖线、圆盘封面）需要重新贴合。
- 双时钟风险：`setCurrentTime` / `update(delta)` 容易被误用成“第二个时钟”。
- **许可证：组合物需按 AGPL-3.0 分发（见 §8）。**

### 方案 B：只参考 AMLL，自研 Web 歌词组件

保留现有单文件零依赖结构，自己实现：遮罩渐变（沿用现有 `background-clip` 技巧 + 可调渐变宽度）、行缩放/透明度/模糊分档、阶梯延迟位移、弹簧（临界阻尼）、间奏点。

- 体积增量小（几 KB CSS + 十几 KB JS）。
- 与现有 PlaybackClock / trim / 诊断天然同源，无适配层风险。
- 无许可证负担。
- 成本最高的是**手感调参**（弹簧参数、阶梯延迟、模糊分档曲线）与**低端机性能**验证。

### 方案 C：保留现有实现，仅改 CSS 与动画

只做视觉升级：背景从静态 radial-gradient 升级为封面取色的多层渐变、行层级 3 档 → 5 档、遮罩渐变宽度跟随字号、换行与间距重调、横屏双栏布局。

- 成本最低（约 1~2 天），风险最低，可随时回退。
- 能拿到 AMLL 观感的“形”，拿不到“动”（阶梯位移、弹簧、间奏点、模糊）。

### 评分对比

| 维度 | A 直接集成 | B 自研参考 | C 仅改 CSS |
|---|---|---|---|
| 开发成本 | 中（构建链 + 适配器 + 时钟桥接 + 视觉重贴） | **高**（组件与手感全自研） | **低** |
| 运行性能 | 中（WebGL 背景 + 弹簧，需实测低端机） | 高（可裁剪，按需） | 最高 |
| 数据模型兼容 | 需适配器（时间戳校验会抛错） | 无（直接用现有 DTO） | 无 |
| 时钟兼容 | 需严格约束（见 §7） | 天然一致 | 天然一致 |
| 维护成本 | 跟随上游升级（API 仍在演进，0.x） | 自己维护 | 最低 |
| 分发形态影响 | **需引入构建步骤**，破坏“单文件内嵌” | 无 | 无 |
| 许可证 | **AGPL-3.0 传染整个分发物** | 无 | 无 |
| 观感上限 | 最高 | 高（取决于投入） | 中 |

---

## 5. 竖屏与横屏设计草图

### 5.1 竖屏（≤ 820px 或 portrait）

```
┌──────────────────────────────┐
│  ◉ 封面(圆盘)  歌名          │  ← .top，紧凑 46px
│                歌手 · 专辑    │
├──────────────────────────────┤
│        〈已唱完的行〉         │  opacity .28  scale .96
│                              │
│      已唱完的行（近）         │  opacity .55  scale .98
│                              │
│  ▎ 当前行 ███████░░░░        │  opacity 1.0  scale 1.00
│    翻译（次行）               │  opacity .7
│    音译（可选）               │  opacity .5  字号 -1
│                              │
│      下一行（近）             │  opacity .55  scale .98
│        〈后续行〉             │  opacity .28  scale .96
│                              │
├──────────────────────────────┤
│  ● 已连接 · 已暂停    [音译]  │  ← .footer
└──────────────────────────────┘
  焦点行锚点：视口高度 40%（沿用现状）
  行距：clamp(22px, 6.4vh, 34px)；当前行额外 +6px
```

### 5.2 横屏（landscape 且 min-width ≥ 820px）

```
┌────────────────────────────────────────────────────────────┐
│ ┌───────────────┐  ┌──────────────────────────────────────┐ │
│ │               │  │            〈已唱完〉                 │ │
│ │   封面 40%    │  │        已唱完（近）                   │ │
│ │  （圆角/模糊）│  │  ▎ 当前行 ████████░░░░                │ │
│ │               │  │    翻译 / 音译                         │ │
│ │  歌名（大）   │  │        下一行（近）                    │ │
│ │  歌手 · 专辑  │  │            〈后续〉                    │ │
│ │  进度/状态    │  │                                       │ │
│ └───────────────┘  └──────────────────────────────────────┘ │
│  ● 已连接                              [音译]               │
└────────────────────────────────────────────────────────────┘
   左栏 38~42%，右栏自适应；两侧各自 padding
   **不是把竖屏旋转**：左栏独立成块，右栏滚动区域独立计算锚点
```

实现要点（两种取向都应遵守）：

- 用 `@media (orientation: landscape) and (min-width: 820px)`，而非复用 `min-width` 断点。
- 横屏时滚动锚点仍取右栏高度的 40~45%，`scrollToLine()` 改为按 `.viewport` 自身高度计算（现有实现已用 `viewport.clientHeight`，天然支持）。
- 左栏封面用 `object-fit: cover` + 可选 `filter: blur()` 做背景层，避免为横屏单独加载图片。
- 安全区：竖屏保留 `env(safe-area-inset-*)`；横屏额外处理左右安全区（刘海/圆角）。

---

## 6. 动画实现建议

按投入从低到高排列，每条都可独立落地：

1. **遮罩渐变宽度随字号**：把现有硬编码 `--g: 12px` 改为 `0.5 * fontSize`（对应 AMLL 的 `setWordFadeWidth(0.5)` = iPad 手感，`1` = Android 手感），并做成可配置项。这是**性价比最高**的一项。
2. **行层级从 3 档扩到 5 档**：按“距焦点行距”推导 `opacity / scale / blur`，用 CSS 变量下发（`--o / --s / --b`），避免新增类名切换。
3. **阶梯延迟位移**（AMLL 的核心观感）：把单一 `transition` 换成“逐行不同 `transition-delay`”，延迟量随相邻行时间间隔缩短而减小；实现上用 CSS 变量 `--d` 写入每行，`transition: transform .55s var(--d) cubic-bezier(...)`。
4. **弹簧替代 transition**（可选开关）：临界阻尼弹簧 `x'' = -k(x - target) - c·x'`，每帧积分；低端机可回退 `transition`（等价 AMLL 的 `setEnableSpring(false)`）。
5. **间奏点**：行间空档 > 阈值时显示三点呼吸动画，Seek 后从目标时间重新计时（对齐 AMLL 行为）。
6. **背景**：从封面 `id` 取图 → 离屏 canvas 降采样到 16×16 → 取 3~4 个主色 → 多层 `radial-gradient` 叠加，用 CSS 动画缓慢漂移（不引入 WebGL；若后续要 mesh 渐变再评估）。
7. **性能红线**（沿用上一轮的教训）：每帧只允许写 CSS 变量；**不得**每帧改 `transform`（会打断合成层）、不得每帧重建 DOM、不得每帧重启 `transition`；滚动只在行索引真正变化时触发。

---

## 7. 播放时钟兼容性分析

**结论：AMLL 不能成为播放时间的权威来源。LyricCast PlaybackClock 继续负责输出当前位置，AMLL 只被“喂时间”。**

| 场景 | LyricCast 侧 | 喂给 AMLL 的方式 | 注意事项 |
|---|---|---|---|
| 正常播放 | `nowMs()` 每帧前进 | 每帧 `setCurrentTime(t)` + `update(delta)` | 推送间隔 16~33ms，远小于 1.2s，不会误判跳转 |
| 暂停 | `playing=false`，`nowMs()` 冻结 | `setCurrentTime(t)` 继续喂同一个值 + `player.pause()` | `player.pause()` **不冻结时间**，只停“演出”（间奏点/背景歌词）；时间冻结必须由我们保证 |
| 恢复 | `playing=true` | `player.resume()` + 继续喂时间 | — |
| Seek | 收到 `playback` 消息 → 硬重锚 | `setCurrentTime(t, /*isSeek*/ true)` | 显式 `isSeek` 可覆盖自动推导的边界情况；我们本来就知道是不是 Seek |
| 切歌 | `buildLines()` 重建 | `setLyricLines(newLines, currentTime)` → `setCurrentTime(t, true)` → `update(0)` | 必须**新数组**；旧数组不得复用 |
| 页面切后台再回来 | `visibilitychange` → 重新校准 | 先 `update(0)` 再 `setCurrentTime(t, true)` | rAF 暂停会让 `delta` 变得很大 |
| WebSocket 断线重连 | 收到 `hello` → 重锚 | 同上 | — |

**关键约束（必须写进实现规范）**：

1. **`update(delta)` 的 `delta` 只表示“距上次调用过了多久”，绝不能用来累加播放位置。** 时间只来自 `nowMs()`。
2. `delta` 要用 `MAX_FRAME_DELTA` 钳制（切后台回来时 `delta` 可能是几十秒，会让弹簧爆炸）。
3. **推送要足够密**：官方明示 >1.2s 会让每次推送都被判为跳转；我们的 rAF 推送天然满足，但若做“低功耗模式”（降到 1Hz）就会踩坑 → 低功耗时必须显式 `setEnableAutoSeekDetection(false)` 并改用 `isSeek` 参数。
4. **我们已有的到达延迟补偿 / `trimMs` 在喂时间之前生效**，AMLL 完全不需要感知；这也保证 `?diag=1` 的诊断数字仍然有效。
5. **不要**因为 AMLL 内部有 `TimelineController` / `SeekDetector` 就把进度计算搬进去——那会形成双时钟，且与我们已验证的“逐条到达延迟补偿”冲突。

---

## 8. AGPL-3.0-only 许可证影响

### 8.1 双方许可

| 项目 | 许可 |
|---|---|
| `@applemusic-like-lyrics/core@0.7.2` | **AGPL-3.0-only**（npm `license` 字段实测） |
| AMLL 仓库 | **AGPL-3.0**（GitHub API `license.spdx_id`） |
| LyricCast 仓库 | **GPL-3.0**（`LICENSE` 为 GNU GPL v3 全文 674 行） |
| 宿主 SDK `BetterLyrics.Sdk` | `GPL-3.0-or-later` |

### 8.2 组合是否合法：合法

LyricCast 的 `LICENSE` 含 **GPL-3.0 第 13 条「Use with the GNU Affero General Public License」**，原文：

> “Notwithstanding any other provision of this License, you have permission to link or combine any covered work with a work licensed under version 3 of the GNU Affero General Public License into a single combined work, and to convey the resulting work. The terms of this License will continue to apply to the part which is the covered work, but **the special requirements of the GNU Affero General Public License, section 13, concerning interaction through a network will apply to the combination as such.**”

也就是说：**GPLv3 与 AGPLv3 可以组合，但组合物整体要满足 AGPL §13。**

### 8.3 具体触发点与义务（若选方案 A）

1. `LyricCast.Plugin.v0.1.0.blp` 一旦内嵌 `amll-core` 的代码，该 `.blp` 就是“组合物”→ 分发时整个组合物须按 **AGPL-3.0** 提供。
2. AGPL §13 的“网络条款”：用户通过局域网访问 LyricCast 页面，属于“与程序远程交互”→ 必须向这些用户提供 **Corresponding Source**（可通过公开仓库 URL 满足，但需在页面/文档中明确声明与指引）。
3. 仓库需要从 `GPL-3.0` 改为 **AGPL-3.0**（或至少在 `LICENSE`/`NOTICE`/README 中声明分发物整体为 AGPL-3.0 并说明组合来源）。
4. 由于本项目本身开源，实际负担主要是**声明与合规动作**，不涉及额外付费或闭源禁忌；但对“希望以更宽松许可分发”的后续计划是实质限制。

### 8.4 方案 B / C 的许可影响

**零影响**：只参考设计、不复制代码，不产生衍生作品。注意“参考”的边界——照抄 AMLL 的具体实现代码（哪怕改写）仍可能构成衍生作品，因此 B 方案应当**独立实现**，不逐文件翻译上游代码。

---

## 9. 推荐方案及原因

**推荐路线：C（先做，立刻见效）→ 视验收结果再决定是否升级到 B；A 仅在明确接受 AGPL 与构建链时考虑。**

理由：

1. **当前缺口主要是“动”而不是“形”**：现状已有遮罩渐变、行层级、滚动锚点、封面与噪点底纹，缺少的是阶梯位移、连续层级、间奏点、动态背景。其中 1、3、5、6 项（§6）在**方案 C 内就能实现大半**，成本 1~2 天、零许可风险、单文件内嵌不被破坏。
2. **方案 A 的代价不成比例**：为拿到剩余观感，要引入 319KB+ 的 ESM + 7 个 Pixi peer 依赖 + 构建步骤，把“DLL 内嵌单文件、手机零联网”这一优势牺牲掉；同时把项目许可拉成 AGPL，并增加双时钟风险（我们已经花了很大力气把时钟做对）。
3. **方案 B 是“正确但昂贵”的选项**：如果验收后仍觉得比 AMLL 差一截（尤其是阶梯位移与弹簧手感），再自研组件，此时可复用 §6 的弹簧/层级算法，且仍然零依赖、零许可负担。
4. **AMLL 仍处于 0.x**（0.7.2，API 仍在演进，本轮就看到 `setOptimizeOptions` / `updateLyricProcessConfig` 这类新接口），直接绑定上游的长期维护成本偏高。

**决策阈值**（给后续确认用）：

- 若验收标准是“明显更顺滑、更有层次、横屏可用” → **C 足够**。
- 若验收标准是“要和 AMLL 播放器观感基本一致（含阶梯位移、弹簧、间奏点、动态背景）” → 走 **B**。
- 若还想复用 AMLL 的 TTML 解析、更多渲染后端、React/Vue 生态，且团队接受 AGPL + 构建链 → 才考虑 **A**。

---

## 10. 预计修改文件清单

### 方案 C（推荐先做）

| 文件 | 改动 | 风险 |
|---|---|---|
| `LyricCast.Server/wwwroot/index.html` | CSS 主体重写（层级变量、阶梯延迟、间距、遮罩宽度、横屏双栏）；`frame()/setActive()/scrollToLine()` 增加层级与延迟变量下发 | 中：触及滚动与高亮的既有解耦结构，需回归“无回弹” |
| `LyricCast.Server/wwwroot/index.html`（`buildLines()`） | 为每行写入 `--d`（阶梯延迟）等变量 | 低 |
| `LyricCast.Server/wwwroot/index.html`（`updateCover()`） | 新增“封面取色 → 背景渐变”逻辑（离屏 canvas 降采样） | 低：仅视觉 |
| `docs/reports/` | 本报告 | — |

**不需要改**：`LyricCast.Server/LyricCastServer.cs`（无新增路由）、`*.csproj`（无新增嵌入资源）、协议、DTO、PlaybackClock。

### 方案 B（若升级）

| 文件 | 改动 |
|---|---|
| `LyricCast.Server/wwwroot/index.html` | 拆出内部模块（仍在同一 `<script>` 内，用 IIFE 分区）：`layout` / `anim` / `karaoke` / `interlude` |
| `LyricCast.Server/wwwroot/index.html` | 新增弹簧积分器、层级推导、间奏点 DOM 与动画 |
| `docs/reports/` | 实现说明与性能实测数据 |

仍**不需要**改服务端与协议。

### 方案 A（若最终选择集成）

| 文件 | 改动 |
|---|---|
| `LyricCast.Server/wwwroot/vendor/amll.bundle.js`（新增） | esbuild 预打包产物（IIFE） |
| `LyricCast.Server/wwwroot/vendor/amll.css`（新增） | 上游 `style.css` + 本地覆盖 |
| `LyricCast.Server/LyricCast.Server.csproj` | 新增 `EmbeddedResource`（bundle/css） |
| `LyricCast.Server/LyricCastServer.cs` | 新增静态路由（`/vendor/amll.js`、`/vendor/amll.css`）与 `Content-Type` |
| `LyricCast.Server/wwwroot/index.html` | 换成 `LyricPlayer` + 适配器 + 时钟桥接；保留配对/连接/诊断 UI |
| `LICENSE` / `README.md` / `docs/handoff.md` | **AGPL-3.0 合规声明**与源码获取指引 |
| `package.json` / 构建脚本（新增） | 锁定 AMLL 版本、生成 bundle |

---

## 11. 未验证项与后续建议

1. **打包后体积与 PixiJS 是否被树摇**：需实际构建（本轮受“不得安装 AMLL”约束）。
2. **低端手机 WebGL2 性能**：`MeshGradientRenderer` + 弹簧在真机上的帧率未知，需真机实测（与上一轮一样，用 `?diag=1` + CDP/真机采样）。
3. **AMLL 0.7.x 与更高版本的行为差异**：跳转判定阈值（1.2s）、`data-amll-role` 集合、CSS 变量都可能在 0.8 变化，绑定上游需锁定版本。
4. **`isBG` / `isDuet` 的数据来源**：BetterLyrics DTO 目前未暴露，若要做背景人声/对唱效果，需先扩展 `LyricLineDto`（属于协议变更，需单独评审）。
5. **横屏布局需要在真实平板上验证**：`orientation` 切换时 `ResizeObserver` / `scrollToLine()` 的重算时机（现有实现有 `resize` 监听，但横竖屏切换会伴随视口高度剧变）。

---

## 12. 一句话总结

AMLL 的**数据模型与我们的 DTO 高度兼容**（写个适配器即可，不需要重新解析 QRC/LRC），**时钟契约也天然吻合**（它只要被喂时间）；但它**体积、依赖、构建形态与 AGPL 许可**都不适合直接塞进“单文件内嵌、手机零联网”的 LyricCast。差距主要在动画机制而非视觉骨架，因此先做方案 C（CSS + 阶梯位移 + 层次 + 横屏），把观感拉到 80%，再按验收结果决定是否自研组件（B）。
