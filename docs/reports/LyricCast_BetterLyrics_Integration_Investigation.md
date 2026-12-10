# LyricCast × BetterLyrics 宿主集成机制调查报告

- 调查对象：BetterLyrics 宿主（`E:\GitRepo\LyricCast\BetterLyrics\src\BetterLyrics.DotNet`）与 LyricCast 插件项目（`E:\GitRepo\LyricCast\LyricCast`）
- 调查方式：源码静态分析 + 项目文件/打包产物分析 + 隔离进程内的程序集解析与类型身份实验（未修改宿主与插件源码）
- 调查日期：2026-12-08
- 结论强度约定：
  - **【已验证】** = 本次在隔离进程中实测得到，附命令输出
  - **【源码证实】** = 有明确源码行号支撑
  - **【推断】** = 由 CLR 规则 + 源码推导，尚未在真实宿主进程中运行验证

---

## 1. 调查摘要

### 1.1 直接回答任务中的核心问题

> 在不修改 BetterLyrics 宿主源码的前提下，LyricCast 能否通过官方插件机制取得宿主已创建的 `IGsmtcService` 实例，并持续监听 `CurrentSongInfo`、`CurrentLyricsData`、`CurrentPosition`、`CurrentIsPlaying`？

**结论：可以，但不是通过“官方 SDK 公开的播放状态接口”，而是通过宿主已经配置好的全局服务定位器 `CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default` 取得宿主 DI 容器中的 `IGsmtcService` 单例，再订阅其 `INotifyPropertyChanged`。**

该结论成立依赖三个硬性前提：

1. 插件发布包内**不得包含** `BetterLyrics.Core.dll`、`BetterLyrics.Sdk.dll`、`CommunityToolkit.Mvvm.dll` 等宿主已有程序集；
2. 插件必须编译期对齐宿主的 `BetterLyrics.Core` 公开 API（宿主升级需重新编译）；
3. 插件必须在宿主管线中运行（`AssemblyLoadContext.Default` 回退），否则类型身份与静态成员身份都会分裂。

第 1 条不是“建议”而是“必须”：本次实验证明，只要插件目录里出现 `BetterLyrics.Sdk.dll`，宿主 `PluginService` 的 `typeof(IPlugin).IsAssignableFrom(t)` 判断就会返回 `false`，插件**根本不会被加载**（详见 §4.4）。同理，插件的 `Ioc.Default` 若是另一份 `CommunityToolkit.Mvvm` 副本，则是另一个未配置的静态实例，取服务直接抛 `InvalidOperationException`（详见 §2.4）。

### 1.2 分项结论

| 问题 | 结论 |
|---|---|
| 是否存在官方插件可直接使用的播放状态接口？ | **不存在**。SDK 只有 `IPluginContext`（`PluginDirectory` / `AIService` / `Localizer` / `Configurator`），扩展点只有 `ILyricsSource`、`ILyricsTranslator`、`ILyricsTransliterator` |
| 是否可以获取 `IGsmtcService` 实例？ | **可以**：`Ioc.Default.GetService(typeof(IGsmtcService))`，宿主在 `Program.ConfigureServices()` 中已注册单例并把该 `ServiceProvider` 灌入 `Ioc.Default` |
| 是否可以安全引用 BetterLyrics.Core？ | **可以，但只能“编译期引用 + 运行期共享宿主实例”**。打包/输出目录必须不含 `BetterLyrics.Core.dll`，否则插件 ALC 会加载私有副本，导致 `IPlugin` / 消息类型 / `IGsmtcService` 类型身份不一致 |
| 是否存在 Messenger 监听方案？ | **存在**：`CurrentSongInfoChangedMessage` / `CurrentLyricsDataChangedMessage` / `CurrentPositionChangedMessage` / `CurrentIsPlayingChangedMessage` / `AlbumArtBytesChangedMessage` 均为 `public sealed`，位于 Core。但只有“变化通知”，没有初始快照；且外部播放器走默认通道、内置播放器走 `"BuiltInGsmtc"` 通道 |
| 宿主是否提供 HTTP / WebSocket / IPC 对外数据接口？ | **没有任何对外数据接口**。仅有一个 **入站** 的 Windows 小组件命名管道命令服务器（`play/pause/next/prev`），以及一个 JSON 快照文件（`widget-state.json`） |
| 最推荐的集成路线？ | **DevTools `.blp` 打包（自动裁剪宿主程序集）+ 通过 `Ioc.Default` 取 `IGsmtcService`/`IBuiltInGsmtcService` + 订阅 `PropertyChanged`**；小组件快照文件只作为降级/兜底 |

### 1.3 一句话风险

这条路线依赖两个**非契约**事实：`Ioc.Default` 被宿主配置、`IGsmtcService` 被注册为单例。二者当前都成立且被 Core 自身大量使用（Core 内部也靠 `Ioc.Default` 取服务），但都不是 SDK 的正式承诺；宿主未来若移除 `Ioc.Default` 或改变服务注册，LyricCast 需要同步修改。

---

## 2. DI 容器调查结果

### 2.1 容器创建位置

`BetterLyrics.WinUI3\Program.cs`：

- 第 47 行：`private static ServiceProvider? _serviceProvider;` —— 容器字段，**private static，无公开 getter**
- 第 78 行：`ConfigureServices();`
- 第 293–403 行：`ConfigureServices()` 方法
- 第 299 行：`var services = new ServiceCollection()`
- 第 398–399 行：

```csharp
_serviceProvider = services.BuildServiceProvider();
Ioc.Default.ConfigureServices(_serviceProvider);
```

- 第 408–415 行：`DisposeServices()`（`public static`，但只用于释放，不暴露容器）

### 2.2 DI 注册位置（与播放状态相关的部分）

`Program.cs` 第 309–349 行，关键三行：

```csharp
.AddSingleton<ISettingsService, SettingsService>()      // 324
.AddSingleton<ISmtcService, SmtcService>()              // 325
.AddSingleton<IGsmtcService, GsmtcService>()            // 326  ← 外部播放器
.AddSingleton<IBuiltInGsmtcService, BuiltInGsmtcService>() // 327 ← 内置播放器
```

另外：`IPluginService`（337）、`IWidgetLiveStateService`（349）、`INowPlayingNotificationService`（360）。

### 2.3 是否存在全局访问入口

**存在，且是全项目唯一的通用入口：`CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default`。**

- 【源码证实】`Program.cs:399` 把宿主 `ServiceProvider` 注入 `Ioc.Default`。
- 【源码证实】宿主 App 层几乎所有服务获取都走 `Ioc.Default.GetRequiredService<T>()`（`App.xaml.cs` 134–261 行有 20 余处）。
- 【源码证实】Core 自身也在字段初始化时用 `Ioc.Default` 取服务，例如：
  - `GsmtcServiceBase.cs:42-46`：`Ioc.Default.GetRequiredService<IMediaManagerProvider>()`、`IMonitorProvider`
  - `GsmtcService.cs:34-35`：`Ioc.Default.GetRequiredService<IUniversalMemoryReaderProvider>()`
  - `LyricsDataExtensions.cs:10`：静态字段即取 `ILocalizationService`
