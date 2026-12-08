# LyricCast HostProbe 真实宿主验证报告

> 目标：在**真实** BetterLyrics 宿主进程中验证 `Ioc.Default.GetService(typeof(IGsmtcService))` 是否可行，并验证属性监听、初始化时序与插件启停行为。
> 说明：本报告中所有“已验证”结论均来自真实宿主进程；未验证项单独列在 §10。

---

## 1. 测试环境和版本

| 项目 | 值 |
|---|---|
| 操作系统 | Windows NT 10.0.26300（Windows 11，x64） |
| 宿主 | BetterLyrics **1.3.551.0**（Microsoft Store / MSIX 安装版） |
| 宿主包族名 | `37412.BetterLyrics_rd1g0rsrrtxw8` |
| 宿主安装目录 | `C:\Program Files\WindowsApps\37412.BetterLyrics_1.3.551.0_x64__rd1g0rsrrtxw8\BetterLyrics.WinUI3` |
| 宿主数据目录 | `C:\Users\Frandre\AppData\Local\Packages\37412.BetterLyrics_rd1g0rsrrtxw8\LocalState` |
| 宿主导出日志 | `...\LocalCache\logs\log-20261208.txt` |
| `BetterLyrics.Core.dll` | AssemblyVersion **1.0.0.0**（1533440 字节，2026/11/26） |
| `BetterLyrics.Sdk.dll` | AssemblyVersion **1.0.3.0**（19456 字节，2026/11/26） |
| `CommunityToolkit.Mvvm.dll` | AssemblyVersion **8.4.0.0** |
| 宿主 .NET 运行时 | **10.0.10**（进程内 `Environment.Version`） |
| 构建用 SDK | .NET SDK 10.0.302 |
| 插件 TFM | `net10.0` |
| 宿主运行时框架清单 | 仅 `Microsoft.NETCore.App` + `Microsoft.WindowsDesktop.App`（无 ASP.NET Core） |

> 重要：本机安装的 1.3.551 **比仓库源码旧**——仓库里的 `WidgetSupport` / `WidgetSnapshotStore` / `PathHelper.WidgetStatePath` 在该版本中**不存在**（首次编译即报 `CS0234`）。因此探针编译期直接引用**已安装宿主的 DLL**，以保证二进制一致性。

---

## 2. 项目结构和引用配置

```
e:\GitRepo\LyricCast\
├─ LyricCast\                        ← 正式插件仓库（未改动）
├─ LyricCast.HostProbe\              ← 本阶段新增的独立探针插件（不污染正式工程）
│  ├─ LyricCast.HostProbe.csproj
│  ├─ Plugin.cs                      ← 探针逻辑 + 生命周期驱动
│  ├─ Config.cs                      ← 空配置（复用 PluginBase<TConfig>）
│  ├─ Dist\LyricCast.HostProbe.v0.1.0.blp
│  └─ TestLogs\                      ← 四次真实运行的探针日志（证据留档）
└─ Tools\MediaSessionProbe\          ← 测试辅助：创建真实 SMTC 媒体会话（不模拟宿主）
```

### 2.1 引用配置（关键）

```xml
<PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <EnableDynamicLoading>true</EnableDynamicLoading>
    <AssemblyName>LyricCast.HostProbe</AssemblyName>
    <RepositoryUrl>https://github.com/LyricCast/LyricCast</RepositoryUrl>  <!-- 必须，见 §9.4 -->
    <HostAppDir>C:\Program Files\WindowsApps\37412.BetterLyrics_1.3.551.0_x64__rd1g0rsrrtxw8\BetterLyrics.WinUI3</HostAppDir>
</PropertyGroup>

<ItemGroup>
    <Reference Include="BetterLyrics.Sdk"><HintPath>$(HostAppDir)\BetterLyrics.Sdk.dll</HintPath><Private>false</Private></Reference>
    <Reference Include="BetterLyrics.Core"><HintPath>$(HostAppDir)\BetterLyrics.Core.dll</HintPath><Private>false</Private></Reference>
    <Reference Include="CommunityToolkit.Mvvm"><HintPath>$(HostAppDir)\CommunityToolkit.Mvvm.dll</HintPath><Private>false</Private></Reference>
    <Reference Include="Microsoft.Extensions.DependencyInjection.Abstractions"><HintPath>$(HostAppDir)\Microsoft.Extensions.DependencyInjection.Abstractions.dll</HintPath><Private>false</Private></Reference>
</ItemGroup>
```

