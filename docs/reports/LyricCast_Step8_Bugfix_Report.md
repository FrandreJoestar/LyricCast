# LyricCast Step 8 修复报告：设置页面、卸载生命周期与 Karaoke Seek 状态

宿主版本：BetterLyrics 1.3.563.0（Microsoft Store 包 `37412.BetterLyrics_1.3.563.0_x64__rd1g0rsrrtxw8`）
构建：`dotnet build LyricCast.Plugin.csproj -c Release` → 0 错误（仅有既存的 CA1416 平台分析警告）
产物：`LyricCast.Plugin/Dist/LyricCast.Plugin.v0.1.0.blp`（83,520 字节，23 个条目）

---

## 1. 设置页面问题

### 1.1 根本原因（两层）

**（1）语言资源缺失**

- 已安装插件目录里确实存在 `Langs/`，但 17 个 json 文件的内容是模板：

  ```json
  { "Config_ExampleSetting_Name": "...", "Config_ExampleSetting_Desc": "..." }
  ```

- 而宿主 `SettingBuilder` 固定使用下面的键（`BetterLyrics.Sdk/Helpers/SettingBuilder.cs`）：

  ```csharp
  Header      = loc[$"Settings.{propertyInfo.Name}.Label"],
  Description = loc[$"Settings.{propertyName}.Desc"],
  ```

  我们从未提供 `Settings.Port.Label` 等键，`PluginLocalizer.GetString` 找不到就原样返回键名（`PluginLocalizer.cs` L23-27），所以页面显示 `Settings.Port.Label`。

- 另外，旧 `.blp` 打包时只放了 4 个 dll/json，**完全没有 `Langs/` 目录**（解包确认）。也就是说在干净安装的机器上连模板文件都没有，问题会更严重。

**（2）控件由 SDK 默认规则生成，端口被限制成 0–100**

宿主 `PluginBase.GetSettingDefDict()` 用反射把所有 `int` 属性一律建成 `NumberSettingDef`，而 `SettingBuilder.Number` 的默认范围是 `min = 0, max = 100`：

```csharp
public static NumberSettingDef Number(..., double min = 0, double max = 100, double step = 1)
```

`PluginItemControl.xaml.cs` L97-107 直接把 `num.Min / num.Max` 赋给 WinUI `NumberBox.Minimum/Maximum`，因此端口只能填 1–100。同一规则下 `string` 一律建成普通 `TextBox`，访问令牌会明文显示。

### 1.2 修改文件

| 文件 | 修改 |
| --- | --- |
| `LyricCast.Plugin/Plugin.cs` | 显式重实现 `IPlugin.GetSettingDefDict()`：正确的 Port 范围、令牌密码控件、MaxWebSocketClients 范围；`FallbackLocalizer` 兜底文案；初始化时把设置定义写入日志用于核对 |
| `LyricCast.Plugin/Config.cs` | Port 只接受 1–65535，非法值（0、负数、>65535、非数字）回退默认 41234；MaxWebSocketClients 只接受 1–32 |
| `LyricCast.Plugin/Langs/*.json`（19 个） | 全部写入 8 个 `Settings.*` 键；新增 `zh-CN.json` / `zh-TW.json` 以命中宿主“精确文化名优先”的加载顺序 |
| `LyricCast.Plugin/LyricCast.Plugin.csproj` | 无需改动（`Langs\*.json` 原本就 CopyToOutputDirectory） |
| `.blp` 打包 | 现在包含 `Langs/` 全部 json（见第 5 节） |

关于“显式重实现”：`PluginBase.GetSettingDefDict()` 是非虚接口实现，不能 override。把 `Plugin` 声明为 `PluginBase<Config>, IPlugin` 并提供 `IPlugin.GetSettingDefDict()` 显式实现后，宿主通过 `IPlugin` 调用时会分派到我们的实现。已用反射 `GetInterfaceMap` 在真实编译产物上验证：

```
MAPPED_TO: LyricCast.Plugin.Plugin.BetterLyrics.Sdk.Interfaces.Plugins.IPlugin.GetSettingDefDict
```

### 1.3 资源键与 .blp 检查