- 【源码证实】全仓仅两处调用 `Ioc.Default.ConfigureServices`：`Program.cs:399`（生产）与 `BetterLyrics.Core.Tests\TestBootstrap.cs:47`（测试）。**不存在** `Host.Services`、`App.Services`、`Services.GetService` 之类的其它入口。
- 【源码证实】`Ioc` 来自 `CommunityToolkit.Mvvm`（`BetterLyrics.Core.csproj:19`，`CommunityToolkit.Mvvm 8.4.2`）。
- 【已验证】用反射读取宿主 `publish\win-x64\CommunityToolkit.Mvvm.dll`：

```
Assembly: CommunityToolkit.Mvvm, Version=8.4.0.0, Culture=neutral, PublicKeyToken=4aff67a105548ee2
Type: CommunityToolkit.Mvvm.DependencyInjection.Ioc
prop:   Ioc Default
method: get_Default()
method: GetService(Type serviceType)
method: GetService()
method: GetRequiredService()
method: ConfigureServices(IServiceProvider serviceProvider)
```

即：`Ioc.Default` 是**公开静态属性**，`GetService(Type)` / `ConfigureServices(IServiceProvider)` 都是**公开 API**。插件不需要任何反射或特殊权限即可调用。

### 2.4 插件是否真的能访问到“同一个” Ioc

关键不在“能不能写这行代码”，而在“拿到的是哪一个 `CommunityToolkit.Mvvm` 实例”。

【已验证】在隔离进程中把同一份 `CommunityToolkit.Mvvm.dll` 再加载一次（独立 `AssemblyLoadContext`）后实测：

```
[1] Ioc type assembly: ...\bin\Debug\net10.0\CommunityToolkit.Mvvm.dll
[2] unconfigured GetService threw InvalidOperationException: The service provider has not been configured yet.
[3] same Ioc Type object? False
[4] same Ioc.Default instance? False
[5] duplicate GetService threw InvalidOperationException: The service provider has not been configured yet.
[6] after ConfigureServices, GetService => probe
```

含义：

- 同一份 DLL 被加载两次 = 两个 `Ioc` 类型对象、两个 `Default` 静态实例（`[3]`、`[4]` 均为 `False`）。
- 未配置的那个副本取服务会**直接抛异常**，不会静默返回 `null`（`[2]`、`[5]`）。
- 只要插件使用宿主那一份（不携带副本），`Ioc.Default` 就是宿主已配置的实例，能正常解析服务（`[6]`）。

因此插件侧有两种写法：

1. **强类型**：`<PackageReference Include="CommunityToolkit.Mvvm" ... />` + `ExcludeAssets="runtime"`（不复制 DLL、不写入 deps 运行时资产），代码里直接 `Ioc.Default.GetService(typeof(IGsmtcService))`；
2. **零依赖反射**：`Type.GetType("CommunityToolkit.Mvvm.DependencyInjection.Ioc, CommunityToolkit.Mvvm")` → `GetProperty("Default")` → `GetService(Type)`。这种方式连编译期依赖都没有，天然走 `Default` ALC 回退。

两种方式的前提相同：**插件发布包中不能出现 `CommunityToolkit.Mvvm.dll`**。

### 2.5 生命周期与时序

- 【源码证实】容器在 `Program.Main` → `Application.Start` 回调里创建（`Program.cs:68-90`，`ConfigureServices()` 在 78 行），早于 `new App()`（86 行）。
- 【源码证实】插件加载发生在 `App.InitAppServicesAsync()`：`App.xaml.cs:238-239`

```csharp
var pluginService = Ioc.Default.GetRequiredService<IPluginService>();
await pluginService.LoadPluginsAsync();
```

此时容器早已构建完成，`Ioc.Default` 可用。✔

- 【源码证实】`IWidgetLiveStateService.Initialize()` 在插件加载之后（`App.xaml.cs:253`），`NowPlayingWindow` 等窗口则在更后面的 `HandleNormalLaunch()`（124–191 行）里打开。

**推论（需要在真实宿主验证）**：插件 `OnInitializeAsync` 执行时，`GsmtcService`（单例、首次解析才构造）**很可能尚未被创建**。若插件在此处同步解析 `IGsmtcService`，会把它的构造时机提前到 `InitAppServicesAsync` 中段（其构造函数里会执行 `Initialize()` → `InitMediaManager()`），可能改变宿主初始化顺序。建议插件延后解析（见 §7.5）。

---

## 3. PluginContext 调查结果

### 3.1 插件上下文暴露了什么

`BetterLyrics.Sdk\Interfaces\Plugins\IPluginContext.cs`（第 3–16 行）：

```csharp
public interface IPluginContext
{
    string PluginDirectory { get; }
    IAIService? AIService { get; }
    ILocalizer Localizer { get; }
    IConfigurator Configurator { get; }
}
```

`PluginBase<TConfig>`（`PluginBase.cs:9`、`99-115`）只把这些东西交给插件：`Context`、`Config`、`InitializeAsync` / `DisposeAsync` 生命周期；`Context` 在构造函数中不可用（16–18 行显式抛异常）。

### 3.2 是否存在间接服务访问路径

`PluginContext.cs`（第 6–25 行）实现如下：

```csharp
public class PluginContext : IPluginContext
{
    private readonly IPluginService _pluginService;
    ...
    public IAIService? AIService => _pluginService.GetPlugin<IAIService>();
    public ILocalizer Localizer { get; }
    public IConfigurator Configurator { get; }
}
```

- 它**不持有** `IServiceProvider`，也不持有任何宿主服务。
- `AIService` 是 `IPluginService.GetPlugin<IAIService>()` —— 返回的是“某个实现了 `IAIService` 的**插件**”，不是宿主服务。这也是它可为 `null` 的原因。
- `PluginContext` 上还有一个 `Dictionary<string, object> Settings`（19 行），但**不在 `IPluginContext` 接口里**，插件通过 SDK 编译拿不到。

### 3.3 PluginService 的公开能力

`IPluginService`（接口全文 3–32 行）+ `PluginService.cs`：

| 成员 | 作用 | 能否取宿主服务 |
|---|---|---|
| `GetPlugin<T>()`（32–42） | 在 `AppSettings.PluginsInfo` 中找“已启用、已初始化”的插件实例 | **不能**，只是插件实例查找 |
| `LoadPluginsAsync()`（44–82） | 扫描插件目录并初始化 | 不能 |
| `InstallPlugin` / `UninstallPlugin` / `TogglePluginAsync` | 安装/卸载/启停 | 不能 |
| `SetSettingItem` / `GetSettingItem` | 读写当前插件配置 | 不能 |
| `GetPluginHashedId` / `GetPluginId` | 插件 ID ↔ 整数映射（歌词源 UI 用） | 不能 |

`GetPlugin<T>()` 的实现（32–42 行）明确只查 `PluginsInfo`，**不是** `IServiceProvider.GetService`。任务书里的提醒成立。

