# LyricCast 插件生命周期与运行态管理验证报告

> 范围：任务 1（禁用事件调查）、任务 2（PluginRuntime）、任务 3（3 轮真实启停）、任务 4（懒加载线程）、任务 5（程序集/打包/安装）。
> 本阶段按约束**未实现** HTTP / WebSocket / 网页端，也未修改宿主源码与正式 LyricCast 插件。
>
> 结论标注约定：
> **[源码]** = 有宿主源码行号支撑；**[实测]** = 真实 BetterLyrics 1.3.551.0 进程内测得；**[推断]** = 由源码+CLR 规则推导；**[未验证]** = 明确尚未测试。

---

## 1. 摘要

| 问题 | 结论 |
|---|---|
| 插件能否自行监听启用/禁用？ | **能**。`PluginEnabledChangedMessage` 是 public，`WeakReferenceMessenger.Default` 可用。但**不能依赖它的时序**做清理。 |
| 禁用通知与 `DisposeAsync` 的先后？ | **[实测]** 第一次禁用：`OnShutdownAsync`（含完整停止流程）**先全部执行完**，8–10 ms 后插件才收到 `PluginEnabledChangedMessage`。第二/三次禁用：根本不会调用 `OnShutdownAsync`，只会收到消息。 |
| 能否依赖 `OnShutdownAsync`？ | **不能**。宿主只在第一次禁用时调用（`PluginBase._isDisposed` 未复位），第 2 次起完全不调用。 |
| 兜底方案是否有效？ | **有效**。用消息监听触发 `PluginRuntime.StopAsync()`，3 轮禁用全部在 1–2 ms 内完成解绑、计时器释放、后台任务退出。 |
| 3 轮启停是否干净？ | **干净**。每轮禁用后：订阅 2→0、计时器 false、pumpTask 退出、`strayEvents=0`、6 秒窗口内宿主事件增量 0。 |
| 懒加载线程是否安全？ | **安全**。后台线程直接首次解析 `GsmtcService` 成功（96.2 ms），宿主无异常；调度到 UI 线程同样可行（但会等 UI 队列）。 |
| `.blp` 安装流程是否可用？ | **可用**。[实测] `InstallPlugin(.blp)` → `plugins-pending` → 重启 → `Applied plugin update/install` → 插件正常初始化。 |

**可以进入正式网络服务开发**，但必须遵守 §9 的三条硬约束。

---

## 2. 测试环境

| 项目 | 值 |
|---|---|
| 宿主 | BetterLyrics **1.3.551.0**（MSIX，`37412.BetterLyrics_rd1g0rsrrtxw8`） |
| `BetterLyrics.Core.dll` | 1.0.0.0，`C:\Program Files\WindowsApps\37412.BetterLyrics_1.3.551.0_x64__rd1g0rsrrtxw8\BetterLyrics.WinUI3\BetterLyrics.Core.dll` |
| `BetterLyrics.Sdk.dll` | 1.0.3.0（同上目录） |
| `CommunityToolkit.Mvvm.dll` | 8.4.0.0（同上目录） |
| 运行环境 | Windows 10.0.26300 / .NET 10.0.10 / x64 |
| 测试插件 | `LyricCast.HostProbe` v0.2.0（TFM `net10.0`） |
| 真实播放源 | 测试期间用户正在用 **网易云音乐（cloudmusic.exe）** 播放 `SUPERPOWER`（58 行歌词、封面 105152 字节），另用 `MediaSessionProbe.exe` 构造可控会话 |
| 数据目录 | `%LOCALAPPDATA%\Packages\37412.BetterLyrics_rd1g0rsrrtxw8\LocalState` |

---

## 3. 任务 1：禁用事件链路调查

### 3.1 源码确认