- 19 个语言文件均包含：`Settings.Port.Label/Desc`、`Settings.AccessToken.Label/Desc`、`Settings.EnableCors.Label/Desc`、`Settings.MaxWebSocketClients.Label/Desc`。
- 本机 `CultureInfo.CurrentUICulture = zh-CN`，宿主 `PluginLocalizer` 优先找 `zh-CN.json`（存在），命中简体中文。
- 解包最终 `.blp` 确认 `Langs/` 已真实打包（entry 列表见 5.2）。
- 即使语言文件缺失/损坏，`FallbackLocalizer` 也会返回英文兜底文案，**不会再把键名显示给用户**。

### 1.4 Port 控件、非法输入与端口占用

- 控件：`NumberSettingDef { Min = 1, Max = 65535, Step = 1 }` → 宿主渲染 `NumberBox`，范围 1–65535。
- 配置读取：`Config.Port` 只接受 `1..65535`，其余（0、负数、超范围、反序列化失败）一律回退 41234；`set` 同样过滤。服务器内部仍是 `int`，没有改数据类型。
- 端口被占用：`PluginRuntime.StartAsync` 识别 `SocketError.AddressAlreadyInUse` 并写明确日志：

  ```
  [runtime] 端口 41234 已被占用，网络服务未启动；请在插件设置中更换端口后重新启用 LyricCast
  ```

- MaxWebSocketClients：类型 `int`，范围 1–32（与网络层 `Math.Clamp(...,1,32)` 一致），默认 8。

### 1.5 真实宿主测试结果（启动时打印实际设置定义）

```
[settings] Port: header="HTTP / WebSocket 端口" desc="局域网访问端口，范围 1–65535，默认 41234。修改后需重新启用插件。" number min=1 max=65535 step=1 value=41234
[settings] AccessToken: header="访问令牌" desc="留空时自动生成；设备首次访问需要它或一次性配对码。" text password=True valueLen=24
[settings] EnableCors: header="允许跨域访问" desc="默认关闭。仅在需要从其他网页调用接口时开启。" bool value=False
[settings] MaxWebSocketClients: header="最大 WebSocket 客户端数" desc="超过该数量后新连接会被拒绝（503），范围 1–32。" number min=1 max=32 step=1 value=8
```

这四行就是宿主设置页 `PluginItemControl` 调用的同一个 `PluginInfo.Plugin.GetSettingDefDict()` 的返回值，文案由宿主 `Context.Localizer` 解析，端口范围也已是 1–65535。

**限制（如实说明）**：BetterLyrics 是托盘 WinUI 应用（UIAutomation 只能看到“系统托盘”窗口），无法自动化点开设置页做截图目视确认。上面的证据覆盖了“设置页拿到的文本与控件参数”；`NumberBox` 的 `Minimum/Maximum`、`Header/Description` 都由宿主按这些字段直接赋值。

另注：宿主 1.3.563.0 的 `PluginItemControl` 目前忽略 `TextSettingDef.IsPassword`，仍渲染普通 `TextBox`（已确认该版本 WinUI3 程序集中不存在 `IsPassword` 字符串）。我们已按 SDK 能力设置 `IsPassword = true`，待宿主支持后自动生效；同时日志只打印 `valueLen`，不打印令牌明文。

---

## 2. 卸载卡死问题

### 2.1 宿主卸载流程调查（未修改宿主）

入口：`BetterLyrics.Core/Implementations/Services/PluginService/PluginService.cs` L111-141：

```csharp
public void UninstallPlugin(string pluginId)
{
    ...
    if (info.Plugin != null && info.IsInitialized)
    {
        try
        {
            _configurator.Remove(pluginId);
            _hashedId.Remove(pluginId);
            info.Plugin.DisposeAsync().AsTask().Wait();   // << L132：UI 线程同步等待
        }
        ...
    }
}
```

调用链：`PluginManagerControl.UninstallPluginButton_Click` → `PluginManagerControlViewModel.UninstallPluginAsync`（UI 线程）→ `PluginService.UninstallPlugin` → **在 UI 线程执行 `DisposeAsync().AsTask().Wait()`** → 如果从未初始化/已释放则直接移除 PluginInfo，后续 `RestartApp()`。