设计取舍：

1. **不使用 `BetterLyrics.DevTools` 打包**。Step2 明确要求“不要假设 DevTools 能自动正确裁剪新增的所有依赖”，而 DevTools 的裁剪逻辑不透明（见调查报告 E8）。这里用 `Private=false` 从源头保证宿主 DLL 根本不进入输出目录，再用脚本手工组包，行为完全可预测。
2. 没有使用 `PackageReference BetterLyrics.Sdk`（模板默认 1.0.0），而是直接引用宿主 1.0.3，避免“编译期 1.0.0 / 运行期 1.0.3”的签名漂移。
3. 插件目录名 = 程序集名 = 插件 Id（`LyricCast.HostProbe`），满足宿主 `插件目录\{Id}.dll` 的约定。

### 2.2 构建产物

`bin\Release\net10.0\`：

| 文件 | 大小 |
|---|---|
| `LyricCast.HostProbe.dll` | 26624 字节（SHA256 `D2E8DA8C…F105548`） |
| `LyricCast.HostProbe.deps.json` | 451 字节 |
| `LyricCast.HostProbe.runtimeconfig.json` | 377 字节 |
| `LyricCast.HostProbe.pdb` | 调试符号（不部署） |

**没有任何宿主 DLL 被复制到输出目录**（Build 日志与目录清单均可证实）。

---

## 3. `.blp` 文件清单

`LyricCast.HostProbe\Dist\LyricCast.HostProbe.v0.1.0.blp`（zip 格式，手工组包）：

| 条目 | 大小 |
|---|---|
| `LyricCast.HostProbe.dll` | 26624 |
| `LyricCast.HostProbe.deps.json` | 451 |
| `LyricCast.HostProbe.runtimeconfig.json` | 377 |

对照宿主源码 `PluginLoadContext` + `PluginService.LoadPluginAssembly` 的要求：包内**不含** `BetterLyrics.Core.dll` / `BetterLyrics.Sdk.dll` / `CommunityToolkit.Mvvm.dll`，即所有宿主类型都会走 `AssemblyLoadContext.Default` 回退。

> 本次实际部署方式是“把 `.blp` 的三个文件直接放入 `LocalState\plugins\LyricCast.HostProbe\`”，与宿主安装 `.blp` 解压后的目录结构一致；`.blp` 本身的“设置页安装”流程未测试（见 §10）。

---

## 4. `.deps.json` 依赖情况

```json
{
  "runtimeTarget": { "name": ".NETCoreApp,Version=v10.0", "signature": "" },
  "compilationOptions": {},
  "targets": {
    ".NETCoreApp,Version=v10.0": {
      "LyricCast.HostProbe/0.1.0": {
        "runtime": { "LyricCast.HostProbe.dll": {} }
      }
    }
  },
  "libraries": {
    "LyricCast.HostProbe/0.1.0": { "type": "project", "serviceable": false, "sha512": "" }
  }
}
```

结论：依赖表里**只有插件自身**。这带来两个直接效果：

1. `AssemblyDependencyResolver.ResolveAssemblyToPath("BetterLyrics.Core")` 等一律返回 `null` → 回退默认 ALC；
2. 不会出现“插件私有副本导致类型身份分裂”的问题。

> 对照实验（调查报告 E9）：若把 `BetterLyrics.Sdk.dll` 放进插件目录，`typeof(IPlugin).IsAssignableFrom` 立即变为 `False`，插件被静默跳过。本工程通过 `Private=false` 从根上避免了该问题。

---

## 5. 程序集实际加载路径（真实宿主）

Run A 探针日志（`TestLogs\probe-runA-immediate.log`）：

```
plugin assembly    : ...\LocalState\plugins\LyricCast.HostProbe\LyricCast.HostProbe.dll
IPlugin assembly   : C:\Program Files\WindowsApps\37412.BetterLyrics_1.3.551.0_x64__rd1g0rsrrtxw8\BetterLyrics.WinUI3\BetterLyrics.Sdk.dll
IGsmtcService asm  : C:\Program Files\WindowsApps\37412.BetterLyrics_1.3.551.0_x64__rd1g0rsrrtxw8\BetterLyrics.WinUI3\BetterLyrics.Core.dll
Ioc type assembly  : C:\Program Files\WindowsApps\37412.BetterLyrics_1.3.551.0_x64__rd1g0rsrrtxw8\BetterLyrics.WinUI3\CommunityToolkit.Mvvm.dll
instance assembly  : C:\Program Files\WindowsApps\37412.BetterLyrics_1.3.551.0_x64__rd1g0rsrrtxw8\BetterLyrics.WinUI3\BetterLyrics.Core.dll
```

| 类型 | 来源 | 判定 |
|---|---|---|
| `IPlugin` | 宿主 SDK（WindowsApps） | 与宿主同源 ✔ |
| `IGsmtcService` | 宿主 Core（WindowsApps） | 与宿主同源 ✔ |
| `Ioc` | 宿主 CommunityToolkit.Mvvm | 与宿主同源 ✔ |
| `GsmtcService` 实例 | 宿主 Core | 是宿主单例 ✔ |

---

## 6. 服务获取结果

### 6.1 `Ioc.Default.GetService(typeof(IGsmtcService))`

| 项目 | 结果 |
|---|---|
| 是否成功 | **成功**（5 次插件初始化全部成功，见 §8.2） |
| 实例运行时类型 | `BetterLyrics.Core.Implementations.Services.GsmtcService.GsmtcService` |
| 实例程序集 | 宿主 `BetterLyrics.Core.dll` |
| 首次解析耗时 | 60.5 / 86.2 / 100.9 / 153.8 ms（构造函数内部初始化媒体管理器） |
| 已构造后解析耗时 | 0.0 ms（Run B / Run D 复解析） |
| `IBuiltInGsmtcService` | 同样可取到 `BuiltInGsmtcService`（同一 Core） |
| 异常 | 无（未出现 `InvalidOperationException: The service provider has not been configured yet.`） |

日志原文（Run A）：

```
[immediate] Ioc.Default.GetService(typeof(IGsmtcService)) => BetterLyrics.Core.Implementations.Services.GsmtcService.GsmtcService  (86.2 ms)
[immediate] RESULT: SUCCESS —— PropertyChanged 已订阅（service + CurrentSongInfo）
[immediate] Ioc.Default.GetService(typeof(IBuiltInGsmtcService)) => ...BuiltInGsmtcService  asm=...\BetterLyrics.Core.dll
```

### 6.2 初始状态快照（Run C，有真实媒体会话）

```
playing=True position=0.000s song=title="N/A" artist="N/A" album="N/A" durationMs=180000
lyrics=<null> albumArt=-1 provider=<null>
```

说明：插件初始化（`App.InitAppServicesAsync` 内）时，`CurrentSongInfo` 仍是占位对象、歌词尚未加载、`CurrentMediaSourceProviderInfo` 尚未赋值；这些字段要在随后几百毫秒内才陆续到达（见 §7）。**插件不能假设初始化时状态已就绪。**

---

## 7. 属性变化监听日志

测试方式：先用 `Tools\MediaSessionProbe` 创建**真实 SMTC 媒体会话**（真实 `MediaPlayer` + 真实 180s WAV，曲名 `HostProbe Song One`），再启动宿主；媒体工具按时间线执行“播放 → 暂停 → 恢复 → 改曲名并 seek 0 → 暂停”。宿主全程真实。

### 7.1 事件时间线（`TestLogs\probe-runC-media.log`，节选）

```
12:20:36.902 [change] CurrentSongInfo: title="HostProbe Song One" artist="Probe Artist" album="Probe Album" durationMs=180000 playerId=MediaSessionProbe.exe
12:20:36.921 [change] CurrentMediaSourceProviderInfo: provider="MediaSessionProbe.exe"
12:20:37.208 [change] CurrentLyricsData: lines=1 first="加载歌词中... (1/3)"
12:20:37.403 [change] CurrentPosition: 00:00:06.0344375 (6.034s)
12:20:43.460 [change] CurrentPosition: 00:00:12.0944375 (12.094s)
12:20:45.576 [change] CurrentLyricsData: lines=1 first="加载歌词中... (2/3)"
12:20:49.519 [change] CurrentPosition: 00:00:18.1532917 (18.153s)
12:20:49.580 [change] CurrentLyricsData: lines=1 first="加载歌词中... (3/3)"
12:20:50.114 [change] CurrentLyricsData: lines=1 first="未找到歌词"
12:20:52.653 [change] CurrentIsPlaying: False
12:20:52.654 [change] CurrentPosition: 00:00:21.2740417 (21.274s)
12:20:56.645 [change] CurrentIsPlaying: True
12:20:56.653 [change] CurrentPosition: 00:00:21.3000000 (21.300s)
12:21:02.689 [change] CurrentPosition: 00:00:27.3376667 (27.338s)
12:21:07.660 [change] CurrentSongInfo: title="HostProbe Song Two" artist="Probe Artist" album="Probe Album" durationMs=180000 playerId=MediaSessionProbe.exe
12:21:08.766 [change] CurrentPosition: 00:00:02.1035834 (2.104s)
12:21:12.654 [change] CurrentIsPlaying: False
```

### 7.2 订阅项覆盖情况

| 订阅的属性 | 是否收到 | 备注 |
|---|---|---|
| `CurrentSongInfo` | ✔ | 切歌时收到；`SongInfo` 对象本身会复用 |
| `CurrentLyricsData` | ✔ | 完整走完 加载中(1/3→2/3→3/3) → 未找到歌词 |
| `CurrentPosition` | ✔ | 见 7.3 的频率问题 |
| `CurrentIsPlaying` | ✔ | 播放 / 暂停 / 恢复 / 再暂停全部收到 |
| `AlbumArtBytes` | ✘ | 本次测试曲目无封面，未触发（**未验证**） |
| `CurrentMediaSourceProviderInfo` | ✔ | `provider="MediaSessionProbe.exe"` |
| `SongInfo.PropertyChanged`（额外订阅） | ✔ | 收到 `SongInfo.DurationMs`（宿主就地修改，见下） |

日志证据（宿主就地更新时长，只触发 `SongInfo` 自己的事件）：

```
12:18:31.206 [change] SongInfo.DurationMs: title="N/A" ... durationMs=180000
```

若不额外订阅 `CurrentSongInfo.PropertyChanged`，这个变化对副屏是**丢失**的。

### 7.3 进度更新频率（重要）

Run C 中 `CurrentPosition` 的变化间隔实测约 **6.0–6.1 秒**：

```
37.403 → 43.460 → 49.519 → (暂停触发 52.654) → (恢复触发 56.653) → 02.689 → 08.766
```

即：宿主服务层的 `CurrentPosition` **不是高频推送**，只在媒体会话时间轴事件到达时才更新（Windows SMTC 时间轴事件的批处理间隔，取决于播放器与宿主轮询）。此外，播放/暂停/切歌会立刻触发一次位置刷新。

**对 LyricCast 的直接要求**：副屏必须用“最近一次位置 + 本地时钟插值 + `CurrentIsPlaying`”计算实时进度，不能把 `CurrentPosition` 当作逐帧进度源。

### 7.4 无关属性的噪声

除目标属性外，`ScrobbledDuration`（约每 1s 一次）、`IsExternalSourceActive`、`TargetScrobbledDuration` 也会出现在 `PropertyChanged` 中。插件**必须按属性名过滤**，否则会被无意义事件淹没。

### 7.5 线程亲和性

- 所有服务级 `PropertyChanged` 回调都在 **T002（UI 线程）** 执行（日志 `[T002]`）；
- 心跳（`System.Threading.Timer`）在 `T005/T009/T018/T020` 等线程池线程执行，读取属性**未抛异常**，也未出现跨线程访问异常；
- 结论：事件处理要保持轻量，转发到自己的队列，不要在回调里做重活。

---

## 8. 初始化时序测试结果

### 8.1 两种模式

| 模式 | 实现 | 触发点 |
|---|---|---|
| A `immediate` | `OnInitializeAsync` 内同步解析 | 插件初始化阶段（`App.InitAppServicesAsync` → `LoadPluginsAsync`） |
| B `deferred` | `Task.Run` + 延后 3s 再解析 | 插件初始化之后的后台任务 |

### 8.2 关键对比：谁构造了 `GsmtcService`

`GsmtcService` 构造函数会打一条宿主日志 `Media manager initialized, sessions: …`。用它作为“谁先构造”的客观标记：

| 运行 | 宿主 `Media manager initialized` | 插件解析完成 | 解析耗时 | 结论 |
|---|---|---|---|---|
| Run A（immediate） | 12:15:00.832 | 12:15:00.834 | 86.2 ms | 构造函数落在插件解析的时间窗内 → **插件提前触发了构造** |
| Run C（immediate） | 12:18:30.535 | 12:18:30.543 | 153.8 ms | 同上 |
| Run D（immediate） | 12:21:49.452 | 12:21:49.458 | 60.5 ms | 同上 |
| Run B（deferred） | 12:16:39.732 | 12:16:42.738 | **0.0 ms** | 宿主已先构造，插件只是取用 |

### 8.3 对宿主的实际影响

两种模式下宿主启动均**正常**：

- 日志均有 `Application services initialized. … plugins: 1.`；
- `NowPlayingWindow` / `LyricsWindowSwitchWindow` 正常创建；
- 媒体管理器正常列出会话（Run C/D 甚至完整走完歌词搜索流程）；
- 未出现线程访问异常、未出现 WinUI 异常。

**但不等于“提前构造无害”**：Run A 把 `GsmtcService`（含 `MediaManager.Init()` 订阅）的构造时机从“宿主自己的 widget/notification 初始化阶段”提前到了“插件初始化阶段”，只是本次观察不到可见副作用。LyricCast 若要绝对保守，应采用 B。

### 8.4 关于“初始化完成信号”的限制（必须记录）

已安装的 1.3.551 **没有暴露任何可用于判断“宿主导航已完成初始化”的信号**：

- 没有 `IHostApplicationLifetime` / `IApplicationLifetime` 一类的宿主对象；
- 没有 `App.IsReady` / `Program.IsInitialized` 之类的公开属性；
- 新版源码里的 `widget-state.json` 就绪标记在本版本**不存在**（编译期即失败）。

因此 B 的“延后 3s”**只是时间延后，不是就绪信号**。若要严格实现，只能：

1. 观察 `Application services initialized` 无法从进程内拿到（日志文件轮询可行但脆弱）；
2. 或首次需要数据时再懒加载（推荐，见 §10 的 V4）。

---

## 9. 插件启停测试结果

### 9.1 驱动方式

宿主插件开关的真实链路是：
`PluginInfo.IsEnabled` 变化 → `PluginEnabledChangedMessage` → `PluginService.Receive` → `TogglePluginAsync`。

测试中由探针自身读取 `lifecycle.cmd`（`disable@5 / enable@12 / disable@20 / report@26 / cleanup@30 / enable@34`），在进程内修改 `AppSettings.PluginsInfo[...].IsEnabled`，**走的是与 UI 开关完全相同的宿主代码路径**（区别仅在于触发者不是鼠标）。

### 9.2 时间线（`TestLogs\probe-runD-lifecycle.log`）

| 时间 | 事件 | initCount | shutdownCount | serviceAttached | heartbeat |
|---|---|---|---|---|---|
| 12:21:49 | 首次初始化（Thread T002） | 1 | 0 | True | 0 |
| 12:21:54 | **禁用**（第 1 次） | 1 | **1（OnShutdownAsync 被调用）** | True→False | 0 |
| 12:22:01 | **重新启用**（同一实例 `#52958434`，Thread T016） | **2** | 1 | False→True | 0 |
| 12:22:09 | **禁用**（第 2 次） | 2 | **1（未增加！）** | **True（未解除）** | 0 |
| 12:22:11 | 禁用后仍收到心跳 | 2 | 1 | True | 1 |
| 12:22:15 | report | 2 | 1 | True | 1 |
| 12:22:23 | 再次启用（Thread T008） | 3 | 1 | False→True | 1 |

