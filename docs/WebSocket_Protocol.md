# LyricCast WebSocket 协议

- 端点：`ws://<host>:41234/ws`
- 子协议：可选 `lyriccast`（服务端会在客户端提供时回显）
- 编码：UTF-8 文本帧，JSON
- 只读：服务端不接受客户端上行数据（为将来的播放控制预留）

---

## 1. 连接与认证

```js
// 推荐：先配对换取 HttpOnly 设备 Cookie，再连接（URL 中不出现任何令牌）
const ws = new WebSocket(`ws://${location.host}/ws`);
```

- 认证方式与 HTTP 相同，见 [`HTTP_API.md`](./HTTP_API.md#1-认证)：
  - 首选 `Cookie: lyriccast_device=...`（配对成功后自动下发）；
  - 过渡期仍接受 `Cookie: lyriccast_token=...` 或 `Authorization: Bearer <旧令牌>`；
  - **不接受 `?token=` 查询参数**；
- 握手阶段校验凭证；凭证缺失或无效直接返回 `401`，不会升级为 WebSocket；
- 设备凭证在握手时校验有效期与是否已撤销；撤销设备时服务端会**主动关闭**该设备的全部连接，重连会被拒绝；
- 浏览器额外校验：`Origin` 必须与 `Host` 同源，否则 `403`；`Host` 必须是本机私网 IP / localhost / 机器名，否则 `400`（防 DNS rebinding）；
- 客户端数超过上限（默认 8）：返回 `503 {"error":"too_many_clients"}`。

> 旧令牌连接无法按设备撤销（`DeviceId` 为空），只能通过清空 `AccessToken` 或停止服务来断开。过渡期结束后应移除该入口。

---

## 2. 消息封装

所有服务端消息统一为：

```json
{
  "type": "hello",
  "seq": 12,
  "at": 1796706712345,
  "data": { }
}
```

| 字段 | 说明 |
|---|---|
| `type` | 消息类型 |
| `seq` | 服务端自增序号（同一进程内单调递增） |
| `at` | 服务端发送时间（毫秒） |
| `data` | 负载，结构见下 |

---

## 3. 消息类型

### 3.1 `hello`（连接后第一帧）

`data` = 完整快照，结构同 [`GET /api/state`](./HTTP_API.md#3-get-apistate)。

客户端应以 `hello` 完成首屏渲染，不要依赖后续消息补齐状态。

### 3.2 `state`（快照重建）

插件（重新）订阅宿主服务后推送一次完整快照，`data` 结构同 `hello`。
用于“插件被重新启用但客户端仍在线”等场景。

### 3.3 `playback`（歌曲 / 播放状态 / 时长变化）

```json
{
  "song": { "title": "SUPERPOWER", "artist": "…", "album": "…", "durationMs": 182987 },
  "playback": 1,
  "isPlaying": true,
  "positionMs": 53571,
  "positionAtUnixMs": 1796706712345,
  "durationMs": 182987
}
```

`song` 为 `null` 表示当前没有歌曲。

### 3.4 `lyrics`（歌词变化）

`data` = `lyrics` 对象（`state` / `songKey` / `matchesCurrentSong` / `lines`）。

只在歌词数据变化时推送（切歌加载中、加载失败、解析完成）。

### 3.5 `cover`（封面变化）

```json
{
  "id": "e9603a3a2ac0f29b",
  "contentType": "image/jpeg",
  "size": 105152,
  "hasCover": true,
  "url": "/api/cover?v=e9603a3a2ac0f29b"
}
```

`url` 不携带任何令牌；客户端直接请求即可，浏览器会自动带上已配对的设备 Cookie。
`id` 为 `null` 表示封面被清空。

### 3.6 `position`（进度心跳）

```json
{
  "positionMs": 60123,
  "atUnixMs": 1796706712345,
  "isPlaying": true,
  "durationMs": 182987
}
```

- 播放中：**每秒** 1 条；
- 暂停：每 5 秒 1 条；
- `positionMs` 是 `atUnixMs` 时刻已插值过的位置（服务端基于最后一次宿主采样 + 本地时钟计算）。

客户端直接使用即可，无需再叠加延迟：

```js
const now = data.isPlaying
  ? data.positionMs + (Date.now() - data.atUnixMs)
  : data.positionMs;
```

### 3.7 `stress`（仅测试工具使用）

真实插件不会发送；由 `Tools/LanServerProbe` 用于慢客户端压力验证。

---

## 4. 限流与容错

| 项目 | 策略 |
|---|---|
| 每客户端发送队列 | 32 条；队列满即判定为慢客户端并断开（不影响其他客户端） |
| 单条消息上限 | 1 MB（超出则跳过该次广播并记录日志） |
| 客户端上行 | 只读取用于探测关闭；单条 >1 KB 视为异常并断开；非法帧（保留 opcode / RSV）由底层实现直接断开 |
| 客户端上限 | 默认 8（插件设置可调，范围 1–32） |
| 握手校验 | 无凭证 `401`、跨站 Origin `403`、Host 非法 `400`、非 WebSocket Upgrade `400`、缺 `Sec-WebSocket-Key` `400` |
| 设备撤销 | 先让凭证失效，再关闭该设备全部连接，随后新连接一律 `401` |
| 插件停止 | 向所有客户端发送 `Close(1000)`，等待最多 600 ms 后强制释放 |
| 断线 | 客户端应自行重连（建议指数退避）；重连时重新校验凭证，成功后重新收到 `hello` |

---

## 5. 最小客户端示例

```js
const ws = new WebSocket(`ws://${host}/ws`); // 依赖已配对的设备 Cookie
let basePos = 0, baseAt = 0, playing = false;

ws.onmessage = (ev) => {
  const { type, data } = JSON.parse(ev.data);
  switch (type) {
    case 'hello':
    case 'state':
      renderFull(data);
      basePos = data.positionMs; baseAt = data.positionAtUnixMs; playing = data.isPlaying;
      break;
    case 'playback':
      renderSong(data);
      basePos = data.positionMs; baseAt = data.positionAtUnixMs; playing = data.isPlaying;
      break;
    case 'lyrics':
      renderLyrics(data);
      break;
    case 'position':
      basePos = data.positionMs; baseAt = data.atUnixMs; playing = data.isPlaying;
      break;
    case 'cover':
      updateCover(data.id);
      break;
  }
};

ws.onclose = async (ev) => {
  // 401 时不会触发 onopen；先探测凭证是否仍然有效，再决定“重新配对”还是“重连”
  const r = await fetch('/api/state', { cache: 'no-store' });
  if (r.status === 401) showPairingPanel();
  else setTimeout(connect, 2000);
};
```