| 环节 | 位置 | 关键事实 |
|---|---|---|
| 属性变更 | `PluginInfo.cs:32-35` | `partial void OnIsEnabledChanged(bool value) => WeakReferenceMessenger.Default.Send(new PluginEnabledChangedMessage(this, value));` |
| 消息类型 | `Messages\AppSettings\PluginEnabledChangedMessage.cs:5-9` | `public sealed class`，携带 `PluginInfo` 与 `IsEnabled`；**不是** `ValueChangedMessage<T>` |
| 宿主接收 | `PluginService.cs:193-196` | `Receive(PluginEnabledChangedMessage) { _ = TogglePluginAsync(message.PluginInfo.Id); }`（fire-and-forget） |
| 启停实现 | `PluginService.cs:143-170` | 禁用分支：`await info.Plugin.DisposeAsync();` 然后 `IsInitialized = false` |
| 释放 | `PluginBase.cs:106-115` | `if (_isDisposed) return; await OnShutdownAsync(); ... _isDisposed = true;` |
| 重新初始化 | `PluginBase.cs:99-104` | `InitializeAsync` **不复位** `_isDisposed` |

由此可得两条源码级结论：

1. 插件**可以**注册 `PluginEnabledChangedMessage`（public + 同一 `WeakReferenceMessenger.Default`）；
2. `PluginService` 在容器构造时（`PluginService.cs:29`）注册为接收者，早于插件注册，因此按分发顺序宿主先处理。

### 3.2 实测时序（Run G2，第一次禁用）

```
12:41:51.929 [T005] [driver] >>> disable
12:41:51.930 [T005] [driver] IsEnabled -> False（已在宿主 UI 线程提交）
12:41:51.934 [T002] [order] ON_SHUTDOWN_ENTER shutdownCount=1 runtimeRunning=True      ← DisposeAsync 开始
12:41:51.938 [T002] [runtime] stop BEGIN reason=OnShutdownAsync subscriptions=2
12:41:51.940 [T005] [runtime] stop END        subscriptions=0 timer=False pumpTask=False pumpExited=True
12:41:51.942 [T005] [order] ON_SHUTDOWN_EXIT  shutdownCount=1 runtimeRunning=False
12:41:51.944 [T002] [order] MSG PluginEnabledChangedMessage IsEnabled=False runtimeRunning=False
12:41:51.944 [T002] [runtime] stop ignored（已停止）
```

**[实测] 顺序：`OnShutdownAsync`（完整执行）→ `PluginEnabledChangedMessage`。**
原因（[源码]+[实测]）：`PluginService.Receive` 先被调用，`TogglePluginAsync` 在第一个真正异步点之前同步执行到 `DisposeAsync` → `OnShutdownAsync`；我们的停止逻辑同步完成，所以消息到达时已经停完。若 `OnShutdownAsync` 内部有真实 `await`，顺序会变成“消息先于停止完成”。

### 3.3 第二次禁用起（Run G2）

```
12:42:11.920 [T005] [driver] IsEnabled -> False（已在宿主 UI 线程提交）
12:42:11.921 [T002] [order] MSG PluginEnabledChangedMessage IsEnabled=False runtimeRunning=True
12:42:11.921 [T002] [runtime] stop BEGIN reason=PluginEnabledChangedMessage
12:42:11.923 [T002] [runtime] stop END   subscriptions=0 timer=False pumpTask=False
```

**没有 `ON_SHUTDOWN_ENTER`** —— `shutdownCount` 始终保持 1，与调查报告和 Step2 的推断一致。

### 3.4 结论

- **[实测]** 插件能可靠收到启用/禁用消息（3 轮 5 条消息，`msgCount=5`，无丢失）；
- **[实测]** 但不能指望它“先于释放”到达，也不能指望 `OnShutdownAsync` 一定会来；
- **正确做法**：`OnShutdownAsync` 与消息监听**都**调用同一个幂等 `StopAsync()`（本实现即如此）。

---

## 4. 任务 2：PluginRuntime 设计

### 4.1 职责

`LyricCast.HostProbe\PluginRuntime.cs`，一个类统一持有：

| 资源 | 字段 | 生命周期 |
|---|---|---|
| `IGsmtcService` 引用 | `_service` | Start 解析 / Stop 置空（DI 单例本身不释放） |
| 服务 `PropertyChanged` | `_serviceHandler` | Start 订阅 / Stop 解绑 |
| `SongInfo.PropertyChanged` | `_songInfoHandler` | 同上 |
| 进度插值计时器 | `_interpolationTimer`（250 ms） | Start 创建 / Stop Dispose |
| 后台任务 | `_pumpTask` | Start 创建 / Stop 取消并等待退出 |
| `CancellationTokenSource` | `_cts` | Start 创建 / Stop Cancel+Dispose |
| HTTP / WebSocket | — | **本阶段不实现**；同一 Start/Stop 挂载点已就位 |

