# LyricCast Step 5 验证报告：真实设备联调与网络安全加固

- 日期：2026-12-08
- 插件版本：`LyricCast.Plugin 0.1.0`（`.blp` 四个文件：Plugin/Server 的 dll + deps + runtimeconfig）
- 宿主：BetterLyrics `1.3.551.0`（Microsoft Store / MSIX，`37412.BetterLyrics_rd1g0rsrrtxw8!App`）
- 系统：Windows 10.0.26100（x64）
- 本阶段不包含：播放控制、HTTPS、多用户管理

> 本报告严格区分：**实测**（本机执行并留有输出）、**源码确认**（阅读宿主/插件源码）、**推断**、**未验证**。
> 本机没有真实手机/平板，因此**没有任何“真实手机访问”结论**；同机浏览器与回环/局域网 IP 测试不能替代真实设备测试。

---

## 0. 结论摘要

| 项目 | 结果 | 证据类型 |
|---|---|---|
| HTTP/WS 安全回归（畸形报文、超限、穿越、慢连接、非法帧） | 全部通过 | 本机回环实测（LanServerProbe） |
| 一次性配对码 + HttpOnly Cookie | 通过 | 真实宿主实测（ClientProbe / 浏览器） |
| Host / Origin 校验（DNS rebinding、跨站） | 通过 | 本机回环实测 |
| 旧 `?token=` 链接迁移为 Cookie | 通过 | 本机回环实测 |
| 100 次客户端连接/断开 | 通过（100/100，139 ms） | 真实宿主实测 |
| 100 次快速切歌 | 通过（最终一致，无旧歌词串台） | 真实宿主实测（MediaSessionProbe churn 100） |
| 插件连续启用/禁用（3 轮） | 通过（无订阅/端口残留，令牌不丢） | 真实宿主实测（lifecycle 驱动） |
| 禁用时在线客户端 | 收到 `Close(1000)`，重启用后 HTTP 恢复 200 | 真实宿主实测 |
| 端口被占用 | 记录 `SocketException 10048`，宿主不崩溃，释放后恢复 | 真实宿主实测 |
| 最终 `.blp` 安装 | 安装机制等价验证通过；设置页点选未验证 | 源码确认 + 实测 |
| 真实手机/平板访问 | **未验证** | — |
| 24 小时稳定性 | **未验证**（仅做了约 5 分钟定向 soak） | — |

---

## 1. 任务 1：真实设备联调

### 1.1 未验证项（明确声明）

以下均**未执行**，因为没有真实手机/平板：

- 手机连接同一 Wi-Fi 后通过 PC 局域网 IPv4 访问首页；
- 手机端 HTTP API / WebSocket 实测；
- 手机切 Wi-Fi、锁屏、浏览器切后台后的重连行为；
- 不同移动浏览器（Safari/Chrome/微信内置）兼容性。

**不得把本节的同机测试写成真实手机访问结果。**

### 1.2 已完成的替代验证（同机、非回环地址）

| 测试 | 结果 | 说明 |
|---|---|---|
| 通过局域网 IP `http://192.168.1.108:41234/` 访问 | 通过 | 监听 `0.0.0.0`，`Host` 校验接受私网 IP |
| 局域网 IP `/api/state` | 200，约 28 KB JSON | 歌曲、58 行歌词、封面、进度齐全 |
| 局域网 IP WebSocket（Cookie 鉴权） | 101 + `hello`/`position` | 真实宿主实测 |
| 真实浏览器（Chromium 内核）打开首页并配对 | PASS | 见 3.4 |
| 客户端断开/重连 | 通过 | 100 次 churn |

> 同机浏览器与“PC 上另一个进程”能验证网络栈、Cookie、Origin 和页面逻辑，但**不能**验证手机端网络切换、后台挂起、移动浏览器差异。

---

## 2. 任务 2：网络安全检查

### 2.1 实现（源码确认）

