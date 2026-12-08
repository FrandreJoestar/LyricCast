# LyricCast HTTP API

- 默认端口：`41234`
- 绑定：`0.0.0.0`（仅接受私网/回环地址的连接；公网来源直接关闭）
- 编码：UTF-8，JSON 使用 camelCase
- 版本：LyricCast.Plugin 0.1.0（验证于 BetterLyrics 1.3.563.0）

---

## 1. 认证

系统区分三类凭证：

| 凭证 | 用途 | 生命周期 |
|---|---|---|
| 配对码（Pairing Code） | 把一台新设备兑换成设备凭证 | 180 秒、一次性 |
| 设备凭证（Device Credential） | 已配对设备的日常访问 | 30 天，可撤销 |
| 旧访问令牌（Legacy AccessToken） | 过渡期兼容老客户端 | 配置中保留期间有效，可清空关闭 |

**配对码只在本机管理页 `/admin` 显示**，不写入文件、不写日志、不通过普通 API 或 WebSocket 下发。

### 1.1 设备凭证（推荐）

`POST /api/pair` 成功后，服务端下发：

```http
Set-Cookie: lyriccast_device=<43 字符 Base64Url>; HttpOnly; SameSite=Lax; Path=/; Max-Age=2592000
```

- 凭证 = 32 字节 CSPRNG 的 Base64Url 编码，明文只在配对响应中出现一次；
- 服务端磁盘只保存其 SHA-256 摘要（Base64，44 字符）；
- 后续 `/api/state`、`/api/cover`、`/ws` 均通过该 Cookie 认证；
- 撤销设备后，其 Cookie 立即失效，服务端同时关闭该设备的全部 WebSocket 连接；
- Cookie 未设置 `Secure`：本项目是局域网 HTTP，不提供传输加密，不能宣称它是加密信道。

### 1.2 配对码与配对接口

```http
POST /api/pair
Content-Type: application/json
Content-Length: 46

{"code":"ABCD-EFGH","deviceName":"我的手机"}
```

| 字段 | 说明 |
|---|---|
| `code` | 8 位配对码；服务端会忽略 `-`、空格、制表符并转大写 |
| `deviceName` | 可选；控制字符剔除，最长 48 字符，空则记为“未命名设备” |

成功：

```http
HTTP/1.1 200 OK
Set-Cookie: lyriccast_device=...; HttpOnly; SameSite=Lax; Path=/; Max-Age=2592000

{"ok":true,"device":{"id":"9f3c…（16 位 hex）","name":"我的手机",
 "createdAtUnixMs":1796706712345,"expiresAtUnixMs":1799298712345}}
```

失败：

| 状态 | 响应 | 说明 |
|---|---|---|
| `400` | `{"error":"bad_body"}` / `{"error":"bad_json"}` | 请求体缺失或不是 JSON |
| `401` | `{"error":"pair_failed"}` | 配对码错误 / 已过期 / 已使用 / 未生成（响应一致，不泄露内部状态） |
| `429` | `{"error":"pair_limited","retryAfter":N}` + `Retry-After: N` | 触发限速或全局短暂暂停 |
| `409` | `{"error":"too_many_devices"}` | 已达到设备数量上限（默认 16） |
| `500` | `{"error":"store_write_failed"}` | 设备文件写入失败（此时配对码已被消费，需重新生成） |

配对码规则：

- 8 位，来自 32 个无歧义字符 `23456789ABCDEFGHJKLMNPQRSTUVWXYZ`（排除 0/1/I/O）；
- 由 `RandomNumberGenerator.GetInt32` 生成（内部拒绝采样，无模数偏差），不使用 `Random`、时间戳或 GUID 截取；
- 180 秒有效、一次性；重新生成后旧码立即失效；
- 状态机：`NotGenerated` → `Active` → `Consumed` / `Expired` / `Revoked`；
- 校验与消费是同一把锁内的原子操作：两个客户端同时提交同一个正确码，只有一个成功。

