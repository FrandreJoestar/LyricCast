# LyricCast：BetterLyrics 宿主服务访问机制调查任务

## 一、项目背景

我正在开发一个名为 **LyricCast** 的 BetterLyrics 官方插件。

项目目标：

通过局域网将 BetterLyrics 当前播放的歌曲信息、歌词、播放状态和进度同步到手机、平板等浏览器设备，实现歌词副屏。

目前项目使用 BetterLyrics 官方插件 SDK，要求尽可能不修改 BetterLyrics 宿主源码。

当前插件项目位置：

```text
E:\GitRepo\LyricCast\LyricCast
```

BetterLyrics 宿主源码位置：

```text
E:\GitRepo\LyricCast\BetterLyrics\src\BetterLyrics.DotNet
```

当前插件基于：

- .NET 10
- BetterLyrics.Sdk 1.0.0
- BetterLyrics.DevTools 1.0.1
- 官方插件模板

插件已经可以正常编译。

## 二、目前已经确认的源码信息

### 1. 插件接口

`BetterLyrics.Sdk\Interfaces\Plugins\IPluginContext.cs`：

```csharp
public interface IPluginContext
{
    string PluginDirectory { get; }

    IAIService? AIService { get; }
    ILocalizer Localizer { get; }
    IConfigurator Configurator { get; }
}
```

目前没有看到 `IServiceProvider`、`IGsmtcService` 或其他播放状态服务入口。

### 2. 插件基类

`BetterLyrics.Sdk\Abstractions\Plugins\PluginBase.cs`：

- `PluginBase<TConfig>` 实现了 `IPlugin`。
- 插件通过 `InitializeAsync(IPluginContext context)` 初始化。
- 可以通过 `OnInitializeAsync()` 和 `OnShutdownAsync()` 实现生命周期逻辑。
- 插件配置通过 `Config` 属性访问。

宿主使用：

```csharp
Activator.CreateInstance(type)
```

创建插件实例，因此目前没有证据表明宿主支持通过构造函数注入宿主服务。

### 3. 插件加载机制

文件：

```text
BetterLyrics.Core\Implementations\Services\PluginService\PluginLoadContext.cs
```

源码：

```csharp
public class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;

    public PluginLoadContext(string pluginPath) : base(true)
    {
        _resolver = new AssemblyDependencyResolver(pluginPath);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var assemblyPath = _resolver.ResolveAssemblyToPath(assemblyName);
        if (assemblyPath != null) return LoadFromAssemblyPath(assemblyPath);

        return null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var libraryPath = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        if (libraryPath != null) return LoadUnmanagedDllFromPath(libraryPath);

        return IntPtr.Zero;
    }
}
```

需要注意：

- 插件依赖可能由独立的 AssemblyLoadContext 加载。
- 如果解析器无法找到某程序集，则返回 null，回退到默认加载上下文。
- 目前不能直接认定插件一定能够共享宿主的 BetterLyrics.Core 程序集。
- 需要实际调查程序集解析行为和插件部署方式。

### 4. PluginService

文件：

```text
BetterLyrics.Core\Implementations\Services\PluginService\PluginService.cs
```

构造函数：

```csharp
public PluginService(
    ISettingsService settingsService,
    ILogger<PluginService> logger)
{
    _settingsService = settingsService;
    _logger = logger;

    WeakReferenceMessenger.Default.RegisterAll(this);
}
```

插件初始化：

```csharp
var localizer = new PluginLocalizer(pluginDir);
var configurator = new PluginConfigurator(pluginDir);
var context = new PluginContext(
    this,
    pluginDir,
    localizer,
    configurator);

await pluginInfo.Plugin.InitializeAsync(context);
```

其中：

```csharp
public T? GetPlugin<T>() where T : class
```

用于获取已经加载的插件实例，并不是获取宿主 DI 容器中的任意服务。

因此不能把它当作获取 `IGsmtcService` 的接口。

### 5. 已经发现的关键服务：IGsmtcService

文件位置：

```text
BetterLyrics.Core\Interfaces\Services\IGsmtcService.cs
```

接口的重要属性：

```csharp
public interface IGsmtcService : INotifyPropertyChanged
{
    bool CurrentIsPlaying { get; }

    SongInfo CurrentSongInfo { get; }

    SongInfo? CurrentRawSongInfo { get; }

    TimeSpan CurrentPosition { get; }

    LyricsData? CurrentLyricsData { get; }

    byte[]? AlbumArtBytes { get; }

    byte[]? OriginalAlbumArtBytes { get; }

    LyricsCacheItem? CurrentLyricsSearchResult { get; }

    void UpdateLyrics();

    // 还有其他播放控制方法
}
```