### 3.4 已排除的方案

- ❌ 构造函数注入宿主服务：`PluginService.LoadPluginAssembly` 用 `Activator.CreateInstance(type)`（`PluginService.cs:280`）。
- ❌ 从 `IPluginContext` 取 `IServiceProvider`：接口没有，实现类也没有。
- ❌ 宿主提供“插件服务访问扩展方法”：SDK 全目录只有 `PluginBase`、`PluginConfigBase`、`SettingBuilder`、若干 `SettingDef`、`ILyricsSource/Translator/Transliterator`、`IAIService`、`ILocalizer`、`IConfigurator`，**没有任何 DI 相关 API**。

### 3.5 仍然存在的间接路径

1. `Ioc.Default`（§2）—— 与 `PluginContext` 无关，属于进程级全局静态，插件代码在任何地方都能调用；
2. `WeakReferenceMessenger.Default`（§5）；
3. `PluginService.GetPlugin<T>()` —— 只能用于“取其它插件”，例如将来若有人写一个“状态广播插件”，可被 LyricCast 用这个接口拿到。当前无实用价值。

---

## 4. 程序集加载调查结果

### 4.1 PluginLoadContext 的工作机制

`PluginLoadContext.cs`（全文 6–31 行）：

```csharp
public class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;

    public PluginLoadContext(string pluginPath) : base(true)      // 10: collectible
    {
        _resolver = new AssemblyDependencyResolver(pluginPath);   // 12
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var assemblyPath = _resolver.ResolveAssemblyToPath(assemblyName);
        if (assemblyPath != null) return LoadFromAssemblyPath(assemblyPath); // 18
        return null;                                               // 20-21: 回退默认 ALC
    }
    ...
}
```

要点：

- 每个插件一个 **collectible** ALC；
- 依赖解析只看**插件自己的 `*.deps.json`**；
- 解析失败的依赖返回 `null` → 回退到 `AssemblyLoadContext.Default`（即宿主已加载程序集）。

`PluginService.LoadPluginAssembly`（267–294 行）：

```csharp
var context = new PluginLoadContext(dllPath);            // 269
var assembly = context.LoadFromAssemblyPath(dllPath);    // 273
var type = assembly.GetExportedTypes()
    .FirstOrDefault(t => typeof(IPlugin).IsAssignableFrom(t) && !t.IsAbstract); // 275-277
if (type == null) return null;                           // 278
return (IPlugin?)Activator.CreateInstance(type);         // 280
```

`typeof(IPlugin)` 是**宿主 ALC（Default）里的 SDK 类型**。这就是类型身份问题的判定点。

### 4.2 项目与目标框架

| 项目 | TargetFramework | 关键依赖 |
|---|---|---|
| `BetterLyrics.Core.csproj` | `net10.0;net10.0-windows10.0.26100.0`（第 4 行） | `CommunityToolkit.Mvvm 8.4.2`、`Microsoft.Extensions.Logging 11`、`Microsoft.Extensions.Http 11`、`SixLabors.ImageSharp`、`NAudio`、`Microsoft.Data.Sqlite`、`LiteDB`、`Serilog` 等约 25 个包；`ProjectReference` → `BetterLyrics.Sdk`（45–47 行） |
| `BetterLyrics.Sdk.csproj` | 同上（第 4 行） | 仅 `NLanguageTag 4.1.2`（25 行） |
| LyricCast 插件（当前为模板项目） | `net10.0`（第 4 行），`EnableDynamicLoading=true`（7 行） | `BetterLyrics.Sdk 1.0.0`、`BetterLyrics.DevTools 1.0.1`（26–27 行） |

关于“Core 是否依赖 WinUI / Windows App SDK”：

- Core **本身不直接依赖** WinUI 或 Windows App SDK（csproj 里没有）；它通过 `net10.0-windows10.0.26100.0` TFM 使用 `Windows.Storage`（`PathHelper.cs:8-9` 用 `#if WINDOWS` 区分）、GSMTC（`Windows.Media.Control`）等 Windows SDK 投影。
- 但 Core 的第三方依赖很重，且大量服务实现（`GsmtcService`、`WidgetLiveStateService`、`DiscordService`…）都是完整实现。
- 因此“把 Core 当普通 NuGet 库塞进插件”会带来巨大的依赖复制和版本冲突风险；正确姿势是**共享宿主实例**。

### 4.3 当前的打包链路：DevTools 会裁剪宿主已有程序集

`BetterLyrics.DevTools`（用户级 NuGet 包）通过 MSBuild Target 在 `Build` 之后运行：

`C:\Users\Frandre\.nuget\packages\betterlyrics.devtools\1.0.1\build\BetterLyrics.DevTools.targets`

```xml
<Target Name="RunBetterLyricsDevTools" AfterTargets="Build">
    <BetterLyricsBuildTask ProjectDir="$(ProjectDir)" HostSlnDir="$(BetterLyricsHostDir)" />
</Target>
```

从 `tasks\BetterLyrics.DevTools.dll` 提取到的字符串（节选）：

```
Executing smart dependency trimming and .blp packaging...
Host deps.json file not found.
Host solution directory is invalid or does not exist:
Host JSON parsing failed (
Successfully packed! Trimmed ... redundant dependencies. Output: ...
), falling back to full packaging.
BetterLyrics.Core.dll / BetterLyrics.WinUI3.deps.json / BetterLyrics.deps.json
```

即：**DevTools 读取宿主目录下的 deps.json，把“宿主已经提供的程序集”从插件包中裁掉**；找不到宿主 deps.json 时退回“全量打包”。

当前模板插件的 `.blp` 内容（实际解压结果）：

```
BetterLyrics.Plugins.Template.deps.json
BetterLyrics.Plugins.Template.dll
BetterLyrics.Plugins.Template.runtimeconfig.json
Langs/*.json
```

**不含 `BetterLyrics.Sdk.dll`**，而 `bin\Debug\net10.0\` 里是**有** `BetterLyrics.Sdk.dll` 的。也就是说：

> `bin` 输出目录 ≠ 可部署的插件目录。直接拷 `bin` 会带上 SDK 副本，**插件将无法被宿主识别**（见 4.4）。必须以 `.blp` 或手工裁剪后的目录为部署单位。

`.blp` 内的 `deps.json` 仍然保留 SDK 条目（`BetterLyrics.Sdk/1.0.0` → `lib/net10.0/BetterLyrics.Sdk.dll`），只是文件不存在。

### 4.4 实际解析行为（已实测）

用与 `PluginLoadContext` 完全相同的 `AssemblyDependencyResolver` 逻辑，对两种插件目录做解析：

```
=== no-sdk（.blp 解压目录，无 BetterLyrics.Sdk.dll）===
  BetterLyrics.Sdk     -> <null>
  BetterLyrics.Core    -> <null>
  CommunityToolkit.Mvvm-> <null>
=== with-sdk（bin 目录，根目录放了 BetterLyrics.Sdk.dll）===
  BetterLyrics.Sdk     -> ...\with-sdk\BetterLyrics.Sdk.dll
  BetterLyrics.Core    -> <null>
  CommunityToolkit.Mvvm-> <null>