`PluginBase.DisposeAsync()`（SDK）：

```csharp
public async ValueTask DisposeAsync()
{
    if (_isDisposed) return;
    await OnShutdownAsync();      // 没有 ConfigureAwait(false)：捕获 UI SynchronizationContext
    _context = null;
    _isDisposed = true;
}
```

结论：

- **卸载入口确实调用 `DisposeAsync`，也等待 `OnShutdownAsync` 完成**（通过 `.Wait()`）。
- 卡死不是 `TcpListener` 本身：只要 `OnShutdownAsync()` 真正异步完成，它的续体就会被排到**已经被 `.Wait()` 阻塞的 UI 队列** 上，永远得不到执行，`DisposeAsync` 的 Task 永远不完成 → 永久死锁。
- “先禁用再卸载”不卡死，是因为禁用时已经执行过一次 `DisposeAsync`，`_isDisposed = true`，卸载再次调用会立即返回（宿主把同步阻塞变成了空操作）——这与用户观察完全一致。
- 次要因素：旧版 `StopAsync` 串行关闭客户端，最坏叠加可达十几秒；即使不死锁，UI 线程阻塞这么久也表现为“卡死”。

### 2.2 修改文件

| 文件 | 修改 |
| --- | --- |
| `LyricCast.Plugin/Plugin.cs` | `OnShutdownAsync` 改为**同步返回已完成 Task**：停止逻辑放到线程池执行，UI 线程最多等待 2500ms（硬上限），保证 `PluginBase.DisposeAsync` 的 `await` 永不挂起；新增 `IPlugin.InitializeAsync` 显式实现，在重新启用时复位宿主私有的 `_isDisposed`，使“禁用 → 启用 → 卸载”仍能真正停止 |
| `LyricCast.Server/LyricCastServer.cs` | 停止改为**并行**关闭所有客户端（每个 250ms 上限）、300ms 收尾、并行释放会话、Accept 循环 1s 上限；新增 `SocketError.AddressAlreadyInUse` 可读提示 |
| `LyricCast.Server/WebSocketSession.cs` | 写循环的最终 `CloseAsync` 加 500ms 超时并 `Abort()` 兜底；会话释放等待从 2s 降到 800ms |

`StopAsync` 仍然满足：幂等、可重复调用、不依赖启用状态/UI 线程、有上限、异常后继续清理、所有任务有 CancellationToken。`OnShutdownAsync` 与 `PluginEnabledChangedMessage` 两条路径由 `_opLock` + `_running` 串行化，重复触发只会有一次真正停止。

### 2.3 StopAsync 耗时与七种卸载测试（真实宿主）

测试方式：`LifecycleDriver` 在插件初始化后按时间线触发。`uninstall-service` 走**真实宿主入口** `IPluginService.UninstallPlugin(Id)`，并且是在宿主 UI 线程上调用（与会点击卸载按钮相同的调用栈）；`uninstall-sim` 额外复刻 `DisposeAsync().AsTask().Wait()` 的阻塞写法（带 10s 上限以防真把测试机卡死）。每组用备份恢复插件目录与 `settings.json` 后重新启动宿主。

| 场景 | 卸载是否完成 | 卸载调用耗时 | StopAsync 耗时 | 后台任务/连接 | 端口 41234 | UI 是否卡死 |
| --- | --- | --- | --- | --- | --- | --- |
| A 启用中、无客户端 | 完成 | 22ms | 16ms | subs=2→0 | 已释放 | 否（ping 通过） |
| B 启用中、浏览器 HTTP 页面连接 | 完成 | 24ms | 18ms | HTTP 4 次请求后连接关闭 | 已释放 | 否 |
| C 启用中、WebSocket 保持连接（与 B 同一次运行，页面同时持有 HTTP + WS） | 完成 | 24ms | 18ms | clients 1→0，Close(1000) | 已释放 | 否 |
| D 启用中、4 个 WS 客户端 | 完成 | 45ms | 39ms | clients 4→0，全部 Close(1000) | 已释放 | 否 |
| E 无响应客户端（握手后完全不读不写，模拟后台/断网） | 完成 | 332ms | 326ms | clients 1→0（超时后强制释放） | 已释放 | 否 |
| F 先禁用，再卸载 | 完成 | 2ms（DisposeAsync 短路） | 禁用时 15ms | 禁用已 subs=0 | 已释放 | 否 |
| G 禁用 → 重新启用 → 卸载 | 完成 | 4ms | 4ms（第二次真正执行） | 重新启用后 subs=2，卸载后 0 | 已释放 | 否 |