宿主在 `Program.cs` 中注册：

```csharp
.AddSingleton<IGsmtcService, GsmtcService>()
```

这是 LyricCast 最希望访问的服务。

它提供了：

- 当前歌曲。
- 当前播放状态。
- 当前播放进度。
- 当前最终歌词。
- 当前歌词搜索结果。
- 专辑封面。

并且继承 `INotifyPropertyChanged`，理论上可以监听属性变化。

### 6. 当前歌词的数据结构

相关文件：

```text
BetterLyrics.Core\Models\Lyrics\LyricsData.cs
BetterLyrics.Core\Models\Lyrics\LyricsLine.cs
BetterLyrics.Core\Models\Lyrics\BaseLyrics.cs
```

`LyricsData` 包含：

```csharp
public List<LyricsLine> LyricsLines { get; set; }
```

`LyricsLine` 包含：

```csharp
public string PrimaryText { get; set; }
public string SecondaryText { get; set; }
public string TertiaryText { get; set; }

public List<BaseLyrics> PrimarySyllables { get; set; }
public List<BaseLyrics> SecondarySyllables { get; set; }
public List<BaseLyrics> TertiarySyllables { get; set; }

public List<BaseLyrics> PrimaryChars { get; }
public List<BaseLyrics> SecondaryChars { get; private set; }
public List<BaseLyrics> TertiaryChars { get; private set; }
```

`BaseLyrics` 包含：

```csharp
public int StartMs { get; set; }
public int? EndMs { get; set; }
public int DurationMs { get; }
public string Text { get; set; }
public int StartIndex { get; set; }
public int EndIndex { get; }
```

### 7. 已经确认最终歌词的形成过程

`GsmtcServiceBase.LyricsUpdater.cs` 中：

```csharp
[ObservableProperty]
public partial LyricsData? CurrentLyricsData { get; private set; }
```

歌词加载完成后：

```csharp
var lyricsParser = new LyricsContentParser();

CurrentLyricsData = await Task.Run(async () =>
    await lyricsParser.ParseAsync(CurrentLyricsSearchResult, token), token);
```

解析器会将翻译写入：

```csharp
line.SecondaryText = transLine.PrimaryText;
```

将音译写入：

```csharp
line.TertiaryText = transLine.PrimaryText;
```

最后返回合并后的原文 `LyricsData`。

因此，`IGsmtcService.CurrentLyricsData` 是目前最理想的歌词数据源。

---

## 三、本次调查的核心目标

请围绕以下问题进行源码调查。

### 任务 A：寻找宿主 DI 容器的访问入口

这是本次调查的最高优先级。

需要确认：

1. BetterLyrics 是否存在全局 `IServiceProvider`？
2. 是否存在全局服务定位器？
3. 是否使用 `Ioc.Default`？
4. 是否有静态 `ServiceProvider`、`App.Services`、`Host.Services` 等公开入口？
5. `Program.cs` 创建的 DI 容器是否被保存在某个可访问的对象中？
6. 是否有其他服务通过静态类、单例对象或公开属性访问宿主服务？
7. 是否存在插件可以使用的服务获取扩展方法？

重点搜索：

```text
IServiceProvider
ServiceProvider
Ioc.Default
GetRequiredService
GetService
Host.Services
App.Services
Services.GetService
```

不要只搜索名称，还要追踪相关属性和对象的定义位置，确认访问权限和实际生命周期。

### 任务 B：调查 PluginContext 是否可以扩展或间接访问宿主服务

重点检查：

```text
BetterLyrics.Core\Implementations\Services\PluginService\PluginContext.cs
BetterLyrics.Sdk\Interfaces\Plugins\IPluginContext.cs
BetterLyrics.Sdk\Abstractions\Plugins\PluginBase.cs
BetterLyrics.Core\Implementations\Services\PluginService\PluginService.cs
```

需要确认：

1. `PluginContext` 是否持有宿主的服务容器？
2. 是否可以通过 `PluginService` 间接取得其他宿主服务？
3. `PluginService` 是否存在其他未注意到的公开方法？
4. 是否有其他插件上下文扩展接口？
5. 是否有宿主提供的插件服务访问机制？

特别注意：