```

进一步在隔离进程中用“模拟宿主 + 模拟 `PluginLoadContext`”加载真实模板插件 DLL（宿主 SDK 为 `1.0.3.0`，插件编译时引用 `1.0.0.0`）：

```
=== A: plugin dir without BetterLyrics.Sdk.dll ===
[7] found IPlugin implementation: BetterLyrics.Plugins.Template.Plugin
[8]  Plugin type assignable to host IPlugin? True
[8b] Plugin type's IPlugin assembly: ...\lyriccast-ioc-probe\bin\Debug\net10.0\BetterLyrics.Sdk.dll

=== B: plugin dir with BetterLyrics.Sdk.dll ===
[8]  Plugin type assignable to host IPlugin? False
[8b] Plugin type's IPlugin assembly: ...\lyriccast-alc-probe\with-sdk\BetterLyrics.Sdk.dll
```

结论【已验证】：

1. 插件目录无 SDK DLL → 解析返回 `null` → 回退 Default ALC → **与宿主共享同一份 `BetterLyrics.Sdk` 类型**，`IsAssignableFrom` 为 `True`，插件可加载；
2. 插件目录有 SDK DLL → 插件 ALC 加载私有副本 → **类型身份不同**，`IsAssignableFrom` 为 `False`，`LoadPluginAssembly` 返回 `null`，插件被**静默跳过**：`PluginService.cs:64-65` 只有 `if (plugin == null) continue;`，既不会崩溃，也**不会写任何日志**（排查时极具迷惑性）；
3. 版本不同（1.0.0 与 1.0.3）不影响回退：Default ALC 返回更高版本的宿主 SDK，低版本请求被接受。

### 4.5 类型身份风险的完整清单

同一机制对以下程序集同样成立，**它们都必须由宿主提供，插件不得携带**：

| 程序集 | 后果 |
|---|---|
| `BetterLyrics.Sdk.dll` | 插件不会被加载（`IsAssignableFrom` 失败） |
| `BetterLyrics.Core.dll` | 若同时引用 `IPlugin` 与 Core，要么加载失败；即使强行加载，`Ioc`/Messenger 的 Core 消息类型 / `IGsmtcService` 也会是另一套类型，`GetService(typeof(IGsmtcService))` 必然拿不到宿主单例 |
| `CommunityToolkit.Mvvm.dll` | `Ioc.Default` 是另一个未配置实例（抛 `InvalidOperationException`）；`WeakReferenceMessenger.Default` 也是另一个实例，收不到宿主消息 |
| `Microsoft.Extensions.DependencyInjection(.Abstractions)` | 一般无直接危害（少用），但会造成装配重复 |

`BetterLyrics.Core` 的 AssemblyVersion 恒为 `1.0.0.0`（本次实测宿主 `publish\win-x64\BetterLyrics.Core.dll` → `1.0.0.0`），**不能用版本号判断宿主是否升级**，这是兼容性上必须注意的点。

### 4.6 推荐的程序集引用与部署策略

1. **编译期**：直接 `Reference` 宿主输出目录的 `BetterLyrics.Core.dll`（`HintPath` + `Private=false`），或 `ProjectReference` 到 `..\BetterLyrics\src\BetterLyrics.DotNet\BetterLyrics.Core\BetterLyrics.Core.csproj` 但把输出复制关掉；
2. **运行期**：核心程序集一律走 Default ALC 回退，**插件目录中不得出现** `BetterLyrics.Core.dll`、`BetterLyrics.Sdk.dll`、`CommunityToolkit.Mvvm.dll`；
3. **分发**：只用 `.blp`（DevTools 自动修剪），不要直接分发 `bin`；
4. **自检**：插件初始化时检查 `typeof(IGsmtcService).Assembly.Location` 是否等于宿主目录下的 `BetterLyrics.Core.dll`（而不是插件目录），不一致就直接停用并写日志，避免“静默拿到错误实例”。

---

## 5. Messenger 调查结果

### 5.1 可用消息清单

全部位于 `BetterLyrics.Core\Messages\Playback\`，均为 `public sealed`，继承 `CommunityToolkit.Mvvm.Messaging.Messages.ValueChangedMessage<T>`：

| 消息名称 | 可见性 | 内容 | 发送位置 | 插件可否监听 |
|---|---|---|---|---|
| `CurrentSongInfoChangedMessage` | public sealed | `SongInfo` | `GsmtcServiceBase.cs:283-284` | 可（需类型身份一致） |
| `CurrentLyricsDataChangedMessage` | public sealed | `LyricsData?` + `IsPresentationChange` | `GsmtcServiceBase.LyricsUpdater.cs:27-28` | 可 |
| `CurrentPositionChangedMessage` | public sealed | `TimeSpan` | `GsmtcServiceBase.cs:889-893` | 可 |
| `CurrentIsPlayingChangedMessage` | public sealed | `bool` | `GsmtcServiceBase.cs:883-887` | 可 |
| `AlbumArtBytesChangedMessage` | public sealed | `byte[]?` | `AlbumArtUpdater.cs:32`、`186` | 可 |
| `CurrentMediaSourceProviderChangedMessage` | public sealed | `MediaSourceProviderInfo?` | `GsmtcServiceBase.cs:895-899` | 可 |
| `SongScrobbledMessage` | public sealed | `bool` | `GsmtcServiceBase.cs:280-281` | 可（与副屏无关） |

### 5.2 通道（token）机制

`GsmtcServiceBase.cs:151-162`：

```csharp
private void SendMessage<TMessage>(TMessage message) where TMessage : class
{
    var token = MessageToken;
    if (token == null) WeakReferenceMessenger.Default.Send(message);
    else WeakReferenceMessenger.Default.Send(message, token);
}
```

- `MessageToken` 基类默认为 `null`（99 行）→ `GsmtcService`（外部播放器）**发到默认通道**；
- `BuiltInGsmtcService` 覆写为 `GsmtcMessageToken.BuiltIn`（`BuiltInGsmtcService.cs:30`，常量值 `"BuiltInGsmtc"`，`GsmtcMessageToken.cs:8`）→ 内置播放器**发到命名通道**。
- 宿主自己就是这么用的：`NowPlayingBarViewModel` 走默认通道（`:21`、`:425`），`NowPlayingCanvas` 显式注册 `"BuiltInGsmtc"` 通道（`NowPlayingCanvas.xaml.cs:1114-1116`）。

### 5.3 插件能否监听

技术上可以，前提与 §4 相同（`CommunityToolkit.Mvvm` + Core 消息类型必须与宿主同源）。此时：

```csharp
WeakReferenceMessenger.Default.Register<CurrentSongInfoChangedMessage>(this, (r, m) => { ... });
WeakReferenceMessenger.Default.Register<CurrentSongInfoChangedMessage, string>(this, GsmtcMessageToken.BuiltIn, ...);
```

**阻碍与不足**：

1. **没有初始快照**：Messenger 只在“变化时”推送。插件启动（或热重启）后，直到下一次属性变化前拿不到任何状态 —— 而 `CurrentPosition` 每秒都在变，另当别论；但 `CurrentLyricsData` 可能长时间不变，会一直空着。必须在注册后主动取一次状态 —— 那还是得用 `Ioc.Default` 取 `IGsmtcService`。
2. **双通道**：内置播放器与外部播放器的消息不会互相串台，插件必须同时订阅两个通道（或在取到服务实例后直接读属性，绕开这个问题）。
3. **类型身份**：消息类型在 Core，`WeakReferenceMessenger.Default` 在 `CommunityToolkit.Mvvm`，两者都必须共享宿主实例，否则 `Register` 成功但永远收不到（不同 Messenger 实例 + 不同类型键）。

结论：**Messenger 适合作为“变化触发”，不适合作为“状态来源”**。推荐做法是直接用 `IGsmtcService`（属性 + `INotifyPropertyChanged`），Messenger 只在需要“歌词呈现更新”这种细分信号时作为补充。

---

## 6. 候选集成方案对比

| 方案 | 是否需要修改宿主 | 实现难度 | 稳定性 | 主要风险 |
|---|---|---|---|---|
| ① 官方 SDK 接口（`ILyricsSource` 等） | 否 | 低 | 高 | **不提供任何播放状态**，无法满足 LyricCast 需求 |
| ② 通过 `Ioc.Default` 取宿主 DI 服务（`IGsmtcService`） | 否 | 中 | 中 | 非 SDK 契约；依赖“不携带重复程序集”；Core API 漂移 |
| ③ 强类型引用 `BetterLyrics.Core` | 否 | 中 | 中 | 必须与宿主同版本编译；打包必须裁剪；Core 版本号恒为 1.0.0.0，无法自动识别宿主升级 |
| ④ `WeakReferenceMessenger` 监听 | 否 | 中 | 中低 | 只有变化通知、无初始快照、双通道、类型身份 |
| ⑤ 本地 IPC / HTTP（宿主侧） | **是**（宿主当前不存在此类接口） | 高 | — | 等于改宿主；违背项目约束 |
| ⑥ 监听小组件快照文件（`widget-state.json`） | 否 | 低 | 中 | 仅 Win11 22H2+；只有当前 ±2 行歌词与译文；无完整歌词；心跳 15s；依赖宿主开关与小组件可用性 |
| ⑦（组合）插件自带局域网 HTTP 服务 + ②/④/⑥ 作为数据源 | 否 | 中 | 中高 | 宿主运行时无 ASP.NET Core（不可用 Kestrel）；`HttpListener` 监听非 localhost 需 URL ACL/管理员；插件生命周期管理 |

---

## 7. 最终推荐方案

### 7.1 为什么推荐

- 只有方案 ② 能同时满足：**不修改宿主**、**拿到完整数据**（歌曲 / 播放状态 / 进度 / 完整 `LyricsData`（含初级/二级/三级文本与逐字音节） / 封面字节）；
- 宿主已经把“全局服务定位器”作为自己的基础设施（Core 内部 20+ 处使用），短期内不会消失；
- 方案 ⑥ 可以作为“② 不可用时的降级”，但信息量不足以支撑歌词副屏（只有当前行前后各 2 行）。

### 7.2 需要引用哪些程序集

编译期：

| 引用 | 用途 | 运行时是否随插件分发 |
|---|---|---|
| `BetterLyrics.Sdk`（建议对齐 1.0.3） | `IPlugin` / `PluginBase` / `ILyricsSource` | **否**（DevTools 自动裁剪） |
| `BetterLyrics.Core`（`HintPath` 指向宿主输出，`Private=false`） | `IGsmtcService`、`SongInfo`、`LyricsData`、`LyricsLine` | **否** |
| `CommunityToolkit.Mvvm`（`ExcludeAssets="runtime"`） | `Ioc.Default`、`ObservableObject` 基类 | **否** |
| `Microsoft.Extensions.DependencyInjection.Abstractions` / `NLanguageTag` 等 | 仅为编译 | 否（若被 Core 的公开签名需要） |

> 校验手段：发布后检查 `.blp` 内文件清单，确认**不含** `BetterLyrics.Core.dll`、`BetterLyrics.Sdk.dll`、`CommunityToolkit.Mvvm.dll`。这是硬门槛。

### 7.3 如何取得服务实例

```csharp
// 外部播放器（网易云 / QQ 音乐 / Spotify …）
var gsmtc   = Ioc.Default.GetRequiredService<IGsmtcService>();