额外提供只读状态量用于断言：`SubscriptionCount`、`HasTimer`、`HasPumpTask`、`PumpExited`、`ServiceChangeCount`、`InterpolationTickCount`、`PumpTickCount`、`StrayEventCount`。

### 4.2 幂等与并发控制

```csharp
private readonly SemaphoreSlim _opLock = new(1, 1);

public async Task StartAsync(string reason)
{
    await _opLock.WaitAsync();
    try
    {
        if (_running) { _log("start ignored（已运行）"); return; }   // 重复启动 = no-op
        ...解析服务、订阅、建计时器、起后台任务...
        _running = true;
    }
    finally { _opLock.Release(); }
}

public async Task StopAsync(string reason)
{
    await _opLock.WaitAsync();
    try
    {
        if (!_running) { _log("stop ignored（已停止）"); return; }  // 重复停止 = no-op
        ...Cancel → 解绑 → Dispose 计时器 → 等待后台任务≤3s...
    }
    finally { _opLock.Release(); }
}
```

- Start/Stop 串行化，杜绝“并发启停导致双订阅”；
- 模板方法 `StartCore/StopCore` 保证状态切换与资源操作成对出现；
- 订阅前检查 `_serviceHandler/_songInfoHandler`，若发现残留立即强制解绑并记录 ERROR（实测从未触发）。

### 4.3 “停止后不得继续监听”的三重保障

1. Stop 解绑两个 `PropertyChanged`；
2. 事件回调首行判断 `IsRunning`，否则 `StrayEventCount++` 并写 `STRAY 事件` 日志（实测 3 轮均为 0）；
3. 计时器与后台任务都受同一个 `CancellationToken` 约束。

### 4.4 进度插值（对齐 Step2 实测的 ~6s 更新间隔）

```csharp
case nameof(IGsmtcService.CurrentPosition):
    lock (_stateGate) { _positionBase = service.CurrentPosition; _positionBaseTimestamp = Stopwatch.GetTimestamp(); }
    break;

public TimeSpan InterpolatedPosition
{
    get
    {
        lock (_stateGate)
            return _isPlaying ? _positionBase + Stopwatch.GetElapsedTime(_positionBaseTimestamp) : _positionBase;
    }
}
```

计时器本身不做 UI 更新，只负责节拍计数（为后续 WebSocket 推送预留）；插值值可随时读取。

### 4.5 与插件生命周期解耦

- `Plugin.OnInitializeAsync` → `Runtime.StartAsync()`（可重复调用）；
- `Plugin.OnShutdownAsync` → `Runtime.StopAsync("OnShutdownAsync")`；
- `PluginEnabledChangedMessage`（`IsEnabled=false`）→ `Runtime.StopAsync("PluginEnabledChangedMessage")`；
- 三个入口都指向同一个幂等实现，因此**不依赖** `OnShutdownAsync` 是否被再次调用。

---

## 5. 任务 4：懒加载与线程验证

### 5.1 三种模式的实测数据

| 模式 | 首个解析线程 | 耗时 | 说明 |
|---|---|---|---|
| `immediate`（Run G2） | **T002（宿主 UI 线程）** | 60.5–65.2 ms | 插件初始化时同步解析，构造函数含 `MediaManager.Init()` |
| `lazy-direct`（Run E） | **T005（线程池）** | 96.2 ms | **首次构造发生在后台线程**，宿主日志 `Media manager initialized` 落在解析窗口内，无异常 |
| `lazy-ui`（Run F） | **T002（UI 线程）**，由 `IAppUIThreadProvider.Execute` 调度 | 616 ms（等待 UI 队列） | 解析动作确实在 UI 线程执行；等待时间来自宿主启动期 UI 繁忙 |
| 再次解析（服务已存在） | 调用线程 | **0.2–0.5 ms** | DI 单例已缓存，符合“按需 + 缓存” |

### 5.2 懒加载实现（保留宿主 Ioc 来源）

