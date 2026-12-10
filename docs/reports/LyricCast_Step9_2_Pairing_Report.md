# LyricCast Step 9.2：设备配对与凭证系统报告

- 日期：2026-12-08
- 宿主：BetterLyrics 1.3.563.0（Microsoft Store / MSIX，`37412.BetterLyrics_rd1g0rsrrtxw8!App`）
- 服务：`LyricCast.Server`（TcpListener 自实现 HTTP/1.1 + WebSocket）
- 构建：`dotnet build LyricCast.Plugin\LyricCast.Plugin.csproj -c Release` → 0 错误（166 条既存 CA1416 平台分析警告）
- 产物：`LyricCast.Plugin/Dist/LyricCast.Plugin.v0.1.0.blp`（103,768 字节，23 个条目）
- 本报告不包含任何配对码、设备凭证或旧 AccessToken 明文。

---

## 1. 当前认证架构

```
手机浏览器
  │  ① POST /api/pair {code, deviceName}
  │  ② Set-Cookie: lyriccast_device=<32B 随机值的 Base64Url>; HttpOnly; SameSite=Lax; Path=/; Max-Age=2592000
  │  ③ GET /api/state            （Cookie 认证）
  │  ④ WS /ws                    （Cookie 认证，握手时校验）
  ▼
LyricCastServer
  ├─ AuthService        统一认证入口（HTTP 与 WS 共用）
  │    ├─ 设备 Cookie → DeviceStore.Validate（SHA-256 摘要 + 固定时间比较 + 有效期）
  │    └─ 旧 AccessToken → Cookie / Bearer（不接受 URL 参数）
  ├─ PairingCodeManager 8 位一次性配对码（纯内存）
  ├─ DeviceStore        devices/devices.json（只存摘要）
  └─ /admin + /api/admin/* 仅回环 + X-LyricCast-Admin + 每分钟限速
```

三类凭证严格区分：

| 凭证 | 载体 | 生命周期 | 存储 |
|---|---|---|---|
| 配对码 | `/admin` 页面显示，手机手动输入 | 180 秒、一次性 | 仅内存 |
| 设备凭证 | `lyriccast_device` HttpOnly Cookie | 30 天（不滑动续期），可撤销 | 服务端只存 SHA-256 摘要 |
| 旧 AccessToken | `lyriccast_token` Cookie 或 `Authorization: Bearer` | 过渡期，可清空关闭 | `config/config.json` |

