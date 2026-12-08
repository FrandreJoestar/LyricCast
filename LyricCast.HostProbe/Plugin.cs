using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Messages.AppSettings;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Sdk.Abstractions.Plugins;
using BetterLyrics.Sdk.Interfaces.Plugins;
using BetterLyrics.Sdk.Models.SettingsSchema;
using CommunityToolkit.Mvvm.Messaging;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace LyricCast.HostProbe
{
    /// <summary>
    /// 生命周期探针：验证 PluginRuntime 的重复启停、资源清理、禁用消息与懒加载线程。
    /// 只读，不联网，不做播放控制。
    /// 另外提供 Step9.1 需要的设置页能力探针：ActionSettingDef 实际行为、设置定义读取次数、
    /// 以及从插件进程内打开本地页面（Process.Start / 设置窗口）的可行性。
    /// </summary>
    public sealed class Plugin : PluginBase<Config>, IPlugin
    {
        private static int _initCount;
        private static int _shutdownCount;
        private static int _disableMessageCount;
        private static int _settingsDefCalls;
        private static int _actionClicks;

        private readonly CancellationTokenSource _driverCts = new();

        private PluginRuntime? _runtime;
        private static int _uiThreadId;
        private int _messengerRegistered;

        public override string Title { get; set; } = "LyricCast HostProbe";

        // ================================================================ Step9.1 设置页探针

        /// <summary>
        /// 只放一个 Action，用来在真实宿主里点按验证：
        /// Action 是否执行、执行线程、执行后设置页是否刷新、能否打开本地页面。
        /// </summary>
        Dictionary<string, SettingDef> IPlugin.GetSettingDefDict()
        {
            var count = Interlocked.Increment(ref _settingsDefCalls);
            ProbeLog.Write($"[settings] GetSettingDefDict 被调用 count={count} thread=T{Environment.CurrentManagedThreadId}");

            return new Dictionary<string, SettingDef>(StringComparer.Ordinal)
            {
                ["ProbeOpenPage"] = new ActionSettingDef
                {
                    Key = "ProbeOpenPage",
                    Header = "Step9.1 探针",
                    Description = "点击后由插件进程尝试打开本地页面，并在 probe.log 记录结果。",
                    ButtonText = "打开本地页面",
                    Value = "",
                    Action = _ => OnProbeAction()
                }
            };
        }

        internal static void OnProbeAction()
        {
            var count = Interlocked.Increment(ref _actionClicks);
            ProbeLog.Write($"[action] 按钮被点击 count={count} thread=T{Environment.CurrentManagedThreadId} " +
                           $"isUiThread={Environment.CurrentManagedThreadId == _uiThreadId}");

            try
            {
                var info = new ProcessStartInfo("http://127.0.0.1:41234/") { UseShellExecute = true };
                var process = Process.Start(info);
                ProbeLog.Write($"[action] Process.Start(UseShellExecute) 成功 pid={process?.Id}");
            }
            catch (Exception ex)
            {
                ProbeLog.Write($"[action] Process.Start 失败: {ex.GetType().Name}: {ex.Message}");
            }
        }

        internal static void OpenSettingsWindowFromProbe()
        {
            try
            {
                var manager = CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default
                    .GetService(typeof(BetterLyrics.Core.Interfaces.Providers.IWindowManagerProvider))
                    as BetterLyrics.Core.Interfaces.Providers.IWindowManagerProvider;
                var ui = CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default
                    .GetService(typeof(BetterLyrics.Core.Interfaces.Providers.IAppUIThreadProvider))
                    as BetterLyrics.Core.Interfaces.Providers.IAppUIThreadProvider;

                void Open()
                {
                    try
                    {
                        var window = manager?.OpenOrShowWindow(BetterLyrics.Core.Enums.WindowType.SettingsWindow);
                        ProbeLog.Write($"[driver] 设置窗口已请求打开 result={window?.GetType().Name ?? "<null>"}");
                    }
                    catch (Exception ex)
                    {
                        ProbeLog.Write("[driver] 打开设置窗口失败: " + ex);
                    }
                }

                if (ui != null) ui.Execute(Open); else Open();
            }
            catch (Exception ex)
            {
                ProbeLog.Write("[driver] opensettings EXCEPTION: " + ex);
            }
        }

        // ================================================================ 生命周期

        protected override async Task OnInitializeAsync()
        {
            ProbeLog.Configure(Context.PluginDirectory);

            ProbeLog.Write("================================================================");
            ProbeLog.Write($"ON_INIT_ENTER instance=#{RuntimeHelpers.GetHashCode(this)} " +
                           $"initCount={Interlocked.Increment(ref _initCount)} shutdownCount={_shutdownCount} " +
                           $"thread=T{Environment.CurrentManagedThreadId}");

            ProbeLog.Write($"plugin dir        : {Context.PluginDirectory}");
            ProbeLog.Write($"plugin assembly   : {typeof(Plugin).Assembly.Location}");
            ProbeLog.Write($"IPlugin asm       : {typeof(BetterLyrics.Sdk.Interfaces.Plugins.IPlugin).Assembly.Location}");
            ProbeLog.Write($"IGsmtcService asm : {typeof(IGsmtcService).Assembly.Location}");
            ProbeLog.Write($"IAppUIThread asm  : {typeof(BetterLyrics.Core.Interfaces.Providers.IAppUIThreadProvider).Assembly.Location}");
            ProbeLog.Write($"host process      : {Environment.ProcessId} runtime={Environment.Version}");

            if (_runtime == null)
            {
                _uiThreadId = Environment.CurrentManagedThreadId;
                ProbeLog.Write($"[runtime] created, hosting UI thread id=T{_uiThreadId}");
            }

            EnsureDisableMessageRegistered();

            var mode = ReadMode();
            ProbeLog.Write($"probe mode        : {mode}");

            switch (mode)
            {
                case "lazy-ui":
                    _runtime ??= new PluginRuntime(ProbeLog.Write, PluginRuntime.ResolveMode.UiThreadPreferred, _uiThreadId);
                    StartRuntimeInBackground("lazy-ui");
                    break;

                case "lazy-direct":
                    _runtime ??= new PluginRuntime(ProbeLog.Write, PluginRuntime.ResolveMode.Direct, _uiThreadId);
                    StartRuntimeInBackground("lazy-direct");
                    break;

                default:
                    _runtime ??= new PluginRuntime(ProbeLog.Write, PluginRuntime.ResolveMode.Direct, _uiThreadId);
                    ProbeLog.Write("[runtime] start awaited（immediate）");
                    await _runtime.StartAsync("OnInitializeAsync(immediate)").ConfigureAwait(false);
                    break;
            }

            LifecycleDriver.TryStart(this);

            ProbeLog.Write($"ON_INIT_EXIT initCount={_initCount} runtimeRunning={_runtime?.IsRunning}");
        }

        protected override async Task OnShutdownAsync()
        {
            ProbeLog.Write($"[order] ON_SHUTDOWN_ENTER shutdownCount={Interlocked.Increment(ref _shutdownCount)} " +
                           $"thread=T{Environment.CurrentManagedThreadId} runtimeRunning={_runtime?.IsRunning}");

            if (_runtime != null)
            {
                await _runtime.StopAsync("OnShutdownAsync").ConfigureAwait(false);
            }

            ProbeLog.Write($"[order] ON_SHUTDOWN_EXIT shutdownCount={_shutdownCount} runtimeRunning={_runtime?.IsRunning}");
        }

        /// <summary>
        /// 防御性兜底：宿主第二次禁用时不会调用 OnShutdownAsync（PluginBase._isDisposed 未复位），
        /// 因此额外监听启用状态变更消息，确保禁用即停止运行态。
        /// </summary>
        private void EnsureDisableMessageRegistered()
        {
            if (Interlocked.Exchange(ref _messengerRegistered, 1) == 1) return;

            try
            {
                if (!WeakReferenceMessenger.Default.IsRegistered<PluginEnabledChangedMessage>(this))
                {
                    WeakReferenceMessenger.Default.Register<PluginEnabledChangedMessage>(this,
                        static (recipient, message) => ((Plugin)recipient).OnPluginEnabledChanged(message));
                }

                ProbeLog.Write("[msg] PluginEnabledChangedMessage 已注册（防御性解绑通道）");
            }
            catch (Exception ex)
            {
                ProbeLog.Write($"[msg] 注册失败（完整异常）: {ex}");
            }
        }

        private void OnPluginEnabledChanged(PluginEnabledChangedMessage message)
        {
            if (message?.PluginInfo?.Id != Id) return;

            Interlocked.Increment(ref _disableMessageCount);

            ProbeLog.Write($"[order] MSG PluginEnabledChangedMessage IsEnabled={message.IsEnabled} " +
                           $"msgCount={_disableMessageCount} initCount={_initCount} shutdownCount={_shutdownCount} " +
                           $"runtimeRunning={_runtime?.IsRunning} thread=T{Environment.CurrentManagedThreadId}");

            if (!message.IsEnabled && _runtime != null)
            {
                _ = _runtime.StopAsync("PluginEnabledChangedMessage");
            }
        }

        private void StartRuntimeInBackground(string reason)
        {
            ProbeLog.Write($"[runtime] start scheduled on background thread（mode={reason}）");
            _ = Task.Run(async () =>
            {
                try
                {
                    await _runtime!.StartAsync(reason).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    ProbeLog.Write($"[runtime] 后台启动失败（完整异常）: {ex}");
                }
            });
        }

        // ================================================================ 驱动接口

        internal static int InitCount => _initCount;
        internal static int ShutdownCount => _shutdownCount;
        internal static int DisableMessageCount => _disableMessageCount;

        internal PluginRuntime? Runtime => _runtime;
        internal string DriverPluginDirectory => Context.PluginDirectory;
        internal void EnsureLogConfigured(string pluginDirectory) => ProbeLog.Configure(pluginDirectory);

        private string ReadMode()
        {
            try
            {
                var path = Path.Combine(Context.PluginDirectory, "probe-mode.txt");
                if (!File.Exists(path)) return "immediate";

                var text = File.ReadAllText(path).Trim().ToLowerInvariant();
                return text is "lazy-ui" or "lazy-direct" ? text : "immediate";
            }
            catch (Exception ex)
            {
                ProbeLog.Write($"[mode] read failed: {ex.GetType().Name}: {ex.Message}");
                return "immediate";
            }
        }
    }

    /// <summary>
    /// 生命周期驱动：由插件目录下的 lifecycle.cmd 触发（不存在则不启动）。
    /// 通过宿主真实的 IsEnabled 变更链路（PluginEnabledChangedMessage → PluginService.TogglePluginAsync）
    /// 执行启用/禁用，避免依赖 UI 点击。
    /// </summary>
    internal static class LifecycleDriver
    {
        private static int _started;

        public static void TryStart(Plugin plugin)
        {
            try
            {
                var path = Path.Combine(plugin.DriverPluginDirectory, "lifecycle.cmd");
                if (!File.Exists(path)) return;
                if (Interlocked.Exchange(ref _started, 1) != 0) return;

                ProbeLog.Write("[driver] 发现 lifecycle.cmd，启动生命周期驱动");
                _ = Task.Run(() => RunAsync(plugin, path));
            }
            catch (Exception ex)
            {
                ProbeLog.Write("[driver] start failed: " + ex);
            }
        }

        private static async Task RunAsync(Plugin plugin, string path)
        {
            try
            {
                var steps = new List<(int Seconds, string Action)>();
                foreach (var raw in File.ReadAllLines(path))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;

                    var parts = line.Split('@');
                    if (parts.Length == 2 && int.TryParse(parts[1], out var seconds))
                    {
                        steps.Add((seconds, parts[0].Trim().ToLowerInvariant()));
                    }
                }

                steps.Sort((a, b) => a.Seconds.CompareTo(b.Seconds));
                ProbeLog.Write($"[driver] steps: {string.Join(", ", steps.Select(s => s.Action + "@" + s.Seconds + "s"))}");

                var stopwatch = Stopwatch.StartNew();
                var lastServiceChanges = 0;

                foreach (var (seconds, action) in steps)
                {
                    var delay = TimeSpan.FromSeconds(seconds) - stopwatch.Elapsed;
                    if (delay > TimeSpan.Zero) await Task.Delay(delay).ConfigureAwait(false);

                    switch (action)
                    {
                        case "snapshot":
                            var runtime = plugin.Runtime;
                            if (runtime != null)
                            {
                                ProbeLog.Write("[driver] " + runtime.Snapshot($"t+{seconds}s") +
                                               $" deltaServiceChanges={runtime.ServiceChangeCount - lastServiceChanges}");
                                lastServiceChanges = runtime.ServiceChangeCount;
                            }
                            break;

                        case "final":
                            ProbeLog.Write($"[driver] FINAL initCount={Plugin.InitCount} shutdownCount={Plugin.ShutdownCount} " +
                                           $"disableMessages={Plugin.DisableMessageCount} " +
                                           $"runtime={plugin.Runtime?.Snapshot("final")}");
                            break;

                        case "cleanup":
                            if (plugin.Runtime is { IsRunning: true })
                            {
                                ProbeLog.Write("[driver] RESIDUAL：最终禁用后 runtime 仍在运行，执行兜底停止");
                                await plugin.Runtime.StopAsync("driver-cleanup").ConfigureAwait(false);
                            }
                            else
                            {
                                ProbeLog.Write("[driver] cleanup check: runtime 已停止（无残留）");
                            }
                            break;

                        case "enable":
                        case "disable":
                            await SetEnabledAsync(action == "enable", action).ConfigureAwait(false);
                            if (plugin.Runtime != null) lastServiceChanges = plugin.Runtime.ServiceChangeCount;
                            break;

                        case "opensettings":
                            Plugin.OpenSettingsWindowFromProbe();
                            break;

                        case "openurl":
                            Plugin.OnProbeAction();
                            break;
                    }
                }

                ProbeLog.Write("[driver] all steps finished");
            }
            catch (Exception ex)
            {
                ProbeLog.Write("[driver] EXCEPTION: " + ex);
            }
        }

        private static async Task SetEnabledAsync(bool enable, string action)
        {
            ProbeLog.Write($"[driver] >>> {action}");

            try
            {
                if (CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default.GetService(typeof(ISettingsService))
                    is not ISettingsService settings)
                {
                    ProbeLog.Write("[driver] ISettingsService == null");
                    return;
                }

                var info = settings.AppSettings.PluginsInfo.FirstOrDefault(p => p.Id == "LyricCast.HostProbe");
                if (info == null)
                {
                    ProbeLog.Write("[driver] 未找到 PluginInfo");
                    return;
                }

                // 与真实 UI 开关一致：在宿主 UI 线程上修改 IsEnabled（避免 WinUI 绑定跨线程异常）
                void ApplyOnUiThread() => info.IsEnabled = enable;

                if (CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default.GetService(
                        typeof(BetterLyrics.Core.Interfaces.Providers.IAppUIThreadProvider))
                    is BetterLyrics.Core.Interfaces.Providers.IAppUIThreadProvider ui)
                {
                    ui.Execute(ApplyOnUiThread);
                    ProbeLog.Write($"[driver] IsEnabled -> {enable}（已在宿主 UI 线程提交）");
                }
                else
                {
                    ApplyOnUiThread();
                    ProbeLog.Write($"[driver] IsEnabled -> {enable}（无 UI 线程提供者，直接提交）");
                }
            }
            catch (Exception ex)
            {
                ProbeLog.Write($"[driver] {action} EXCEPTION: {ex}");
            }

            await Task.Delay(1500).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 追加写插件目录下的 probe.log。
    /// </summary>
    internal static class ProbeLog
    {
        private static readonly object Gate = new();
        private static string? _path;

        public static void Configure(string pluginDirectory)
        {
            _path = Path.Combine(pluginDirectory, "probe.log");
        }

        public static void Write(string message)
        {
            try
            {
                var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [T{Environment.CurrentManagedThreadId:D3}] {message}{Environment.NewLine}";

                lock (Gate)
                {
                    if (_path == null) return;
                    File.AppendAllText(_path, line, Encoding.UTF8);
                }
            }
            catch
            {
                // 探针日志失败不能影响宿主
            }
        }
    }
}
