# LyricCast Step 6/7 报告：原文 Karaoke 逐字高亮前端实现

- 日期：2026-12-08
- 宿主：BetterLyrics `1.3.563.0`（真实安装）
- 插件：`LyricCast.Plugin 0.1.0`（本次已重新构建并部署到宿主）
- 范围：只做前端显示与必要的最小后端修复；不修改宿主源码、不重新实现歌词获取、不解析 Raw

---

## 1. 修改文件列表

| 文件 | 改动 |
|---|---|
| [index.html](file:///e:/GitRepo/LyricCast/LyricCast.Server/wwwroot/index.html) | 重写为沉浸式暗色 Karaoke 页面：逐字渐变、播放时钟、滚动管理、降级、音译开关、配对页重设计 |
| [SyllableMapping.cs](file:///e:/GitRepo/LyricCast/LyricCast.Server/SyllableMapping.cs) | 新增纯函数：音节 `EndMs` 缺失/重叠/异常时间的规范化 |
| [SnapshotStore.cs](file:///e:/GitRepo/LyricCast/LyricCast.Plugin/Runtime/SnapshotStore.cs#L181-L196) | 改用 `SyllableMapping.Map(...)`，替换 `EndMs ?? StartMs` |
| [SyllableMappingProbe.cs](file:///e:/GitRepo/LyricCast/Tools/LanServerProbe/SyllableMappingProbe.cs) | 新增 9 个边界用例 |
| [LanServerProbe/Program.cs](file:///e:/GitRepo/LyricCast/Tools/LanServerProbe/Program.cs#L36-L42) | 接入上述用例 |
| [MediaSessionProbe/Program.cs](file:///e:/GitRepo/LyricCast/Tools/MediaSessionProbe/Program.cs) | 新增 `song <title> <artist>` 与 `seek <seconds>` 测试参数 |

构建：`dotnet build LyricCast.Plugin.csproj -c Release` → 0 错误；`.blp` 已同步重建（67,555 字节）。

---

## 2. 关键实现说明

### 2.1 设计方向

- 视觉：深墨底色（`#07080C`）+ 钨丝灯暖色（`#F4B25F`），避免默认“纯黑 + 荧光绿”。
- 签名元素：**声线针**——每个音节内部一条约 12px 的高亮过渡带，随演唱推进扫过文字；行首另有一道极细的暖色竖线标记当前行。
- 排版：原文 600 字重、`clamp(23px, 5.4vw, 40px)`；译文在下、更小更淡；音译默认隐藏。
- 手机竖屏优先，平板/桌面居中列（最大 920px），`env(safe-area-inset-*)` 适配刘海。
- 静态资源全部内联，无外部字体/CDN（局域网离线可用）。

### 2.2 逐字高亮

- 仅当 `line.hasWordByWord === true` 且 `primarySyllables` 非空时启用；否则整行高亮。
- 每个音节渲染为 `span.syl`，用 CSS 渐变 + `background-clip:text`：
  ```
  linear-gradient(90deg, warm 0 p%, hot p%, hot (p+glow), dim (p+glow+1px))
  ```
  `p` 由 `(now - start) / (end - start)` 计算并 clamp 0..1；只有 `0<p<1` 时才显示 12px 的“针”过渡带。
- 每帧只更新当前音节（1–2 次样式写入），已完成的音节直接置 100%，不重建 DOM。
- 降级：`hasWordByWord=false` 的行不生成 `span.syl`，只做整行提亮，绝不做“平均分配”的伪高亮。

### 2.3 换行与长句

原始 QRC 的“音节”可能是一整句（例如韩文行），直接 `white-space:pre` 会撑破屏幕。实现上：

- 按空白把音节文本切成词，空格作为 **span 之外的文本节点**，才能成为真正的断行点；
- 无空格超长串每 16 个字素切块，块间插入 `<wbr>`；
- 实测 390×844 下 58 行全部 `scrollWidth == clientWidth`，无横向溢出。

### 2.4 播放时钟

- 基准：`position` 消息以“到达时刻”为基准（`posBase/posAt`），避免手机与 PC 时钟不一致；
- `atUnixMs` 仅在两端的系统时间接近（0 ≤ 偏差 < 1.2s）时用于补偿网络延迟；
- `requestAnimationFrame` 插值，暂停时冻结；
- 新 position 到达时只向目标收敛 35%（避免抖动），差值 > 1.5s 判定为拖动/跳转并立即对齐；
- 切歌/hello 直接以快照位置为基准并重定位。

### 2.5 滚动

- 仅在活动行索引变化时更新 `#track` 的 `translateY`，CSS 过渡 0.55s；
- 逐字变化不触发滚动；
- 暂停时不再自动滚动（拖动/切歌时用 `transition:none` 立即定位）；
- 歌词 DOM 只在 `lyrics` 消息内容变化时重建（JSON 去重），`playback/position` 消息不重建。

### 2.6 状态与异常

- `None` → “等待播放”；`Loading` → “歌词加载中”；`NotFound`/空行 → “未找到歌词”；
- `matchesCurrentSong=false` 时保留旧歌词并加 `.stale`（降低透明度 + 状态栏“歌词同步中”）；
- 空文本音节跳过；零/负时长按“已唱完”处理；重叠时间在 DTO 层截断；
- 音译开关持久化到 `localStorage`，无音译数据时按钮隐藏；
- 遵守 `prefers-reduced-motion`；焦点可见样式、状态 `aria-live=polite`。

---

## 3. DTO 字段使用说明（以前端实际收到的 camelCase 为准）

| 字段 | 用途 |
|---|---|
| `lyrics.state` | `0=None / 1=Loading / 2=NotFound / 3=Ready` |
| `lyrics.songKey` | 判断歌词是否属于当前歌曲 |
| `lyrics.matchesCurrentSong` | `false` → stale 样式，但继续显示 |
| `lyrics.lines[].startMs / endMs` | 行时间，**毫秒**，相对歌曲开头 |
| `lyrics.lines[].primary` | 原文（无逐字时直接渲染它） |
| `lyrics.lines[].secondary / tertiary` | 译文 / 音译，整行文本 |
| `lyrics.lines[].hasWordByWord` | 唯一判定是否启用逐字高亮的字段 |
| `lyrics.lines[].primarySyllables[]` | `{ startMs, endMs, text }`，毫秒 |
| `position.positionMs / atUnixMs / isPlaying` | 播放时钟校准 |
| `playback.positionMs / positionAtUnixMs / song` | 切歌/恢复时的基准 |
| `hello` / `state` | 首屏完整快照 |

后端修复后的语义：`primarySyllables[].endMs` 一定 ≥ `startMs`，缺失时回退到下一音节开始、最后一个回退到行结束，且不与下一音节重叠。

测试输出（LanServerProbe）：

```
[PASS] 中间音节缺 EndMs → 下一音节开始
[PASS] 最后音节缺 EndMs → 行结束
[PASS] 最后音节缺 EndMs 且无行结束 → 零时长
[PASS] 时间重叠 → 截断到下一音节开始
[PASS] EndMs 小于 StartMs → 收敛为零时长
[PASS] 行结束小于起始时间 → 收敛为零时长
[PASS] 空文本保留、不影响时间
[PASS] 空音节列表 → null
[PASS] null 输入 → null
```

---

## 4. 测试歌曲及结果

### 4.1 真实逐字（QRC）

歌曲：`SUPERPOWER`（QQ 来源 QRC）
数据：58 行、58 行真实逐字、315 个音节

| 验证项 | 结果 | 证据 |
|---|---|---|
| 逐字同步 | PASS | 采样中进度持续推进：30.17% → 53.12% → 55.91% → 57.09% → 67.75% … |
| 暂停冻结 | PASS | 暂停期间同一行进度连续两次为 `70.43%`（另一轮为 `92.47%`），状态“已暂停” |
| 恢复播放 | PASS | 恢复后进度继续：70.96% → 72.98% → 75.32% |
| 拖动进度 | PASS | `seek 90s` 后活动行从 `나열해 top 10…` 直接跳到 `Broken & bruised…`，并继续推进 |
| 切歌重置 | PASS | 标题变为 `SUPERPOWER (Instrumental)` 时活动行清空，随后从新歌第一行开始 |
| 译文跟随 | PASS | 每行原文下方紧邻该行译文（如 “Pain is my superpower / 苦痛赐我力量”） |
| 中英韩混合 | PASS | 同一页内英文、中文、韩文均正常换行与高亮 |
| 页面无横向溢出 | PASS | CDP：`overflowLines=0`，`maxScrollWidth=maxClientWidth=324`（390×844） |

日志：`Tools/Step5Artifacts/playback-watch.log`、`playback-watch-seek.log`

### 4.2 普通 LRC（降级）

歌曲：`Uptown Funk`（LrcLib 来源，108 行，`hasWordByWord` 全为 false）
方法：临时把 MediaSessionProbe 的歌词来源限制为 LrcLib，测完已恢复原设置。

| 验证项 | 结果 | 证据 |
|---|---|---|
| 不出现伪 Karaoke | PASS | 全页 `.syl` 与 `.line.k` 数量为 0；当前行整行统一颜色 |
| 整行高亮 | PASS | 当前行 `active` 类、计算色 `rgb(237,231,220)` |
| 译文缺失时不报错 | PASS | 该来源本身无译文，页面仅少译文行；数据源问题非前端缺陷 |

### 4.3 无歌词

歌曲：`zzzzzzzzzz`（宿主返回 `state=2`）

- 页面显示“未找到歌词”，页头显示歌名，连接状态正常，无脚本错误。

### 4.4 音译开关

- 宿主当前关闭了全部罗马音（`Is*RomanizationEnabled=false`），没有可用的 `tertiary` 数据；
- **未实测**开关视觉效果；代码层默认隐藏 `.line-tertiary`，只有存在音译行时才显示“音译”按钮。

---

## 5. 手机端截图

> 说明：以下为 Chromium 设备模拟（390×844、DPR 2），**不是真实手机**。

- [手机竖屏 390×844](computer://e:\GitRepo\LyricCast\Tools\Step5Artifacts\mobile-390x844.png)
- [桌面 1280×800](computer://e:\GitRepo\LyricCast\Tools\Step5Artifacts\desktop-1280x800.png)
- [无歌词状态](computer://e:\GitRepo\LyricCast\Tools\Step5Artifacts\empty-state.png)
- 预览（压缩版）：[mobile-preview.jpg](computer://e:\GitRepo\LyricCast\Tools\Step5Artifacts\mobile-preview.jpg)、[desktop-preview.jpg](computer://e:\GitRepo\LyricCast\Tools\Step5Artifacts\desktop-preview.jpg)

截图要点：

- 当前行部分文字暖色、其余暗色，边界有 12px 高光带；
- 已唱过的行保持暖色但整体降低不透明度；
- 译文在原文下方，未播放行自然淡出（顶部/底部遮罩）；
- 页脚显示连接状态与“已暂停”。

---

## 6. 已知问题

1. **真实手机/平板未验证**：只有设备模拟与桌面 Chromium；未验证 iOS Safari、微信内置浏览器、锁屏/后台恢复。
2. **音译逐字不存在**：宿主 `SecondarySyllables/TertiarySyllables` 从未赋值，译文/音译只能整行显示；音译开关未实测（无数据）。
3. **音译按钮无数据时隐藏**：这是有意设计，但用户可能不知道存在该能力。
4. **宿主播放器退出后保留旧状态**：`ready=true` 且继续显示上一首；插件无法区分“播放器退出”和“暂停无新会话”。
5. **无 HTTPS**：局域网可嗅探 Cookie/令牌；配对码为 6 位数字且无失败次数锁定（仅 10 分钟 / 5 次上限）。
6. **`atUnixMs` 依赖两端时钟接近**：偏差 ≥1.2s 时退回“到达时刻”基准，会带入约一个网络单程延迟的误差（局域网通常 <10ms）。
7. **超长无空格文本**：按 16 个字素硬切；极端语言（无空格且不可断行）可能出现不自然的断点。
8. **文本以音节为准**：若某来源的音节拼接与 `primary` 不一致，页面显示的是音节文本（当前 QRC/LRC/TTML 实测一致）。
9. **未提供进度条/拖动控件**：本阶段只做只读展示；拖动由播放器侧完成，页面只负责跟随。
10. **`.blp` 的宿主设置页点选安装**仍未在自动化环境点击（与 Step5 结论一致）。

---

## 7. 复现方式

```powershell
# 1) 后端映射单测
dotnet run --project Tools\LanServerProbe\LanServerProbe.csproj -c Release

# 2) 真实宿主：逐字歌曲
Tools\MediaSessionProbe\bin\Release\net10.0-windows10.0.26100.0\MediaSessionProbe.exe continuous

# 3) 暂停 / 恢复 / 切歌
Tools\MediaSessionProbe\bin\Release\net10.0-windows10.0.26100.0\MediaSessionProbe.exe

# 4) 拖动 90 秒
Tools\MediaSessionProbe\bin\Release\net10.0-windows10.0.26100.0\MediaSessionProbe.exe seek 90

# 5) 手机尺寸截图（CDP 设备模拟）
pwsh -File Tools\Step5Artifacts\cdp-mobile-shot.ps1 `
  -Url "http://127.0.0.1:41234/?token=<token>" -Width 390 -Height 844 -Mobile `
  -Out Tools\Step5Artifacts\mobile-390x844.png
```