// 内置播放器（BetterLyrics 自己的 Music Gallery）
var builtIn = Ioc.Default.GetRequiredService<IBuiltInGsmtcService>();
```

- 两者都是 `GsmtcServiceBase` 子类，都实现了 `INotifyPropertyChanged` 与同一套属性；
- 宿主侧证据：`Program.cs:326-327`（注册）、`GsmtcServiceBase.cs:69-99`（属性）、`IGsmtcService.cs:16-59`（接口）；
- 若希望完全避免编译期依赖 `CommunityToolkit.Mvvm`，用反射版：`Type.GetType("CommunityToolkit.Mvvm.DependencyInjection.Ioc, CommunityToolkit.Mvvm")` → `GetProperty("Default").GetValue(null)` → `GetMethod("GetService", new[]{typeof(Type)}).Invoke(...)`。

### 7.4 如何监听歌曲、歌词、进度变化

1. 订阅服务级属性变化：
   - `PropertyName ∈ { CurrentSongInfo, CurrentLyricsData, CurrentPosition, CurrentIsPlaying, AlbumArtBytes, CurrentMediaSourceProviderInfo }`
   - 【源码证实】这些都是 `[ObservableProperty]` 生成的属性（`GsmtcServiceBase.cs:69-99`、`LyricsUpdater.cs:24-30`）。
2. 订阅 `CurrentSongInfo` 实例自身的 `PropertyChanged`：宿主会就地修改 `CurrentSongInfo.DurationMs`（`GsmtcServiceBase.cs:478`、`:259`、`:866`），这**不会**触发 `IGsmtcService.CurrentSongInfo` 属性变化，只会触发 `SongInfo` 自己的 `PropertyChanged`。副屏进度条/总时长需要这个。
3. 过滤占位对象：
   - `SongInfoExtensions.Placeholder`（`Title/Artist/Album = "N/A"`，`SongInfoExtensions.cs:11-17`）
   - `LyricsDataExtensions.NotFoundPlaceholder`（`LyricsDataExtensions.cs:116+`）
   - `LyricsData.GetLoadingPlaceholder(...)`（`LyricsDataExtensions.cs:14-20`，切歌瞬间会先写入"加载中"）
   - 判断方式建议与宿主一致：`ReferenceEquals(song, SongInfoExtensions.Placeholder) || string.IsNullOrWhiteSpace(song.Title)`（`WidgetLiveStateService.cs:124-129`）。
4. 歌词内容读取：`CurrentLyricsData.LyricsLines`，每行 `PrimaryText` / `SecondaryText`（翻译）/ `TertiaryText`（音译）以及 `PrimarySyllables` / `SecondarySyllables` / `TertiarySyllables` 提供逐字时间（`LyricsLine.cs:33-43`、`BaseLyrics.StartMs/EndMs`）。
5. 进度精度：`CurrentPosition` 由 Windows SMTC 时间轴事件驱动（`GsmtcServiceBase.cs:469-486`），**不是**固定高频定时器。副屏必须在收到更新后本地插值（`本地时钟 + IsPlaying`），否则会出现 1s 级跳动。

### 7.5 初始化时序处理（重要）

- 插件初始化点：`App.xaml.cs:239`，此时容器已就绪，但 `GsmtcService` 单例**可能尚未构造**；
- 若在 `OnInitializeAsync` 里同步解析 `IGsmtcService`，会提前触发 `GsmtcService` 构造 → `Initialize()` → `InitMediaManager()`（`GsmtcServiceBase.cs:177-186`），把宿主原本在 `App.xaml.cs:253`（`IWidgetLiveStateService.Initialize()` 会解析 `IGsmtcService`）才发生的初始化提前；
- 建议：`OnInitializeAsync` 只做注册与启动本地 HTTP 服务，**把服务解析延后**到 `Task.Run` + 少量延迟，或首个客户端请求时懒加载；
- 同理，若使用小组件快照文件兜底，插件初始化时该文件可能还不存在（`WidgetLiveStateService.Initialize()` 在插件之后），必须容忍“暂时无数据”。

### 7.6 插件关闭与事件解绑

- `OnShutdownAsync` 中：`gsmtc.PropertyChanged -= handler`、`songInfo.PropertyChanged -= handler`、取消 Messenger 注册、停止 HTTP 服务、释放 `CancellationTokenSource`。
- **必须处理的宿主缺陷**：`PluginBase` 用 `_isDisposed` 做幂等，但 `InitializeAsync` **不会**把它复位（`PluginBase.cs:99-115`）。宿主“禁用插件 → 再启用”时（`PluginService.TogglePluginAsync` 143–170 + `InitializePluginsAsync` 198–225）会复用**同一个插件实例**并再次调用 `InitializeAsync`，此时 `_isDisposed` 仍为 `true` —— 之后再关闭时 `DisposeAsync` 会直接 `return`，**`OnShutdownAsync` 不会被调用**。
  - 对策：把“启动/停止”做成显式、可重复调用的方法；在 `OnInitializeAsync` 开头先执行一次“停止上一次运行”的清理；不要依赖 `OnShutdownAsync` 一定被调用。
- 宿主卸载插件时会 `DisposeAsync().AsTask().Wait()`（`PluginService.cs:132`），**在 UI 线程上同步等待**：`OnShutdownAsync` 里不要做会切回 UI 线程的同步等待，否则可能死锁。

### 7.7 是否需要兼容宿主升级

需要，且没有自动化手段：

- `BetterLyrics.Core` 的 AssemblyVersion 恒为 `1.0.0.0`（实测），SDK README 里也只有 `1.0.0 / 1.0.3` 的粗粒度兼容表；
- 建议在 GsmtcService 取到实例后做一次**成员探测**（`GetType().GetProperty("CurrentLyricsData")` 等 + 关键属性类型校验），不匹配时降级为“仅歌曲信息 + 小组件快照”，并写日志；
- 维护“LyricCast 版本 ↔ BetterLyrics 版本”对应表。

### 7.8 网络层（LyricCast 自身实现，与本调查的正交部分）

- 【源码证实】宿主运行时只加载 `Microsoft.NETCore.App` + `Microsoft.WindowsDesktop.App`（`BetterLyrics.WinUI3.runtimeconfig.json`），**没有 `Microsoft.AspNetCore.App`** → 插件里**不能**使用 ASP.NET Core / Kestrel（框架依赖方式）；插件自己的 `runtimeconfig.json` 在宿主进程内不生效。
- 可行方案：`System.Net.HttpListener`（监听 `http://+:port/` 需要 URL ACL 或管理员权限；`http://localhost:port/` 受限本机）或直接 `TcpListener` 实现极简 HTTP/WebSocket。
- 这一层是 LyricCast 的核心功能，本次不展开。

