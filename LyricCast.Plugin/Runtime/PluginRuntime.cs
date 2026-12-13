using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.Core.Interfaces.Services;
using CommunityToolkit.Mvvm.DependencyInjection;
using LyricCast.Server;
using System.ComponentModel;
using System.Diagnostics;

namespace LyricCast.Plugin.Runtime
{
    /// <summary>
    /// 正式插件的运行态管理器：统一持有宿主服务引用、事件订阅、HTTP/WebSocket 服务、
    /// 进度插值计时器、CancellationTokenSource 与后台任务。
    /// Start/Stop 幂等，可重复调用；不依赖 OnShutdownAsync 一定会被宿主重复调用。
    /// </summary>
    public sealed class PluginRuntime
    {
        private readonly Config _config;
        private readonly string _dataDirectory;
        private readonly Action<string> _log;
        private readonly int _uiThreadId;
        private readonly SnapshotStore _store;

        private readonly SemaphoreSlim _opLock = new(1, 1);
        private readonly object _serviceLock = new();

        private LyricCastServer? _server;
        private IGsmtcService? _service;
        private Task<IGsmtcService?>? _serviceTask;

        private CancellationTokenSource? _cts;
        private Task? _initTask;
        private Timer? _positionTimer;
        private PropertyChangedEventHandler? _serviceHandler;
        private PropertyChangedEventHandler? _songInfoHandler;

        private bool _running;
        private int _startCount;
        private int _stopCount;
        private int _positionTicks;
        private int _broadcasts;

        public PluginRuntime(Config config, string dataDirectory, int uiThreadId, SnapshotStore store,
            Action<string> log)
        {
            _config = config;
            if (store != null)
            {
                store.PositionOffsetProvider = () => _config.PositionOffsetMs;
                store.PositionFollowThresholdProvider = () => _config.PositionFollowThresholdMs;
                store.UseSourceProfileProvider = () => _config.UseSourceProfile;
            }
            _dataDirectory = dataDirectory;
            _uiThreadId = uiThreadId;
            _store = store;
            _log = log;
        }

        public bool IsRunning
        {
            get
            {
                lock (_serviceLock) return _running;
            }
        }

        public int StartCount => Volatile.Read(ref _startCount);
        public int StopCount => Volatile.Read(ref _stopCount);
        public int PositionTicks => Volatile.Read(ref _positionTicks);
        public int BroadcastCount => Volatile.Read(ref _broadcasts);
        public int SubscriptionCount => (Volatile.Read(ref _serviceHandler) != null ? 1 : 0)
                                        + (Volatile.Read(ref _songInfoHandler) != null ? 1 : 0);
        public int ClientCount => _server?.ClientCount ?? 0;
        public long DroppedMessages => _server?.DroppedMessages ?? 0;
        public string? Endpoint => _server?.BoundEndpoint;
        public string? PairingCode => _server?.PairingCode;
        public DateTime PairingCodeExpiresUtc => _server?.PairingCodeExpiresUtc ?? DateTime.MinValue;

        public string Snapshot(string tag)
            => $"[runtime:{tag}] running={IsRunning} start={StartCount} stop={StopCount} subs={SubscriptionCount} " +
               $"ticks={PositionTicks} broadcasts={BroadcastCount} clients={ClientCount} dropped={DroppedMessages} " +
               $"endpoint={Endpoint ?? "<null>"} server={_server?.StatsSnapshot() ?? "<null>"}";

        // ---------------------------------------------------------------- start / stop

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

                _log($"[runtime] start BEGIN reason={reason} thread=T{Environment.CurrentManagedThreadId}");

                var cts = new CancellationTokenSource();
                _cts = cts;
                _running = true;
                Interlocked.Increment(ref _startCount);

                var options = new LyricCastServerOptions
                {
                    Port = _config.Port,
                    AccessToken = _config.AccessToken,
                    EnableCors = _config.EnableCors,
                    MaxWebSocketClients = Math.Clamp(_config.MaxWebSocketClients, 1, 32),
                    DataDirectory = _dataDirectory
                };