关键日志：

```
[12:21:54.483] [T008] OnShutdownAsync START  instance=#52958434  shutdownCount=1  serviceAttached=True
[12:21:54.485] [T008] [detach:shutdown] serviceAttached=True heartbeatCount=0
[12:22:01.477] [T016] OnInitializeAsync START  instance=#52958434  initCount=2  shutdownCount=1
[12:22:09.477] [T008] [driver] IsEnabled 已置为 False，等待宿主处理 2s
[12:22:11.490] [T008] [heartbeat] playing=False position=6.010s ... (禁用后仍有心跳)
[12:22:15.487] [driver] RESIDUAL：插件已禁用，但 IGsmtcService 订阅/心跳仍存活，说明 OnShutdownAsync 未执行
[12:22:19.478] [T018] [detach:driver-cleanup] serviceAttached=True heartbeatCount=1
```

### 9.3 结论对照 Step2 的检查项

| 检查项 | 结果 |
|---|---|
| 是否重复订阅 `PropertyChanged` | **第一次启用/禁用循环中没有重复**（首次禁用正确解绑，重新启用时 `serviceAttached=False`，无 “WARNING 上一次订阅仍未解除”）；**第二次禁用后订阅残留**（因为 `OnShutdownAsync` 未被调用） |
| 后台任务是否残留 | **是**：第 2 次禁用后心跳计时器仍在运行（12:22:11 仍有 `[heartbeat]`），必须由插件自身兜底清理 |
| 端口或其他资源是否残留 | 本探针不开端口，无 socket 残留；但“计时器 + 事件订阅”残留已实测复现 |
| `OnShutdownAsync` 是否被调用 | 第 1 次禁用：**是**；第 2 次禁用：**否** |
| `_isDisposed` 问题（调查报告推断） | **已实测复现**：`PluginBase._isDisposed` 在重新启用后不复位，第二次 `DisposeAsync` 直接 return |