限速（按客户端 IP，独立计数）：

- 每分钟最多 10 次尝试（插件可配置），超出后封禁 60 秒；
- 连续失败 ≥3 次后逐步延迟（200 ms 起、指数增长、上限 2 秒）；
- 全局每分钟失败达阈值时只**短暂暂停**（默认 60 秒），不废弃当前配对码；
- 配对成功会清空该 IP 的失败计数与全局计数；
- 过期或已消费的码不可恢复。

### 1.3 旧访问令牌（过渡期）

令牌在插件首次启用时生成，保存在插件目录 `config/config.json` 的 `AccessToken` 字段。

仅接受两种传递方式：

| 方式 | 示例 |
|---|---|
| Bearer | `Authorization: Bearer XXXXXXXX` |
| Cookie | `Cookie: lyriccast_token=XXXXXXXX` |

- **不接受 URL 查询参数**；
- **不接受 WebSocket 查询参数**；
- 旧令牌不会被自动转换成长期设备凭证；
- 把 `AccessToken` 清空即可关闭这条兼容路径。

### 1.4 旧链接迁移（仅首页）

浏览器访问 `/?token=XXXXXXXX` 时，校验成功后 302 到 `/` 并写入旧令牌 Cookie：

```http
HTTP/1.1 302 Found
Location: /
Set-Cookie: lyriccast_token=XXXXXXXX; HttpOnly; SameSite=Lax; Path=/; Max-Age=31536000
```

该入口只用于把地址栏里的旧令牌搬进 Cookie，**不会**产生设备凭证；API 与 WebSocket 仍需 1.1 或 1.3 的凭证。

### 1.5 未认证响应

```http
HTTP/1.1 401 Unauthorized
WWW-Authenticate: Bearer realm="LyricCast"
Content-Type: application/json

{"error":"unauthorized"}
```

> 比较使用常量时间比较（`CryptographicOperations.FixedTimeEquals`）。
> 请求携带了 `lyriccast_device` Cookie 但校验失败时**不会回退**到旧令牌，避免“设备已撤销却仍能访问”。

### 1.6 请求校验

| 检查 | 行为 |
|---|---|
| `Host` | 必须是本机私网 IP / `localhost` / 机器名，且端口等于插件端口；否则 `400 {"error":"bad_host"}`（防 DNS rebinding） |
| `Origin` | 浏览器请求的 Origin 必须与 Host 同源；否则 `403 {"error":"origin_not_allowed"}`。非浏览器客户端（无 Origin）放行 |
| 请求行 | ≤ 2 KB，且必须是 `METHOD SP target SP HTTP/x.y` |
| 请求头总长 | ≤ 16 KB；同名头重复直接断开（`Cookie` 除外） |
| 请求体 | ≤ 1 KB；仅 `/api/pair`、`/api/admin/pairing/regenerate`、`/api/admin/devices/revoke` 允许；`Transfer-Encoding` 一律拒绝 |
| 读取超时 | 请求头 10 秒内未收全则断开 |
| 路径 | 禁止 `..`、反斜杠、空字节、`//`；否则直接断开 |

---

## 2. 本机管理页 `/admin`

`GET /admin` 只允许**回环地址**访问，否则 `403 {"error":"admin_loopback_only"}`。页面响应头固定包含：

```
Cache-Control: no-store
Referrer-Policy: no-referrer
X-Frame-Options: DENY
X-Content-Type-Options: nosniff
Content-Security-Policy: default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline';
  connect-src 'self'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'
```

`/api/admin/*` 在回环之外额外要求请求头 `X-LyricCast-Admin: 1`，并做每分钟限速（默认 120 次）：

| 状态 | 响应 |
|---|---|
| `403` | `{"error":"admin_loopback_only"}` / `{"error":"admin_forbidden"}`（缺少自定义头） |
| `429` | `{"error":"admin_rate_limited","retryAfter":N}` + `Retry-After` |

