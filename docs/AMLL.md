# LyricCast UI 优化：AMLL 设计与渲染架构参考调查

## 1. 目标

参考开源项目 AMLL（Apple Music Like Lyrics），对现有 LyricCast Web UI 进行设计和技术调查。

参考项目：

- https://github.com/amll-dev/applemusic-like-lyrics
- https://amll.dev/
- https://amll.dev/guides/component/sequence
- https://amll.dev/guides/component/seeking
- https://amll.dev/guides/component/styling

当前 LyricCast 页面：

`LyricCast.Server/wwwroot/index.html`

目标不是直接复制 AMLL Player，而是研究如何将其优秀的逐字歌词表现、布局、动态背景和动画机制应用到 LyricCast。

## 2. 必须保留的现有功能

不得破坏：

- 现有设备配对流程。
- HttpOnly Cookie 认证。
- WebSocket 连接与重连。
- hello、state、playback、lyrics、position、cover 消息处理。
- 现有 PlaybackClock。
- Seek 同步逻辑。
- 歌词 DTO。
- 逐字时间戳。
- 当前设置和连接状态显示。

不得为了 UI 优化修改服务端协议。

## 3. AMLL 重点研究内容

### 3.1 歌词渲染

研究：

- LyricPlayer。
- setLyricLines。
- setCurrentTime。
- resume / pause。
- update(delta)。
- 歌词行动画。
- 逐字遮罩。
- 多行歌词。
- 翻译与音译。
- 长歌词换行。

重点分析 AMLL 的歌词数据模型与 BetterLyrics DTO 是否兼容。

如果不兼容，设计一个独立的 LyricCastToAmlAdapter。

禁止重新解析 QRC/LRC。

### 3.2 播放时钟

研究 AMLL 对以下内容的处理：

- 正常播放推进。
- Seek。
- 暂停。
- 恢复。
- 页面恢复。
- 歌词重新加载。
- 动画帧更新。

特别注意：

AMLL 的 `setCurrentTime()` 和 `update(delta)` 是两个不同职责。

不得让 AMLL 成为 LyricCast 播放时间的权威来源。

LyricCast PlaybackClock 仍然负责输出当前播放位置。

### 3.3 视觉设计

研究以下部分：

- 当前行和上下文歌词的层次。
- 逐字高亮效果。
- 歌词行之间的间距。
- 翻译和音译布局。
- 歌词切换动画。
- 封面模糊背景。
- 动态渐变。
- 动画节奏。
- 主题和颜色变量。

### 3.4 竖屏与横屏

分别设计：

竖屏：
- 封面位于上方。
- 歌曲信息清晰。
- 歌词位于下方主要区域。
- 控制按钮和进度条合理布置。

横屏：
- 左侧封面和歌曲信息。
- 右侧歌词。
- 不简单旋转竖屏布局。

## 4. 比较三种实现方案

A. 直接集成 AMLL Core。

B. 仅参考 AMLL，自行实现 Web 歌词组件。

C. 保留现有歌词实现，仅改进 CSS 和动画。

比较：

- 开发成本。
- 性能。
- 与当前数据模型的兼容性。
- 时钟兼容性。
- 维护成本。
- 许可证影响。

AMLL 当前使用 AGPL-3.0-only。必须单独分析直接集成的许可证影响，不能忽略。


## 5. 输出报告

文件：

`LyricCast_AMLL_UI_Investigation_Report.md`

报告包含：

1. 当前 index.html 的 UI 结构分析。
2. AMLL 的设计和技术特点。
3. 两者数据模型对照。
4. 三种集成方案比较。
5. 竖屏和横屏设计草图。
6. 动画实现建议。
7. 播放时钟兼容性分析。
8. AGPL-3.0-only 许可证影响。
9. 推荐方案及原因。
10. 预计修改文件清单。

## 7. 执行约束

本阶段只调查，不修改代码。

不要：

- 直接安装 AMLL。
- 修改 index.html。
- 修改 WebSocket 协议。
- 修改 PlaybackClock。
- 修改 BetterLyrics 插件。
- 删除现有 UI 功能。

最终先提交调查报告，等待确认后再进入实现阶段。