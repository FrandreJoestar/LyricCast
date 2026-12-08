using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Models;
using BetterLyrics.Core.Models.Lyrics;
using CommunityToolkit.Mvvm.DependencyInjection;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace LyricCast.HostProbe
{
    /// <summary>
    /// 插件运行态管理器：统一持有宿主服务引用、事件订阅、计时器、CTS 与后台任务。
    /// 设计目标：
    /// 1. Start/Stop 均可重复调用且幂等；
    /// 2. 任何时刻最多一份订阅、一个计时器、一个后台任务；
    /// 3. 不依赖宿主一定会调用 OnShutdownAsync；
    /// 4. 停止后不再处理宿主事件（残留事件会被计数并报警）。
    /// 本阶段不包含 HTTP / WebSocket（§4 约束），但预留了 Start/Stop 挂载点。
    /// </summary>
    public sealed class PluginRuntime
    {
        public enum ResolveMode
        {
            /// <summary>把首次解析调度到宿主 UI 线程（通过 IAppUIThreadProvider）。</summary>
            UiThreadPreferred,
            /// <summary>在调用线程上直接解析（用于验证线程敏感性）。</summary>
            Direct
        }

        private readonly Action<string> _log;
        private readonly ResolveMode _resolveMode;
        private readonly int _uiThreadId;

        private readonly SemaphoreSlim _opLock = new(1, 1);
        private readonly object _stateGate = new();

        private bool _running;
        private CancellationTokenSource? _cts;
        private IGsmtcService? _service;
        private PropertyChangedEventHandler? _serviceHandler;
        private PropertyChangedEventHandler? _songInfoHandler;
        private Timer? _interpolationTimer;
        private Task? _pumpTask;

        private int _startCount;
        private int _stopCount;
        private int _serviceChanges;
        private int _songInfoChanges;
        private int _interpolationTicks;
        private int _pumpTicks;
        private int _strayEvents;
        private int _pumpExited;

        private long _positionBaseTimestamp;
        private TimeSpan _positionBase;
        private bool _isPlaying;

        public PluginRuntime(Action<string> log, ResolveMode resolveMode, int uiThreadId)
        {
            _log = log;
            _resolveMode = resolveMode;
            _uiThreadId = uiThreadId;
        }

        // ---------------------------------------------------------------- 状态

        public bool IsRunning
        {
            get { lock (_stateGate) return _running; }
        }

        public int StartCount => Volatile.Read(ref _startCount);
        public int StopCount => Volatile.Read(ref _stopCount);
        public int ServiceChangeCount => Volatile.Read(ref _serviceChanges);
        public int SongInfoChangeCount => Volatile.Read(ref _songInfoChanges);
        public int InterpolationTickCount => Volatile.Read(ref _interpolationTicks);
        public int PumpTickCount => Volatile.Read(ref _pumpTicks);
        public int StrayEventCount => Volatile.Read(ref _strayEvents);
        public bool PumpExited => Volatile.Read(ref _pumpExited) == 1;
        public int SubscriptionCount => (Volatile.Read(ref _serviceHandler) != null ? 1 : 0)
                                         + (Volatile.Read(ref _songInfoHandler) != null ? 1 : 0);
        public bool HasTimer => Volatile.Read(ref _interpolationTimer) != null;
        public bool HasPumpTask => Volatile.Read(ref _pumpTask) != null;
        public string ServiceTypeName => _service?.GetType().FullName ?? "<null>";
        public string ServiceAssembly => _service?.GetType().Assembly.Location ?? "<null>";

        public TimeSpan InterpolatedPosition
        {
            get
            {
                lock (_stateGate)
                {
                    if (!_isPlaying) return _positionBase;

                    var elapsed = Stopwatch.GetElapsedTime(_positionBaseTimestamp);
                    return _positionBase + elapsed;
                }
            }
        }

        public string Snapshot(string tag)
        {
            return $"[snapshot:{tag}] running={IsRunning} startCount={StartCount} stopCount={StopCount} " +
                   $"subscriptions={SubscriptionCount} timer={HasTimer} pumpTask={HasPumpTask} pumpExited={PumpExited} " +
                   $"serviceChanges={ServiceChangeCount} songInfoChanges={SongInfoChangeCount} " +
                   $"interpTicks={InterpolationTickCount} pumpTicks={PumpTickCount} strayEvents={StrayEventCount} " +
                   $"service={ServiceTypeName}";
        }

        // ---------------------------------------------------------------- Start / Stop

        public async Task StartAsync(string reason)
        {
            await _opLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_running)
                {
                    _log($"[runtime] start ignored（已运行） reason={reason}");
                    return;
                }

                _log($"[runtime] start BEGIN reason={reason} callThread=T{Environment.CurrentManagedThreadId} mode={_resolveMode}");

                var cts = new CancellationTokenSource();
                lock (_stateGate)
                {
                    _running = true;
                    _cts = cts;
                    _positionBase = TimeSpan.Zero;
                    _positionBaseTimestamp = Stopwatch.GetTimestamp();
                    _isPlaying = false;
                }

                Interlocked.Increment(ref _startCount);

                IGsmtcService? service;
                try
                {
                    service = await ResolveServiceAsync(cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log($"[runtime] 解析 IGsmtcService 失败（完整异常）: {ex}");
                    await StopCoreAsync("resolve-failed").ConfigureAwait(false);
                    return;
                }

                if (service == null)
                {
                    _log("[runtime] 解析结果为 null，启动中止");
                    await StopCoreAsync("resolve-null").ConfigureAwait(false);
                    return;
                }

                lock (_stateGate)
                {
                    _service = service;
                }

                _log($"[runtime] service ready type={service.GetType().FullName} asm={service.GetType().Assembly.Location}");

                // 订阅（严格保证只有一份）
                if (Volatile.Read(ref _serviceHandler) != null || Volatile.Read(ref _songInfoHandler) != null)
                {
                    _log("[runtime] ERROR 检测到遗留订阅，先强制解绑（正常情况下不应出现）");
                    DetachHandlers();
                }

                var serviceHandler = new PropertyChangedEventHandler(OnServicePropertyChanged);
                var songHandler = new PropertyChangedEventHandler(OnSongInfoPropertyChanged);

                Volatile.Write(ref _serviceHandler, serviceHandler);
                Volatile.Write(ref _songInfoHandler, songHandler);

                service.PropertyChanged += serviceHandler;
                service.CurrentSongInfo.PropertyChanged += songHandler;

                // 初始同步位置基线
                lock (_stateGate)
                {
                    _positionBase = service.CurrentPosition;
                    _positionBaseTimestamp = Stopwatch.GetTimestamp();
                    _isPlaying = service.CurrentIsPlaying;
                }

                var timer = new Timer(_ => OnInterpolationTick(cts.Token), null, 250, 250);
                Volatile.Write(ref _interpolationTimer, timer);

                _pumpTask = Task.Run(() => PumpAsync(cts.Token), cts.Token);
                Volatile.Write(ref _pumpExited, 0);

                _log($"[runtime] start END subscriptions={SubscriptionCount} timer=true pumpTask=true " +
                     $"position={service.CurrentPosition} playing={service.CurrentIsPlaying}");
            }
            finally
            {
                _opLock.Release();
            }
        }

        public async Task StopAsync(string reason)
        {
            await _opLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await StopCoreAsync(reason).ConfigureAwait(false);
            }
            finally
            {
                _opLock.Release();
            }
        }

        /// <summary>调用方必须已持有 _opLock。</summary>
        private async Task StopCoreAsync(string reason)
        {
            if (!_running)
            {
                _log($"[runtime] stop ignored（已停止） reason={reason}");
                return;
            }

            _log($"[runtime] stop BEGIN reason={reason} thread=T{Environment.CurrentManagedThreadId} " +
                 $"subscriptions={SubscriptionCount} strayEvents={StrayEventCount}");

            lock (_stateGate)
            {
                _running = false;
            }

            Interlocked.Increment(ref _stopCount);

            var cts = _cts;
            _cts = null;
            try
            {
                cts?.Cancel();
            }
            catch (Exception ex)
            {
                _log($"[runtime] cts.Cancel 异常: {ex.GetType().Name}: {ex.Message}");
            }

            DetachHandlers();

            var timer = _interpolationTimer;
            Volatile.Write(ref _interpolationTimer, null);
            try
            {
                timer?.Dispose();
            }
            catch (Exception ex)
            {
                _log($"[runtime] timer dispose 异常: {ex.GetType().Name}: {ex.Message}");
            }

            var pump = _pumpTask;
            _pumpTask = null;

            if (pump != null)
            {
                try
                {
                    var completed = await Task.WhenAny(pump, Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
                    if (completed != pump)
                    {
                        _log("[runtime] STOP 超时：后台任务 3s 内未退出");
                    }
                }
                catch (Exception ex)
                {
                    _log($"[runtime] 等待后台任务异常: {ex.GetType().Name}: {ex.Message}");
                }
            }

            cts?.Dispose();

            lock (_stateGate)
            {
                _service = null;
                _isPlaying = false;
            }

            _log($"[runtime] stop END subscriptions={SubscriptionCount} timer={HasTimer} pumpTask={HasPumpTask} " +
                 $"pumpExited={PumpExited} strayEvents={StrayEventCount}");
        }

        private void DetachHandlers()
        {
            var service = _service;
            var serviceHandler = Interlocked.Exchange(ref _serviceHandler, null);
            var songHandler = Interlocked.Exchange(ref _songInfoHandler, null);

            if (service != null)
            {
                try
                {
                    if (serviceHandler != null) service.PropertyChanged -= serviceHandler;
                }
                catch (Exception ex)
                {
                    _log($"[runtime] 解绑 service.PropertyChanged 异常: {ex.GetType().Name}: {ex.Message}");
                }

                try
                {
                    if (songHandler != null) service.CurrentSongInfo.PropertyChanged -= songHandler;
                }
                catch (Exception ex)
                {
                    _log($"[runtime] 解绑 SongInfo.PropertyChanged 异常: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        // ---------------------------------------------------------------- 懒解析

        private async Task<IGsmtcService?> ResolveServiceAsync(CancellationToken token)
        {
            if (_service != null) return _service; // 已解析则直接复用（按需 + 缓存）

            var callThread = Environment.CurrentManagedThreadId;
            var stopwatch = Stopwatch.StartNew();

            object? raw;

            var onUiThread = Environment.CurrentManagedThreadId == _uiThreadId;

            if (_resolveMode == ResolveMode.UiThreadPreferred && !onUiThread &&
                Ioc.Default.GetService(typeof(IAppUIThreadProvider)) is IAppUIThreadProvider ui)
            {
                var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

                ui.Execute(() =>
                {
                    try
                    {
                        _log($"[runtime] resolve running on T{Environment.CurrentManagedThreadId}（UI 线程调度）");
                        tcs.TrySetResult(Ioc.Default.GetService(typeof(IGsmtcService)));
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                });

                using var registration = token.Register(() => tcs.TrySetCanceled(token));
                raw = await tcs.Task.ConfigureAwait(false);
            }
            else
            {
                _log($"[runtime] resolve running on T{Environment.CurrentManagedThreadId}（直接解析，onUiThread={onUiThread}）");
                raw = Ioc.Default.GetService(typeof(IGsmtcService));
            }

            stopwatch.Stop();

            _log($"[runtime] resolve done callThread=T{callThread} elapsed={stopwatch.Elapsed.TotalMilliseconds:F1}ms " +
                 $"result={(raw == null ? "<null>" : raw.GetType().FullName)}");

            return raw as IGsmtcService;
        }

        // ---------------------------------------------------------------- 事件

        private void OnServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (!IsRunning)
            {
                Interlocked.Increment(ref _strayEvents);
                _log($"[runtime] STRAY 事件（停止后仍收到）: {e.PropertyName}");
                return;
            }

            try
            {
                Interlocked.Increment(ref _serviceChanges);
                var service = _service;
                var name = e.PropertyName;

                switch (name)
                {
                    case nameof(IGsmtcService.CurrentSongInfo):
                        _log($"[change] {name}: {DescribeSong(service?.CurrentSongInfo)}");
                        break;

                    case nameof(IGsmtcService.CurrentLyricsData):
                        _log($"[change] {name}: {DescribeLyrics(service?.CurrentLyricsData)}");
                        break;

                    case nameof(IGsmtcService.CurrentPosition):
                        lock (_stateGate)
                        {
                            _positionBase = service?.CurrentPosition ?? TimeSpan.Zero;
                            _positionBaseTimestamp = Stopwatch.GetTimestamp();
                        }
                        _log($"[change] {name}: {service?.CurrentPosition} interpolated={InterpolatedPosition.TotalSeconds:F3}s");
                        break;

                    case nameof(IGsmtcService.CurrentIsPlaying):
                        lock (_stateGate)
                        {
                            _positionBase = service?.CurrentPosition ?? TimeSpan.Zero;
                            _positionBaseTimestamp = Stopwatch.GetTimestamp();
                            _isPlaying = service?.CurrentIsPlaying ?? false;
                        }
                        _log($"[change] {name}: {service?.CurrentIsPlaying}");
                        break;

                    case nameof(IGsmtcService.AlbumArtBytes):
                        _log($"[change] {name}: length={service?.AlbumArtBytes?.Length ?? -1}");
                        break;

                    case nameof(IGsmtcService.CurrentMediaSourceProviderInfo):
                        var info = service?.CurrentMediaSourceProviderInfo;
                        _log($"[change] {name}: provider={(info == null ? "<null>" : "\"" + info.Provider + "\"")}");
                        break;
                }
            }
            catch (Exception ex)
            {
                _log($"[change] HANDLER EXCEPTION: {ex}");
            }
        }

        private void OnSongInfoPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (!IsRunning)
            {
                Interlocked.Increment(ref _strayEvents);
                _log($"[runtime] STRAY SongInfo 事件（停止后仍收到）: {e.PropertyName}");
                return;
            }

            try
            {
                Interlocked.Increment(ref _songInfoChanges);
                _log($"[change] SongInfo.{e.PropertyName}: {DescribeSong(sender as SongInfo)}");
            }
            catch (Exception ex)
            {
                _log($"[change] SongInfo HANDLER EXCEPTION: {ex}");
            }
        }

        private void OnInterpolationTick(CancellationToken token)
        {
            if (token.IsCancellationRequested || !IsRunning) return;

            try
            {
                Interlocked.Increment(ref _interpolationTicks);
            }
            catch
            {
                // 计时器回调不能抛异常
            }
        }

        private async Task PumpAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(1000, token).ConfigureAwait(false);
                    Interlocked.Increment(ref _pumpTicks);
                }
            }
            catch (OperationCanceledException)
            {
                // 正常停止
            }
            catch (Exception ex)
            {
                _log($"[runtime] pump 异常: {ex}");
            }
            finally
            {
                Volatile.Write(ref _pumpExited, 1);
                _log("[runtime] pump 已退出");
            }
        }

        // ---------------------------------------------------------------- 格式化

        private static string DescribeSong(SongInfo? song)
        {
            if (song == null) return "<null>";

            return $"title=\"{Truncate(song.Title, 40)}\" artist=\"{Truncate(song.Artist, 30)}\" " +
                   $"album=\"{Truncate(song.Album, 30)}\" durationMs={song.DurationMs:F0} playerId={song.PlayerId ?? "<null>"}";
        }

        private static string DescribeLyrics(LyricsData? lyrics)
        {
            if (lyrics == null) return "<null>";

            var lines = lyrics.LyricsLines;
            if (lines == null) return "lines=<null>";

            var first = lines.Count > 0 ? lines[0] : null;
            return $"lines={lines.Count} first=\"{Truncate(first?.PrimaryText, 40)}\"";
        }

        private static string Truncate(string? value, int max)
        {
            if (string.IsNullOrEmpty(value)) return value ?? "";
            return value.Length <= max ? value : value.Substring(0, max) + "…";
        }
    }
}