> 回环限制不等于“只有当前用户”：本机其他进程同样可以访问。该页面不应被视为管理员身份认证机制。

### 2.1 `GET /api/admin/pairing`

```json
{
  "state": "Active",
  "code": "ABCD-EFGH",
  "expiresAtUnixMs": 1796706892345,
  "remainingMs": 132000,
  "deviceCount": 1,
  "maxDevices": 16
}
```

- `state`：`NotGenerated` / `Active` / `Consumed` / `Expired` / `Revoked`；
- `code` 只在 `Active` 时返回明文（`4-4` 分隔展示），其余状态为 `null`；
- 该接口只允许回环 + `X-LyricCast-Admin: 1`，手机端无法读取。

### 2.2 `POST /api/admin/pairing/regenerate`

重新生成配对码（旧码立即失效），返回结构同 2.1。请求体可为空。

### 2.3 `GET /api/admin/devices`

```json
{
  "devices": [
    {
      "id": "9f3c1a2b4d5e6f70",
      "name": "我的手机",
      "createdAtUnixMs": 1796706712345,
      "lastSeenAtUnixMs": 1796706812345,
      "expiresAtUnixMs": 1799298712345
    }
  ],
  "maxDevices": 16
}
```

- 只返回摘要记录，**不含凭证或摘要本身**；
- 刷新时会顺带清理已过期记录。

### 2.4 `POST /api/admin/devices/revoke`

```http
POST /api/admin/devices/revoke
Content-Type: application/json

{"deviceId":"9f3c1a2b4d5e6f70"}
```

成功返回 `{"ok":true}`，随后：

1. 该设备的凭证在服务端立即失效；
2. 服务端主动关闭该设备的全部 WebSocket 连接；
3. 后续携带该 Cookie 的请求一律 `401`。

失败：`400 {"error":"bad_device_id"}`（不是 16 位 hex）、`404 {"error":"device_not_found"}`。

---

## 3. `GET /api/state`

需要设备凭证或旧令牌。返回当前完整播放快照（不可变 DTO，不会暴露宿主对象、文件路径或宿主配置）。

```json
{
  "ready": true,
  "version": 42,
  "updatedAtUnixMs": 1796706712345,
  "playback": 1,
  "isPlaying": true,
  "positionMs": 53571,
  "positionAtUnixMs": 1796706712345,
  "durationMs": 182987,
  "song": {
    "title": "SUPERPOWER",
    "artist": "VALORANT / KISS OF LIFE / 段宜恩",
    "album": "SUPERPOWER",
    "durationMs": 182987
  },
  "lyrics": {
    "state": 3,
    "songKey": "SUPERPOWER\u001fVALORANT / KISS OF LIFE / 段宜恩\u001f638...",
    "matchesCurrentSong": true,
    "lines": [
      {
        "startMs": 1250,
        "endMs": 4820,
        "primary": "……",
        "secondary": "……",
        "tertiary": null,
        "hasWordByWord": true,
        "primarySyllables": [
          { "startMs": 1250, "endMs": 1560, "text": "S" }
        ]
      }
    ]
  },
  "cover": {
    "id": "e9603a3a2ac0f29b",
    "contentType": "image/jpeg",
    "size": 105152
  }
}
```

### 字段说明