认证逻辑集中在 [AuthService.cs](file:///e:/GitRepo/LyricCast/LyricCast.Server/Auth/AuthService.cs)，HTTP 与 WebSocket 不再各自实现一套判断。

---

## 2. 新增与修改的代码文件

新增：

| 文件 | 作用 |
|---|---|
| [PairingCodeManager.cs](file:///e:/GitRepo/LyricCast/LyricCast.Server/Auth/PairingCodeManager.cs) | 配对码生成、状态机、原子消费、限速 |
| [DeviceStore.cs](file:///e:/GitRepo/LyricCast/LyricCast.Server/Auth/DeviceStore.cs) | 设备记录、摘要校验、原子持久化、撤销 |
| [AuthService.cs](file:///e:/GitRepo/LyricCast/LyricCast.Server/Auth/AuthService.cs) | 统一认证、Cookie 构造、管理接口判定 |
| [admin.html](file:///e:/GitRepo/LyricCast/LyricCast.Server/wwwroot/admin.html) | 本机管理页（嵌入式资源） |
| [Tools/PairingProbe/Program.cs](file:///e:/GitRepo/LyricCast/Tools/PairingProbe/Program.cs) | 安全矩阵自动化测试（52 项） |
| [Tools/Step5Artifacts/cdp-pairing-check.ps1](file:///e:/GitRepo/LyricCast/Tools/Step5Artifacts/cdp-pairing-check.ps1) | 手机尺寸页面流程回放（无头 Chromium，非真机） |

修改：

| 文件 | 变更 |
|---|---|
| [LyricCastServer.cs](file:///e:/GitRepo/LyricCast/LyricCast.Server/LyricCastServer.cs) | 新增 `/admin`、`/api/admin/*` 路由；配对接口改为设备模型；删除旧 `?token=` 认证与 `pairing-code.txt`；撤销时关闭该设备 WS |
| [WebSocketSession.cs](file:///e:/GitRepo/LyricCast/LyricCast.Server/WebSocketSession.cs) | 记录 `DeviceId`，支持按设备关闭 |
| [index.html](file:///e:/GitRepo/LyricCast/LyricCast.Server/wwwroot/index.html) | 配对面板、设备名输入、401 回落、重连退避，URL 不再携带令牌 |
| [Plugin.cs](file:///e:/GitRepo/LyricCast/LyricCast.Plugin/Plugin.cs) | 设置页改为静态说明 + “打开配对页面” Action；删除 `WritePairingCodeFile` |
| [PluginRuntime.cs](file:///e:/GitRepo/LyricCast/LyricCast.Plugin/Runtime/PluginRuntime.cs) | 传入数据目录，签名纳入数据目录 |
| `Langs/*.json`（19 个） | 新增 3 个 `Settings.Pairing.*` 键 |
| [docs/HTTP_API.md](file:///e:/GitRepo/LyricCast/docs/HTTP_API.md) / [docs/WebSocket_Protocol.md](file:///e:/GitRepo/LyricCast/docs/WebSocket_Protocol.md) | 同步新认证模型 |
| [Tools/LanServerProbe/Step5SecurityProbe.cs](file:///e:/GitRepo/LyricCast/Tools/LanServerProbe/Step5SecurityProbe.cs) / `Program.cs` | 改用 Bearer/Cookie，新增管理页/配对/撤销/限速用例 |
| [Tools/ClientProbe/Program.cs](file:///e:/GitRepo/LyricCast/Tools/ClientProbe/Program.cs) | 支持 `lyriccast_device` Cookie 与 `--pair` |

未修改宿主源码、未修改 SDK、未改变快照 DTO 与 WebSocket 消息格式。

---

## 3. 配对码生成与验证实现

- 字符集：`23456789ABCDEFGHJKLMNPQRSTUVWXYZ`（32 个，排除 `0/1/I/O`）
- 长度：8；显示时按 `XXXX-XXXX` 分组；服务端会忽略 `-`、空格、制表符并转大写
- 随机源：`RandomNumberGenerator.GetInt32(32)`（内部拒绝采样，无模数偏差）
- 有效期：180 秒；启动时自动生成一个，`StopAsync` 时清空
- 状态机：`NotGenerated → Active → Consumed / Expired / Revoked`
- 一次性：`TryConsume` 在同一把锁内完成“校验 + 置为 Consumed + 清空码”，并发请求只有一个成功
- 配置集中在 [LyricCastServerOptions](file:///e:/GitRepo/LyricCast/LyricCast.Server/LyricCastServer.cs#L12-L45)，不同 HTTP 路径共用同一个实例

---

## 4. 防暴力与限速策略

| 机制 | 实现 |
|---|---|
| 按 IP 计数 | 每个客户端 IP 独立的失败时间窗（60 秒） |
| 每分钟尝试上限 | 默认 10 次，超出后该 IP 封禁 60 秒 |
| 连续失败渐进延迟 | 连续 ≥3 次：200 ms 起按 2 的幂增长，上限 2 秒 |
| 全局阈值 | 每分钟失败达阈值（默认 30）时**只短暂暂停**（默认 60 秒），**不废弃当前配对码**，暂停结束后同一个码仍可用 |
| 成功清理 | 配对成功清空该 IP 失败计数与全局计数 |
| 过期不可恢复 | `Expired` / `Consumed` 状态不能通过重试恢复 |
| 一致错误响应 | 不存在 / 错误 / 过期 / 已使用统一返回 `401 {"error":"pair_failed"}` |
| 明文保护 | 配对码只在内存中，不写文件、不写日志、不进入普通 API/WS |
| 全局限速下限修正 | 构造参数 clamp 为 1–1000，测试可使用较小阈值 |

实测：同一 IP 连续 12 次错误 → `401=1 / 429=11`，触发限速且未使当前配对码失效。

---

## 5. DeviceStore 持久化方案

- 路径：`<插件目录>/devices/devices.json`（不在 Web 根目录，不会被 HTTP 提供）
- 记录字段：`id`（16 位 hex）/ `name` / `credentialHash`（SHA-256 的 Base64，44 字符）/ `createdAtUnixMs` / `lastSeenAtUnixMs` / `expiresAtUnixMs`
- 明文：**不保存**设备凭证；凭证只在配对响应中出现一次
- 写入：临时文件 + `File.Replace` 原子替换；`LastSeenAt` 最多每分钟落盘一次，避免每个请求写盘
- 并发：`DeviceStore` 内部单一锁保护读取/写入
- 损坏处理：解析失败时把原文件改名为 `devices.corrupt-<时间戳>.json` 保留，再以空列表启动，**不会静默覆盖**
- 重启：宿主重启后设备记录仍然有效（第 15 节实测）
- 撤销：从列表移除并立即落盘，随后关闭该设备的 WS 连接

---

## 6. Cookie 配置

```
Set-Cookie: lyriccast_device=<43 字符 Base64Url>; HttpOnly; SameSite=Lax; Path=/; Max-Age=2592000
```

- `Max-Age` 与服务端 30 天有效期一致
- 旧令牌 Cookie：`lyriccast_token`，仅由 `/?token=` 迁移入口写入
- 未设置 `Secure`：本项目是局域网 HTTP，不提供传输加密；`HttpOnly` 只阻止页面脚本读取，不阻止网络窃听

---

## 7. 设备凭证有效期与续期规则

- 固定 30 天，不做滑动续期；`Validate` 只更新 `LastSeenAt`，不延长 `ExpiresAt`
- 每次认证都重新检查 `ExpiresAt`，过期立即返回失败
- 撤销后记录被删除，凭证无法再通过任何入口续期
- 服务重启后 `ExpiresAt` 仍按磁盘记录生效

---

## 8. 管理页面接口与权限边界

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/admin` | 管理页面（仅回环） |
| GET | `/api/admin/pairing` | 配对状态：`state / code / expiresAtUnixMs / remainingMs / deviceCount / maxDevices` |
| POST | `/api/admin/pairing/regenerate` | 重新生成，旧码立即失效 |
| GET | `/api/admin/devices` | 设备列表（不含凭证或摘要） |
| POST | `/api/admin/devices/revoke` | `{"deviceId":"16 位 hex"}` |

权限边界：

- 仅接受回环地址；非回环直接 `403 admin_loopback_only`
- `/api/admin/*` 额外要求请求头 `X-LyricCast-Admin: 1`，并做每分钟 120 次限速
- 全局 Host 与 Origin 校验同样作用于管理请求（跨站 Origin → `403 origin_not_allowed`）
- 页面响应头：`Content-Security-Policy`（含 `frame-ancestors 'none'`）、`X-Frame-Options: DENY`、`Cache-Control: no-store`、`Referrer-Policy: no-referrer`、`X-Content-Type-Options: nosniff`
- 管理凭证不写入 URL
- **回环限制不是管理员身份认证**：本机其他进程同样可以访问，页面页脚已明确写出这一点

---

## 9. 手机端配对流程

1. 打开 `/` → 先 `GET /api/state` 探测凭证
2. `401` → 显示配对面板（8 位配对码、设备名称、有效期提示），**不渲染任何歌词**
3. 输入配对码 → `POST /api/pair`
4. 成功后服务端下发 HttpOnly 设备 Cookie；前端不保存凭证明文
5. 页面隐藏配对面板 → 连接 `/ws` → 收到 `hello`
6. 渲染失败（429 / 401 / 409）分别显示“稍后再试 / 配对码错误或过期 / 设备数量已满”
7. 已配对设备再次打开 → 直接连接，无需重新输入

---

## 10. HTTP 认证迁移结果

| 接口 | 迁移后 |
|---|---|
| `/api/state` | 必须设备 Cookie 或旧令牌（Bearer / 旧 Cookie） |
| `/api/cover` | 必须认证；封面 `url` 不再携带令牌 |
| `/`、`/index.html` | 匿名可访问，但只有静态页面；无凭证不返回歌词 |
| `/?token=` | 仅首页 302 + 旧令牌 Cookie，不再作为 API/WS 认证 |
| `?token=` 查询参数 | 已关闭（实测 `401`） |

真实宿主实测：未认证 `/api/state` → `401`；设备 Cookie → `200`；`?token=xxx` → `401`。

---

## 11. WebSocket 认证迁移结果

- 握手统一走 `AuthService.TryAuthenticate`：设备 Cookie 优先，失败不回退旧令牌
- 校验 `Origin`、`Host`、凭证格式、摘要、有效期
- 会话记录 `SessionId → DeviceId`
- 撤销设备：先让凭证失效 → 再关闭该设备全部 WS → 新握手一律 `401` → 清理会话映射
- 旧令牌连接 `DeviceId = null`，无法按设备撤销（只能停服或清空 AccessToken）

真实宿主实测：设备 Cookie 握手 `101`；撤销后已建立连接被关闭；撤销后重新握手 `401`。

---

## 12. 设备撤销并发处理

| 竞争 | 处理 |
|---|---|
| 撤销与 HTTP 请求 | 认证每次读取 `DeviceStore`；撤销先删记录再返回，之后请求 `401` |
| 撤销与 WS 握手 | 握手校验失败直接 `401`；若握手已通过，撤销时按 `DeviceId` 关闭该会话 |
| 撤销与消息广播 | 广播遍历 `ConcurrentDictionary` 快照；已移除会话不再投递 |
| 两个管理请求同时撤销 | `DeviceStore` 单锁，第二次 `Revoke` 返回 false → `404 device_not_found` |
| 撤销后立即重新配对 | 生成新的独立 `DeviceId` 与凭证；旧凭证仍 `401`（W8） |

配对码消费同样是原子操作：6 个并发请求争用同一正确码，只有 1 个成功。

---

## 13. 旧 AccessToken 兼容策略

- 仅接受 `Authorization: Bearer` 与 `lyriccast_token` Cookie
- 不接受 URL 查询参数，不作为 WebSocket 查询参数
- 不会被自动转换为长期设备凭证
- 不写入日志；报告、截图、日志均不含明文
- 当前状态：默认保留，清空 `config.json` 的 `AccessToken` 即可关闭

迁移期限建议：

- 过渡期保留至用户完成设备配对后
- 移除条件：手机端已全部使用设备 Cookie；旧客户端不再依赖 `?token=`；管理页可稳定撤销设备
- 移除动作：删除 `AuthService` 的 Legacy 分支与首页 302 迁移入口；届时 `/?token=` 直接返回首页

---

## 14. 安全测试矩阵

### 14.1 自动化（`Tools/PairingProbe`）

`PairingProbe` 共 52 项检查，**52/52 PASS**，覆盖：

| 组 | 覆盖 | 结果 |
|---|---|---|
| P1–P9 | 正确/错误/过期/已用/重生成/并发/单 IP 限速/全局暂停/成功后旧码失效 | PASS |
| D1–D9 | 正确、伪造、篡改、过期、撤销、重启后有效/过期仍无效、Cookie 与服务端策略、损坏文件保留 | PASS |
| A1–A8 | 回环访问、缺少自定义头、非法 Host/Origin、跨站表单、iframe、缓存、限速 | PASS |
| W1–W8 | 无/错/有效凭证握手、非法 Origin、已撤销连接、广播中断、撤销与握手并发、重配对 | PASS |

### 14.2 裸 TCP 安全回归（`Tools/LanServerProbe/Step5SecurityProbe`）

本轮已按新认证模型重写并重跑，插件服务相关用例全部 PASS：

- 报文框架：重复 `Content-Length`、`Transfer-Encoding`、请求体超限、非配对接口带体
- 长度/超时：超长请求行、超长请求头、路径穿越、10 秒头部超时
- Host/Origin：伪造 Host、端口不匹配、缺 Host、跨站 Origin、同源 Origin
- `?token=` 查询参数 → `401`
- 管理页安全头：CSP（含 `frame-ancestors 'none'`）、XFO=DENY、no-store、no-referrer、nosniff
- 配对：格式、管理页 4-4 展示、错误码、一次性、Consumed、重生成、旧码失效、限速
- 设备：Cookie 属性、43 字符 Base64Url、设备列表不泄露摘要、撤销 → WS 关闭 → 握手/API 均 `401`
- 旧链接迁移：302 + 旧令牌 Cookie；错误 token 仍回首页；旧令牌 Cookie 可访问 API
- WS：非法帧断开、100 次连接/断开无残留

说明：同一工具中 **HttpListener** 的三项失败（`wildcard(+)` / `lan-ip` 启动被拒、`AcceptWebSocketAsync` 阻塞）是本机 URL ACL / HttpListener 环境限制，与 LyricCast 服务无关，历史报告中同样存在。

### 14.3 真实宿主抽查（本轮）

| 检查 | 结果 |
|---|---|
| 未认证 `/api/state` | `401` |
| `/api/state?token=旧令牌` | `401` |
| `/admin` 安全头 | CSP / XFO / no-store / no-referrer 全部存在 |
| 管理接口缺少自定义头 | `403` |
| 配对码格式 | 8 位、`4-4` 展示、180 秒 |
| 配对成功 | `200` + 设备 Cookie + `device.id` 16 位 |
| 配对后 `/api/state` | `200`，返回真实歌曲与 48 行歌词 |
| 撤销设备 | `200`，旧 Cookie 立刻 `401`，设备数归零 |

---

## 15. 真实手机测试结果

**本项由用户自行完成，当前状态：未验证。**

已完成的同尺寸替代测试（**无头 Chromium 设备模拟，不是真实手机**）：

```
DIAG1: {"step":"first-visit","panelVisible":true,"status":"需要配对后才能访问","lines":0}
DIAG2: {"step":"paired","stateStatus":200,"panelVisible":false,"status":"已连接 · 已暂停","lines":48,"codeFormat":9}
DIAG3: {"step":"reload","panelVisible":false,"status":"已连接 · 已暂停","lines":48}
DIAG4: {"step":"revoked","revokeStatus":200,"panelVisible":true,"status":"需要配对后才能访问","lines":48}
```

截图：

- [step9-phone-pairing.png](file:///e:/GitRepo/LyricCast/Tools/Step5Artifacts/step9-phone-pairing.png)（390×844 配对面板）
- [step9-phone-connected.png](file:///e:/GitRepo/LyricCast/Tools/Step5Artifacts/step9-phone-connected.png)（配对后逐字高亮）
- [step9-admin-1280x800.png](file:///e:/GitRepo/LyricCast/Tools/Step5Artifacts/step9-admin-1280x800.png)（管理页）

真实设备需由用户确认：手机浏览器配对、刷新保持、关闭浏览器重新打开仍有效、撤销后回落配对。

---

## 16. 已知安全限制

1. **局域网 HTTP 无传输加密**：Cookie、歌词与配对请求都可被同网段嗅探；本阶段未引入 HTTPS。
2. **回环不是管理员身份认证**：本机任意进程都能访问 `/admin` 与 `/api/admin/*`（有自定义头与限速，但不是身份认证）。
3. **设备 Cookie 可被复制**：拿到 Cookie 的设备/进程可冒充该设备，直到撤销或 30 天过期。
4. **旧令牌无法按设备撤销**：旧令牌连接 `DeviceId` 为空，只能停服或清空 AccessToken。
5. **管理页面无独立会话令牌**：按本阶段设计，未增加额外管理员令牌。
6. **配对码在管理页可见**：180 秒窗口内，能看到本机屏幕的人可以完成配对。
7. **未做传输层防护与证书管理**：与 Step 9.2 约束一致，不在本阶段引入。

---

## 17. 未完成事项

| 项目 | 状态 | 说明 |
|---|---|---|
| 真实手机配对与后续访问 | **由用户完成 / 未验证** | 按用户要求自行测试；不得把 CDP 模拟当作真机结果 |
| 普通 LRC 降级回归 | 未重复执行 | Step 8 已验证；本阶段未改动歌词解析/序列化路径 |
| 插件禁用 / 启用 / 卸载回归 | 未在本轮重复 | 托盘窗口无 UIAutomation 可访问控件；Step 8 已用 7 种场景验证过同一停止/卸载代码路径；本阶段对 `StopAsync` 仅新增 `_pairing.Clear()` |
| 浏览器关闭后重新打开保持授权 | 未验证 | 依赖 Cookie `Max-Age`；需真机确认 |
| 通过设置页文件选择器安装 `.blp` | 未自动化 | WinUI 文件选择器无法脚本点击（与 Step 5/7/8 相同） |
| 旧认证入口移除 | 待后续阶段 | 条件与步骤见第 13 节 |

---

## 附：本轮功能回归证据（真实宿主）

1. **服务与认证**：端口 41234 监听；未认证 `401`；`?token=` `401`；设备 Cookie `200`。
2. **配对**：管理页重生成 → `Active`；配对新设备 → `200`；重复使用同一码 → `401`。
3. **多客户端**：`ClientProbe --pair` 4 个 WS 客户端 + 每秒 HTTP 轮询，12 秒内全部 `200`，每个 WS 收到 `hello` 与 `position`。
4. **重连/抖动**：`--churn 20` → 成功 20、失败 0；事后 `/api/state` `200`。
5. **切歌**：宿主从 `Jealousy (Extended Version)` 切到 `SUPERPOWER`，`lyricsState=3`、`matchesCurrentSong=true`、58 行。
6. **逐字 + Seek**：`MediaSessionProbe` 播放 180 秒音轨并执行 `120s → 10s → 65s` 拖动；46 次 DOM 采样中
   `aheadFilled>0` 次数 = **0**，`behindUnfilled>0` 次数 = **0**；回退后目标位置之后不再保持绿色。
7. **撤销**：3 台测试设备逐个撤销 → `200`；设备数 `3 → 0`；撤销后的 Cookie `401`。
8. **宿主重启持久化**：重启前配对，重启后同一 Cookie 仍 `200`；`devices` 计数在重启后保留（2 → 3）。
9. **交付一致性**：部署到宿主插件目录的 `LyricCast.Plugin.dll`、`LyricCast.Server.dll` 与 Release 构建哈希一致（`same=True`）。