```csharp
if (_resolveMode == ResolveMode.UiThreadPreferred && !onUiThread &&
    Ioc.Default.GetService(typeof(IAppUIThreadProvider)) is IAppUIThreadProvider ui)
{
    var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
    ui.Execute(() => tcs.TrySetResult(Ioc.Default.GetService(typeof(IGsmtcService))));
    raw = await tcs.Task;
}
else
{
    raw = Ioc.Default.GetService(typeof(IGsmtcService));   // 仍然来自宿主 Ioc.Default
}
```

- `IAppUIThreadProvider` 来自宿主 Core（`Program.cs:357` 注册），是宿主自己的 UI 调度器；
- 加 `onUiThread` 判断，**避免在 UI 线程上等待 UI 队列造成自死锁**（启动期插件初始化就在 UI 线程）；
- 解析结果缓存在运行时字段，后续 Start 直接复用。

### 5.3 结论与建议

- **[实测]** 1.3.551 上，`GsmtcService` 首次构造在**后台线程是可行的**（媒体管理器正常列出会话、属性事件正常）；
- **[实测]** 事件回调**始终在 T002（UI 线程）**，与 Start 在哪个线程无关；
- **建议正式实现**采用：`OnInitializeAsync` 不解析服务；首个真正需要数据的时机（如 HTTP 请求到来）再 `EnsureService()`，默认走 `UiThreadPreferred` 以贴合宿主既有约束，解析后缓存；
- **不要**用固定延迟来“等宿主初始化完成”——1.3.551 没有就绪信号（Step2 已确认）。

---

## 6. 任务 3：3 轮重复启停（真实宿主）

驱动方式：插件目录下 `lifecycle.cmd`（`disable@6 / snapshot@12 / enable@16 / …`），通过**宿主真实链路**修改 `PluginInfo.IsEnabled`（并在 UI 线程提交，见 §8.2），从而触发 `PluginEnabledChangedMessage → PluginService.TogglePluginAsync`。测试期间有持续播放的媒体会话，保证“运行中有事件、停止后无事件”可区分。

### 6.1 轮次记录（Run G2，`TestLogs\probe-runG-3rounds.log`）

| 轮次 | 操作 | 时间 | 实例 | initCount | shutdownCount | stopCount | 订阅数 | 计时器 | pumpTask | 6s 窗口事件增量 | stray |
|---|---|---|---|---|---|---|---|---|---|---|---|
| 初始 | 启动 | 12:41:45.8 | #55695928 | 1 | 0 | 0 | 2 | true | running | — | 0 |
| 1 | **禁用** | 12:41:51.9 | 同上 | 1 | **1** | 1 | **0** | **false** | **exited** | **0** | 0 |
| 2 | 启用 | 12:42:01.9 | 同上 | **2** | 1 | 1 | 2 | true | running | **1（有事件）** | 0 |
| 2 | **禁用** | 12:42:11.9 | 同上 | 2 | **1（未增加）** | 2 | **0** | **false** | **exited** | **0** | 0 |
| 3 | 启用 | 12:42:21.9 | 同上 | **3** | 1 | 2 | 2 | true | running | **1（有事件）** | 0 |
| 3 | **禁用** | 12:42:31.9 | 同上 | 3 | **1（未增加）** | 3 | **0** | **false** | **exited** | **0** | 0 |

收尾快照（12:42:41.9）：

```
[runtime:final] running=False startCount=3 stopCount=3 subscriptions=0 timer=False
pumpTask=False pumpExited=True serviceChanges=7 interpTicks=102 pumpTicks=23 strayEvents=0
```

- **实例复用**：三轮 `ON_INIT_ENTER instance=#55695928` 完全一致（[实测]）；
- **OnInitializeAsync 调用次数**：3；**OnShutdownAsync 调用次数**：**1**；
- **服务订阅数量**：运行时 2（`IGsmtcService.PropertyChanged` + `CurrentSongInfo.PropertyChanged`），停止后 0；
- **计时器**：运行中 `interpTicks` 持续增长（24→47→63→86→102），停止后冻结；
- **后台任务**：每次 Stop 后 `pumpExited=True`，重启后重新创建（pumpTicks 5→10→14→19→23）；
- **禁用后是否还收到宿主事件**：**没有**。三个 6 s 窗口 `deltaServiceChanges=0`、`strayEvents=0`；对照运行窗口 `deltaServiceChanges=1`（真实 `CurrentPosition` 事件），证明测试方法能区分“有/无事件”。

