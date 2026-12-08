# LyricCast Step 8：设置页面、卸载生命周期与 Karaoke 状态修复

## 一、任务背景

用户在真实手机和 BetterLyrics 宿主中测试当前 LyricCast 版本，发现三个问题：

### 问题 A：设置页面显示异常

设置页面显示：

Settings.Port.Label
Settings.Port.Desc
Settings.AccessToken.Label
Settings.AccessToken.Desc
Settings.EnableCors.Label
Settings.EnableCors.Desc
Settings.MaxWebSocketClients.Label
Settings.MaxWebSocketClients.Desc

同时 Port 输入框被渲染成 1～100 的数字输入框。

### 问题 B：插件启用时直接卸载会导致 BetterLyrics 卡死

当前观察：

- 插件启用时，点击卸载，BetterLyrics 可能卡死。
- 先禁用插件，再卸载，没有观察到相同问题。
- 怀疑与 HTTP Server、WebSocket 连接和后台任务没有正确关闭有关。

### 问题 C：Seek 后歌词已播放状态错误

当前观察：

- 正常播放时已播放歌词显示绿色。
- 向后拖动播放进度后，原本已播放的歌词仍然显示绿色。
- 向前拖动时也可能存在状态更新不正确的问题。

本阶段目标是定位并修复这三个问题，不增加新的视觉功能，不进行无关重构。

---

# 二、问题 A：设置页面修复

## 2.1 检查本地化资源

检查：

- Config 配置类。
- 设置属性上的元数据。
- SettingBuilder 调用。
- Langs 语言资源文件。
- 插件本地化资源加载逻辑。
- DevTools 打包配置。
- 最终 .blp 文件内容。

重点检查以下键：

- Settings.Port.Label
- Settings.Port.Desc
- Settings.AccessToken.Label
- Settings.AccessToken.Desc
- Settings.EnableCors.Label
- Settings.EnableCors.Desc
- Settings.MaxWebSocketClients.Label
- Settings.MaxWebSocketClients.Desc

需要明确：

1. 设置属性实际使用的资源键是什么？
2. 资源文件是否存在对应键？
3. 资源键是否大小写一致？
4. BetterLyrics 的 Localizer 是否能够找到这些键？
5. 语言资源是否被打包进最终 .blp？
6. 是否存在语言目录或资源文件命名不符合宿主要求的情况？

不能只检查源码目录，必须解包最终 .blp 检查。

修复后，设置页面必须显示可读的实际文本，不能继续显示资源键名称。

## 2.2 Port 输入控件修复

Port 是 TCP 端口。

合法范围：

1～65535。

检查当前 NumberSettingDef 的实际配置：

- MinValue
- MaxValue
- 默认值
- 配置加载和保存类型
- SDK 默认范围

将 Port 控件调整为正确的数字输入控件，明确设置范围 1～65535。

如果当前 SDK 版本无法正确设置 Number 控件范围，先验证原因，再考虑改为 Text 控件并进行严格的端口校验。

不要擅自改变服务器内部端口的数据类型。

还需要处理：

- 非法输入。
- 0。
- 大于 65535 的数字。
- 配置加载时的异常值。
- 端口被占用时的错误提示。

## 2.3 AccessToken

检查 AccessToken 当前使用的控件类型。

如果 SDK 支持 PasswordSettingDef，优先使用密码控件，避免密钥以明文显示。

不要在日志中打印完整 AccessToken。

## 2.4 MaxWebSocketClients

确认该设置的类型、范围和默认值合理。

不要因为 Port 输入框的问题而修改其他设置项的类型或范围。

---

# 三、问题 B：卸载卡死修复

这是本次任务的最高优先级。

## 3.1 先调查 BetterLyrics 卸载流程

检查宿主源码中：

- 插件卸载入口。
- PluginService。
- PluginManager。
- IPlugin.DisposeAsync。
- PluginBase.DisposeAsync。
- AssemblyLoadContext 卸载逻辑。
- 卸载前是否先禁用插件。
- 是否等待 OnShutdownAsync 完成。
- 是否存在同步等待异步任务的情况。

必须明确以下流程：

点击卸载
→ 插件卸载入口
→ 插件是否停止
→ DisposeAsync
→ OnShutdownAsync
→ 后台资源清理
→ AssemblyLoadContext 卸载

特别检查卸载流程是否可能在 UI 线程同步等待某个需要 UI 线程继续执行的异步操作，导致死锁。

不允许直接修改 BetterLyrics 宿主源码。

如果发现问题来自宿主卸载机制，应提供证据和插件侧兼容方案，不要擅自修改宿主。

## 3.2 检查 LyricCast StopAsync

检查现有 PluginRuntime.StopAsync 是否真正释放所有资源。

需要逐项检查：

### TcpListener

- 停止监听。
- 取消 Accept 循环。
- 确认监听任务退出。
- 确认端口释放。

### HTTP 请求

- 取消正在处理的请求。
- 关闭未完成的连接。
- 防止 StopAsync 无限等待请求任务。
- 检查请求处理任务是否有超时保护。

### WebSocket

- 遍历所有已连接客户端。
- 取消接收循环。
- 取消发送循环。
- 尝试有超时保护的正常关闭。
- 超时后使用 Abort。
- 清理客户端集合。
- 确认所有客户端任务退出。

特别注意手机浏览器处于后台、网络断开、客户端无响应等情况。

不能无限等待 WebSocket CloseAsync。

### 后台任务

检查：