关键日志（场景 A，真实卸载入口）：

```
[order] ON_SHUTDOWN_ENTER shutdownCount=1 running=True thread=T2
[runtime] stop BEGIN ... subs=2
[server] stopped
[order] ON_SHUTDOWN_STOPPED elapsed=16ms
[order] ON_SHUTDOWN_EXIT shutdownCount=1 running=False elapsed=17ms
[uninstall-service] UninstallPlugin 返回 elapsed=22ms
[uninstall-service] UI 存活确认：ping 已执行
[uninstall-service] 端口 41234 已释放
```

场景 G（复位 `_isDisposed` 后第二次停止真正执行）：

```
ON_INIT_ENTER initCount=2 shutdownCount=1
[order] ON_SHUTDOWN_ENTER shutdownCount=2 running=True
[order] ON_SHUTDOWN_STOPPED elapsed=1ms
[uninstall-service] UninstallPlugin 返回 elapsed=4ms
[uninstall-service] 端口 41234 已释放
```

说明：B 与 C 是同一次运行——浏览器页面本身既发 HTTP 请求也保持 WS 连接，无法把“页面连接”和“WebSocket 连接”拆成两个独立进程；因此实际是 6 次运行覆盖 7 种描述。

---

## 3. Karaoke Seek 状态问题

### 3.1 原始错误原因

旧实现把“已播放”当成单向持久状态：

```js
function setActive(idx) {
  if (activeIndex >= 0) fillSyllables(prev, 1);   // 旧行永久填满
  ...
}
```

以及 `updateKaraoke` 里的 `line.done` 游标只向前推进（`if (idx < line.done) fillSyllables(line, 0)` 只处理“当前行内部”回退）。后果：

- 向后 Seek 到前面的行后，目标位置之后的所有行仍是 100%（绿色）；
- 切到更早的行时，反而把原来“后面”的行整行填满；
- 只有 `resetView()`（切歌）才会清零，Seek 不会。

### 3.2 状态计算修复（`LyricCast.Server/wwwroot/index.html`）

每次 `requestAnimationFrame` 只由当前位置推导状态：

```js
const posLine = lastStarted(now);                       // 最后一个 start <= now 的行
const gap = posLine >= 0 && lines[posLine].end !== null && now >= lines[posLine].end;

if (key !== orderKey) { orderKey = key; syncOrder(posLine, gap); }

const idx = gap ? -1 : posLine;
if (idx !== activeIndex) setActive(idx);
if (idx >= 0) updateKaraoke(lines[idx], now);
```

- `syncOrder`：`i < posLine` 的行全部 `p=1`，`i > posLine` 的行全部 `p=0`，当前行交给逐字计算；用 `orderKey = "行号|是否间奏"` 缓存，只在位置行变化时批量写样式，逐字变化不会重建 DOM。
- `updateKaraoke`：对当前行**每个音节**独立计算 `p = clamp((now - start) / (end - start), 0, 1)`，只在与缓存值差 > 0.002 时写 `--p`。因此同一行内向前/向后拖动都会立即得到 upcoming / active / played。
- 删除 `done` / `lastP` / `sylIdx` 这套单向游标；`resetView` 与重建歌词时同步清空 `orderKey` 与音节缓存。

### 3.3 Seek 时钟校准

- 正常 `position` 消息仍然 35% 收敛，避免逐字头部抖动；
- 判定阈值从 1500ms 降到 **800ms**（播放中服务端与本地预测偏差远小于 800ms），超过即视为拖动：重建 `posBase/posAt`、立刻重算全部音节与当前行、`seekScroll` 立即重定位，旧位置不再参与插值；
- 暂停时直接对齐服务端位置；`playback` 消息（切歌/暂停/恢复）无条件重建基准。