---

## 8. 未解决问题（需要运行验证）

| 编号 | 待验证项 | 建议验证方式 |
|---|---|---|
| V1 | 真实宿主进程中，插件通过 `Ioc.Default.GetRequiredService<IGsmtcService>()` 能否拿到非 null 实例，且与宿主自身使用的是同一对象 | 写一个只读探针插件，在 `OnInitializeAsync` 里取服务并写日志（`ReferenceEquals` + `RuntimeHelpers.GetHashCode`） |
| V2 | 引用 `BetterLyrics.Core` + `CommunityToolkit.Mvvm` 的插件，DevTools 是否会把这两个 DLL 从 `.blp` 中裁掉 | 构造一个引用 Core 的测试插件，构建后解压 `.blp` 检查清单；并检查插件 deps.json 的运行时资产 |
| V3 | 插件目录中残留 `BetterLyrics.Core.dll` 时的真实表现（是否只“静默跳过”，还是抛异常） | 用 §4.4 的方式对本机插件做扩展实验（把 Core.dll 放进插件目录） |
| V4 | 在 `OnInitializeAsync` 里解析 `IGsmtcService` 是否会引起宿主初始化顺序问题（媒体会话、Toast、小组件） | 两种时序（立即解析 / 延迟解析）各跑一次，对比宿主日志与播放状态是否正常 |
| V5 | `CurrentPosition` 的实际更新频率与抖动（SMTC 时间轴事件频率） | 插件内记录 60s 的 `PropertyChanged` 时间戳序列，统计间隔分布 |
| V6 | `HttpListener`/`TcpListener` 在本机的端口占用与 ACL 行为（尤其是否要求管理员） | 用独立控制台程序在非管理员账户下绑定 `http://+:port/` 观察是否 `AccessDenied` |
| V7 | 宿主“禁用→启用”插件后，`PluginBase._isDisposed` 不复位导致 `OnShutdownAsync` 不执行的实际影响面 | 通过 UI 反复启停插件，观察端口/事件是否残留 |
| V8 | 内置播放器（`IBuiltInGsmtcService`）与外部播放器（`IGsmtcService`）同时活跃时，副屏应展示哪一个 | 需要结合宿主 UI 的“当前播放源”语义确认（`GsmtcService.GetCurrentDesiredSession` 的优先级逻辑：`GsmtcService.cs:153-183`） |

> 建议的测试程序方案（**尚未实现，需确认后再做**）：一个独立的 `LyricCast.HostProbe` 插件（只读、不联网），在 `OnInitializeAsync` 中：
> 1. 打印 `typeof(IGsmtcService).Assembly.Location`、`typeof(IPlugin).Assembly.Location`、`Ioc.Default` 的类型所在程序集路径；
> 2. 尝试 `GetService(typeof(IGsmtcService))`，打印实例与 `CurrentSongInfo.Title`；
> 3. 订阅 `PropertyChanged` 并写日志（带时间戳），运行 60s 后输出统计。
>
> 这样可以一次性回答 V1/V4/V5，且不污染 LyricCast 正式工程。