### 6.2 `_isDisposed` 缺陷复现

```
第 1 次禁用：ON_SHUTDOWN_ENTER → stop → ON_SHUTDOWN_EXIT      （shutdownCount 1）
第 2 次禁用：MSG（无 ON_SHUTDOWN）→ runtime 由消息触发停止      （shutdownCount 仍 1）
第 3 次禁用：MSG（无 ON_SHUTDOWN）→ runtime 由消息触发停止      （shutdownCount 仍 1）
```

**[实测] 结论**：宿主复用同一实例且 `_isDisposed` 不复位，第二次起 `DisposeAsync` 直接 return。**如果不加消息兜底，第 2、3 次禁用将永久泄漏订阅与计时器。**

### 6.3 额外观测

- 重新启用时 `OnInitializeAsync` 运行在**线程池线程**（T008/T002 视触发线程而定），不是启动时的 UI 线程 → 插件初始化逻辑必须线程无关（本实现已满足）；
- 重新启用时解析耗时 0.2 ms（DI 已缓存），说明 `IGsmtcService` 在禁用后仍是同一个单例；
- 禁用动作本身不抛异常（UI 线程提交后），宿主日志无错误。

---

## 7. 任务 5：程序集与打包

### 7.1 引用策略（不变）

```xml
<Reference Include="BetterLyrics.Sdk"><HintPath>$(HostAppDir)\BetterLyrics.Sdk.dll</HintPath><Private>false</Private></Reference>
<Reference Include="BetterLyrics.Core"><HintPath>$(HostAppDir)\BetterLyrics.Core.dll</HintPath><Private>false</Private></Reference>
<Reference Include="CommunityToolkit.Mvvm"><HintPath>$(HostAppDir)\CommunityToolkit.Mvvm.dll</HintPath><Private>false</Private></Reference>
```

构建产物只有 4 个文件（含 pdb），**没有任何宿主 DLL**。

### 7.2 最终 `.blp` 清单

`LyricCast.HostProbe\Dist\LyricCast.HostProbe.v0.2.0.blp`：

| 条目 | 大小 |
|---|---|
| `LyricCast.HostProbe.dll` | 37888 |
| `LyricCast.HostProbe.deps.json` | 451 |
| `LyricCast.HostProbe.runtimeconfig.json` | 377 |

检查项：

- 不含 `BetterLyrics.Core.dll` ✔
- 不含 `BetterLyrics.Sdk.dll` ✔
- 不含 `CommunityToolkit.Mvvm.dll` ✔
- 含合法 `RepositoryUrl` 元数据（DLL 内可检出 `github.com/LyricCast/LyricCast`）✔

### 7.3 `.deps.json`

```json
{
  "targets": {
    ".NETCoreApp,Version=v10.0": {
      "LyricCast.HostProbe/0.2.0": { "runtime": { "LyricCast.HostProbe.dll": {} } }
    }
  },
  "libraries": {
    "LyricCast.HostProbe/0.2.0": { "type": "project", "serviceable": false, "sha512": "" }
  }
}
```

依赖表只有自身 → `AssemblyDependencyResolver` 对宿主程序集一律返回 `null` → 走 Default ALC 共享（与实际运行日志一致：`IPlugin/IGsmtcService/Ioc` 全部来自 WindowsApps 目录）。

### 7.4 「设置页安装」流程验证

源码确认（`PluginManagerControlViewModel.cs:51-68`）：设置页按钮 = 选文件 + `_pluginService.InstallPlugin(path)` + `RestartApp()`。

为了能在无 UI 自动化的情况下验证**同一条管线**，本阶段用一个 40 行的 `LyricCast.InstallProbe` 插件在进程内调用宿主 API：

```
12:44:13.646 target blp=...\plugins\LyricCast.InstallProbe\LyricCast.HostProbe.v0.2.0.blp
12:44:13.660 InstallPlugin 返回成功
12:44:13.661 pending 目录: ...\LocalState\plugins-pending\LyricCast.HostProbe
12:44:13.662   pending file: LyricCast.HostProbe.dll (37888 bytes)
12:44:13.662   pending file: LyricCast.HostProbe.deps.json (451 bytes)
12:44:13.662   pending file: LyricCast.HostProbe.runtimeconfig.json (377 bytes)
12:44:15.168 调用 RestartApp()
```

