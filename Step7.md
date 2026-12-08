# LyricCast Step 6：原文 Karaoke 逐字高亮前端实现

## 一、当前状态

已经完成 BetterLyrics 逐字歌词调查，具体见：

LyricCast_WordByWord_Lyrics_Investigation.md

已确认：

1. BetterLyrics 的 IGsmtcService.CurrentLyricsData 可以提供原文逐字数据。
2. LyricsLine.PrimarySyllables 包含逐字/逐词时间信息。
3. 时间单位为毫秒，基准为歌曲开始位置。
4. IsPrimaryHasRealSyllableInfo 用于区分真实逐字数据和推定数据。
5. LyricCast 后端已经映射为 SyllableDto 和 LyricLineDto。
6. HTTP /api/state 和 WebSocket 已经传输 primarySyllables。
7. 真实宿主测试已验证 58 行、315 个音节的数据传输。
8. 当前 index.html 尚未使用 primarySyllables，仍然采用整行高亮。

因此本阶段重点是前端实现，不要重新实现歌词获取和解析。

## 二、设计要求

采用已确定的 UI 方向：

- 沉浸式暗色视觉风格。
- 原文优先。
- 翻译显示在原文下方。
- 原文使用 Karaoke 逐字高亮。
- 音译默认隐藏。
- 手机竖屏优先，兼容平板横屏和桌面。

## 三、开发前检查

检查当前前端实现：

- index.html
- WebSocket 消息处理
- position 消息结构
- hello / lyrics 消息结构
- PlaybackSnapshot
- LyricsDto
- LyricLineDto
- SyllableDto

确认真实字段名称、大小写和时间单位。

不要假设前端字段与 C# 属性名称完全一致。

## 四、Karaoke 实现

对每行歌词：

当满足：

line.hasWordByWord === true

且：

line.primarySyllables 非空

则启用真实逐字高亮。

否则使用整行高亮降级。

每个音节包含：

- startMs
- endMs
- text

根据当前播放位置计算音节高亮状态。

设：

progress = (positionMs - startMs) / (endMs - startMs)

将结果限制在 0 到 1。

推荐使用 CSS 渐变或遮罩实现平滑高亮。

注意：

1. 不要对整句文本做简单的平均时间分配。
2. 不要把推定音节误认为真实逐字数据。
3. 不要伪造翻译和音译的逐字时间。
4. 正确处理空文本和零时长片段。
5. 处理异常时间戳和时间重叠。
6. 逐字动画不能引发整行歌词反复重建。

## 五、播放时钟

使用现有 position 消息进行时间校准。

优先检查 atUnixMs 的真实含义和单位。

不要简单地用 setInterval 累加 positionMs。

使用 requestAnimationFrame 更新动画。

播放暂停时冻结时间。

恢复播放时重新校准。

切歌时重置旧歌曲的动画状态。

收到新的 position 消息时平滑校准，避免突然跳动。

如果播放器进度存在跳转或拖动，应及时校准，不要继续使用旧的插值时间。

## 六、歌词滚动

逐字高亮与歌词滚动分开管理：

- 当前歌词行保持在可视区域中心附近。
- 上下歌词自然移动。
- 同一行内部的逐字变化不触发整行滚动。
- 切歌时重新定位。
- 暂停时停止自动滚动。
- 不允许频繁重建全部歌词 DOM。

## 七、数据处理问题

调查报告指出当前后端映射存在一个潜在问题：

syllable.EndMs ?? syllable.StartMs

建议将 EndMs 缺失时的回退逻辑改为下一音节的 StartMs，最后一个音节回退到行结束时间。

先检查当前代码是否仍然存在该问题。

如果存在，进行最小修复并添加测试。

StartIndex 可以作为可选增强字段，不是当前阶段必须条件。

不要为了实现逐字高亮而直接序列化 BetterLyrics 的 LyricsData 或 LyricsLine。

继续使用现有 DTO。

## 八、异常和降级处理

以下情况都必须正常显示：

1. 没有歌词。
2. 歌词加载中。
3. 歌词匹配歌曲不一致。
4. 普通 LRC。
5. 真实逐字歌词。
6. 某些行有逐字数据，某些行没有。
7. 歌词行存在空格和标点。
8. 中英文混合歌词。
9. 歌曲切换。
10. 暂停、恢复和拖动进度。

对于没有真实逐字信息的行，使用整行高亮，不要显示伪 Karaoke。

## 九、测试要求

至少使用：

- 一首有真实 QRC/KRC 逐字数据的歌曲。
- 一首普通 LRC 歌曲。
- 一首中英文混合歌词。

验证：

- 逐字高亮是否与播放进度同步。
- 切歌后是否正确重置。
- 暂停和恢复是否正常。
- 拖动进度是否正确定位。
- 翻译是否跟随当前原文行。
- 无逐字数据时是否正确降级。
- 手机端是否出现歌词换行、抖动或明显卡顿。

## 十、交付

完成后提供：

1. 修改文件列表。
2. 关键实现说明。
3. DTO 字段使用说明。
4. 测试歌曲及测试结果。
5. 手机端截图。
6. 已知问题。

本阶段不修改 BetterLyrics 宿主源码，不重新实现歌词获取服务，不解析 Raw 原始歌词。