---

## 9. 关键源码证据

> 路径均为绝对路径；`#Lx-Ly` 为行号区间。

### E1. 全局服务定位器的配置（本报告最关键的证据）

- 文件：`E:\GitRepo\LyricCast\BetterLyrics\src\BetterLyrics.DotNet\BetterLyrics.WinUI3\BetterLyrics.WinUI3\Program.cs#L398-L399`
- 代码：

```csharp
_serviceProvider = services.BuildServiceProvider();
Ioc.Default.ConfigureServices(_serviceProvider);
```

- 能证明：宿主把 DI 容器发布到了公开静态服务定位器 `Ioc.Default` 上；任何同进程代码（包括插件）都可以调用 `Ioc.Default.GetService(...)`。
- 不能证明：宿主承诺长期保留该行为（非 SDK 契约）；也不能证明插件一定拿到同一个 `Ioc` 类型实例（取决于程序集加载，见 E8/E9）。

### E2. `IGsmtcService` 的单例注册

- 文件：`...\BetterLyrics.WinUI3\Program.cs#L324-L327`
- 代码：

```csharp
.AddSingleton<ISettingsService, SettingsService>()
.AddSingleton<ISmtcService, SmtcService>()
.AddSingleton<IGsmtcService, GsmtcService>()
.AddSingleton<IBuiltInGsmtcService, BuiltInGsmtcService>()
```

- 能证明：`IGsmtcService` 是进程级单例，`Ioc.Default` 解析到的就是宿主各处使用的那一个。
- 不能证明：其构造时机（首次解析时构造）。

### E3. 插件加载时序

- 文件：`...\BetterLyrics.WinUI3\BetterLyrics.WinUI3\App.xaml.cs#L238-L239`（调用链：`App.xaml.cs:109` → `InitAppServicesAsync` 205 → 239；`IWidgetLiveStateService.Initialize()` 在 253 行）
- 代码：

```csharp
var pluginService = Ioc.Default.GetRequiredService<IPluginService>();
await pluginService.LoadPluginsAsync();
```

- 能证明：插件初始化发生在容器构建之后、小组件服务初始化之前。
- 不能证明：`GsmtcService` 此时是否已存在（它没有在此前被显式解析）。

### E4. 插件上下文的全部能力

- 文件：`...\BetterLyrics.Sdk\Interfaces\Plugins\IPluginContext.cs#L3-L16`；`...\BetterLyrics.Core\Implementations\Services\PluginService\PluginContext.cs#L6-L25`
- 代码：

```csharp
public interface IPluginContext
{
    string PluginDirectory { get; }
    IAIService? AIService { get; }
    ILocalizer Localizer { get; }
    IConfigurator Configurator { get; }
}
```

```csharp
private readonly IPluginService _pluginService;
public IAIService? AIService => _pluginService.GetPlugin<IAIService>();
```

- 能证明：官方插件上下文**没有**任何宿主服务/容器入口；`AIService` 实际是“实现了 `IAIService` 的插件”。
- 不能证明：不存在其它获取宿主服务的途径（见 E1）。

### E5. `GetPlugin<T>` 不是 `GetService`

- 文件：`...\BetterLyrics.Core\Implementations\Services\PluginService\PluginService.cs#L32-L42`
- 代码：

```csharp
public T? GetPlugin<T>() where T : class
{
    var info = _settingsService.AppSettings.PluginsInfo
        .FirstOrDefault(p => p.IsEnabled && p.IsInitialized && p.Plugin is T);
    return info?.Plugin as T;
}
```

- 能证明：它只在 `PluginsInfo` 里查插件实例。
- 不能证明：它能取到宿主任意服务。

### E6. 插件实例由无参构造创建

- 文件：`...\PluginService.cs#L267-L294`
- 代码：

```csharp
var context = new PluginLoadContext(dllPath);
var assembly = context.LoadFromAssemblyPath(dllPath);
var type = assembly.GetExportedTypes()
    .FirstOrDefault(t => typeof(IPlugin).IsAssignableFrom(t) && !t.IsAbstract);
if (type == null) return null;
return (IPlugin?)Activator.CreateInstance(type);
```

- 能证明：不支持构造函数注入；并且**这里就是类型身份判定点**（`typeof(IPlugin)` 来自宿主 ALC）。
- 不能证明：`IsAssignableFrom` 在跨 ALC 时的具体行为（见 E9，已实测）。

### E7. PluginLoadContext 的回退语义

- 文件：`...\BetterLyrics.Core\Implementations\Services\PluginService\PluginLoadContext.cs#L6-L31`
- 代码：

```csharp
protected override Assembly? Load(AssemblyName assemblyName)
{
    var assemblyPath = _resolver.ResolveAssemblyToPath(assemblyName);
    if (assemblyPath != null) return LoadFromAssemblyPath(assemblyPath);
    return null;
}
```

- 能证明：插件依赖解析失败时回退到 `AssemblyLoadContext.Default`（宿主程序集）。
- 不能证明：`AssemblyDependencyResolver` 对“包类型 runtime 资产”的具体探测细节（见 E8/E9，已实测）。

### E8. 打包裁剪机制

- 文件：`C:\Users\Frandre\.nuget\packages\betterlyrics.devtools\1.0.1\build\BetterLyrics.DevTools.targets`；`...\tasks\BetterLyrics.DevTools.dll`（字符串）
- 关键字符串：`Executing smart dependency trimming and .blp packaging...`、`Host deps.json file not found.`、`Successfully packed! Trimmed ... redundant dependencies.`、`falling back to full packaging.`
- 实测产物：`Dist\BetterLyrics.Plugins.Template.v1.0.0.blp` 内**没有** `BetterLyrics.Sdk.dll`，而 `bin\Debug\net10.0\` 内有。
- 能证明：`.blp` 会裁掉宿主已有程序集，`bin` 目录不能直接部署。
- 不能证明：裁剪名单是否覆盖 `BetterLyrics.Core.dll` 与 `CommunityToolkit.Mvvm.dll`（需 V2 验证）。

### E9. 跨 ALC 的类型身份（实测输出）

- 实验路径：`C:\Users\Frandre\AppData\Local\Temp\lyriccast-ioc-probe`（临时目录，**未进入仓库**）
- 输出：

```
=== A: plugin dir without BetterLyrics.Sdk.dll ===
[7] found IPlugin implementation: BetterLyrics.Plugins.Template.Plugin
[8] Plugin type assignable to host IPlugin? True
=== B: plugin dir with BetterLyrics.Sdk.dll ===
[8] Plugin type assignable to host IPlugin? False
[8b] Plugin type's IPlugin assembly: ...\with-sdk\BetterLyrics.Sdk.dll
```

- 能证明：同一份 `BetterLyrics.Sdk.dll` 若随插件分发，类型身份即分裂，插件不会被识别。
- 不能证明：在真实宿主中除了这条路径外是否还有其它加载分支（当前源码中只有 `Load` 这一处）。

### E10. `Ioc` 的重复副本与未配置行为（实测输出）

- 输出：

```
[2] unconfigured GetService threw InvalidOperationException: The service provider has not been configured yet.
[3] same Ioc Type object? False
[4] same Ioc.Default instance? False
[5] duplicate GetService threw InvalidOperationException: The service provider has not been configured yet.
[6] after ConfigureServices, GetService => probe
```

- 能证明：`CommunityToolkit.Mvvm.dll` 被复制进插件会导致 `Ioc.Default` 是另一个未配置实例。
- 不能证明：宿主是否会在别处二次调用 `ConfigureServices` 来“修复”这个副本（源码中不存在这样的调用）。

### E11. 播放状态服务的数据面

- 文件：`...\BetterLyrics.Core\Interfaces\Services\IGsmtcService.cs#L16-L59`；`...\GsmtcServiceBase.cs#L69-L99`
- 代码（节选）：