| 字段 | 说明 |
|---|---|
| `ready` | `false` 表示宿主服务尚未解析完成（插件刚启动的极短窗口），此时其余字段为空值 |
| `version` | 快照版本，每次重建 +1 |
| `updatedAtUnixMs` | 快照生成时间（毫秒） |
| `playback` | `0=Idle` `1=Playing` `2=Paused` |
| `isPlaying` | 是否正在播放（`playback` 的布尔等价） |
| `positionMs` | **`positionAtUnixMs` 时刻** 的播放位置 |
| `positionAtUnixMs` | 位置采样时间 |
| `durationMs` | 总时长（无歌曲时为 0） |
| `song` | `null` 表示没有正在播放的歌曲 |
| `lyrics.state` | `0=None`（无歌曲） `1=Loading` `2=NotFound` `3=Ready` |
| `lyrics.songKey` | 歌词所属歌曲的键，用于识别“歌词仍是上一首” |
| `lyrics.matchesCurrentSong` | `false` 表示歌词与当前歌曲不一致（客户端应保留旧歌词但标记 stale） |
| `lyrics.lines` | 歌词行；`secondary`=翻译、`tertiary`=音译，无内容时为 `null` |
| `lyrics.lines[].hasWordByWord` | 宿主是否提供逐字时间 |
| `lyrics.lines[].primarySyllables` | 逐字/逐词时间与文本（不可用时为 `null`） |
| `cover.id` | 封面内容哈希（前 16 位），可用于缓存键；`null` 表示无封面 |
| `cover.contentType` | `image/jpeg` / `image/png` / `image/gif` / `image/webp` |
| `cover.size` | 字节数 |

### 进度插值（客户端必须实现）

宿主 `CurrentPosition` 实测约每 6 秒更新一次，因此：

```
当前进度 ≈ positionMs + (isPlaying ? (Date.now() - positionAtUnixMs) : 0)
```

---

## 4. `GET /api/cover`

需要设备凭证或旧令牌。返回当前封面原始字节。

| 情况 | 响应 |
|---|---|
| 有封面 | `200` + `Content-Type: image/*` + `ETag: "<coverId>"` |
| 无封面 | `404` `{"error":"no_cover"}` |
| 封面超过 4 MB | `413` `{"error":"cover_too_large"}` |
| `If-None-Match` 命中 | `304 Not Modified` |
| 未认证 | `401 {"error":"unauthorized"}` |

```
GET /api/cover
Cookie: lyriccast_device=...
```

> 建议客户端用 `cover.id` 作为缓存键，只在 `id` 变化时重新下载。
> 封面 URL 不再携带令牌；浏览器会自动带上已配对的 Cookie。

---

## 5. `GET /` 与 `GET /index.html`

返回面向手机的歌词页面（静态 HTML，不含数据）。页面流程：

1. 先 `GET /api/state` 探测凭证；
2. 未配对 → 显示配对面板（8 位配对码 + 设备名称）；
3. 配对成功 → 服务端下发设备 Cookie → 连接 `/ws`；
4. 已配对 → 直接连接。

未认证时页面不会显示任何歌词内容。

---

## 6. 其他约定

| 项目 | 行为 |
|---|---|
| 方法限制 | 各接口见上；不支持的方法返回 `405 {"error":"method_not_allowed"}` |
| 未知路径 | `404 {"error":"not_found"}` |
| 缓存 | 状态接口 `Cache-Control: no-store`；封面 `public, max-age=3600` + ETag；管理页 `no-store` |
| CORS | **默认关闭**（不返回 `Access-Control-Allow-Origin`）；需在插件设置中开启。管理接口不返回 CORS 头 |
| 网络范围 | 默认拒绝非私网/回环来源连接（直接断开） |
| 播放控制 | **本阶段不提供**，只读 |

---

## 7. 设备数据文件

| 项目 | 说明 |
|---|---|
| 路径 | `<插件数据目录>/devices/devices.json`（不在 Web 根目录内） |
| 内容 | `id` / `name` / `credentialHash` / `createdAtUnixMs` / `lastSeenAtUnixMs` / `expiresAtUnixMs` |
| 明文 | **不保存**任何设备凭证或配对码 |
| 写入 | 临时文件 + 原子替换（`File.Replace`），避免并发写坏文件 |
| 损坏 | 原文件改名为 `devices.corrupt-<时间戳>.json` 保留，然后以空列表启动；不会静默覆盖 |
| 版本控制 | 不应提交到 Git |
