# LyricCast：BetterLyrics 逐字歌词数据获取机制调查

## 调查目标

确认 LyricCast 能否直接获取 BetterLyrics 已经解析的逐字歌词数据，用于手机端 Karaoke 逐字高亮。

本阶段只调查，不修改业务代码，不实现前端动画。

## 一、检查宿主歌词模型

重点检查：

- LyricsData.cs
- LyricsLine.cs
- LyricsData 和 LyricsLine 引用的其他模型
- IGsmtcService.CurrentLyricsData
- 歌词解析器相关实现

需要明确：

1. LyricsData 包含哪些字段？
2. LyricsLine 包含哪些字段？
3. 是否存在逐字、逐词或逐音节数据？
4. 每个字词是否包含独立时间戳？
5. 时间戳使用什么单位？
6. 是否包含开始时间和结束时间？
7. 是否包含原文、翻译、音译各自的逐字数据？
8. 是否存在逐字数据缺失的情况？

不要仅根据属性名称推断含义，必须追踪到赋值和解析代码。

## 二、检查原始歌词数据

调查 BetterLyrics 是否保留歌词源返回的原始文件或原始文本。

重点确认：

- 原始歌词内容是否仍然保留？
- 是否有原始 LRC/YRC 等文件内容？
- 原始数据是否能够通过公开模型或服务取得？
- 解析完成后是否会丢弃原始数据？
- 不同歌词来源是否使用不同的数据模型？

如果可以获取，请指出准确的服务、属性和调用路径。

## 三、追踪数据流

从歌词获取开始追踪：

歌词源
→ 原始歌词数据
→ 歌词解析器
→ LyricsData
→ IGsmtcService.CurrentLyricsData
→ LyricCast

需要明确逐字时间戳在哪个环节产生，以及是否最终进入 CurrentLyricsData。

## 四、检查 LyricCast 当前实现

检查目前的快照 DTO、WebSocket 消息和序列化代码：

- 是否已经传输逐字歌词数据？
- 是否在 DTO 转换时丢失了逐字信息？
- System.Text.Json 是否能够正确序列化相关模型？
- 是否存在循环引用或不适合直接序列化的宿主对象？

## 五、最终报告格式

请给出：

1. BetterLyrics 原始歌词数据结构。
2. LyricsData 和 LyricsLine 完整结构。
3. 逐字歌词的具体模型及字段。
4. 逐字时间戳的单位和含义。
5. 是否可以直接通过 CurrentLyricsData 获取。
6. 原始歌词文件是否能够获取，以及获取路径。
7. 当前 LyricCast 是否已经传输逐字数据。
8. 推荐的最小改动方案。
9. 相关源码文件路径和关键代码位置。

特别要求：

不要修改 BetterLyrics 宿主源码。

优先使用现有 IPluginContext 和 IGsmtcService 已经提供的能力，不要为了获取逐字歌词而重新实现歌词获取或解析器。