补充观察：

1. **重新启用复用同一个插件实例**（`instance=#52958434` 两次相同），说明宿主不会重建实例；
2. **重新启用时的 `OnInitializeAsync` 运行在线程池线程**（T016 / T008），而不是启动时的 UI 线程（T002）——插件的初始化逻辑必须线程无关；
3. 禁用链路里宿主会 `await plugin.DisposeAsync()`（同步等待语法但异步执行），探针 `OnShutdownAsync` 内没有阻塞 UI 的操作，未观察到死锁。

### 9.4 额外发现：`RepositoryUrl` 为空会让宿主崩溃

第一次运行（未设置 `RepositoryUrl`）时，打开“设置 → 插件”页面直接导致宿主未处理异常退出：

```
[12:16:46.739] [ERR] [BetterLyrics.WinUI3.App] App_UnhandledException
System.ArgumentException: 参数错误。The value cannot be converted to type Uri
   at WinRT.ExceptionHelpers...ThrowExceptionForHR
   at Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(Type type, Object value)
   at BetterLyrics.WinUI3.Controls.PluginItemControl...Update_PluginInfo_Plugin_RepositoryUrl(String obj, Int32 phase)
   at ...PluginItemControl...Update_PluginInfo(PluginInfo obj, Int32 phase)
   ...
```

