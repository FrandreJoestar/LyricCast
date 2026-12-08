# LyricCast Step 4 报告：HTTP / WebSocket 网络服务

> 本阶段按 Step4 的 8 条硬约束实现：资源统一由运行态管理器管理、启停幂等、网络层不引用 `BetterLyrics.Core`、只对外输出 LyricCast 自己的不可变 DTO、不修改宿主、`.blp` 不含宿主程序集。

- 验证日期：2026-12-08
- 宿主：BetterLyrics **1.3.551.0**（MSIX，`37412.BetterLyrics_rd1g0rsrrtxw8`）
- 宿主运行时：.NET 10.0.10 / Windows 10.0.26300 / x64
- 插件：`LyricCast.Plugin` **0.1.0**
- 相关文档：[HTTP_API.md](computer://e:\GitRepo\LyricCast\docs\HTTP_API.md) · [WebSocket_Protocol.md](computer://e:\GitRepo\LyricCast\docs\WebSocket_Protocol.md)

结论标注：**[实测]** 真实宿主/真实进程测得；**[源码]** 有源码行号；**[推断]** 未运行验证的推导；**[未验证]** 明确未测试。

---

## 1. 交付清单

| # | 交付项 | 状态 | 位置 |
|---|---|---|---|
| 1 | 可编译的正式插件代码 | ✔ | `LyricCast.Plugin/` |
| 2 | 明确的项目目录结构 | ✔ | §2 |
| 3 | HTTP API 文档 | ✔ | `docs/HTTP_API.md` |
| 4 | WebSocket 消息协议文档 | ✔ | `docs/WebSocket_Protocol.md` |
| 5 | 网络监听器技术验证报告 | ✔ | §3 |
| 6 | 多客户端测试记录 | ✔ | §6 |
| 7 | 插件连续启用/禁用测试记录 | ✔ | §7 |
| 8 | 最终 `.blp` 包清单 | ✔ | §8 |

---

## 2. 项目结构

```
e:\GitRepo\LyricCast\
├─ LyricCast.Server\                 # 网络层：零宿主引用（net10.0）
│  ├─ LyricCastServer.cs             # TcpListener + 自实现 HTTP/WebSocket
│  ├─ HttpProtocol.cs                # 报文解析、响应、WS 握手、令牌比较、私网判定
│  ├─ WebSocketSession.cs            # 每客户端有界队列 + 独立写循环 + 优雅关闭
│  ├─ Models\Snapshot.cs             # PlaybackSnapshot / SongDto / LyricLineDto / CoverDto
│  └─ wwwroot\index.html             # 内置极简测试页（嵌入资源）
├─ LyricCast.Plugin\                 # 正式插件：宿主引用 + 适配层
│  ├─ Plugin.cs                      # 生命周期、禁用消息（按 Id 过滤）、配置令牌
│  ├─ Config.cs                      # 端口 / 令牌 / CORS / 最大客户端
│  ├─ Runtime\PluginRuntime.cs       # 统一持有：服务、订阅、HTTP/WS、计时器、CTS、任务
│  ├─ Runtime\SnapshotStore.cs       # 宿主对象 → 不可变 DTO（唯一转换点）
│  ├─ Dist\LyricCast.Plugin.v0.1.0.blp
│  └─ TestLogs\                      # 本报告引用的原始日志
├─ Tools\
│  ├─ LanServerProbe\                # 任务 1 技术验证 + 多客户端/慢客户端压测
│  ├─ ClientProbe\                   # 宿主内多客户端 + HTTP 轮询观测工具
│  └─ MediaSessionProbe\             # 真实 SMTC 媒体会话（测试辅助，不模拟宿主）
└─ docs\HTTP_API.md / WebSocket_Protocol.md
```

依赖方向（强约束 5 的落地方式）：

```
LyricCast.Plugin ──► LyricCast.Server   (只传 DTO，不传宿主对象)
        │
        └──► BetterLyrics.Core / Sdk / CommunityToolkit.Mvvm   （编译期引用，运行期共享宿主实例）
```

`LyricCast.Server` 的 csproj 中**没有任何宿主引用**，从工程结构上保证网络层不可能碰到 `SongInfo` / `LyricsData`。

---

## 3. 任务 1：网络监听器技术验证

验证程序：`Tools/LanServerProbe`（原始输出 `LyricCast.Plugin/TestLogs/network-listener-probe.log`）。

### 3.1 HttpListener 实验结果

| 场景 | 结果 | 结论 |
|---|---|---|
| 回环前缀 `http://127.0.0.1:45123/` 启动 | **[实测] PASS** | 回环可用 |
| 回环 HTTP 请求 | **[实测] PASS**（`{"pong":true}`） | 回环 HTTP 可用 |
| 回环 WebSocket Upgrade | **[实测] FAIL**：`IsWebSocketRequest=True` 后 `AcceptWebSocketAsync` **8 秒未返回** | 该环境不可用 |
| 通配前缀 `http://+:45124/` | **[实测] FAIL** `HttpListenerException 5 拒绝访问` | 需要 URL ACL / 管理员 |
| 局域网 IP 前缀 `http://192.168.1.108:45124/` | **[实测] FAIL** `HttpListenerException 5 拒绝访问` | 同上 |

> 结论：`HttpListener` 在本机（非管理员、未配置 `netsh http add urlacl`）**无法监听局域网地址**；且 WebSocket 升级路径在本环境阻塞。对“手机访问 PC 上的歌词副屏”这一核心场景不可行。

### 3.2 TcpListener 自实现结果

`LyricCast.Server` 基于 `TcpListener` + 自写 HTTP 报文解析 + 自写 WebSocket 握手（帧由 `WebSocket.CreateFromStream(..., IsServer: true)` 处理）。

| 验证项 | 结果 |
|---|---|
| 指定端口监听 | **[实测] PASS**：`0.0.0.0:45125` 绑定成功 |
| 回环 HTTP | **[实测] PASS**：无令牌 401、有令牌 200 |
| **局域网 IP 访问** | **[实测] PASS**：`http://192.168.1.108:45125/api/state` 返回 200 |
| 首页 / 404 / 封面 | **[实测] PASS**：200 HTML、404 JSON、200 `image/png` |
| CORS 默认关闭 | **[实测] PASS**：带 `Origin` 请求不返回 `Access-Control-Allow-Origin` |
| WebSocket 无令牌 | **[实测] PASS**：握手被拒（401） |
| WebSocket 有令牌 | **[实测] PASS**：首帧 `hello`（790 字节） |
| 多客户端上限 | **[实测] PASS**：10 个并发连接 → 8 成功、2 被拒（503），服务端计数 8 |
| 慢客户端隔离 | **[实测] PASS**：不读取的客户端队列满后被断开（`dropped=1`），正常客户端仍收到 301 条消息 |
| 停止监听 | **[实测] PASS**：`StopAsync` 616–621 ms；客户端收到 `Close(1000)`；HTTP 端口不可访问 |
| 重启后重新绑定 | **[实测] PASS**：`StopAsync` → `StartAsync` 后 `/api/state` 正常 |
| 端口被占用 | **[实测] PASS**：第二个实例抛 `SocketException`（上层记录并回滚为停止状态） |
| 客户端异常断开 | **[实测] PASS**：服务端记录“remote party closed…”并释放会话，不影响其他客户端 |

### 3.3 选型结论

**采用 `TcpListener` 自实现 HTTP/WebSocket。**

理由：

1. `HttpListener` 的局域网监听需要管理员或 URL ACL，无法作为“开箱即用插件”的前提；
2. 本环境 `HttpListener` 的 WebSocket 升级阻塞（同样不可控）；
3. 宿主运行时没有 `Microsoft.AspNetCore.App`（Step2 已确认），Kestrel 框架依赖方式不可用；
4. 自实现后报文与握手完全可控，且 WebSocket 帧由 BCL 处理，代码量可控（网络层约 900 行）。

代价与约束：

- 仅支持 HTTP/1.1 + `Connection: close`（不做 keep-alive），对本场景足够；
- 不实现 HTTPS（局域网内明文 + 令牌，见 §5）；
- 首次监听时 Windows 防火墙可能弹窗（**[未验证]**，本次测试环境未出现）。

---

## 4. 任务 2：数据适配层

### 4.1 DTO（`LyricCast.Server/Models/Snapshot.cs`）

| DTO | 字段 | 说明 |
|---|---|---|
| `SongDto` | `title` / `artist` / `album` / `durationMs` | **不含** PlayerId、SongId、文件路径 |
| `LyricLineDto` | `startMs` / `endMs` / `primary` / `secondary` / `tertiary` / `hasWordByWord` / `primarySyllables` | 翻译/音译、逐字时间在宿主提供时输出 |
| `SyllableDto` | `startMs` / `endMs` / `text` | 逐字/逐词 |
| `LyricsDto` | `state` / `songKey` / `matchesCurrentSong` / `lines` | 状态机 + 切歌不一致标记 |
| `CoverDto` | `id` / `contentType` / `size` | `id` = 内容 SHA256 前 16 位 |
| `PlaybackSnapshot` | `ready` / `version` / `updatedAtUnixMs` / `playback` / `isPlaying` / `positionMs` / `positionAtUnixMs` / `durationMs` / `song` / `lyrics` / `cover` | `record`，构造后不可变 |

### 4.2 线程安全

- `SnapshotStore` 内 `lock (_gate)` 构建快照，**每次构建产生一个新对象**；
- 读侧 `Current => Volatile.Read(ref _current)`，HTTP/WebSocket 线程**只读引用**，不会访问宿主对象；
- 宿主事件（UI 线程）→ 重建 → 引用替换；HTTP 线程可能读到上一版快照，这是可接受的（版本号区分）；
- 封面字节：宿主替换 `AlbumArtBytes` 数组时我们只缓存引用并计算哈希，不修改内容，因此可安全共享。

### 4.3 状态机（必须区分的四种情况）

| 场景 | `ready` | `playback` | `lyrics.state` |
|---|---|---|---|
| 插件刚启动、服务未解析 | `false` | `0 Idle` | `0 None` |
| 没有歌曲（`SongInfo` 为占位/空标题） | `true` | `0 Idle` | `0 None` |
| 有歌曲、歌词加载中 | `true` | `1/2` | `1 Loading` |
| 有歌曲、确实没有歌词 | `true` | `1/2` | `2 NotFound` |
| 有歌曲、歌词就绪 | `true` | `1/2` | `3 Ready` |

宿主没有公开“加载中”标记，`Loading` 通过 `LyricsData` 的加载占位符特征判断（1 行、`StartMs=0`、`EndMs=30000`、`Provider=null`，见 `LyricsDataExtensions.GetLoadingPlaceholder`）。**[源码 + 实测]**；这是启发式，极少数“单行 30 秒”歌词会被误判（**[推断]**，未复现）。

### 4.4 切歌时歌曲与歌词短暂不一致

`SnapshotStore` 记录“当前 `LyricsData` 对象引用 + 它出现时的 `songKey`”：

- 宿主切歌会立刻把歌词替换为加载占位符 → 引用变化 → `songKey` 更新；
- 若宿主还没替换歌词，但歌曲已变 → `matchesCurrentSong=false`，客户端可保留旧歌词并标记 stale；
- `songKey` 使用 `title + artist + StartedAt`，可区分同一首歌重新播放。

---

## 5. 任务 5：局域网访问安全

| 要求 | 实现 | 验证 |
|---|---|---|
| 默认只提供局域网服务 | 服务端在 accept 阶段只放行私网/回环地址（10/8、172.16/12、192.168/16、169.254/16、fc00::/7、fe80::/10、127/8） | **[源码]**；公网来源无法在本机模拟，**[未验证]** |
| 访问令牌 | 首次启用自动生成 24 字符（18 字节随机、base64url），存于插件配置；支持 query / Bearer / Cookie | **[实测]**：无令牌 401、有令牌 200、WS 无令牌被拒 |
| WebSocket 验证身份 | 握手阶段校验令牌，失败直接 401，不升级 | **[实测]** |
| 限制跨域 | 默认不回显 `Access-Control-Allow-Origin`（跨域浏览器请求拿不到数据） | **[实测]** |
| 不暴露宿主路径/对象/配置 | DTO 只含歌曲/歌词/封面元数据；无 PlayerId、文件路径、Settings | **[源码]** |
| 不提供播放控制 | 上行数据只用于探测关闭，单条 >1KB 断开 | **[实测]**（压测中客户端上行未触发任何控制） |

补充说明（**[未验证]** / 已知限制）：

- 令牌以明文保存在插件配置目录，任何能读该目录的本机进程都能取得；
- 局域网内为明文 HTTP/WS，同网段嗅探可看到内容（含令牌）；
- 无法阻止用户在路由器上做端口映射；服务端只能拒绝“非私网来源”，公网直连会被拒，但经 NAT 转发后来源仍是私网地址，这一层不做防护。

---

## 6. 任务 6：生命周期集成

### 6.1 Start/Stop 顺序

`PluginRuntime.StartAsync()`：

1. 幂等检查（已运行直接返回）；
2. 读取配置（端口/令牌/CORS/最大客户端）；
3. 创建并启动 HTTP/WS 服务（绑定失败 → 捕获 → 回滚为停止并记录完整异常）；
4. 启动进度插值计时器（1 s）；
5. **single-flight** 异步解析 `IGsmtcService`（非 UI 线程时经 `IAppUIThreadProvider` 调度），成功后订阅 `PropertyChanged` + `SongInfo.PropertyChanged` 并推送 `state`。

`PluginRuntime.StopAsync()`：

1. 幂等检查；
2. 取消防止令牌；
3. 解绑所有宿主事件；
4. 释放位置计时器；
5. 停止网络服务：停止接受新连接 → 向所有客户端发 `Close(1000)` → 等待 ≤600 ms → 强制释放；
6. 等待初始化任务退出（≤3 s）；
7. 释放 CTS，并**清空 single-flight 任务**，保证下次启用重新订阅。

入口有三处，全部指向同一幂等实现：`OnShutdownAsync`、`PluginEnabledChangedMessage`（按 `Id` 过滤）、测试驱动。

### 6.2 关键修复（本次联调发现）

| 问题 | 现象 | 修复 |
|---|---|---|
| single-flight 任务被缓存 | 重新启用后 `subs=0`，服务端快照不再更新 | `StopCoreAsync` 中把 `_serviceTask` 置空，重启时重新订阅 |
| 宿主配置读取失效 | 二次初始化读到 `tokenLen=0` → 鉴权被静默关闭 | 不走 SDK `Get<T>`（`JsonElement` 无法 `Convert.ChangeType`），改用 `IConfigurator` 原始值 + `JsonElement` 解析，并在每次初始化重新绑定 Configurator |
| Accept 循环 NRE | 停止瞬间 `_listener` 置空导致空引用风暴 | 每轮循环取本地引用并判空；异常时退避 50 ms |
| 停止时客户端收到 1006 | 直接 Dispose 导致 RST | 改为先发 Close 帧、等待对端回应；实测客户端收到 `Close(1000)` |

### 6.3 “HTTP 请求不得触发多次初始化 / 停止后不得初始化”

本实现中**HTTP/WebSocket 线程完全没有初始化能力**：

- 服务只在 `StartAsync` 中启动，请求处理函数只读 `SnapshotStore.Current` / `GetCover()`；
- 初始化只由 `StartAsync` 发起一次（single-flight），且 `InitializeServiceAndSubscribeAsync` 在解析完成后再检查一次 `token.IsCancellationRequested || !IsRunning`，停止后不会创建订阅（**[源码]**）；
- 实测：禁用后再请求 `/api/state`，连接被拒（端口已关闭）。

---

## 7. 测试记录

### 7.1 宿主内 HTTP 接口（真实插件 + 真实歌曲）

在宿主运行、插件启用、播放 `SUPERPOWER`（58 行歌词、封面 105152 字节）时：

```
state(no token): 401
state(token):    200  application/json; charset=utf-8  len=28784
cover:           200  image/jpeg                        len=105152
index:           200  text/html; charset=utf-8          len=4731
404:             404
```

### 7.2 多客户端（`TestLogs/client-3clients-lyrics-ready.log`）

```
[client] token loaded from config, length=24
[http] 200 ready=True song="SUPERPOWER" lyrics=3/58 pos=6048ms len=28236
...
[ws#1] state=Aborted msgs=[hello=1, position=14]
[ws#2] state=Aborted msgs=[hello=1, position=14]
```

- 2 个 WebSocket 客户端 + 1 个 HTTP 轮询并发，互不影响；
- 12 秒内每客户端收到 14 条 `position`（约 1 条/秒）；
- 歌词 58 行、负载约 28 KB，单条消息未超限。

> 宿主测试中 `state=Aborted` 出现在测试工具主动取消读取时（`ClientWebSocket` 取消 `ReceiveAsync` 会中止连接），**不是服务端异常**；服务端日志只有正常断开记录。

### 7.3 插件启用/禁用（`TestLogs/client-enable-disable-full.log`）

时间线（宿主内真实插件，`lifecycle.cmd` 驱动）：

| 时间 | 事件 | 观测 |
|---|---|---|
| 13:18:28–35 | 运行中 | HTTP 200；WS 收到 `hello` / `playback` / `lyrics`×2 / `cover` / `position`×8 |
| ~13:18:36 | **禁用** | WS 收到 **`Close(1000)`**；HTTP 连续失败（端口关闭） |
| ~13:18:47 | **重新启用** | HTTP 恢复 200；`subs=2` 恢复；位置更新继续（54539 → 60616） |
| ~13:19:01 | **再次禁用** | HTTP 再次失败；`stop END subs=0` |

插件日志（`TestLogs/plugin-host.log`）对应：

```
13:18:27 [config] port=41234 tokenLen=24 ...
13:18:27 [runtime] 订阅完成 subs=2 song="<none>"
13:18:35 ON_SHUTDOWN_ENTER ... stop END subs=0
13:18:47 [config] port=41234 tokenLen=24 ...   ← 二次初始化令牌仍在
13:18:47 [runtime] 订阅完成 subs=2 song="SUPERPOWER" lyrics=Ready
13:19:01 stop BEGIN reason=PluginEnabledChangedMessage → stop END subs=0
```

> 第二次禁用没有 `ON_SHUTDOWN_ENTER`（Step3 已验证的宿主 `_isDisposed` 缺陷），由 `PluginEnabledChangedMessage` 完成停止。

---

## 8. 最终 `.blp` 清单

`LyricCast.Plugin\Dist\LyricCast.Plugin.v0.1.0.blp`：

| 条目 | 大小 |
|---|---|
| `LyricCast.Plugin.dll` | 44544 |
| `LyricCast.Server.dll` | 72192 |
| `LyricCast.Plugin.deps.json` | 845 |
| `LyricCast.Plugin.runtimeconfig.json` | 377 |

检查项：

- 不含 `BetterLyrics.Core.dll` ✔
- 不含 `BetterLyrics.Sdk.dll` ✔
- 不含 `CommunityToolkit.Mvvm.dll` ✔
- `.deps.json` 仅解析到 `LyricCast.Plugin.dll` 与 `LyricCast.Server.dll`（自有程序集），宿主程序集全部走默认 ALC 回退 ✔
- 含合法 `RepositoryUrl` 元数据 ✔

`.deps.json` 关键片段：

```json
"LyricCast.Plugin/0.1.0": { "dependencies": { "LyricCast.Server": "0.1.0" },
                            "runtime": { "LyricCast.Plugin.dll": {} } },
"LyricCast.Server/0.1.0": { "runtime": { "LyricCast.Server.dll": {} } }
```

---

## 9. 未验证 / 已知限制

| 编号 | 事项 | 说明 |
|---|---|---|
| V1 | 真实手机/平板访问 | 本次仅在本机通过局域网 IP 访问；未用第二台设备验证（服务端已确认非 loopback 绑定可用） |
| V2 | Windows 防火墙首次弹窗 | 首次监听时可能要求授权；测试环境未出现（**[未验证]**） |
| V3 | 长时间稳定性 | 未做 24h soak；计时器、重连、内存未评估 |
| V4 | 公网来源拒绝 | 私网判定逻辑有源码但无法在本机模拟公网来源 |
| V5 | CORS 开启路径 | 仅在 `EnableCors=false` 下验证；开启后回显 Origin 的分支未实测 |
| V6 | 多宿主版本 | 只验证 1.3.551.0；Core API 漂移需按版本探测 |
| V7 | 逐字歌词 | 本次 `SUPERPOWER` 未提供真实的 `primarySyllables`（`hasWordByWord=false`），逐字字段只在结构上验证 |
| V8 | 歌词“加载中”启发式 | 单行 30 秒的歌词可能被误判为 Loading（未复现） |
| V9 | `.blp` 经设置页安装 | Step3 已用宿主安装管线验证同目录结构；本次改动未重新走安装流程（直接部署目录） |
| V10 | IPv6 / 多网卡 | 仅 IPv4 验证 |

已知功能限制：

- 只读，不提供播放控制（Step4 明确要求暂不提供）；
- 无 TLS；
- WebSocket 客户端默认上限 8；
- 进度精度依赖宿主 ~6 s 采样 + 客户端插值，无法做到逐帧精确。

---

## 10. 证据索引

| 文件 | 内容 |
|---|---|
| `LyricCast.Plugin\TestLogs\network-listener-probe.log` | HttpListener 三种前缀 + TcpListener 全量用例（多客户端、慢客户端、停止、重绑、端口冲突） |
| `LyricCast.Plugin\TestLogs\client-3clients-lyrics-ready.log` | 宿主内 2 WS + 1 HTTP 并发，58 行歌词 |
| `LyricCast.Plugin\TestLogs\client-enable-disable-full.log` | 禁用 → 重新启用 → 再禁用 的完整客户端观测 |
| `LyricCast.Plugin\TestLogs\client-enable-disable-token-fixed.log` | 配置读取修复后的同场景复测 |
| `LyricCast.Plugin\TestLogs\plugin-host.log` | 插件侧日志（初始化、订阅、停止、端口、客户端计数） |
| `LyricCast.Plugin\Dist\LyricCast.Plugin.v0.1.0.blp` | 发布包 |

宿主日志：`%LOCALAPPDATA%\Packages\37412.BetterLyrics_rd1g0rsrrtxw8\LocalCache\logs\log-20261208.txt`（13:08–13:21 段落）。

---

## 11. 环境说明

- 测试期间多次重启 BetterLyrics 以加载/重载插件；
- 已移除测试用的 `lifecycle.cmd`；
- 测试辅助进程（`MediaSessionProbe` / `ClientProbe` / `LanServerProbe`）均已退出；
- 插件当前仍安装在宿主插件目录中（便于你直接体验），如需移除：关闭宿主后删除
  `%LOCALAPPDATA%\Packages\37412.BetterLyrics_rd1g0rsrrtxw8\LocalState\plugins\LyricCast.Plugin`，
  并清空 `settings.json` 中的 `PluginsInfo` 条目（宿主不会自动清理，Step3 已记录该缺陷）。
- 未修改 BetterLyrics 宿主源码。