- AcceptLoop
- ClientReceiveLoop
- ClientSendLoop
- BroadcastLoop
- 其他定时或后台任务

所有后台任务都必须有明确的 CancellationToken 和退出机制。

### 事件和计时器

停止时清理：

- PropertyChanged 订阅。
- BetterLyrics 消息订阅。
- PluginEnabledChangedMessage 订阅。
- Timer。
- CancellationTokenSource。
- requestAnimationFrame 相关服务器端任务（如存在）。

## 3.3 生命周期要求

StopAsync 必须满足：

1. 幂等。
2. 可重复调用。
3. 不依赖插件仍然处于启用状态。
4. 不依赖特定 UI 线程。
5. 不允许无限等待。
6. 清理过程中发生异常时继续释放其他资源。
7. 所有后台任务退出后才能认为插件停止完成。

需要确认 OnShutdownAsync 和 PluginEnabledChangedMessage 两条清理路径不会互相冲突。

如果同一个插件实例被重复启用、禁用、卸载，必须保证资源不会重复释放或残留。

## 3.4 卸载测试

至少测试：

A. 插件启用，手机没有连接，直接卸载。

B. 插件启用，手机保持 HTTP 页面连接，直接卸载。

C. 插件启用，手机保持 WebSocket 连接，直接卸载。

D. 插件启用，多个客户端连接，直接卸载。

E. 手机处于后台或网络断开状态，直接卸载。

F. 插件先禁用，再卸载。

G. 插件重复启用、禁用、重新启用后卸载。

每种情况都要记录：

- 卸载是否完成。
- StopAsync 耗时。
- 后台任务是否退出。
- 端口是否释放。
- WebSocket 客户端是否清空。
- BetterLyrics 是否卡死。

如果卸载入口没有调用 DisposeAsync，必须在报告中明确指出，不能将其归因于 TcpListener。

---

# 四、问题 C：Karaoke Seek 状态修复

## 4.1 统一状态计算

不要将 played 状态作为只会从 false 变成 true 的持久状态。

每个音节的状态必须由当前播放位置计算：

positionMs < startMs：
upcoming

startMs <= positionMs < endMs：
active

positionMs >= endMs：
played

向前和向后 Seek 后，都必须重新计算状态。

不要只更新当前音节。

## 4.2 检查前端状态管理

检查：

- 播放时钟。
- position 消息处理。
- KaraokeText。
- Syllable 渲染。
- CSS played / active / upcoming 类。
- 歌词滚动逻辑。

重点检查：

1. played CSS 类是否只添加而没有删除。
2. 是否存在缓存的 syllable 状态。
3. 是否只处理当前播放位置之后的音节。
4. 是否使用了单向状态更新。
5. Seek 后是否更新当前歌词行索引。
6. 是否存在 React/Vue 等框架的 key 导致 DOM 复用错误（按项目实际技术栈检查）。

## 4.3 Seek 时钟校准

检查当前播放时钟的平滑校准机制。

普通 position 消息可以继续使用平滑校准。

但 Seek 必须重新建立播放时间基准。

如果协议存在明确 Seek 事件，直接使用。

如果没有，则根据服务端 positionMs 与前端预测 positionMs 的偏差识别时间跳变。

时间跳变时：

- 更新播放基准。
- 重新计算所有音节状态。
- 更新当前歌词行。
- 更新逐字高亮。
- 更新歌词滚动位置。

不要让旧播放位置继续参与插值。

尤其检查当前的 35% 收敛策略是否会导致 Seek 后短时间状态滞后。

## 4.4 测试用例

至少完成：

1. 正常播放，歌词由 upcoming 变为 active，再变为 played。
2. 播放到歌曲中段，向前 Seek 到前半段。
3. 播放到歌曲中段，向后 Seek 到后半段。
4. 同一歌词行内前后 Seek。
5. 跨越多行歌词向前 Seek。
6. 跨越多行歌词向后 Seek。
7. Seek 后立即暂停。
8. Seek 后立即恢复播放。
9. Seek 后连续快速拖动。
10. Seek 后收到旧 position 消息。

重点验证：向后 Seek 后，目标位置之后的所有歌词必须恢复为 upcoming 或 active，而不是继续保持绿色。

---

# 五、交付与报告

完成后生成：

LyricCast_Step8_Bugfix_Report.md

报告结构：

## 1. 设置页面问题

- 根本原因。
- 修改文件。
- 资源键检查结果。
- .blp 包检查结果。
- Port 控件修复方式。
- 实际宿主测试结果。

## 2. 卸载卡死问题

- BetterLyrics 卸载流程调查结果。
- 是否调用 DisposeAsync。
- 是否等待 OnShutdownAsync。
- 哪些任务或连接导致阻塞。
- 修改文件。
- StopAsync 耗时。
- 七种卸载测试结果。

## 3. Karaoke 状态问题

- 原始错误原因。
- 状态计算修复方式。
- Seek 时钟校准方式。
- 十种测试结果。

## 4. 回归测试

确保此前已通过的功能没有回退：

- 手机页面访问。
- 歌词同步。
- 切歌同步。
- 播放进度同步。
- Karaoke 逐字高亮。
- 普通 LRC 降级。
- 插件启用和禁用。
- 多 WebSocket 客户端。
- HTTP API。

## 5. 构建与部署

- Release 构建结果。
- 最终 .blp 内容。
- 宿主真实安装测试。
- 已知问题。

不要只提供代码修改结果，必须提供真实宿主测试证据。

遇到无法复现的问题，应明确标记为未验证，不要直接标记为修复完成。