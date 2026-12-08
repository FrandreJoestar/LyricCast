# LyricCast Step 3：HTTP / WebSocket 网络服务开发

## 一、项目当前状态

已完成以下验证：

1. 真实 BetterLyrics 进程中可以通过 `Ioc.Default` 获取 `IGsmtcService`。
2. 已验证歌曲、歌词、播放状态、进度和封面数据读取。
3. 已验证宿主 `PropertyChanged` 监听。
4. 已验证 `SongInfo.PropertyChanged` 监听。
5. 已通过三轮真实插件启用/禁用测试。
6. `PluginRuntime` 已实现幂等 Start/Stop。
7. 禁用后事件订阅、计时器和后台任务均能正常清理。
8. 已验证按需解析服务，以及 `IAppUIThreadProvider` 调度。
9. 已验证 `.blp` 打包及安装管线。

详细依据：
`LyricCast_Lifecycle_Validation_Report.md`

## 二、开发硬约束

1. 所有运行资源必须由 `PluginRuntime` 统一管理。
2. HTTP、WebSocket 的启动与停止必须纳入 `PluginRuntime.StartAsync()` / `StopAsync()`。
3. 禁用插件时必须通过 `OnShutdownAsync` 和 `PluginEnabledChangedMessage` 两个入口调用幂等停止方法。
4. 必须过滤 `PluginEnabledChangedMessage.PluginInfo.Id`，不能因为其他插件禁用而停止 LyricCast。
5. 网络层不得直接引用 BetterLyrics.Core 的业务对象。
6. 网络层只能读取 LyricCast 自己维护的不可变 DTO 快照。
7. 不修改 BetterLyrics 宿主源码。
8. 不将 BetterLyrics.Core、BetterLyrics.Sdk、CommunityToolkit.Mvvm 打包进 `.blp`。

## 三、任务 1：网络监听器技术验证

在正式接入之前，先独立验证：

- HttpListener HTTP 请求。
- HttpListener WebSocket Upgrade。
- 指定端口监听。
- 局域网设备访问。
- 禁用时停止监听。
- 重启后重新绑定。
- 多客户端连接。
- 连接异常与客户端断开。

当前宿主运行时没有 Microsoft.AspNetCore.App，不要直接假设 Kestrel 可用。

如果 HttpListener 无法满足要求，再评估 TcpListener + 手动 HTTP/WebSocket 协议处理。

提交技术验证记录，说明选择原因。

## 四、任务 2：数据适配层

设计 LyricCast 自己的数据模型：

- PlaybackSnapshot
- SongDto
- LyricLineDto
- AlbumArtDto（或封面资源接口）

歌词必须保留：

- PrimaryText
- SecondaryText
- TertiaryText
- StartMs
- EndMs
- 逐字歌词信息（可用时）

播放快照至少包含：

- 歌曲信息
- 播放状态
- 当前进度
- 数据更新时间
- 完整歌词
- 封面资源标识

要求：

- 不直接序列化宿主对象。
- 不让 HTTP 请求线程直接读取正在变化的宿主对象。
- 构建不可变 DTO 快照。
- 采用线程安全方式替换当前快照。
- 没有歌曲、歌词加载中、歌词未找到等状态必须明确区分。
- 处理切歌时歌曲信息和歌词数据短暂不一致的问题。

## 五、任务 3：HTTP API

建议实现：

- GET /api/state
- GET /api/cover
- GET /（网页入口）

`GET /api/state` 返回完整播放快照。

封面接口应正确设置 Content-Type，并处理无封面的情况。

HTTP 请求不能直接触发多次并发服务初始化。首次初始化应采用 single-flight，并且在插件停止后不得继续初始化或创建订阅。

## 六、任务 4：WebSocket API

建议实现：

- WS /ws

初始连接时发送完整快照。
后续只发送发生变化的数据。

建议事件类型：

- playback
- lyrics
- position
- cover

播放进度应包含位置与时间戳，前端使用本地时钟插值，避免依赖宿主高频推送。

要求：

- 支持多个客户端。
- 支持客户端异常断开。
- 支持慢客户端，不允许一个客户端阻塞其他客户端。
- 客户端断开后释放资源。
- 插件停止时关闭所有连接。
- 限制消息大小和连接数量。

## 七、任务 5：局域网访问安全

- 默认只提供局域网服务，不提供公网访问。
- 设计访问令牌或配对机制。
- WebSocket 连接必须验证身份。
- 限制跨域访问。
- 不暴露宿主文件路径、内部对象和配置。
- 暂时不提供播放控制接口。

## 八、任务 6：生命周期集成

HTTP Server 和 WebSocket Server 必须作为 PluginRuntime 管理的资源。

StartAsync：

1. 检查运行状态。
2. 按需初始化宿主服务。
3. 初始化 DTO 快照。
4. 启动 HTTP Server。
5. 启动 WebSocket Server。
6. 注册必要的事件订阅。

StopAsync：

1. 阻止新请求和新连接。
2. 取消后台任务。
3. 关闭 WebSocket 客户端。
4. 停止 HTTP 监听器。
5. 解绑宿主事件。
6. 释放计时器和 CancellationTokenSource。
7. 等待任务退出。

注意处理 Start/Stop 并发、初始化期间禁用、端口绑定失败等情况。

## 九、交付要求

1. 可编译的正式插件代码。
2. 明确的项目目录结构。
3. HTTP API 文档。
4. WebSocket 消息协议文档。
5. 网络监听器技术验证报告。
6. 多客户端测试记录。
7. 插件连续启用/禁用测试记录。
8. 最终 `.blp` 包清单。

暂时不要求制作完整的歌词网页 UI，优先完成可靠的数据接口与网络服务。

所有尚未验证的功能必须明确标记，不得将推断写成实测结论。