                try
                {
                    var signature = $"{options.Port}|{options.AccessToken}|{_dataDirectory}";
                    if (_server == null || !string.Equals(_serverSignature, signature, StringComparison.Ordinal))
                    {
                        // 端口/旧令牌/设备目录变化时重建服务对象（配对状态与设备存储随之切换）
                        _server = new LyricCastServer(_store, options, _log);
                        _serverSignature = signature;
                    }

                    await _server.StartAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (ex is System.Net.Sockets.SocketException socket &&
                        socket.SocketErrorCode == System.Net.Sockets.SocketError.AddressAlreadyInUse)
                    {
                        // 明确的可读提示：用户需要到插件设置里换端口后重新启用
                        _log($"[runtime] 端口 {options.Port} 已被占用，网络服务未启动；请在插件设置中更换端口后重新启用 LyricCast");
                    }
                    else
                    {
                        _log($"[runtime] 启动网络服务失败（完整异常）: {ex}");
                    }

                    await StopCoreAsync("start-failed").ConfigureAwait(false);
                    return;
                }

                _positionTimer = new Timer(_ => OnPositionTick(), null, 1000, 1000);
                _initTask = EnsureServiceAsync(cts.Token);

                _log($"[runtime] start END endpoint={_server.BoundEndpoint} tokenRequired={!string.IsNullOrEmpty(options.AccessToken)} " +
                     $"positionOffsetMs={_config.PositionOffsetMs} followThresholdMs={_config.PositionFollowThresholdMs} " +
                     $"autoProfile={_config.UseSourceProfile}");
            }
            finally
            {
                _opLock.Release();
            }
        }

        private string? _serverSignature;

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

            _log($"[runtime] stop BEGIN reason={reason} subs={SubscriptionCount} {_server?.StatsSnapshot()}");

            _running = false;
            Interlocked.Increment(ref _stopCount);

            var cts = _cts;
            _cts = null;

            try
            {
                cts?.Cancel();
            }
            catch
            {
                // 忽略
            }

            DetachHostHandlers();

            var timer = _positionTimer;
            _positionTimer = null;
            try
            {
                timer?.Dispose();
            }
            catch
            {
                // 忽略
            }

            // 先关闭网络服务：停止接受新请求、关闭所有 WebSocket 客户端
            if (_server != null)
            {
                try
                {
                    await _server.StopAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log($"[runtime] 停止网络服务异常: {ex.GetType().Name}: {ex.Message}");
                }
            }

            var initTask = _initTask;
            _initTask = null;
            if (initTask != null)
            {
                try
                {
                    await Task.WhenAny(initTask, Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
                }
                catch
                {
                    // 忽略
                }
            }

            cts?.Dispose();

            // 清空 single-flight 任务：下次 Start 必须重新订阅宿主事件
            lock (_serviceLock)
            {
                _serviceTask = null;
            }

            _log($"[runtime] stop END subs={SubscriptionCount} {_server?.StatsSnapshot()}");
        }

        // ---------------------------------------------------------------- 宿主服务（single-flight）

        private Task<IGsmtcService?> EnsureServiceAsync(CancellationToken token)
        {
            lock (_serviceLock)
            {
                return _serviceTask ??= InitializeServiceAndSubscribeAsync(token);
            }
        }

        private async Task<IGsmtcService?> InitializeServiceAndSubscribeAsync(CancellationToken token)
        {
            try
            {
                var service = _service;
                if (service == null)
                {
                    service = await ResolveServiceAsync().ConfigureAwait(false);

                    if (service == null)
                    {
                        _log("[runtime] IGsmtcService 解析结果为 null");
                        return null;
                    }

                    lock (_serviceLock)
                    {
                        _service = service;
                    }
                }

                // 停止后不得继续初始化或创建订阅
                if (token.IsCancellationRequested || !IsRunning)
                {
                    _log("[runtime] 解析完成时插件已停止，放弃订阅");
                    return service;
                }

                if (Volatile.Read(ref _serviceHandler) != null)
                {
                    _log("[runtime] 已存在订阅，跳过重复订阅");
                    return service;
                }

                var serviceHandler = new PropertyChangedEventHandler(OnServicePropertyChanged);
                var songHandler = new PropertyChangedEventHandler(OnSongInfoPropertyChanged);

                Volatile.Write(ref _serviceHandler, serviceHandler);
                Volatile.Write(ref _songInfoHandler, songHandler);

                service.PropertyChanged += serviceHandler;
                service.CurrentSongInfo.PropertyChanged += songHandler;

                var snapshot = _store.Attach(service);
                _server?.Broadcast("state", snapshot.Project(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                Interlocked.Increment(ref _broadcasts);

                _log($"[runtime] 订阅完成 subs={SubscriptionCount} song=\"{snapshot.Song?.Title ?? "<none>"}\" " +
                     $"lyrics={snapshot.Lyrics.State} cover={snapshot.Cover.Id ?? "<none>"}");
                return service;
            }
            catch (Exception ex)
            {
                _log($"[runtime] 初始化宿主服务失败（完整异常）: {ex}");
                lock (_serviceLock)
                {
                    _serviceTask = null; // 允许下次 Start 重试
                }

                return null;
            }
        }

        private async Task<IGsmtcService?> ResolveServiceAsync()
        {
            if (Ioc.Default.GetService(typeof(IGsmtcService)) is IGsmtcService cached)
            {
                return cached;
            }

            // 宿主没有公开“初始化完成”信号；这里只做一次按需解析，并尽量在 UI 线程执行构造函数
            if (Environment.CurrentManagedThreadId != _uiThreadId &&
                Ioc.Default.GetService(typeof(IAppUIThreadProvider)) is IAppUIThreadProvider ui)
            {
                var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

                ui.Execute(() =>
                {
                    try
                    {
                        tcs.TrySetResult(Ioc.Default.GetService(typeof(IGsmtcService)));
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                });

                var raw = await tcs.Task.ConfigureAwait(false);
                return raw as IGsmtcService;
            }

            return Ioc.Default.GetService(typeof(IGsmtcService)) as IGsmtcService;
        }

        private void DetachHostHandlers()
        {
            var service = _service;
            var serviceHandler = Interlocked.Exchange(ref _serviceHandler, null);
            var songHandler = Interlocked.Exchange(ref _songInfoHandler, null);

            if (service == null) return;

            try
            {
                if (serviceHandler != null) service.PropertyChanged -= serviceHandler;
            }
            catch (Exception ex)
            {
                _log($"[runtime] 解绑 PropertyChanged 异常: {ex.GetType().Name}");
            }

            try
            {
                if (songHandler != null) service.CurrentSongInfo.PropertyChanged -= songHandler;
            }
            catch (Exception ex)
            {
                _log($"[runtime] 解绑 SongInfo.PropertyChanged 异常: {ex.GetType().Name}");
            }
        }

        // ---------------------------------------------------------------- 宿主事件 → 广播

        private void OnServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (!IsRunning) return;

            var property = e.PropertyName ?? "";

            // 只处理会影响播放快照的属性。宿主 ScrobbledDuration 每秒变化一次，
            // 若每次都 Rebuild() 会不断重置 PositionAtUnixMs，使 BroadcastPosition 的
            // 插值失效（服务端位置退化成阶梯值，最终导致浏览器端歌词回弹）。
            switch (property)
            {
                case nameof(IGsmtcService.CurrentSongInfo):
                case nameof(IGsmtcService.CurrentLyricsData):
                case nameof(IGsmtcService.CurrentIsPlaying):
                case nameof(IGsmtcService.CurrentPosition):
                case nameof(IGsmtcService.AlbumArtBytes):
                    break;
                default:
                    return;
            }

            try
            {
                var before = _store.Current;
                var after = _store.Rebuild(property);

                switch (property)
                {
                    case nameof(IGsmtcService.CurrentSongInfo):
                        BroadcastPlayback(after);
                        if (!string.Equals(before.Lyrics.SongKey, after.Lyrics.SongKey, StringComparison.Ordinal))
                        {
                            BroadcastLyrics(after);
                        }

                        if (!string.Equals(before.Cover.Id, after.Cover.Id, StringComparison.Ordinal))
                        {
                            BroadcastCover(after);
                        }

                        break;

                    case nameof(IGsmtcService.CurrentLyricsData):
                        BroadcastLyrics(after);
                        break;

                    case nameof(IGsmtcService.CurrentIsPlaying):
                        BroadcastPlayback(after);
                        break;

                    case nameof(IGsmtcService.CurrentPosition):
                        // 真正的 Seek 会被 BroadcastProgress 识别为 playback（浏览器重建基准）；
                        // 普通阶梯/漂移走 position 心跳做平滑校准。
                        BroadcastProgress(after);
                        break;

                    case nameof(IGsmtcService.AlbumArtBytes):
                        if (!string.Equals(before.Cover.Id, after.Cover.Id, StringComparison.Ordinal))
                        {
                            BroadcastCover(after);
                        }

                        break;
                }
            }
            catch (Exception ex)
            {
                _log($"[runtime] 宿主事件处理异常: {ex}");
            }
        }

        private void OnSongInfoPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (!IsRunning) return;

            try
            {
                var before = _store.Current;
                var after = _store.Rebuild("SongInfo." + e.PropertyName);

                if (Math.Abs(before.DurationMs - after.DurationMs) > 0.5 ||
                    before.IsPlaying != after.IsPlaying ||
                    !string.Equals(before.Song?.Title, after.Song?.Title, StringComparison.Ordinal))
                {
                    BroadcastPlayback(after);
                }
            }
            catch (Exception ex)
            {
                _log($"[runtime] SongInfo 事件处理异常: {ex}");
            }
        }

        private void OnPositionTick()
        {
            if (!IsRunning) return;

            try
            {
                var tick = Interlocked.Increment(ref _positionTicks);
                var snapshot = _store.Current;
                if (!snapshot.Ready) return;

                if (tick % 10 == 0)
                {
                    _log($"[tick] ticks={tick} playing={snapshot.IsPlaying} pos={snapshot.PositionMs:F0} " +
                         $"clients={ClientCount} broadcasts={BroadcastCount}");
                }

                // 播放中每秒推送；暂停时降低频率（每 5 秒）
                if (!snapshot.IsPlaying && tick % 5 != 0) return;

                BroadcastProgress(snapshot);
            }
            catch (Exception ex)
            {
                _log($"[runtime] 位置推送异常: {ex.GetType().Name}");
            }
        }

        private void BroadcastPlayback(PlaybackSnapshot snapshot)
        {
            // 锚点发生变化（切歌/播放/暂停/Seek）：下一次进度广播重新开始比较
            _lastProgressPositionMs = double.NaN;
            _lastProgressAtUnixMs = 0;

            _server?.Broadcast("playback", new
            {
                song = snapshot.Song,
                playback = snapshot.Playback,
                isPlaying = snapshot.IsPlaying,
                positionMs = snapshot.PositionMs,
                positionAtUnixMs = snapshot.PositionAtUnixMs,
                durationMs = snapshot.DurationMs
            });

            Interlocked.Increment(ref _broadcasts);
        }

        private void BroadcastLyrics(PlaybackSnapshot snapshot)
        {
            _server?.Broadcast("lyrics", snapshot.Lyrics);
            Interlocked.Increment(ref _broadcasts);
        }

        private void BroadcastCover(PlaybackSnapshot snapshot)
        {
            _server?.Broadcast("cover", new
            {
                id = snapshot.Cover.Id,
                contentType = snapshot.Cover.ContentType,
                size = snapshot.Cover.Size,
                hasCover = snapshot.Cover.Id != null,
                url = snapshot.Cover.Id == null ? null : "/api/cover?v=" + snapshot.Cover.Id
            });

            Interlocked.Increment(ref _broadcasts);
        }

        private const double SeekBroadcastThresholdMs = 1500;

        private double _lastProgressPositionMs = double.NaN;
        private long _lastProgressAtUnixMs;

        /// <summary>
        /// 进度广播（position 心跳）：位置相对上一条进度若发生超出流逝时间的跳变，
        /// 说明发生了 Seek，改用 playback 消息让浏览器显式重建基准；否则走平滑校准。
        /// </summary>
        private void BroadcastProgress(PlaybackSnapshot snapshot)
        {
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var positionMs = snapshot.PositionMs;
            if (snapshot.IsPlaying)
            {
                positionMs += nowMs - snapshot.PositionAtUnixMs;
            }

            positionMs = Math.Max(0, positionMs);

            var isSeek = false;
            if (!double.IsNaN(_lastProgressPositionMs))
            {
                var elapsed = Math.Max(0, nowMs - _lastProgressAtUnixMs);
                var expected = snapshot.IsPlaying ? elapsed : 0;
                var drift = (positionMs - _lastProgressPositionMs) - expected;
                isSeek = Math.Abs(drift) > SeekBroadcastThresholdMs;
            }

            _lastProgressPositionMs = positionMs;
            _lastProgressAtUnixMs = nowMs;

            if (isSeek)
            {
                BroadcastPlayback(snapshot);
                return;
            }

            _server?.Broadcast("position", new
            {
                positionMs,
                atUnixMs = nowMs,
                isPlaying = snapshot.IsPlaying,
                durationMs = snapshot.DurationMs
            });

            Interlocked.Increment(ref _broadcasts);
        }
    }
}