```csharp
[ObservableProperty] public partial bool CurrentIsPlaying { get; private set; }
[ObservableProperty] public partial TimeSpan CurrentPosition { get; private set; }
[ObservableProperty] public partial SongInfo CurrentSongInfo { get; private set; } = SongInfoExtensions.Placeholder;
```

- 能证明：`IGsmtcService` 就是副屏需要的全部状态源，且是 `ObservableObject`（`INotifyPropertyChanged`）。
- 不能证明：`CurrentPosition` 的更新频率（见 E12）。

### E12. 进度更新来源

- 文件：`...\GsmtcServiceBase.cs#L469-L486`（`OnAnyTimelineChangedCore`）、`#L498-L522`（播放状态）、`#L883-L899`（`partial void On...Changed` → `SendMessage`）
- 代码：

```csharp
CurrentPosition = mediaSession?.CurrentTime ?? TimeSpan.Zero;
CurrentSongInfo.DurationMs = mediaSession?.EndTime.TotalMilliseconds ?? 0;
```

- 能证明：进度来自 SMTC 时间轴事件，且 `DurationMs` 是**就地修改**（不触发服务级 `CurrentSongInfo` 变化）。
- 不能证明：事件间隔是否稳定/是否低于 1s（需 V5）。

### E13. 消息发送与通道

- 文件：`...\GsmtcServiceBase.cs#L151-L162`、`#L883-L899`；`...\GsmtcServiceBase.LyricsUpdater.cs#L24-L28`；`...\Constants\GsmtcMessageToken.cs#L3-L9`；`...\GsmtcService\BuiltInGsmtcService.cs#L30`
- 代码：

```csharp
if (token == null) WeakReferenceMessenger.Default.Send(message);
else WeakReferenceMessenger.Default.Send(message, token);
```

```csharp
protected override string? MessageToken => GsmtcMessageToken.BuiltIn; // "BuiltInGsmtc"
```

- 能证明：外部播放器消息走默认通道，内置播放器走 `"BuiltInGsmtc"`；消息为 public sealed。
- 不能证明：插件进程内注册后一定能收到（取决于类型身份，见 E9/E10）。

### E14. 小组件快照（唯一的“对外”数据落盘）

- 文件：`...\BetterLyrics.Core\Implementations\Services\WidgetLiveStateService.cs#L50-L118`（初始化与发布）、`#L120-L190`（快照内容）、`#L281-L342`（命名管道命令）；`...\BetterLyrics.Core\Helpers\Widget\WidgetSnapshotStore.cs#L14-L47`；`...\Constants\WidgetConstants.cs#L5-L30`；`...\Helpers\PathHelper.cs#L8-L9,L69-L70`
- 代码（节选）：

```csharp
_gsmtcService.PropertyChanged += OnGsmtcServicePropertyChanged;   // 59
_debouncer.RunAsync(() => PublishSnapshot(force: false), 200);    // 84
WidgetSnapshotStore.Write(snapshot);                              // 111
```

```csharp
public const string StateFileName    = "widget-state.json";
public const string AlbumArtFileName = "widget-album-art.jpg";
public const string CommandPipeName  = "BetterLyrics.WidgetBridge";
public const int SnapshotHeartbeatMilliseconds = 15_000;
```

- 能证明：宿主确实会把“当前歌曲 + 当前/前后各 2 行歌词 + 译文 + 播放状态 + 进度 + 时长 + 封面文件”写到 `LocalFolderPath`，且管道只接受入站命令。
- 不能证明：该文件在所有环境都存在（`WidgetSupport.IsSupported` 要求 Win11 build ≥ 22621，`WidgetSupport.cs:8`），也不包含完整歌词。

### E15. 宿主没有任何对外 HTTP / WebSocket 服务

- 检索：全仓（排除 `obj/bin`）搜索 `HttpListener|WebSocket|NamedPipeServerStream|Kestrel|WebApplication.Create|TcpListener`，唯一命中为 `WidgetLiveStateService.cs:287` 的入站命名管道。
- `RemoteServerConfigControl`（`...\Controls\RemoteServerConfigControl.xaml.cs`）是“远程媒体文件夹（SMB/WebDAV）配置”对话框，与对外 API 无关。
- 能证明：副屏的 HTTP/WebSocket 服务必须由 LyricCast 自己实现。
- 不能证明：第三方或未来版本不会引入（当前源码范围内确定没有）。

### E16. 运行时框架清单（不能使用 ASP.NET Core）

- 文件：`...\publish\win-x64\BetterLyrics.WinUI3.runtimeconfig.json`
- 内容：

```json
"frameworks": [
  { "name": "Microsoft.NETCore.App", "version": "10.0.0" },
  { "name": "Microsoft.WindowsDesktop.App", "version": "10.0.0" }
]
```

- 能证明：宿主进程没有加载 `Microsoft.AspNetCore.App` 共享框架；插件不能依赖 Kestrel 的框架程序集。
- 不能证明：以 NuGet 包形式引入的第三方 HTTP 组件是否可用（需单独验证，但会带来额外的“必须随插件分发”的程序集）。

### E17. 插件生命周期缺陷（`_isDisposed` 不复位）

- 文件：`...\BetterLyrics.Sdk\Abstractions\Plugins\PluginBase.cs#L99-L115`；`...\PluginService.cs#L143-L170`（`TogglePluginAsync`）、`#L198-L225`（`InitializePluginsAsync`）
- 代码：

```csharp
public async Task InitializeAsync(IPluginContext context)
{
    _context = context;
    Config.BindConfigurator(_context.Configurator);
    await OnInitializeAsync();
}

public async ValueTask DisposeAsync()
{
    if (_isDisposed) return;
    await OnShutdownAsync();
    _context = null;
    _isDisposed = true;
    ...
}
```

- 能证明：`InitializeAsync` 不复位 `_isDisposed`；宿主“禁用→启用”复用同一实例，导致之后 `OnShutdownAsync` 不再执行。
- 不能证明：宿主是否在别处重建实例（`LoadPluginsAsync` 仅在启动时加载程序集，运行时不会重载）。