原因：`PluginItemControl` 把 `IPlugin.RepositoryUrl`（`string`，默认为 `string.Empty`）绑定到 `Uri` 类型属性，空字符串转换失败。模板工程之所以不崩，是因为模板 csproj 里有 `<RepositoryUrl>`。

规避：插件必须提供合法的 `RepositoryUrl`（本探针已在 csproj 中补充，并通过二进制字符串校验确认已写入程序集元数据）。**这是宿主健壮性缺陷，LyricCast 正式插件务必设置该项。**

### 9.5 额外发现：删除插件目录后 `PluginsInfo` 残留

移除插件目录并重启宿主后，`settings.json` 中仍保留：

```json
"PluginsInfo": [ { "Id": "LyricCast.HostProbe", "IsEnabled": true } ]
```

对照源码 `PluginService.LoadPluginsAsync`：

```csharp
var pluginsList = _settingsService.AppSettings.PluginsInfo;
pluginsList.ToList().RemoveAll(p => !Directory.Exists(Path.Combine(PathHelper.PluginsDirectory, p.Id)));
```

`ToList()` 产生的是副本，`RemoveAll` 只清理副本 → 原集合不受影响。**这是一处宿主缺陷**（1.3.551 实测与仓库源码一致），会留下“幽灵插件”条目。清理时需手动改 `settings.json`（本次已恢复为 `[]`）。

