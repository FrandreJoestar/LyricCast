using BetterLyrics.Core.Messages.AppSettings;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Sdk.Abstractions.Plugins;
using BetterLyrics.Sdk.Helpers;
using BetterLyrics.Sdk.Interfaces.Plugins;
using BetterLyrics.Sdk.Models.SettingsSchema;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using LyricCast.Plugin.Runtime;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace LyricCast.Plugin
{
    /// <summary>
    /// LyricCast 正式插件入口：把播放状态通过局域网 HTTP / WebSocket 提供给手机、平板等设备。
    /// 本阶段只提供只读数据接口，不包含播放控制。
    /// </summary>
    public sealed class Plugin : PluginBase<Config>, IPlugin
    {
        /// <summary>卸载时宿主在 UI 线程同步等待 DisposeAsync，这里给停止流程一个硬上限，避免界面无限期卡住。</summary>
        private const int ShutdownWaitMs = 2500;

        private static int _initCount;
        private static int _shutdownCount;
        private static int _disableMessageCount;

        private PluginRuntime? _runtime;
        private SnapshotStore? _store;
        private int _uiThreadId;
        private int _messengerRegistered;

        public override string Title { get; set; } = "LyricCast";

        // ================================================================ 设置面板

        /// <summary>
        /// 兜底文案：Lang 资源缺失或键不匹配时，界面仍然显示可读文本而不是资源键名。
        /// </summary>
        private static readonly IReadOnlyDictionary<string, string> SettingTextFallbacks =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Settings.Port.Label"] = "HTTP / WebSocket port",
                ["Settings.Port.Desc"] = "LAN access port (1–65535). Default 41234. Re-enable the plugin after changing.",
                ["Settings.AccessToken.Label"] = "Access token",
                ["Settings.AccessToken.Desc"] = "Generated automatically when empty. Devices need it (or a pairing code) on first access.",
                ["Settings.EnableCors.Label"] = "Allow cross-origin requests",
                ["Settings.EnableCors.Desc"] = "Off by default. Only enable when calling the API from another web page.",
                ["Settings.MaxWebSocketClients.Label"] = "Max WebSocket clients",
                ["Settings.MaxWebSocketClients.Desc"] = "New connections beyond this limit are rejected with 503. Range 1–32.",
                ["Settings.PositionOffsetMs.Label"] = "Lyric offset (ms)",
                ["Settings.PositionOffsetMs.Desc"] = "Positive = lyrics earlier, negative = later, range -2000 to 2000. Compensates players that report a lagging position (e.g. NetEase Cloud Music). Takes effect immediately.",
                ["Settings.UseSourceProfile.Label"] = "Auto offset by player",
                ["Settings.UseSourceProfile.Desc"] = "On by default. Applies built-in per-player offsets (Apple Music +1000 ms, NetEase +275 ms, others 0), mirroring BetterLyrics. The manual lyric offset is added on top.",
                ["Settings.PositionFollowThresholdMs.Label"] = "Position follow threshold (ms)",
                ["Settings.PositionFollowThresholdMs.Desc"] = "Default 400. Below this deviation the plugin free-runs instead of following the player's reported position. Player timelines are quantized (~1 s), so following them constant-shifts lyrics later by about half a tick. 0 = always follow.",
                ["Settings.Pairing.Label"] = "Device pairing",
                ["Settings.Pairing.Desc"] = "Open the pairing page on this PC to view the current code and manage paired devices.",
                ["Settings.Pairing.Button"] = "Open pairing page",
            };

        /// <summary>
        /// 覆盖 SDK 默认设置面板（PluginBase.GetSettingDefDict）：
        /// 1) SDK 把 int 一律建成 0–100 的 NumberBox，端口因此只能填 1–100；
        /// 2) SDK 把 string 一律建成 TextBox，访问令牌会明文显示；
        /// 3) 宿主 Localizer 找不到键时直接回显键名。
        /// 这里仍使用 SDK 的 SettingBuilder，只补齐范围、密码控件与兜底文案。
        /// </summary>
        Dictionary<string, SettingDef> IPlugin.GetSettingDefDict()
        {
            var loc = new FallbackLocalizer(Context.Localizer, SettingTextFallbacks);
            var type = typeof(Config);

            return new Dictionary<string, SettingDef>(StringComparer.Ordinal)
            {
                [nameof(Config.Port)] = SettingBuilder.Number(
                    type.GetProperty(nameof(Config.Port))!, loc, Config.Port,
                    Config.MinPort, Config.MaxPort, 1),

                [nameof(Config.AccessToken)] = SettingBuilder.Password(
                    type.GetProperty(nameof(Config.AccessToken))!, loc, Config.AccessToken),

                [nameof(Config.EnableCors)] = SettingBuilder.Bool(
                    type.GetProperty(nameof(Config.EnableCors))!, loc, Config.EnableCors),

                [nameof(Config.MaxWebSocketClients)] = SettingBuilder.Number(
                    type.GetProperty(nameof(Config.MaxWebSocketClients))!, loc, Config.MaxWebSocketClients,
                    Config.MinWebSocketClients, Config.MaxWebSocketClientsLimit, 1),

                // 歌词偏移：抵消播放器 SMTC 上报位置的滞后（网易云实测约 100~500ms）
                [nameof(Config.PositionOffsetMs)] = SettingBuilder.Number(
                    type.GetProperty(nameof(Config.PositionOffsetMs))!, loc, Config.PositionOffsetMs,
                    Config.MinPositionOffsetMs, Config.MaxPositionOffsetMs, 10),

                // 按播放器自动偏移（参照宿主对 Apple Music 的处理）
                [nameof(Config.UseSourceProfile)] = SettingBuilder.Bool(
                    type.GetProperty(nameof(Config.UseSourceProfile))!, loc, Config.UseSourceProfile),

                // 位置跟随阈值：阈值内自由运行（对齐宿主歌词视图的策略）
                [nameof(Config.PositionFollowThresholdMs)] = SettingBuilder.Number(
                    type.GetProperty(nameof(Config.PositionFollowThresholdMs))!, loc, Config.PositionFollowThresholdMs,
                    Config.MinFollowThresholdMs, Config.MaxFollowThresholdMs, 50),

                // 配对管理页入口：设置页无法动态刷新，所以这里只放静态说明 + Action。
                ["OpenPairingPage"] = new ActionSettingDef
                {
                    Key = "OpenPairingPage",
                    Header = loc["Settings.Pairing.Label"],
                    Description = loc["Settings.Pairing.Desc"],
                    ButtonText = loc["Settings.Pairing.Button"],
                    Value = "",
                    Action = _ => OpenPairingPage()
                },
            };
        }

        /// <summary>把宿主 Localizer 包一层：缺失的键回退到内置文案，绝不把键名显示给用户。</summary>
        private sealed class FallbackLocalizer : ILocalizer
        {
            private readonly ILocalizer _inner;
            private readonly IReadOnlyDictionary<string, string> _fallbacks;

            public FallbackLocalizer(ILocalizer inner, IReadOnlyDictionary<string, string> fallbacks)
            {
                _inner = inner;
                _fallbacks = fallbacks;
            }

            public string CurrentLanguage => _inner.CurrentLanguage;

            public string this[string key] => Resolve(key);

            public string GetString(string key) => Resolve(key);

            private string Resolve(string key)
            {
                try
                {
                    var value = _inner[key];
                    if (!string.IsNullOrWhiteSpace(value) && !string.Equals(value, key, StringComparison.Ordinal))
                    {
                        return value;
                    }
                }
                catch
                {
                    // 忽略 Localizer 异常，继续用兜底文案
                }

                return _fallbacks.TryGetValue(key, out var fallback) ? fallback : key;
            }
        }

        // ================================================================ 生命周期

        /// <summary>
        /// 宿主 PluginBase 在 DisposeAsync 后不会复位私有的 _isDisposed，
        /// 导致「禁用 → 再次启用 → 卸载」时 DisposeAsync 直接返回，OnShutdownAsync 不会执行（Step3 已记录该宿主缺陷）。
        /// 重新初始化时把该标志复位，保证后续卸载仍能真正停止网络服务。
        /// </summary>
        async Task IPlugin.InitializeAsync(IPluginContext context)
        {
            try
            {
                var field = typeof(PluginBase<Config>).GetField("_isDisposed",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                field?.SetValue(this, false);
            }
            catch (Exception ex)
            {
                PluginLog.Write($"[init] 复位 _isDisposed 失败: {ex.GetType().Name}: {ex.Message}");
            }

            await base.InitializeAsync(context).ConfigureAwait(false);
        }

        protected override async Task OnInitializeAsync()
        {
            PluginLog.Configure(Context.PluginDirectory);

            PluginLog.Write("================================================================");
            PluginLog.Write($"ON_INIT_ENTER instance=#{RuntimeHelpers.GetHashCode(this)} " +
                            $"initCount={Interlocked.Increment(ref _initCount)} shutdownCount={_shutdownCount} " +
                            $"thread=T{Environment.CurrentManagedThreadId}");
            PluginLog.Write($"plugin dir = {Context.PluginDirectory}");
            PluginLog.Write($"IPlugin asm = {typeof(BetterLyrics.Sdk.Interfaces.Plugins.IPlugin).Assembly.Location}");

            // 宿主每次初始化都会创建新的 PluginConfigurator，必须重新绑定后再读配置
            Config.BindRaw(Context.Configurator);
            PluginLog.Write($"[config] port={Config.Port} tokenLen={Config.AccessToken.Length} " +
                            $"cors={Config.EnableCors} maxClients={Config.MaxWebSocketClients}");

            EnsureAccessToken();

            if (_runtime == null)
            {
                _uiThreadId = Environment.CurrentManagedThreadId;

                _store = new SnapshotStore(PluginLog.Write);
                _runtime = new PluginRuntime(Config, Context.PluginDirectory, _uiThreadId, _store, PluginLog.Write);
                PluginLog.Write($"[runtime] created; hosting UI thread=T{_uiThreadId}");
            }

            EnsureDisableMessageRegistered();

            await _runtime.StartAsync("OnInitializeAsync").ConfigureAwait(false);

            LogSettingDefs();

            LifecycleDriver.TryStart(this);

            PluginLog.Write($"ON_INIT_EXIT initCount={_initCount} {_runtime.Snapshot("init")}");
        }

        /// <summary>
        /// 宿主 PluginService.UninstallPlugin 会在 UI 线程执行
        /// <c>info.Plugin.DisposeAsync().AsTask().Wait()</c>；
        /// 而 PluginBase.DisposeAsync 在 <c>await OnShutdownAsync()</c> 之后会捕获 UI 的 SynchronizationContext。
        /// 只要 OnShutdownAsync 真异步完成，续体就会被排到已被 Wait 阻塞的 UI 队列 → 永久死锁（界面卡死）。
        /// 所以本方法必须同步返回一个已完成的 Task：把停止逻辑放到线程池，并做有上限的等待。
        /// </summary>
        protected override Task OnShutdownAsync()
        {
            var count = Interlocked.Increment(ref _shutdownCount);
            var runtime = _runtime;
            PluginLog.Write($"[order] ON_SHUTDOWN_ENTER shutdownCount={count} running={runtime?.IsRunning} " +
                            $"thread=T{Environment.CurrentManagedThreadId}");

            if (runtime == null)
            {
                PluginLog.Write($"[order] ON_SHUTDOWN_EXIT shutdownCount={count}（无 runtime）");
                return Task.CompletedTask;
            }

            var stopwatch = Stopwatch.StartNew();
            try
            {
                var stopTask = Task.Run(() => runtime.StopAsync("OnShutdownAsync"));

                if (stopTask.Wait(TimeSpan.FromMilliseconds(ShutdownWaitMs)))
                {
                    PluginLog.Write($"[order] ON_SHUTDOWN_STOPPED elapsed={stopwatch.ElapsedMilliseconds}ms");
                }
                else
                {
                    PluginLog.Write($"[order] ON_SHUTDOWN_TIMEOUT {ShutdownWaitMs}ms，停止任务转入后台继续");
                }
            }
            catch (Exception ex)
            {
                PluginLog.Write($"[order] ON_SHUTDOWN_EXCEPTION: {ex.GetType().Name}: {ex.Message}");
            }

            // 必须返回已完成的 Task（不能 await），否则会触发上述 UI 线程死锁
            PluginLog.Write($"[order] ON_SHUTDOWN_EXIT shutdownCount={count} running={runtime.IsRunning} " +
                            $"elapsed={stopwatch.ElapsedMilliseconds}ms");
            return Task.CompletedTask;
        }

        /// <summary>
        /// 宿主第 2 次禁用起不会调用 OnShutdownAsync（PluginBase._isDisposed 未复位），
        /// 因此额外监听启用状态变更消息；必须按 Id 过滤，不能因为其他插件被禁用而停止自己。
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

                PluginLog.Write("[msg] PluginEnabledChangedMessage 已注册");
            }
            catch (Exception ex)
            {
                PluginLog.Write($"[msg] 注册失败: {ex}");
            }
        }

        private void OnPluginEnabledChanged(PluginEnabledChangedMessage message)
        {
            // 硬约束：只处理自己的启用状态
            if (!string.Equals(message?.PluginInfo?.Id, Id, StringComparison.Ordinal)) return;

            Interlocked.Increment(ref _disableMessageCount);
            PluginLog.Write($"[order] MSG enabled={message.IsEnabled} count={_disableMessageCount} " +
                            $"shutdownCount={_shutdownCount} running={_runtime?.IsRunning}");

            if (!message.IsEnabled && _runtime != null)
            {
                _ = _runtime.StopAsync("PluginEnabledChangedMessage");
            }
        }

        /// <summary>把设置面板实际使用的定义写进日志，方便在真实宿主里核对文案与控件范围（不打印令牌明文）。</summary>
        private void LogSettingDefs()
        {
            try
            {
                foreach (var (key, def) in ((IPlugin)this).GetSettingDefDict())
                {
                    var extra = def switch
                    {
                        NumberSettingDef number => $" number min={number.Min} max={number.Max} step={number.Step} value={number.Value}",
                        TextSettingDef text => $" text password={text.IsPassword} valueLen={(text.Value as string)?.Length ?? 0}",
                        BoolSettingDef flag => $" bool value={flag.Value}",
                        _ => ""
                    };

                    PluginLog.Write($"[settings] {key}: header=\"{def.Header}\" desc=\"{def.Description}\"{extra}");
                }
            }
            catch (Exception ex)
            {
                PluginLog.Write("[settings] 读取设置定义失败: " + ex);
            }
        }

        private void EnsureAccessToken()
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(Config.AccessToken)) return;

                Config.AccessToken = TokenGenerator.New();
                PluginLog.Write("[token] 已自动生成访问令牌（可在插件设置中查看/修改）");
            }
            catch (Exception ex)
            {
                PluginLog.Write($"[token] 生成失败: {ex}");
            }
        }

        /// <summary>
        /// 打开本机配对管理页（仅回环可访问）。配对码只在管理页显示，不写文件、不写日志。
        /// Action 在宿主 UI 线程同步执行，这里只做“启动浏览器”，必须快速返回。
        /// </summary>
        private void OpenPairingPage()
        {
            var url = $"http://127.0.0.1:{Config.Port}/admin";

            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                PluginLog.Write($"[admin] 已请求打开设备配对页面 url={url}");
            }
            catch (Exception ex)
            {
                PluginLog.Write($"[admin] 打开设备配对页面失败: {ex.GetType().Name}: {ex.Message}；请手动访问 {url}");
            }
        }

        // ================================================================ 测试驱动接口

        internal static int InitCount => _initCount;
        internal static int ShutdownCount => _shutdownCount;
        internal static int DisableMessageCount => _disableMessageCount;

        internal PluginRuntime? Runtime => _runtime;
        internal string DriverPluginDirectory => Context.PluginDirectory;
    }

    internal static class TokenGenerator
    {
        public static string New()
        {
            var bytes = RandomNumberGenerator.GetBytes(18);
            return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }
    }

    /// <summary>
    /// 生命周期驱动（测试用）：插件目录下放置 lifecycle.cmd 后按时间线执行
    /// disable / enable / snapshot / final / cleanup。
    /// 通过宿主真实链路修改 PluginInfo.IsEnabled（UI 线程提交）。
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

                PluginLog.Write("[driver] 发现 lifecycle.cmd，启动驱动");
                _ = Task.Run(() => RunAsync(plugin, path));
            }
            catch (Exception ex)
            {
                PluginLog.Write("[driver] start failed: " + ex);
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
                PluginLog.Write($"[driver] steps: {string.Join(", ", steps.Select(s => s.Action + "@" + s.Seconds + "s"))}");

                var stopwatch = Stopwatch.StartNew();
                var lastBroadcast = 0;

                foreach (var (seconds, action) in steps)
                {
                    var delay = TimeSpan.FromSeconds(seconds) - stopwatch.Elapsed;
                    if (delay > TimeSpan.Zero) await Task.Delay(delay).ConfigureAwait(false);

                    var runtime = plugin.Runtime;

                    switch (action)
                    {
                        case "snapshot":
                            if (runtime != null)
                            {
                                PluginLog.Write("[driver] " + runtime.Snapshot($"t+{seconds}s") +
                                                $" deltaBroadcasts={runtime.BroadcastCount - lastBroadcast}");
                                lastBroadcast = runtime.BroadcastCount;
                            }

                            break;

                        case "final":
                            PluginLog.Write($"[driver] FINAL init={Plugin.InitCount} shutdown={Plugin.ShutdownCount} " +
                                            $"disableMsgs={Plugin.DisableMessageCount} " +
                                            $"{runtime?.Snapshot("final")}");
                            break;

                        case "cleanup":
                            if (runtime is { IsRunning: true })
                            {
                                PluginLog.Write("[driver] RESIDUAL：仍在运行，执行兜底停止");
                                await runtime.StopAsync("driver-cleanup").ConfigureAwait(false);
                            }
                            else
                            {
                                PluginLog.Write("[driver] cleanup check: 已停止（无残留）");
                            }

                            break;

                        case "enable":
                        case "disable":
                            await SetEnabledAsync(action == "enable", action).ConfigureAwait(false);
                            if (runtime != null) lastBroadcast = runtime.BroadcastCount;
                            break;

                        case "uninstall-sim":
                            await UninstallSimAsync(plugin).ConfigureAwait(false);
                            break;

                        case "uninstall-service":
                            await UninstallServiceAsync(plugin).ConfigureAwait(false);
                            break;
                    }
                }

                PluginLog.Write("[driver] all steps finished");
            }
            catch (Exception ex)
            {
                PluginLog.Write("[driver] EXCEPTION: " + ex);
            }
        }

        /// <summary>模拟宿主卸载时在 UI 线程上的调用：DisposeAsync().AsTask().Wait()（带 10s 上限，避免真的把测试机卡死）。</summary>
        private static async Task UninstallSimAsync(Plugin plugin)
        {
            PluginLog.Write("[uninstall-sim] BEGIN");

            var ui = Ioc.Default.GetService(typeof(BetterLyrics.Core.Interfaces.Providers.IAppUIThreadProvider))
                as BetterLyrics.Core.Interfaces.Providers.IAppUIThreadProvider;
            var done = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);

            void Blocking()
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    var task = plugin.DisposeAsync().AsTask();
                    var completed = task.Wait(TimeSpan.FromSeconds(10));
                    PluginLog.Write($"[uninstall-sim] UI 线程阻塞等待返回 completed={completed} " +
                                    $"taskIsCompleted={task.IsCompleted} elapsed={sw.ElapsedMilliseconds}ms");
                }
                catch (Exception ex)
                {
                    PluginLog.Write("[uninstall-sim] EXCEPTION: " + ex);
                }
                finally
                {
                    done.TrySetResult(sw.ElapsedMilliseconds);
                }
            }

            if (ui != null) ui.Execute(Blocking); else Blocking();

            var elapsed = await done.Task.ConfigureAwait(false);
            PluginLog.Write($"[uninstall-sim] Wait 结束 elapsed={elapsed}ms " +
                            $"running={plugin.Runtime?.IsRunning} clients={plugin.Runtime?.ClientCount}");

            await PingUiAsync("uninstall-sim").ConfigureAwait(false);
            ProbePort(plugin, "uninstall-sim");
        }

        /// <summary>真实调用宿主卸载入口 IPluginService.UninstallPlugin（会写 .delete 标记并移除 PluginInfo）。</summary>
        private static async Task UninstallServiceAsync(Plugin plugin)
        {
            PluginLog.Write("[uninstall-service] BEGIN（真实卸载入口）");

            var ui = Ioc.Default.GetService(typeof(BetterLyrics.Core.Interfaces.Providers.IAppUIThreadProvider))
                as BetterLyrics.Core.Interfaces.Providers.IAppUIThreadProvider;
            var done = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);

            void Call()
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    if (Ioc.Default.GetService(typeof(ISettingsService)) is not ISettingsService)
                    {
                        PluginLog.Write("[uninstall-service] 无法解析 ISettingsService");
                    }

                    if (Ioc.Default.GetService(typeof(IPluginService)) is IPluginService service)
                    {
                        service.UninstallPlugin(plugin.Id);
                        PluginLog.Write($"[uninstall-service] UninstallPlugin 返回 elapsed={sw.ElapsedMilliseconds}ms");
                    }
                    else
                    {
                        PluginLog.Write("[uninstall-service] IPluginService == null");
                    }
                }
                catch (Exception ex)
                {
                    PluginLog.Write("[uninstall-service] EXCEPTION: " + ex);
                }
                finally
                {
                    done.TrySetResult(sw.ElapsedMilliseconds);
                }
            }

            if (ui != null) ui.Execute(Call); else Call();

            var elapsed = await done.Task.ConfigureAwait(false);
            PluginLog.Write($"[uninstall-service] 卸载调用结束 elapsed={elapsed}ms");

            await PingUiAsync("uninstall-service").ConfigureAwait(false);
            ProbePort(plugin, "uninstall-service");
        }

        private static async Task PingUiAsync(string tag)
        {
            var ui = Ioc.Default.GetService(typeof(BetterLyrics.Core.Interfaces.Providers.IAppUIThreadProvider))
                as BetterLyrics.Core.Interfaces.Providers.IAppUIThreadProvider;

            if (ui == null)
            {
                PluginLog.Write($"[{tag}] 无 IAppUIThreadProvider，跳过 UI 存活探测");
                return;
            }

            var ping = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ui.Execute(() => ping.TrySetResult(true));

            var winner = await Task.WhenAny(ping.Task, Task.Delay(3000)).ConfigureAwait(false);
            PluginLog.Write(winner == ping.Task
                ? $"[{tag}] UI 存活确认：ping 已执行"
                : $"[{tag}] UI 3s 内无响应（疑似卡死）");
        }

        private static void ProbePort(Plugin plugin, string tag)
        {
            int port;
            try
            {
                port = plugin.Config.Port;
            }
            catch
            {
                return;
            }

            var listener = new TcpListener(IPAddress.Any, port);
            try
            {
                listener.Start();
                listener.Stop();
                PluginLog.Write($"[{tag}] 端口 {port} 已释放");
            }
            catch (Exception ex)
            {
                PluginLog.Write($"[{tag}] 端口 {port} 仍被占用: {ex.GetType().Name}");
            }
        }

        private static async Task SetEnabledAsync(bool enable, string action)
        {
            PluginLog.Write($"[driver] >>> {action}");

            try
            {
                if (CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default.GetService(typeof(ISettingsService))
                    is not ISettingsService settings)
                {
                    PluginLog.Write("[driver] ISettingsService == null");
                    return;
                }

                var info = settings.AppSettings.PluginsInfo.FirstOrDefault(p => p.Id == "LyricCast.Plugin");
                if (info == null)
                {
                    PluginLog.Write("[driver] 未找到 PluginInfo");
                    return;
                }

                // 与真实 UI 一致：在宿主 UI 线程上修改，避免 WinUI 绑定跨线程异常
                void Apply() => info.IsEnabled = enable;

                if (CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default.GetService(
                        typeof(BetterLyrics.Core.Interfaces.Providers.IAppUIThreadProvider))
                    is BetterLyrics.Core.Interfaces.Providers.IAppUIThreadProvider ui)
                {
                    ui.Execute(Apply);
                }
                else
                {
                    Apply();
                }

                PluginLog.Write($"[driver] IsEnabled -> {enable}（已提交）");
            }
            catch (Exception ex)
            {
                PluginLog.Write($"[driver] {action} EXCEPTION: {ex}");
            }

            await Task.Delay(1200).ConfigureAwait(false);
        }
    }

    internal static class PluginLog
    {
        private static readonly object Gate = new();
        private static string? _path;

        public static void Configure(string pluginDirectory)
        {
            _path = Path.Combine(pluginDirectory, "lyriccast.log");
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
                // 日志失败不能影响宿主
            }
        }
    }
}