不要把 `PluginService.GetPlugin<T>()` 误认为 `IServiceProvider.GetService<T>()`。

### 任务 C：判断插件能否安全引用 BetterLyrics.Core

调查以下文件：

```text
BetterLyrics.Core\BetterLyrics.Core.csproj
BetterLyrics.Sdk\BetterLyrics.Sdk.csproj
```

需要确认：

1. Core 的 TargetFramework。
2. Core 对 SDK 的依赖关系。
3. Core 的第三方依赖。
4. Core 是否依赖 WinUI、Windows App SDK 或其他宿主专用组件。
5. Core 是否可以被普通 .NET 10 插件项目引用。
6. 插件是否需要复制 Core DLL 和其依赖。
7. 插件引用 Core 后，是否可能与宿主加载的 Core 形成不同的程序集实例。

同时调查：

```text
PluginLoadContext
AssemblyDependencyResolver
AssemblyLoadContext.Default
```

重点确认：

- 插件目录中缺少某个依赖时，实际会从哪里加载？
- 插件发布时如果包含 BetterLyrics.Core.dll，会发生什么？
- 插件没有携带 BetterLyrics.Core.dll 时，是否能使用宿主默认上下文中的 Core？
- SDK 是否有特殊共享程序集处理？

不要仅根据 `Load()` 返回 null 就直接下结论。需要结合插件发布文件、依赖清单以及实际加载流程分析。

### 任务 D：调查 Messenger 是否能作为替代数据入口

目前宿主使用：

```csharp
WeakReferenceMessenger.Default
```

并且 `GsmtcServiceBase` 中有：

```csharp
SendMessage(
    new CurrentLyricsDataChangedMessage(
        value,
        _isPresentationUpdate));
```

请调查：

1. `CurrentLyricsDataChangedMessage` 的定义。
2. 消息类型是否为 public。
3. 消息是否位于 BetterLyrics.Core。
4. 是否有其他歌曲变化、播放进度变化消息。
5. 插件是否可以安全引用相关消息类型。
6. 插件能否访问同一个 `WeakReferenceMessenger.Default` 实例。
7. 消息是否会在插件加载上下文中产生类型身份冲突。
8. Messenger 是否能提供完整状态，还是只能提供部分变化通知。

注意：

Messenger 只能作为候选方案调查，不要直接假设插件能够监听宿主消息。

### 任务 E：调查其他可能的数据接口

如果前面几条路线不可行，再调查：

- `WidgetLiveStateService`
- `NowPlayingNotificationService`
- `IGsmtcService` 的其他公开消费者
- 宿主是否有 HTTP API、WebSocket、Named Pipe、IPC 或其他本地通信机制
- 是否有歌词导出文件及文件监听机制

重点检查 `WidgetLiveStateService` 是否只是内部 UI 状态管理，还是有对外通信能力。

不要为了寻找替代方案而大范围修改宿主源码。

---

## 四、调查约束

本次任务是源码分析，不是开发任务。

必须遵守：

1. 不修改 BetterLyrics 宿主源码。
2. 不修改 LyricCast 插件源码。
3. 不安装或卸载依赖。
4. 不修改项目 TargetFramework。
5. 不生成未经验证的 API 调用代码。
6. 不假设某个接口存在。
7. 不要因为某个类是 public 就认定插件一定能访问其宿主实例。
8. 不要因为 Core 可以编译引用，就认定程序集加载和类型身份一定正确。
9. 优先使用官方 SDK 已经公开的能力。
10. 所有结论必须有源码依据。

允许使用 PowerShell、源码搜索、项目文件分析以及必要的只读构建检查。

如果需要编写测试程序，请先在报告中提出方案，不要直接修改现有项目。

---

## 五、建议的搜索命令

可以按需使用，不要求机械执行所有命令。

### 1. 搜索全局服务容器

```powershell
$root = "E:\GitRepo\LyricCast\BetterLyrics\src\BetterLyrics.DotNet"

Get-ChildItem "$root" -Recurse -Filter *.cs |
    Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' } |
    Select-String -Pattern "IServiceProvider|ServiceProvider|Ioc\.Default|GetRequiredService|GetService<|Host\.Services|App\.Services" |
    Select-Object Path, LineNumber, Line |
    Format-List
```

### 2. 搜索 Messenger 消息