### 9.6 环境复原

- 探针插件目录已删除；
- `PluginsInfo` 已手动清空；
- 测试用的 `MediaSessionProbe` 进程已退出；
- 宿主已重新启动，`settings.json` 备份已删除；
- 未修改宿主任何源码、未修改正式 LyricCast 插件。

---

## 10. 未解决问题

| 编号 | 事项 | 说明 / 建议验证方式 |
|---|---|---|
| V1 | `AlbumArtBytes` 未验证 | 本次测试曲目无封面。需用带内嵌封面的真实音频（或真实播放器）复测，确认 `byte[]` 能拿到、且切换封面时会触发 |
| V2 | 设置页在补齐 `RepositoryUrl` 后是否不再崩溃 | 已确认元数据写入 DLL，但未再次打开“设置 → 插件”页面实测（避免再次打断宿主）。建议人工点开一次确认 |
| V3 | 优雅退出时 `OnShutdownAsync` 是否会被调用 | 本次全部通过 `Stop-Process`/崩溃终止，未走正常退出路径。源码上 `PluginService` 不是 `IDisposable`，`Program.DisposeServices()` 只释放 DI 单例 → **推断不会调用**，需实测确认 |
| V4 | 更可靠的“宿主就绪”判定 | 当前版本无公开信号。建议 LyricCast 采用“首个客户端请求时懒解析 + 解析后缓存”，而不是依赖任何延时 |
| V5 | 提前构造 `GsmtcService` 的长期副作用 | 本次未观察到异常，但构造时机确实被提前（§8.2）。建议按 B 模式实现，并观察真实播放器（QQ 音乐/网易云）下是否出现会话丢失或重复初始化 |
| V6 | `CurrentPosition` 更新间隔在真实播放器下的表现 | 本次为自建会话，实测 ~6s；真实播放器（尤其开了“时间轴同步”的）可能不同，需分别测量后再定插值参数 |
| V7 | `.blp` 经宿主设置页安装的完整流程 | 本次是“解压后目录直接部署”，未走 UI 安装；建议安装一次确认（安装逻辑只是解压到 pending 再移动） |
| V8 | DevTools 对新增依赖的裁剪行为 | 本工程刻意绕开 DevTools；若正式插件改用 `PackageReference`（例如 `CommunityToolkit.Mvvm` 强引用），仍需按调查报告 E8 的方式检查 `.blp` 清单 |
| V9 | 重新启用后的“重复初始化”语义 | `InitializeAsync` 会被再次调用、但 `_isDisposed` 不复位。LyricCast 需自行保证 `OnInitializeAsync` 幂等（先停掉上一次的运行态资源） |

---

## 附：证据文件索引

| 文件 | 内容 |
|---|---|
| `LyricCast.HostProbe\TestLogs\probe-runA-immediate.log` | 立即解析（服务获取、程序集路径、首次运行） |
| `LyricCast.HostProbe\TestLogs\probe-runB-deferred.log` | 延后解析（与宿主构造时序对比） |
| `LyricCast.HostProbe\TestLogs\probe-runC-media.log` | 真实媒体会话下的属性变化全量日志 |
| `LyricCast.HostProbe\TestLogs\probe-runD-lifecycle.log` | 禁用/启用/再禁用/残留复现 |
| `LyricCast.HostProbe\TestLogs\probe-runC-media-partial.log` | 首版媒体工具（元数据未生效）的对照记录 |
| `LyricCast.HostProbe\Dist\LyricCast.HostProbe.v0.1.0.blp` | 发布包（3 个文件，无宿主 DLL） |

宿主侧日志：`C:\Users\Frandre\AppData\Local\Packages\37412.BetterLyrics_rd1g0rsrrtxw8\LocalCache\logs\log-20261208.txt`（本报告引用的 12:14–12:24 段落）。
