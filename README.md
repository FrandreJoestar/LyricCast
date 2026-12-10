# LyricCast

BetterLyrics 插件：把电脑上正在播放的歌词实时投到手机 / 平板的浏览器里（局域网 HTTP + WebSocket，设备配对认证）。

## 目录结构

```
LyricCast.Plugin/    BetterLyrics 插件本体（宿主事件订阅、快照、设置页）
LyricCast.Server/    HTTP + WebSocket 服务（含内嵌页面 wwwroot/index.html、admin.html）
Tools/               测试与诊断工具（见下）
docs/                文档
  HTTP_API.md              HTTP 接口
  WebSocket_Protocol.md    WebSocket 协议
  handoff.md               交接说明（现状 / 构建部署 / 未完成项 / 已知坑）
  Fix.md                   播放时钟与歌词回弹的任务说明
  searchGuide.md           早期检索记录
  reports/                 阶段报告（调查 / 验证 / 缺陷修复）
  steps/                   各阶段任务书（Step2 … Step9.2）
```

> 文档中出现的 `Tools/...`、`LyricCast.Server/...` 等路径均相对**仓库根目录**。

## 工具

| 目录 | 用途 |
|---|---|
| `Tools/ClientProbe` | 多 WebSocket 客户端 + HTTP 轮询，支持 `--pair` / `--churn` |
| `Tools/PairingProbe` | 配对码、设备凭证、管理接口安全矩阵 |
| `Tools/LanServerProbe` | 局域网 / 安全 / 协议回归 |
| `Tools/MediaSessionProbe` | 用真实 MediaPlayer 造 SMTC 会话（含 seek 时间线） |
| `Tools/PlaybackClockDiagnostics` | 播放时钟与歌词对齐诊断（WS 抓包、时钟回放、CDP 采样、真机 CSV 分析） |
| `Tools/Step5Artifacts` | 生命周期 / 配对 / 截图脚本 |
| `Tools/env-probe` | 本机 .NET / Visual Studio 环境检查脚本（本地使用，不进仓库） |

## 构建与部署

见 [`docs/handoff.md`](docs/handoff.md) 的「构建 / 部署 / 重启」一节。

## 当前状态

见 [`docs/handoff.md`](docs/handoff.md)。