```powershell
Get-ChildItem "$root" -Recurse -Filter *.cs |
    Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' } |
    Select-String -Pattern "CurrentLyricsDataChangedMessage|CurrentSongInfoChangedMessage|CurrentPositionChangedMessage|WeakReferenceMessenger|SendMessage|Register<|RegisterAll" |
    Select-Object Path, LineNumber, Line |
    Format-List
```

如果搜索结果中发现其他消息类型，应继续检查其定义和发送位置，不要局限于上面的名称。

### 3. 搜索程序集加载相关代码

```powershell
Get-ChildItem "$root" -Recurse -Filter *.cs |
    Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' } |
    Select-String -Pattern "AssemblyDependencyResolver|AssemblyLoadContext|LoadFromAssemblyPath|LoadFromAssemblyName|Default" |
    Select-Object Path, LineNumber, Line |
    Format-List
```

### 4. 检查项目文件

```powershell
Get-Content "$root\BetterLyrics.Core\BetterLyrics.Core.csproj"

Get-Content "$root\BetterLyrics.Sdk\BetterLyrics.Sdk.csproj"
```

如果实际文件路径不同，先确认项目文件位置。

---

## 六、最终报告格式

请最终生成一份 Markdown 报告：

```text
LyricCast_BetterLyrics_Integration_Investigation.md
```

报告必须包含以下章节。

### 1. 调查摘要

用简短文字回答：

- 是否存在官方插件可直接使用的播放状态接口？
- 是否可以获取 `IGsmtcService` 实例？
- 是否可以安全引用 BetterLyrics.Core？
- 是否存在 Messenger 监听方案？
- 最推荐的集成路线是什么？

### 2. DI 容器调查结果

列出：

- DI 容器创建位置。
- DI 注册位置。
- 容器保存位置。
- 是否存在全局访问入口。
- 插件是否能访问。
- 对应源码文件和行号。

### 3. PluginContext 调查结果

明确说明：

- 插件上下文暴露了什么。
- 是否存在间接服务访问路径。
- 哪些方案已经被排除。
- 还存在哪些可能性。

### 4. 程序集加载调查结果

说明：

- PluginLoadContext 的工作机制。
- AssemblyDependencyResolver 的解析逻辑。
- BetterLyrics.Core 的加载行为。
- 插件引用 Core 的潜在风险。
- 是否存在类型身份冲突风险。
- 推荐的程序集引用和部署策略。

### 5. Messenger 调查结果

列出可用消息：

| 消息名称 | 可见性 | 内容 | 发送位置 | 插件可否监听 |
|---|---|---|---|---|

如果不能监听，明确指出阻碍。

### 6. 候选集成方案对比

至少比较：

| 方案 | 是否需要修改宿主 | 实现难度 | 稳定性 | 主要风险 |
|---|---|---|---|---|
| 官方 SDK 接口 | | | | |
| 直接访问宿主 DI 服务 | | | | |
| 引用 BetterLyrics.Core | | | | |
| Messenger | | | | |
| 本地 IPC / HTTP | | | | |
| 歌词文件监听 | | | | |

### 7. 最终推荐方案

选择一个最合理的方案。

必须说明：

- 为什么推荐。
- 需要引用哪些程序集。
- 如何取得服务实例。
- 如何监听歌曲、歌词和进度变化。
- 如何处理插件关闭和事件解绑。
- 是否需要额外的初始化时序处理。
- 是否需要兼容宿主升级。

如果目前没有可靠方案，应明确说明，不要强行给出结论。

### 8. 未解决问题

列出还需要进一步调查或运行验证的事项。

### 9. 关键源码证据

每个重要结论都提供：

- 文件完整路径。
- 行号。
- 关键代码片段。
- 该代码能够证明什么。
- 不能证明什么。

---

## 七、特别重要：最终汇报要求

请不要只给我一份泛泛的架构分析。

我需要的是能够用于下一步开发决策的调查结果。

尤其需要回答这个问题：

**在不修改 BetterLyrics 宿主源码的前提下，LyricCast 是否能够通过官方插件机制，取得宿主已经创建的 `IGsmtcService` 实例，并持续监听 `CurrentSongInfo`、`CurrentLyricsData`、`CurrentPosition` 和 `CurrentIsPlaying` 的变化？**

如果可以，请给出有源码依据的实现路径。

如果不可以，请指出具体阻碍，并给出风险最低的替代方案。

请不要提前开始实现 LyricCast 的网络同步功能。当前阶段只需要完成宿主集成机制调查。

最终将完整 Markdown 报告交付给我。