重启后宿主日志：

```
12:44:49.873 [INF] PluginService: Applied plugin update/install: ...\plugins\LyricCast.HostProbe
```

随后（去掉 InstallProbe、清理 pending 后）启动宿主：

```
12:45:16.918 [INF] App: Application services initialized. Media folders: 0; plugins: 1.
12:45:16.790 [T002] ON_INIT_ENTER instance=#55695928 initCount=1 ...
12:45:17.902 [change] CurrentSongInfo: title="SUPERPOWER" ...
```

**结论**：`.blp` 包结构、`IdentifyPluginId`（依赖“dll 引用 BetterLyrics.Core”，`PluginMetadataHelper.cs:29`）、pending→plugins 迁移、重启后加载全部通过。

> 说明：InstallProbe 每次启动都会再次安装，形成“安装→重启→再安装”的循环（测试脚手架设计导致，非宿主问题）。观察到 4 轮循环后手动终止，最终环境已复原。**真实 UI 安装只执行一次**。

---

## 8. 其他实测发现

### 8.1 禁用状态会持久化

第 3 轮禁用后 `settings.json` 写入 `{"Id":"LyricCast.HostProbe","IsEnabled":false}`；下次启动时宿主日志显示 `plugins: 1`，但**没有** `ON_INIT_ENTER` —— 即“已加载不启用”。这是预期行为，但测试时必须注意。

### 8.2 后台线程修改 `IsEnabled` 会触发 WinUI 跨线程异常

第一版驱动在后台线程直接 `info.IsEnabled = false`，且当时设置页处于打开状态：

```
System.Runtime.InteropServices.COMException (0x8001010E): 应用程序调用一个已为另一线程整理的接口。
   at ...PluginItemControl...Update_PluginInfo_IsEnabled(Boolean obj, Int32 phase)
   at ...PluginItemControl...PropertyChanged_PluginInfo(...)
   at BetterLyrics.Core.Models.Settings.PluginInfo.set_IsEnabled(Boolean value)
   at LyricCast.HostProbe.LifecycleDriver.SetEnabledAsync(...)
```

- 原因：`PluginItemControl` 的绑定直接监听 `PluginInfo.PropertyChanged`，在**赋值的那个线程**上更新 `ToggleSwitch`；
- 影响：只有“在非 UI 线程改这个属性”才会触发，**LyricCast 正式插件不应修改插件启用状态**；
- 修正：驱动改为 `IAppUIThreadProvider.Execute` 在 UI 线程提交（与真实 UI 一致），之后 3 轮无异常。

### 8.3 `PluginEnabledChangedMessage` 分发先于属性绑定异常

由于 `[ObservableProperty]` 生成的 setter 顺序是 `OnIsEnabledChanged(value)` → `OnPropertyChanged(...)`，所以即使 UI 绑定抛异常，消息已经发出、禁用逻辑仍然生效（实测该轮 `stopCount` 正常 +1）。

### 8.4 删除插件目录仍会残留 `PluginsInfo`

与 Step2 一致：`pluginsList.ToList().RemoveAll(...)` 只清理副本。本次测试后已手动把 `PluginsInfo` 置空。

---

## 9. 尚未验证 / 风险

| 编号 | 事项 | 影响 / 建议 |
|---|---|---|
| U1 | 真实 UI 点击“启用/禁用”与“安装 .blp” | 本次用宿主 API + 消息链路等价验证；UI 线程提交已模拟。建议在正式联调时人工点一次确认 |
| U2 | 优雅退出（托盘退出）时 `OnShutdownAsync` 是否被调用 | 本次全部是 `Stop-Process` / `RestartApp`。源码上 `PluginService` 不是 `IDisposable`，**推断**不会调用；需实测 |
| U3 | 宿主 `RestartApp` 期间插件的 `Dispose` 行为 | 同上，安装循环中未能取到 HostProbe 的 shutdown 日志（目录被替换） |
| U4 | 多插件共存时 messenger 分发顺序 | 只测了单插件；若以后有多个插件监听同一消息，顺序依赖注册顺序（[源码] WeakReferenceMessenger） |
| U5 | 长时间运行（>1 小时）计时器漂移与内存 | 本次最长 ~3 分钟；建议做 soak test |
| U6 | 宿主升级后 API 漂移 | `BetterLyrics.Core` AssemblyVersion 恒为 1.0.0.0；需成员探测 + 版本对照表（沿用 Step2 建议） |
| U7 | 在 `StartAsync` 中解析服务失败时的重试策略 | 目前只记录异常并回滚到 Stopped；正式实现建议首个请求返回 503 并允许下次重试 |