代码位置：[HttpProtocol.cs](file:///e:/GitRepo/LyricCast/LyricCast.Server/HttpProtocol.cs)、[LyricCastServer.cs](file:///e:/GitRepo/LyricCast/LyricCast.Server/LyricCastServer.cs)

| 检查项 | 限制 | 失败行为 |
|---|---|---|
| 请求行 | ≤ 2 KB；必须 3 段且 target 以 `/` 开头；方法 ≤ 16 字符 | 直接关闭（无响应） |
| 请求头总长 | ≤ 16 KB | 直接关闭 |
| 同名头重复 | 拒绝（`Cookie` 除外） | 直接关闭（防 Content-Length 走私） |
| 请求体 | 仅 `/api/pair`；≤ 1 KB | `400 body_not_allowed` / `413 body_too_large` |
| `Transfer-Encoding` | 一律拒绝 | `400 transfer_encoding_not_supported` |
| `Content-Length` 非法 | 非整数/负数 | `400 bad_content_length` |
| 请求头读取超时 | 10 秒 | 关闭连接 |
| 路径 | 禁止 `..`、`\`、`\0`、`//`（解码后判断） | 直接关闭 |
| 普通 HTTP 并发 | 默认 32 | 超限直接关闭 |
| WebSocket 并发 | 默认 8（可调 1–32） | `503 too_many_clients` |
| WS 上行消息 | > 1 KB 视为异常 | `Close(MessageTooBig)` |
| 慢客户端 | 每客户端队列 32 条 | 队列满即断开该客户端，不影响其他客户端 |

### 2.2 回归结果（本机回环实测）

工具：[LanServerProbe](file:///e:/GitRepo/LyricCast/Tools/LanServerProbe/Program.cs) + [Step5SecurityProbe.cs](file:///e:/GitRepo/LyricCast/Tools/LanServerProbe/Step5SecurityProbe.cs)
输出：`Tools/LanServerProbe/bin/Release/net10.0/probe-result.log`、`probe-console.log`

| 用例 | 预期 | 实测 |
|---|---|---|
| 重复 `Content-Length: 5/6` | 关闭 | PASS（0–1 ms，无响应直接关闭） |
| `Transfer-Encoding: chunked` | 400 | PASS `transfer_encoding_not_supported` |
| `Content-Length: 2048`（pair） | 413 | PASS `body_too_large` |
| `GET /api/state` 带 body | 400 | PASS `body_not_allowed` |
| `Content-Length: abc` | 400 | PASS `bad_content_length` |
| 超长请求行（3000 字符） | 关闭 | PASS |
| 超长请求头（约 20 KB） | 关闭 | PASS |
| `/../settings.json` | 关闭 | PASS |
| `/%2e%2e/%2e%2e/etc/passwd` | 关闭 | PASS（解码后检出 `..`） |
| 不完整请求（只发半截头） | 10 s 超时关闭 | PASS（10008 ms） |
| 长时间不发送数据 | 10 s 超时关闭 | PASS（10004 ms） |
| `Host: evil.example:45126` | 400 | PASS `bad_host` |
| `Host` 端口不匹配 | 400 | PASS |
| 缺少 `Host` | 400 | PASS |
| 跨站 `Origin: http://evil.example` | 403 | PASS `origin_not_allowed` |
| 同源 `Origin` | 200 | PASS |
| 错误令牌 | 401 | PASS |
| 非法 WS 帧（保留 opcode 0x3） | 断开 | PASS（底层报 `unknown opcode 0x3`） |
| 100 次连接/断开（回环） | 无残留 | PASS（100/100，1041 ms，残留 0） |

### 2.3 已知限制

- **无 TLS**：局域网内可被同网段嗅探（令牌/Cookie 明文），本阶段明确不做 HTTPS。
- Cookie 未设置 `Secure`（HTTP 场景），仅 `HttpOnly; SameSite=Lax; Path=/`。
- 配对码为 6 位数字 + 10 分钟 / 5 次上限，理论上可在线暴力尝试（受“仅私网 + 连接数上限 + 10 分钟窗口”约束，但**没有**专门的失败次数锁定）。这是下一步可加固项。

---

## 3. 任务 3：WebSocket 身份验证

### 3.1 实现（源码确认）

- `POST /api/pair`：校验 6 位一次性配对码 → `Set-Cookie: lyriccast_token=...; HttpOnly; SameSite=Lax; Path=/; Max-Age=31536000`；
- 配对码启动时生成，写入插件目录 `pairing-code.txt`（访问地址/有效期/次数，**不含令牌明文**）；用满 5 次或 10 分钟后自动轮换并重写文件；
- WS 握手阶段校验令牌（Query / Bearer / Cookie）→ 再校验 Host、Origin → 再校验 Upgrade/Key/客户端上限；
- 旧链接 `/?token=xxx` 校验通过后 `302 → /` 并下发 Cookie，令牌不再留在地址栏；
- 旧客户端 `?token=`、`Authorization: Bearer` 继续可用（迁移期双轨）；
- 令牌比较使用 `CryptographicOperations.FixedTimeEquals`。

### 3.2 已验证（本机）

| 项 | 结果 |
|---|---|
| 正确配对码 → 200 + `Set-Cookie` | PASS（`client log: status=200 cookieLen=24 httpOnly=True`） |
| 错误配对码 → 401 | PASS `invalid_code` |
| 用满 5 次自动轮换，旧码失效 | PASS（轮换后旧码 401） |
| Cookie 直接访问 `/api/state` | PASS 200 |
| 无令牌 WS 握手 | PASS 401（不会升级） |
| Cookie WS 握手 | PASS 101 + `hello` |
| 旧 `/?token=` | PASS 302 + `Location: /` + `Set-Cookie` |
| 未配对浏览器连接 | 401，页面停留在配对面板（1006） |

### 3.3 Query Token 风险与迁移策略

- 现状：`?token=` 仍被接受，仅用于兼容旧客户端；内置页面已改为“先配对、后连接”，连接 URL 不再携带令牌。
- 迁移建议（下阶段）：给出弃用公告 → 统计 Query 使用率 → 关闭 Query，仅保留 Cookie/Bearer。

### 3.4 真实浏览器实测（Chromium，`http://192.168.1.108:41234/`）

- 页面显示配对面板（“连接到这台电脑”、6 位配对码输入、备用令牌入口），初始状态“已断开 (1006)”；
- 输入 `pairing-code.txt` 中的配对码 → `POST /api/pair` 200 → 自动重连 → 状态“已连接”；
- 页面显示 `SUPERPOWER`、艺人/专辑/时长、封面（`/api/cover`）、58 行双语歌词；
- 活动歌词行随 `position` 消息推进（实测 5 秒后活动行从 0:24 行切到下一行）；
- 该测试同时验证了浏览器同源 Origin（与 Host 一致）能通过校验。

---

## 4. 任务 4：数据一致性

### 4.1 实现（源码确认）

[SnapshotStore.cs](file:///e:/GitRepo/LyricCast/LyricCast.Plugin/Runtime/SnapshotStore.cs)：

- 快照为 `record`，整体通过 `Volatile.Read/Write` 原子替换；网络线程只读 `ISnapshotSource.Current`，不接触宿主对象；
- 歌词列表包装为 `ReadOnlyCollection<LyricLineDto>`，逐字音节为 `ReadOnlyCollection<SyllableDto>`，构建后不再被修改；
- 封面 `byte[]` 在检测到宿主换对象时立即 `Clone()` 冻结，对外暴露的字节不会被宿主复用/覆盖；
- 歌词与歌曲通过 `SongKey`（标题 + 艺人 + `StartedAt`）关联，输出 `lyrics.matchesCurrentSong`；
- 歌词状态区分 `None / Loading / NotFound / Ready`；宿主“加载中”占位符用启发式识别（已文档标注为启发式）；
- WS 每条消息携带 `seq`，快照携带 `version`；内置页面用 `if (d.version < lastVersion) return;` 丢弃过期快照，`position` 用 `atUnixMs` 插值。

### 4.2 实测

**100 次快速切歌（MediaSessionProbe `churn 100`，约 120 ms/次）**

- 切歌期间宿主 `CurrentSongInfo` 大批量合并，HTTP 观察到 `song=""`、`lyrics=NotFound/0` 的过渡态（宿主侧行为）；
- 稳定后快照为 `song="Churn Song 100"`、`lyrics=2/0`（NotFound）；
- **关键结论**：上一首 `SUPERPOWER` 的 58 行歌词没有出现在新歌快照里，未发生“歌曲/歌词错配”；
- WS 客户端收到 `hello=1, playback=1, lyrics=2, position=29`，无乱序导致的旧快照回退（`version` 单调）。

**播放器退出 / 重新启动**

- 结束 MediaSessionProbe 后，宿主仍保留最后一次状态：`ready=true`、`song="SUPERPOWER"`、`positionMs` 冻结在 27500 ms；
- 新的媒体会话出现后，快照立即更新为 `Churn Song 100` 并恢复进度推送；
- **限制（宿主行为）**：插件无法区分“播放器已退出”和“暂停且无新会话”，因为宿主没有暴露会话结束信号；这是已知限制，不是网络层读取宿主对象导致的。

**Loading 误判**

- 切歌瞬间出现 `lyrics=None` 或 `Loading`（宿主占位符），随后 `NotFound`/`Ready`；
- 由于 `matchesCurrentSong=false` 时客户端应保留旧歌词并标记 stale，页面不会把旧歌词当成新歌歌词。

---

## 5. 任务 5：长期稳定性

### 5.1 未验证

**24 小时连续运行未执行。** 下面 5 分钟数据只能说明“短时间无异常”，**不能**当作长期稳定性结论。

### 5.2 已测项目

**100 次连接/断开（真实宿主）**

```
[churn] count=100 ok=100 failed=0 elapsed=139ms
[churn] 事后 /api/state -> 200
```
插件日志：`wsTotal=101`、`clients=0`，无残留 Session。

**5 分钟定向 soak（3 个 WS 客户端 + 每秒 HTTP 轮询）**

| 时间 | 工作集 | 私有内存 | 线程 | 句柄 | Established |
|---|---|---|---|---|---|
| T0 13:57:57 | 354.3 MB | 227.7 MB | 180 | 2206 | 4 |
| T1 13:58:35 | 354.2 MB | 230.6 MB | 168 | 2117 | 3 |
| T2 14:00:14 | 351.7 MB | 224.1 MB | 171 | 2141 | 3 |
| T3 14:03:01 | 363.7 MB | 260.1 MB | 175 | 2159 | 0（客户端已退出） |

观察：

- 客户端退出后 `clients=0`、Established 归零，无 Socket 泄漏迹象；
- 线程数、句柄数在噪声范围内波动，无单调增长；
- 日志无异常堆栈（仅客户端主动断开的正常记录）；
- 由于没有跑 24 小时，**内存是否长期稳定仍未知**。

**连续启用/禁用（3 轮，真实宿主）**

```
ON_INIT initCount=2/3/4，每次 start 后 subs=2
stop 后 subs=0、endpoint=<null>、clients=0
FINAL init=4 shutdown=1 disableMsgs=6 start=4 stop=3
```

- 每轮重新启用后端口 `41234` 绑定成功、订阅恢复为 2、配对码文件重写；
- 令牌长度始终为 24（`tokenLen=24`），**重复启用不会丢令牌**；
- 第 2/3 轮 `OnShutdownAsync` 不被宿主调用时，`PluginEnabledChangedMessage` 入口完成停止（幂等，`stop ignored（已停止）`）。

**禁用时在线客户端**

```
[ws#1] state=CloseReceived Close(1000) msgs=[hello=1, position=6, playback=1]
[ws#2] state=CloseReceived Close(1000) msgs=[hello=1, position=6, playback=1]
[http] 200 … → ERR ×3（禁用窗口）→ 200（重新启用后）
```

- 客户端收到标准关闭帧，不是 RST/1006；
- 重新启用后客户端可重新连接（HTTP 恢复 200，端口不变）。

---

## 6. 任务 6：最终安装包

### 6.1 `.blp` 结构（实测）

`LyricCast.Plugin/Dist/LyricCast.Plugin.v0.1.0.blp` 是扁平 ZIP：

| 条目 | 大小 |
|---|---|
| `LyricCast.Plugin.dll` | 46,592 |
| `LyricCast.Plugin.deps.json` | 845 |
| `LyricCast.Plugin.runtimeconfig.json` | 377 |
| `LyricCast.Server.dll` | 83,968 |

不含任何宿主程序集（宿主要求 `Private=false` 共享 ALC）。

### 6.2 安装流程

**源码确认**（[PluginService.cs](file:///e:/GitRepo/LyricCast/BetterLyrics/src/BetterLyrics.DotNet/BetterLyrics.Core/Implementations/Services/PluginService/PluginService.cs#L84-L109)、`PerformFileSynchronization`）：

`InstallPlugin(zipPath)`：解压到临时目录 → 识别插件 Id → 移动到 `plugins-pending/<Id>` → 重启应用 → 启动时把 `plugins-pending/<Id>` 移到 `plugins/<Id>` 并加载。

**实测（等价路径）**：

- 删除旧插件目录，把 `.blp` 解压内容放入 `LocalState/plugins-pending/LyricCast.Plugin`；
- 启动宿主后，目录被移动到 `LocalState/plugins/LyricCast.Plugin`，插件初始化成功：

```
ON_INIT_ENTER initCount=1 … [config] port=41234 tokenLen=0 …
[token] 已自动生成访问令牌
[pair] pairing-code.txt 已更新（codeLength=6 endpoint=http://192.168.1.108:41234）
[server] listening on 0.0.0.0:41234
```

- 配置保存正常（`config/config.json`），令牌在后续禁用/重启中保持不变（见 5.2）。

**未验证**：

- “在宿主设置页面点‘安装插件’→ 文件选择器选中 `.blp`”这一 UI 交互未执行（自动化环境无法稳定点击 WinUI 设置页）；
- 尝试用文件关联（`Start-Process xxx.blp`）触发 `Program.HandleFileActivationAsync` 失败：本机 `.blp` 没有默认打开关联（`UserChoice` 为空），系统未把文件交给宿主。这不影响安装机制本身的等价验证，但**安装入口的 UI 部分仍属未验证**。

### 6.3 端口占用与释放

- 端口被占用时：

```
[runtime] 启动网络服务失败（完整异常）: System.Net.Sockets.SocketException (10048):
通常每个套接字地址(协议/网络地址/端口)只允许使用一次。
   at LyricCast.Server.LyricCastServer.StartAsync()
   at LyricCast.Plugin.Runtime.PluginRuntime.StartAsync(String reason)
[runtime] stop END … running=False
```

宿主未崩溃，插件保持停止状态；释放占用端口并重启宿主后服务恢复（`/api/cover` 200 `image/jpeg` 105152 字节）。

- **限制**：当前“提示错误”只写入插件日志（`lyriccast.log`），**没有**在设置页弹出 Toast/对话框。若要满足“用户可见提示”，需要宿主提供通知接口或我们在设置页增加状态展示（下阶段）。

---

## 7. 未通过 / 未验证项汇总

| 项目 | 状态 | 原因 |
|---|---|---|
| 真实手机/平板访问（任务 1 全部子项） | 未验证 | 无真实移动设备 |
| 24 小时连续运行 | 未验证 | 仅完成 5 分钟 soak 与定向压力项 |
| 设置页文件选择器安装 `.blp` | 未验证 | WinUI 设置页无法自动化点击 |
| `.blp` 文件关联直接激活 | 未验证（尝试未触发） | 本机无 `.blp` 默认关联 |
| 端口占用的用户可见提示 | 未实现（仅日志） | 宿主无专用通知接口，本阶段不新增 UI |
| 播放器退出后的“无歌曲”状态 | 受宿主限制 | 宿主保留最后状态，无会话结束信号 |
| 配对码失败次数锁定 | 未实现 | 仅有 10 分钟 / 5 次上限，非按来源锁定 |
| HTTPS / 多用户 | 不实现 | 本阶段范围外 |

所有已实现代码路径的自动化用例（第 2 节表格）均为 PASS，未发现失败项。

---

## 8. 关键日志摘录

配对（真实宿主，ClientProbe）：

```
[pair] status=200 body={"ok":true} cookieLen=24 httpOnly=True
[http] 200 ready=True song="SUPERPOWER" lyrics=3/58 pos=121098ms len=28237
[ws#2] state=Aborted msgs=[hello=1, position=23]
```

100 次连接：

```
[churn] count=100 ok=100 failed=0 elapsed=139ms
```

启用/禁用（节选）：

```
[order] ON_SHUTDOWN_ENTER shutdownCount=1 running=True
[runtime] stop END subs=0 running=False endpoint=
[order] MSG enabled=False count=1 shutdownCount=1 running=False
[runtime] stop ignored（已停止） reason=PluginEnabledChangedMessage
… enable …
ON_INIT_ENTER initCount=2 … [config] port=41234 tokenLen=24
[runtime] 订阅完成 subs=2 song="SUPERPOWER" lyrics=Ready
```

端口冲突：

```
System.Net.Sockets.SocketException (10048): 通常每个套接字地址(协议/网络地址/端口)只允许使用一次。
```

安全回归（回环，节选）：

```
[PASS] 重复 Content-Length -> 连接被直接关闭（1ms）
[PASS] 非法 Transfer-Encoding -> 400（0ms）
[PASS] 超长请求行(>2KB) -> 连接被直接关闭（0ms）
[PASS] 编码路径穿越(%2e%2e) -> 连接被直接关闭（0ms）
[PASS] 不完整请求（10s 头部超时） -> 连接被直接关闭（10008ms）
[PASS] Host 非本机地址（DNS rebinding） -> 400（0ms）
[PASS] 跨站 Origin -> 403（0ms）
[PASS] 配对码用满次数后自动轮换
[PASS] 非法 WS 帧导致服务端断开
[PASS] 100 次连接/断开后无残留 Session
```

---

## 9. 复现方式

```powershell
# 1) 安全回归（本机回环，含 Step5 用例）
dotnet run --project Tools\LanServerProbe\LanServerProbe.csproj -c Release

# 2) 真实宿主 + 配对 + WS + 100 次连接
#    先从插件目录 pairing-code.txt 读取配对码
dotnet run --project Tools\ClientProbe\ClientProbe.csproj -c Release -- 127.0.0.1:41234 --pair <code> 20 2
dotnet run --project Tools\ClientProbe\ClientProbe.csproj -c Release -- 127.0.0.1:41234 --pair <code> --churn 100

# 3) 快速切歌
Tools\MediaSessionProbe\bin\Release\net10.0-windows10.0.26100.0\MediaSessionProbe.exe churn 100

# 4) 连续启用/禁用：插件目录放 lifecycle.cmd（驱动会按秒执行 disable/enable/snapshot）
```

---

## 10. 结论

- 第 5 阶段要求的网络安全加固与认证升级已在代码层落地，并通过回环畸形报文回归与真实宿主/浏览器配对验证；
- 数据一致性的关键风险（深度不可变、封面字节复制、歌词/歌曲错配、过期快照）已处理，100 次切歌实测未出现串台；
- 生命周期与资源释放（禁用端口释放、重新启用恢复、令牌持久化、在线客户端优雅关闭）通过实测；
- **真实手机/平板联调与 24 小时稳定性仍未验证**，最终 `.blp` 的“设置页点选安装”也未在自动化环境执行——这三项需要在有真实设备和可交互桌面的环境中补充，不能以本报告的本机结果代替。
