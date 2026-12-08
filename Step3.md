# LyricCast 下一阶段任务：插件生命周期与运行态管理

## 一、当前已确认的基础

HostProbe 已在真实 BetterLyrics 1.3.551.0 宿主中验证：

- `Ioc.Default.GetService(typeof(IGsmtcService))` 可以获取宿主单例。
- `IBuiltInGsmtcService` 也可以获取。
- 宿主程序集通过默认 AssemblyLoadContext 正确共享，没有发生类型身份分裂。
- `CurrentSongInfo`、`CurrentLyricsData`、`CurrentPosition`、`CurrentIsPlaying` 等属性监听正常。
- `SongInfo.PropertyChanged` 可以捕获对象内部属性更新。
- `CurrentPosition` 在本次测试中约每 6 秒更新一次，网页端需要自行插值。

## 二、当前阻塞问题

HostProbe 已经复现 BetterLyrics 插件基类的生命周期问题：

第一次禁用插件时，`OnShutdownAsync` 正常执行；重新启用后，宿主复用原插件实例；第二次禁用时，`OnShutdownAsync` 不再执行。

初步原因是 `PluginBase` 内部 `_isDisposed` 在第一次释放后没有复位。

这会导致事件订阅、计时器、网络监听器等资源残留。

## 三、本阶段任务

### 任务 1：调查禁用事件

检查 BetterLyrics 源码及 SDK：

- `PluginEnabledChangedMessage`
- `PluginService.TogglePluginAsync`
- `PluginService.Receive`
- `PluginBase.DisposeAsync`
- `PluginBase.InitializeAsync`

重点确认插件能否自行监听启用状态变化，以及禁用通知与 `DisposeAsync` 的先后顺序。

不要未经验证就假设插件可以可靠收到禁用消息。

### 任务 2：设计运行态管理器

设计独立的 `PluginRuntime` 或等价组件，统一管理：

- `IGsmtcService` 实例
- `PropertyChanged` 事件订阅
- `SongInfo.PropertyChanged` 事件订阅
- 进度插值计时器
- HTTP 服务
- WebSocket 服务
- CancellationTokenSource
- 后台任务

要求：

- 支持重复启动。
- 支持重复停止。
- 停止操作必须幂等。
- 不允许重复订阅。
- 不允许遗留后台任务。
- 不允许插件禁用后继续监听宿主服务。
- 不允许依赖 `OnShutdownAsync` 一定会被宿主重复调用。

### 任务 3：验证重复启停

使用真实 BetterLyrics 宿主进行至少 3 轮：

启用 → 禁用 → 启用 → 禁用 → 启用 → 禁用。

记录：

- 插件实例是否复用。
- `OnInitializeAsync` 调用次数。
- `OnShutdownAsync` 调用次数。
- 服务订阅数量。
- 计时器是否仍在运行。
- 后台任务是否退出。
- 禁用后是否还收到宿主事件。

每轮禁用后必须确认资源全部释放。

### 任务 4：验证懒加载线程

不要直接采用固定延迟或随意使用 Task.Run。

分别测试服务首次解析时的线程、构造函数行为及 WinUI/Dispatcher 依赖。

优先设计按需解析、解析后缓存的方式，同时保证服务实例仍然来自宿主的 Ioc.Default。

### 任务 5：检查程序集与打包

正式插件继续采用宿主程序集引用、`Private=false` 的方式。

检查最终 `.blp`：

- 不包含 BetterLyrics.Core.dll。
- 不包含 BetterLyrics.Sdk.dll。
- 不包含 CommunityToolkit.Mvvm.dll。
- `.deps.json` 不应将上述程序集解析到插件私有目录。
- 必须包含合法的 RepositoryUrl 元数据。

另外，验证宿主设置页面的 `.blp` 安装流程。

## 四、本阶段暂不实现

- 暂不实现 HTTP Server。
- 暂不实现 WebSocket Server。
- 暂不实现网页端。
- 暂不修改 BetterLyrics 宿主源码。
- 暂不把宿主对象直接暴露给网络层。

## 五、交付要求

完成后生成：

`LyricCast_Lifecycle_Validation_Report.md`

报告必须区分：

- 源码确认
- 真实宿主实测
- 推断
- 尚未验证

提供完整测试日志、关键代码、程序集路径和最终 `.blp` 清单。

只有在重复启停、资源清理和懒加载线程问题得到验证后，才进入正式网络服务开发。