---

## 10. 结论与进入下一阶段的条件

### 10.1 已满足

- 重复启动 / 重复停止**幂等**（`start ignored` / `stop ignored` 日志可证）；
- 停止后**零残留**：订阅 0、计时器 false、后台任务退出、`strayEvents=0`、事件增量 0；
- **不依赖** `OnShutdownAsync`：第 2、3 次禁用由消息兜底停止；
- 懒加载策略有实测数据支撑，且解析结果仍来自宿主 `Ioc.Default`；
- `.blp` 不含任何宿主程序集，安装管线可用。

### 10.2 进入网络服务开发前必须遵守的三条约束

1. **任何资源都挂在 `PluginRuntime` 上**，且 Start/Stop 只能通过它；不要在其他地方订阅宿主事件或起后台任务。
2. **每个禁用入口都要调用 `StopAsync()`**（`OnShutdownAsync` + `PluginEnabledChangedMessage`），并保持幂等——宿主第 2 次起不会调用 `OnShutdownAsync`。
3. **首次解析服务要按需 + 缓存**；如需 UI 线程，使用 `IAppUIThreadProvider`，并判空/判断当前线程，避免自死锁。

### 10.3 建议的下一步

按 Step3 的分工，接下来可以在 `PluginRuntime` 内挂载 HTTP/WebSocket 的 Start/Stop 钩子（同一 `_cts`、同一 `_opLock`），并复用本次已验证的启停语义；仍然不要把宿主对象直接暴露给网络层，只输出快照 DTO。

---

## 附录 A：证据文件

| 文件 | 内容 |
|---|---|
| `LyricCast.HostProbe\TestLogs\probe-runE-lazy-direct.log` | 后台线程首次解析（T005，96.2 ms），含真实专辑封面与 58 行歌词 |
| `LyricCast.HostProbe\TestLogs\probe-runF-lazy-ui.log` | UI 线程调度解析（T002，616 ms 等待） |
| `LyricCast.HostProbe\TestLogs\probe-runG-3rounds.log` | **主证据**：3 轮启停、幂等、无残留、`_isDisposed` 复现 |
| `LyricCast.HostProbe\TestLogs\probe-runG-3rounds-1.log` | 第一版驱动（后台线程改 `IsEnabled`，含 COMException 记录） |
| `LyricCast.HostProbe\TestLogs\installprobe.log` | `.blp` 安装管线（pending 目录 3 个文件 + RestartApp） |
| `LyricCast.HostProbe\TestLogs\probe-runH-installed-from-blp.log` | 由 `.blp` 安装后的首次初始化 |
| `LyricCast.HostProbe\Dist\LyricCast.HostProbe.v0.2.0.blp` | 最终发布包（3 个文件） |
| `LyricCast.HostProbe\PluginRuntime.cs` | 运行态管理器实现 |
| `LyricCast.HostProbe\Plugin.cs` | 生命周期接线 + 禁用消息兜底 + 测试驱动 |

宿主日志：`%LOCALAPPDATA%\Packages\37412.BetterLyrics_rd1g0rsrrtxw8\LocalCache\logs\log-20261208.txt`（本报告引用 12:36–12:45 段落）。

## 附录 B：环境复原

- 探针插件（`LyricCast.HostProbe`、`LyricCast.InstallProbe`）目录已删除；
- `plugins-pending` 残留已清理；
- `settings.json` 的 `PluginsInfo` 已置空；
- `MediaSessionProbe` 已退出；
- 宿主已重新启动（无插件）；
- 未修改宿主源码，未修改正式 LyricCast 插件。