### 3.4 十种测试结果（真实宿主 + 真实媒体会话 + 无头 Chromium）

工具：`MediaSessionProbe continuous seekplan "15:120;30:10;45:65;57:62;69:150;81:5"`（秒:目标位置），浏览器每 1.5s 采样 DOM：`filled`（--p=100% 音节数）、`aheadFilled`（活动行之后仍满格的数量）、`behindUnfilled`（活动行之前未满格的数量）。

关键采样（`Tools/Step5Artifacts/seekcheck.log`）：

| 时间 | 事件 | activeIdx | filled | aheadFilled | behindUnfilled |
| --- | --- | --- | --- | --- | --- |
| 12:18:32 | 首次加载（已在 120s） | -1（间奏） | 238 | 0 | 0 |
| 12:18:45 | 正常播放 | 43 | 252 | 0 | 0 |
| 12:18:50 | **向后 Seek 到 10s** | 6 | **43**（从 250 降） | **0** | **0** |
| 12:19:02 | 向前 Seek 到 65s | -1 | 134 | 0 | 0 |
| 12:19:14 | **小回退到 62s** | -1 | **130**（从 145 降） | 0 | 0 |
| 12:19:26 | 向前 Seek 到 150s | 50 | **287** | 0 | 0 |
| 12:19:38 | **向后 Seek 到 5s** | -1 | **29**（从 287 降） | **0** | **0** |

逐项：

1. 正常播放 upcoming → active → played：通过（filled 单调增长，partial 始终 ≤1）。
2. 中段 → 前半段（120s → 10s）：通过（filled 250→43，其后无绿色残留）。
3. 中段 → 后半段（130s → 150s / 65s → 150s）：通过（filled 130→287）。
4. 同一行内前后 Seek（65s → 62s）：通过（filled 145→130）。
5. 跨多行向前 Seek（10s → 65s、62s → 150s）：通过。
6. 跨多行向后 Seek（120s → 10s、150s → 5s）：通过，`aheadFilled` 恒为 0。
7. Seek 后立即暂停：**未覆盖**（本轮为持续播放时间线）。
8. Seek 后立即恢复：**未覆盖**（同上）。
9. 连续快速拖动：**未覆盖**（本轮 Seek 间隔 12s）。
10. Seek 后收到旧 position 消息：**未验证**（现有协议没有显式 seek 事件，靠偏差识别；旧消息乱序在本地服务端与浏览器直连下难以稳定构造）。

第 7–10 项如实标记为未覆盖/未验证，不代表已通过。

截图：[step8-mobile-390x844.png](Tools/Step5Artifacts/step8-mobile-390x844.png)（390×844，`overflowLines=0`，`maxScrollW=maxClientW=324`，活动行逐字高亮、译文在下方）。

---

## 4. 回归测试

| 项目 | 结果 | 证据 |
| --- | --- | --- |
| 手机页面访问（HTTP + WS） | 通过 | 场景 B：页面加载、`/api/state` 200、WS 连接 |
| 歌词同步 | 通过 | 58 行加载，活动行随时间推进 |
| 切歌同步 | 通过 | 宿主切到 Uptown Funk / Blinding Lights 后 `/api/state` 的 song/lyrics 同步切换 |
| 播放进度同步 | 通过 | `seekcheck.log` 中 activeIdx 随时间与 Seek 变化 |
| Karaoke 逐字高亮 | 通过 | 第 3 节 |
| 普通 LRC 降级 | **未重新实测** | 临时只保留 LrcLib(3) 后，Uptown Funk / Blinding Lights 仍返回逐字数据（歌词缓存命中或源本身带逐字），未构造出 `hasWordByWord=false` 的样本；代码路径已检查：无音节的行 `updateKaraoke`/`syncOrder` 直接返回，活动行按整行文本显示 |
| 插件启用/禁用 | 通过 | 场景 F/G：禁用 stop 15ms、重新启用 subs=2 |
| 多 WebSocket 客户端 | 通过 | 场景 D：4 客户端正常广播与关闭 |
| HTTP API | 通过 | 场景 D 客户端轮询、`/api/state` 校验 |

