# LyricCast 下一阶段任务：HostProbe 宿主服务访问验证

请基于 `LyricCast_BetterLyrics_Integration_Investigation.md` 的调查结论，开始验证 LyricCast 访问 BetterLyrics 宿主服务的可行性。

## 目标

建立一个独立的 `LyricCast.HostProbe` 测试插件。

本阶段不实现 HTTP、WebSocket、局域网设备发现或网页 UI。

只验证以下调用是否能在真实 BetterLyrics 宿主中工作：

```csharp
Ioc.Default.GetService(typeof(IGsmtcService))
```

## 任务要求

### 1. 建立独立测试插件

不要直接污染正式 LyricCast 插件工程。

尽可能复用现有模板，单独建立 HostProbe 工程。

### 2. 处理程序集引用

参考调查报告：

- 编译期引用 BetterLyrics.Core。
- 编译期引用 CommunityToolkit.Mvvm。
- 运行时不得携带 BetterLyrics.Core.dll。
- 运行时不得携带 BetterLyrics.Sdk.dll。
- 运行时不得携带 CommunityToolkit.Mvvm.dll。

注意：不要直接假设 BetterLyrics.DevTools 能自动正确裁剪新增的所有依赖。

构建后必须检查 `.blp` 内部文件清单及 `.deps.json`。

如果发现依赖解析行为不符合预期，先报告，不要擅自修改宿主 PluginLoadContext。

### 3. 服务获取测试

在插件初始化阶段进行一次服务访问测试：

```csharp
var service = Ioc.Default.GetService(
    typeof(IGsmtcService));
```

输出：

- 是否成功。
- 实例运行时类型。
- 实例所在程序集路径。
- `IGsmtcService` 接口程序集路径。
- `IPlugin` 接口程序集路径。
- `Ioc` 类型所在程序集路径。
- 当前歌曲标题。
- 当前播放状态。
- 当前进度。
- 当前歌词行数。

如果获取失败，输出完整异常，不要吞掉异常。

### 4. 属性变化监听

订阅：

```text
CurrentSongInfo
CurrentLyricsData
CurrentPosition
CurrentIsPlaying
AlbumArtBytes
CurrentMediaSourceProviderInfo
```

每次变化记录：

- 属性名。
- 时间戳。
- 变化后的值或摘要。

歌词不要直接输出全部文本，只输出行数及首行摘要，避免日志过大。

### 5. 初始化时序实验

分别测试：

A. `OnInitializeAsync` 中立即解析服务。

B. 延后解析服务。

比较：

- BetterLyrics 启动是否正常。
- 媒体会话是否正常。
- 歌词是否正常加载。
- 小组件是否正常。
- 是否出现线程访问异常。

不要通过固定延迟时间就认定初始化已经完成。

如果没有可靠的宿主初始化完成信号，请明确记录这一限制。

### 6. 生命周期测试

测试：

- 插件启动。
- 插件禁用。
- 插件重新启用。
- 插件再次禁用。

检查：

- `PropertyChanged` 是否重复订阅。
- 后台任务是否残留。
- 端口或其他资源是否残留。
- `OnShutdownAsync` 是否确实被调用。

特别检查调查报告中提到的 `_isDisposed` 问题。

### 7. 最终交付

生成：

`LyricCast_HostProbe_Test_Report.md`

报告必须包括：

1. 测试环境和版本。
2. 项目结构和引用配置。
3. `.blp` 文件清单。
4. `.deps.json` 依赖情况。
5. 程序集实际加载路径。
6. 服务获取结果。
7. 属性变化监听日志。
8. 初始化时序测试结果。
9. 插件启停测试结果。
10. 未解决问题。

## 约束

- 不修改 BetterLyrics 宿主源码。
- 不修改正式 LyricCast 插件。
- 不实现网络同步功能。
- 不要用模拟宿主的测试结果代替真实宿主测试。
- 不要把推断写成已验证结论。
- 如果失败，保留完整错误信息并分析原因。