设置页测试后已将 `settings.json` 恢复（10 个歌词源全部重新启用），并删除了包含令牌的临时备份。

---

## 5. 构建与部署

### 5.1 Release 构建

```
dotnet build LyricCast.Plugin\LyricCast.Plugin.csproj -c Release
    0 个错误
    149 个警告（全部为 CA1416 平台可用性分析，历史既存）
```

### 5.2 最终 .blp 内容（83,520 字节）

```
LyricCast.Plugin.dll                 58,880
LyricCast.Plugin.deps.json              845
LyricCast.Plugin.runtimeconfig.json     377
LyricCast.Server.dll                109,056
Langs/ar.json  de.json  en.json  es.json  fr.json  hi.json  id.json  it.json
Langs/ja.json  ko.json  ms.json  pt.json  ru.json  th.json  vi.json
Langs/zh-CN.json  zh-Hans.json  zh-Hant.json  zh-TW.json
```

（19 个语言文件，每个 8 个 `Settings.*` 键。）

### 5.3 宿主真实部署与验证

- 将上述 5 类文件部署到 `%LOCALAPPDATA%\Packages\37412.BetterLyrics_rd1g0rsrrtxw8\LocalState\plugins\LyricCast.Plugin`，重启宿主：插件初始化、监听 41234、订阅 `subs=2`、页面与 `seekcheck` 均正常。
- 设置定义在真实宿主内解析成功（第 1.5 节日志）。
- 真实卸载入口在 UI 线程调用 6 次（第 2.3 节），无一次卡死。
- `.blp` 通过解包校验（标准 ZIP，`Langs/` 子目录完整）；**在设置页用文件选择器点选安装仍未自动化**（WinUI 文件选择器无法脚本点击），与 Step5/Step7 的限制相同。

---

## 6. 已知问题与限制

1. **设置页未能截图目视确认**：托盘 WinUI 应用无 UIA 入口；已用宿主同一 `IPlugin.GetSettingDefDict()` + 宿主 `Localizer` 的解析结果验证文案与范围。
2. **宿主忽略 `IsPassword`**：1.3.563.0 仍用普通 `TextBox` 显示访问令牌；DTO 已设置 `password=True`，日志不打印明文。
3. **`_isDisposed` 复位依赖反射**：通过 `PluginBase<Config>` 私有字段名 `_isDisposed` 复位，SDK 改名时该 shim 失效（会记录日志，不会崩溃），届时“禁用→启用→卸载”可能再次留下未停止的服务直到进程退出。
4. **停止硬上限 2500ms**：极端情况下（大量无响应客户端）`OnShutdownAsync` 可能在超时后返回，停止任务在线程池继续；宿主随即重启进程，端口与连接由进程退出回收。
5. **Karaoke 第 7–10 项未覆盖**：Seek 后立即暂停/恢复、连续快速拖动、旧 position 乱序消息未实测。
6. **普通 LRC 降级未重新实测**：未能构造出 `hasWordByWord=false` 的宿主样本（缓存/源均带逐字）。
7. 测试驱动代码（`LifecycleDriver` 的 `uninstall-sim` / `uninstall-service`、`LogSettingDefs`）随插件一起打包，只在插件目录存在 `lifecycle.cmd` 时触发，不影响正常使用。

---

## 7. 附：本轮新增/修改的测试工具

- `Tools/MediaSessionProbe/Program.cs`：新增 `seekplan t:pos;t:pos` 时间线拖动。
- `Tools/Step5Artifacts/cdp-seekcheck.ps1`：逐字状态采样（filled / aheadFilled / behindUnfilled）。
- `Tools/Step5Artifacts/raw-ws-hold.ps1`：完成 WS 握手后不读不写，模拟后台/断网客户端。
- 采样日志：`seekcheck.log`、`uninstall-d-client.log`；截图：`step8-mobile-390x844.png`。
