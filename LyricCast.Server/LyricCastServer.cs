using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LyricCast.Server
{
    public sealed class LyricCastServerOptions
    {
        public int Port { get; init; } = 41234;

        /// <summary>访问令牌；为空表示不做鉴权（正式插件会自动生成）。</summary>
        public string? AccessToken { get; init; }

        /// <summary>是否回显 CORS 头。默认关闭：浏览器跨域请求拿不到 Access-Control-Allow-Origin。</summary>
        public bool EnableCors { get; init; }

        public int MaxWebSocketClients { get; init; } = 8;
        public int MaxConcurrentConnections { get; init; } = 32;
        public int ClientQueueCapacity { get; init; } = 32;

        /// <summary>设备存储与配置的根目录（插件传入插件目录；测试可传临时目录）。</summary>
        public string? DataDirectory { get; init; }

        /// <summary>一次性配对码有效期（默认 180 秒）。</summary>
        public TimeSpan PairingCodeLifetime { get; init; } = TimeSpan.FromSeconds(180);

        /// <summary>设备凭证有效期（默认 30 天，不做滑动续期）。</summary>
        public TimeSpan DeviceCredentialLifetime { get; init; } = TimeSpan.FromDays(30);

        public int MaxDevices { get; init; } = 16;
        public int MaxPairingAttemptsPerMinutePerIp { get; init; } = 10;
        public int MaxPairingFailuresPerMinuteGlobal { get; init; } = 30;
        public TimeSpan PairingGlobalPause { get; init; } = TimeSpan.FromSeconds(60);
        public int AdminRateLimitPerMinute { get; init; } = 120;

        /// <summary>只接受私网/回环地址的连接（默认开启）。</summary>
        public bool AllowOnlyPrivateNetworks { get; init; } = true;

        public int MaxCoverBytes { get; init; } = 4 * 1024 * 1024;
    }

    /// <summary>
    /// LyricCast 的 HTTP + WebSocket 服务。基于 TcpListener 自行处理 HTTP 报文与 WebSocket 握手，
    /// 不依赖 ASP.NET Core（宿主运行时没有 Microsoft.AspNetCore.App），也不需要 HttpListener 的 URL ACL。
    /// 不引用任何 BetterLyrics 类型，只通过 <see cref="ISnapshotSource"/> 读取不可变快照。
    /// </summary>
    public sealed class LyricCastServer : IAsyncDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        private readonly ISnapshotSource _source;
        private readonly LyricCastServerOptions _options;
        private readonly Action<string> _log;

        private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
        private readonly ConcurrentDictionary<string, WebSocketSession> _sessions = new();

        private readonly PairingCodeManager _pairing;
        private readonly DeviceStore _devices;
        private readonly AuthService _auth;

        private TcpListener? _listener;
        private Task? _acceptLoop;
        private CancellationTokenSource _cts = new();
        private int _activeConnections;
        private int _running;
        private int _sessionSeq;
        private long _messageSeq;

        private long _totalRequests;
        private long _totalWebSocketConnections;
        private long _droppedMessages;
        private long _rejectedConnections;
        private long _rejectedRequests;

        public LyricCastServer(ISnapshotSource source, LyricCastServerOptions options, Action<string> log)
        {
            _source = source;
            _options = options;
            _log = log;

            var dataDirectory = string.IsNullOrEmpty(options.DataDirectory)
                ? Path.Combine(Path.GetTempPath(), "lyriccast-server")
                : options.DataDirectory;

            _devices = new DeviceStore(
                Path.Combine(dataDirectory, "devices", "devices.json"),
                options.DeviceCredentialLifetime,
                options.MaxDevices,
                log);

            _pairing = new PairingCodeManager(
                options.PairingCodeLifetime,
                options.MaxPairingAttemptsPerMinutePerIp,
                options.MaxPairingFailuresPerMinuteGlobal,
                options.PairingGlobalPause);

            _auth = new AuthService(options, _devices);
        }

        public bool IsRunning => Volatile.Read(ref _running) == 1;
        public string? BoundEndpoint { get; private set; }
        public int ClientCount => _sessions.Count;
        public long TotalRequests => Interlocked.Read(ref _totalRequests);
        public long TotalWebSocketConnections => Interlocked.Read(ref _totalWebSocketConnections);
        public long DroppedMessages => Interlocked.Read(ref _droppedMessages);
        public long RejectedConnections => Interlocked.Read(ref _rejectedConnections);
        public long RejectedRequests => Interlocked.Read(ref _rejectedRequests);

        /// <summary>进程内诊断/测试用；网络层只在 /admin 管理接口返回配对码。</summary>
        public string? PairingCode => _pairing.GetStatus().Code;

        public DateTime PairingCodeExpiresUtc => _pairing.GetStatus().ExpiresAtUtc;

        public int DeviceCount => _devices.Count;

        public string StatsSnapshot()
            => $"running={IsRunning} endpoint={BoundEndpoint} clients={ClientCount} requests={TotalRequests} " +
               $"wsTotal={TotalWebSocketConnections} dropped={DroppedMessages} rejected={RejectedConnections} " +
               $"rejectedRequests={RejectedRequests} devices={DeviceCount}";

        // ---------------------------------------------------------------- start / stop

        public async Task StartAsync()
        {
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (IsRunning) return;

                if (_cts.IsCancellationRequested)
                {
                    _cts.Dispose();
                    _cts = new CancellationTokenSource();
                }

                var listener = new TcpListener(IPAddress.Any, _options.Port);
                listener.Start();
                _listener = listener;
                Volatile.Write(ref _running, 1);

                var addresses = GetLanAddresses();
                BoundEndpoint = $"http://{addresses.FirstOrDefault() ?? "127.0.0.1"}:{_options.Port}";

                _log($"[server] listening on 0.0.0.0:{_options.Port}（LAN: {string.Join(", ", addresses.Select(a => $"http://{a}:{_options.Port}"))}）");
                _log($"[server] tokenRequired={!string.IsNullOrEmpty(_options.AccessToken)} cors={_options.EnableCors} " +
                     $"maxClients={_options.MaxWebSocketClients}");

                _pairing.Regenerate();
                _log($"[server] 一次性配对码已生成（8 位 / {_options.PairingCodeLifetime.TotalSeconds:F0}s / 一次性），" +
                     $"只在 http://127.0.0.1:{_options.Port}/admin 显示");

                _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task StopAsync()
        {
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!IsRunning && _listener == null) return;

                _log($"[server] stopping; {StatsSnapshot()}");

                Volatile.Write(ref _running, 0);

                // 停止时清空配对码与失败计数；设备授权持久化，不受影响。
                _pairing.Clear();

                // 1) 先停止接受新连接（关闭监听 socket，Accept 循环会自行退出）
                try
                {
                    _listener?.Stop();
                }
                catch
                {
                    // 忽略
                }

                _listener = null;

                // 2) 并行向所有客户端发 Close 帧，并给对端一点时间回应
                //    （必须并行：串行时每个客户端的最坏等待会叠加，卸载会被拖成数秒）
                var sessions = _sessions.Values.ToArray();
                if (sessions.Length > 0)
                {
                    await Task.WhenAll(sessions.Select(s =>
                        s.RequestCloseAsync(TimeSpan.FromMilliseconds(250)))).ConfigureAwait(false);

                    var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(300);
                    while (!_sessions.IsEmpty && DateTime.UtcNow < deadline)
                    {
                        await Task.Delay(25).ConfigureAwait(false);
                    }
                }

                // 3) 取消令牌并强制释放仍未退出的连接
                try
                {
                    _cts.Cancel();
                }
                catch
                {
                    // 忽略
                }

                var remaining = _sessions.Values.ToArray();
                if (remaining.Length > 0)
                {
                    await Task.WhenAll(remaining.Select(s => s.DisposeAsync().AsTask())).ConfigureAwait(false);
                }

                _sessions.Clear();

                if (_acceptLoop != null)
                {
                    try
                    {
                        await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _log($"[server] AcceptLoop 未在 1s 内退出: {ex.GetType().Name}");
                    }

                    _acceptLoop = null;
                }

                BoundEndpoint = null;
                _log("[server] stopped");
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync().ConfigureAwait(false);
            _lifecycleLock.Dispose();
            _cts.Dispose();
        }

        // ---------------------------------------------------------------- broadcast

        public void Broadcast(string type, object? data)
        {
            if (!IsRunning || _sessions.IsEmpty) return;

            var payload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type,
                seq = Interlocked.Increment(ref _messageSeq),
                at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                data
            }, JsonOptions);

            if (payload.Length > 1024 * 1024)
            {
                _log($"[server] 跳过过大的消息 type={type} size={payload.Length}");
                return;
            }

            foreach (var pair in _sessions)
            {
                if (pair.Value.TrySend(payload)) continue;

                Interlocked.Increment(ref _droppedMessages);
                _log($"[server] 客户端 {pair.Key} 队列已满（慢客户端），断开连接");
                _sessions.TryRemove(pair.Key, out _);
                _ = pair.Value.DisposeAsync().AsTask();
            }
        }

        // ---------------------------------------------------------------- accept

        private async Task AcceptLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                var listener = _listener;
                if (listener == null) break;

                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) break;
                    _log($"[server] Accept 异常: {ex.GetType().Name}: {ex.Message}");

                    try
                    {
                        await Task.Delay(50, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    continue;
                }

                var remote = client.Client.RemoteEndPoint as IPEndPoint;

                if (_options.AllowOnlyPrivateNetworks && remote != null && !HttpProtocol.IsPrivateOrLoopback(remote.Address))
                {
                    Interlocked.Increment(ref _rejectedConnections);
                    _log($"[server] 拒绝非私网连接: {remote.Address}");
                    SafeClose(client);
                    continue;
                }

                if (Interlocked.Increment(ref _activeConnections) > _options.MaxConcurrentConnections)
                {
                    Interlocked.Decrement(ref _activeConnections);
                    Interlocked.Increment(ref _rejectedConnections);
                    _log("[server] 超过最大并发连接数，拒绝连接");
                    SafeClose(client);
                    continue;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await HandleConnectionAsync(client, remote?.Address, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // 正常停止
                    }
                    catch (Exception ex)
                    {
                        _log($"[server] 连接处理异常: {ex.GetType().Name}: {ex.Message}");
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _activeConnections);
                        SafeClose(client);
                    }
                }, token);
            }
        }

        private static void SafeClose(TcpClient client)
        {
            try
            {
                client.Close();
            }
            catch
            {
                // 忽略
            }
        }

        private async Task HandleConnectionAsync(TcpClient client, IPAddress? remoteAddress, CancellationToken token)
        {
            client.NoDelay = true;

            // 注意：不要在这层套 BufferedStream —— WebSocket 发送路径不保证调用 Flush，
            // 缓冲会把 101 之后的首帧（hello）困在缓冲区里。请求体的“多读”由 head.Leftover 处理。
            using var stream = client.GetStream();
            using var headCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            headCts.CancelAfter(TimeSpan.FromSeconds(10));

            var head = await HttpProtocol.ReadHeadAsync(stream, headCts.Token).ConfigureAwait(false);
            if (head == null) return;

            Interlocked.Increment(ref _totalRequests);

            // Host 校验（阻止 DNS rebinding：Host 必须是本机私网 IP / localhost / 机器名，且端口一致）
            if (!IsHostAllowed(head))
            {
                Interlocked.Increment(ref _rejectedRequests);
                _log($"[security] 拒绝 Host: {head.Header("Host")}");
                await HttpProtocol.WriteJsonAsync(stream, 400, """{"error":"bad_host"}""", null, token).ConfigureAwait(false);
                return;
            }

            // Origin 校验（阻止不可信网页跨站连接）
            if (!IsOriginAllowed(head))
            {
                Interlocked.Increment(ref _rejectedRequests);
                _log($"[security] 拒绝 Origin: {head.Header("Origin")}（Host={head.Header("Host")}）");
                await HttpProtocol.WriteJsonAsync(stream, 403, """{"error":"origin_not_allowed"}""", null, token)
                    .ConfigureAwait(false);
                return;
            }

            // 报文框架校验：拒绝 Transfer-Encoding、重复/超长 Content-Length、非配对接口的请求体
            if (!ValidateFraming(head, out var contentLength, out var framingError, out var framingStatus))
            {
                Interlocked.Increment(ref _rejectedRequests);
                _log($"[security] 拒绝请求框架: {framingError} path={head.Path}");
                await HttpProtocol.WriteJsonAsync(stream, framingStatus, $$"""{"error":"{{framingError}}"}""", null, token)
                    .ConfigureAwait(false);
                return;
            }

            if (head.Method == "OPTIONS")
            {
                await HttpProtocol.WriteAsync(stream, 204, HttpProtocol.ReasonPhrase(204), "text/plain",
                    ReadOnlyMemory<byte>.Empty, CorsHeaders(head, includeMethods: true), token).ConfigureAwait(false);
                return;
            }

            switch (head.Path)
            {
                case "/ws":
                    await HandleWebSocketAsync(stream, head, remoteAddress, token).ConfigureAwait(false);
                    return;

                case "/api/pair":
                    await HandlePairAsync(stream, head, contentLength, remoteAddress, token).ConfigureAwait(false);
                    return;

                case "/admin":
                    await HandleAdminPageAsync(stream, head, remoteAddress, token).ConfigureAwait(false);
                    return;

                case "/api/admin/pairing":
                    await HandleAdminPairingAsync(stream, head, remoteAddress, token).ConfigureAwait(false);
                    return;

                case "/api/admin/pairing/regenerate":
                    await HandleAdminRegenerateAsync(stream, head, remoteAddress, token).ConfigureAwait(false);
                    return;

                case "/api/admin/devices":
                    await HandleAdminDevicesAsync(stream, head, remoteAddress, token).ConfigureAwait(false);
                    return;

                case "/api/admin/devices/revoke":
                    await HandleAdminRevokeAsync(stream, head, contentLength, remoteAddress, token).ConfigureAwait(false);
                    return;

                case "/api/state":
                    await HandleStateAsync(stream, head, token).ConfigureAwait(false);
                    return;

                case "/api/cover":
                case "/api/cover.jpg":
                    await HandleCoverAsync(stream, head, token).ConfigureAwait(false);
                    return;

                case "/":
                case "/index.html":
                    await HandleIndexAsync(stream, head, token).ConfigureAwait(false);
                    return;

                default:
                    await HttpProtocol.WriteJsonAsync(stream, 404, """{"error":"not_found"}""", CorsHeaders(head), token)
                        .ConfigureAwait(false);
                    return;
            }
        }

        // ---------------------------------------------------------------- routes

        private async Task HandleStateAsync(Stream stream, HttpRequestHead head, CancellationToken token)
        {
            if (head.Method != "GET")
            {
                await HttpProtocol.WriteJsonAsync(stream, 405, """{"error":"method_not_allowed"}""", CorsHeaders(head), token)
                    .ConfigureAwait(false);
                return;
            }

            if (!_auth.TryAuthenticate(head, out _))
            {
                await WriteUnauthorizedAsync(stream, head, token).ConfigureAwait(false);
                return;
            }

            // 快照可能已过期数秒：投射到此刻，避免客户端把陈旧位置当作当前位置
            var snapshot = _source.Current.Project(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            await HttpProtocol.WriteJsonAsync(stream, 200, json, CorsHeaders(head), token).ConfigureAwait(false);
        }

        private async Task HandleCoverAsync(Stream stream, HttpRequestHead head, CancellationToken token)
        {
            if (head.Method != "GET")
            {
                await HttpProtocol.WriteJsonAsync(stream, 405, """{"error":"method_not_allowed"}""", CorsHeaders(head), token)
                    .ConfigureAwait(false);
                return;
            }

            if (!_auth.TryAuthenticate(head, out _))
            {
                await WriteUnauthorizedAsync(stream, head, token).ConfigureAwait(false);
                return;
            }

            var cover = _source.GetCover();
            if (cover == null || cover.Bytes.Length == 0)
            {
                await HttpProtocol.WriteJsonAsync(stream, 404, """{"error":"no_cover"}""", CorsHeaders(head), token)
                    .ConfigureAwait(false);
                return;
            }

            if (cover.Bytes.Length > _options.MaxCoverBytes)
            {
                await HttpProtocol.WriteJsonAsync(stream, 413, """{"error":"cover_too_large"}""", CorsHeaders(head), token)
                    .ConfigureAwait(false);
                return;
            }

            var etag = $"\"{cover.Tag}\"";
            var ifNoneMatch = head.Header("If-None-Match");

            var headers = new List<KeyValuePair<string, string>>
            {
                new("ETag", etag),
                new("Cache-Control", "public, max-age=3600")
            };

            var cors = CorsHeaders(head);
            if (cors != null) headers.AddRange(cors);

            if (!string.IsNullOrEmpty(ifNoneMatch) && ifNoneMatch.Contains(cover.Tag))
            {
                await HttpProtocol.WriteAsync(stream, 304, "Not Modified", cover.ContentType,
                    ReadOnlyMemory<byte>.Empty, headers, token).ConfigureAwait(false);
                return;
            }

            await HttpProtocol.WriteAsync(stream, 200, "OK", cover.ContentType, cover.Bytes, headers, token)
                .ConfigureAwait(false);
        }

        private async Task HandleIndexAsync(Stream stream, HttpRequestHead head, CancellationToken token)
        {
            if (head.Method != "GET")
            {
                await HttpProtocol.WriteJsonAsync(stream, 405, """{"error":"method_not_allowed"}""", CorsHeaders(head), token)
                    .ConfigureAwait(false);
                return;
            }

            // 迁移策略：旧链接 `/?token=xxx` 命中时把令牌转为 HttpOnly Cookie 并 302 到 `/`，
            // 避免令牌继续留在地址栏/浏览器历史中。注意：这只迁移旧 AccessToken，
            // 不会把它转换成设备凭证。API 与 WebSocket 不再接受 URL 查询参数。
            if (!string.IsNullOrEmpty(_options.AccessToken) &&
                head.Query.TryGetValue("token", out var queryToken) &&
                HttpProtocol.FixedTimeEquals(queryToken, _options.AccessToken))
            {
                var redirectHeaders = new List<KeyValuePair<string, string>>
                {
                    new("Location", "/"),
                    new("Set-Cookie", _auth.BuildLegacyCookie(_options.AccessToken))
                };

                _log("[auth] 旧 token 链接已迁移为 HttpOnly Cookie（未记录令牌值）");
                await HttpProtocol.WriteAsync(stream, 302, "Found", "text/plain",
                    ReadOnlyMemory<byte>.Empty, redirectHeaders, token).ConfigureAwait(false);
                return;
            }

            // 静态页面本身不含数据；数据接口需要设备凭证（或兼容期内的旧 AccessToken）。
            await HttpProtocol.WriteTextAsync(stream, 200, "OK", "text/html; charset=utf-8", IndexHtml,
                CorsHeaders(head), token).ConfigureAwait(false);
        }

        // ---------------------------------------------------------------- websocket

        private async Task HandleWebSocketAsync(Stream stream, HttpRequestHead head, IPAddress? remoteAddress,
            CancellationToken token)
        {
            if (!string.Equals(head.Header("Upgrade"), "websocket", StringComparison.OrdinalIgnoreCase))
            {
                await HttpProtocol.WriteJsonAsync(stream, 400, """{"error":"upgrade_required"}""", CorsHeaders(head), token)
                    .ConfigureAwait(false);
                return;
            }

            var key = head.Header("Sec-WebSocket-Key");
            if (string.IsNullOrEmpty(key))
            {
                await HttpProtocol.WriteJsonAsync(stream, 400, """{"error":"missing_ws_key"}""", CorsHeaders(head), token)
                    .ConfigureAwait(false);
                return;
            }

            if (!_auth.TryAuthenticate(head, out var identity))
            {
                _log($"[ws] 握手被拒绝（无有效凭证）ip={remoteAddress}");
                await WriteUnauthorizedAsync(stream, head, token).ConfigureAwait(false);
                return;
            }

            if (_sessions.Count >= _options.MaxWebSocketClients)
            {
                await HttpProtocol.WriteJsonAsync(stream, 503, """{"error":"too_many_clients"}""", CorsHeaders(head), token)
                    .ConfigureAwait(false);
                return;
            }

            var accept = HttpProtocol.ComputeWebSocketAccept(key);
            var protocol = head.Header("Sec-WebSocket-Protocol");
            var selectedProtocol = string.IsNullOrEmpty(protocol)
                ? null
                : protocol.Split(',').Select(p => p.Trim()).FirstOrDefault(p => p.Equals("lyriccast", StringComparison.OrdinalIgnoreCase));

            await HttpProtocol.WriteWebSocketUpgradeAsync(stream, accept, selectedProtocol, token).ConfigureAwait(false);

            var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
            {
                IsServer = true,
                SubProtocol = selectedProtocol,
                KeepAliveInterval = TimeSpan.FromSeconds(30)
            });

            var id = $"c{Interlocked.Increment(ref _sessionSeq)}";
            var session = new WebSocketSession(id, socket, _options.ClientQueueCapacity, _log, identity.DeviceId);
            _sessions[id] = session;
            Interlocked.Increment(ref _totalWebSocketConnections);

            _log($"[ws] 客户端 {id} 已连接 device={identity.DeviceId ?? "<legacy>"} 当前客户端数={_sessions.Count}");

            try
            {
                // 初始帧：完整快照
                var helloAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var hello = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    type = "hello",
                    seq = Interlocked.Increment(ref _messageSeq),
                    at = helloAt,
                    data = _source.Current.Project(helloAt)
                }, JsonOptions);

                if (!session.TrySend(hello))
                {
                    _log($"[ws] 客户端 {id} 初始帧入队失败");
                }

                await ReceiveLoopAsync(socket, id, token).ConfigureAwait(false);
            }
            finally
            {
                _sessions.TryRemove(id, out _);
                await session.DisposeAsync().ConfigureAwait(false);
                _log($"[ws] 客户端 {id} 已断开，当前客户端数={_sessions.Count}");
            }
        }

        private async Task ReceiveLoopAsync(WebSocket socket, string id, CancellationToken token)
        {
            var buffer = new byte[2048];

            while (!token.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                WebSocketReceiveResult result;
                try
                {
                    result = await socket.ReceiveAsync(buffer, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (WebSocketException ex)
                {
                    _log($"[ws] 客户端 {id} 接收异常: {ex.Message}");
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    try
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        // 忽略
                    }

                    break;
                }

                if (result.Count > 1024)
                {
                    _log($"[ws] 客户端 {id} 发送了过大的消息，断开");
                    try
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "message too big",
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        // 忽略
                    }

                    break;
                }

                // 当前协议为只读：忽略客户端上行内容（预留播放控制）
            }
        }

        // ---------------------------------------------------------------- auth / cors

        // ---------------------------------------------------------------- security checks

        private bool IsHostAllowed(HttpRequestHead head)
        {
            var host = head.Header("Host");
            if (string.IsNullOrEmpty(host)) return false;

            var colon = host.LastIndexOf(':');
            if (colon <= 0) return false;

            var hostPart = host[..colon].Trim().Trim('[', ']');
            var portPart = host[(colon + 1)..].Trim();

            if (!int.TryParse(portPart, out var port) || port != _options.Port) return false;

            if (IPAddress.TryParse(hostPart, out var address))
            {
                return HttpProtocol.IsPrivateOrLoopback(address);
            }

            // 非 IP 主机名：仅允许 localhost 与本机机器名（阻止 DNS rebinding）
            return hostPart.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                   hostPart.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsOriginAllowed(HttpRequestHead head)
        {
            var origin = head.Header("Origin");
            if (string.IsNullOrEmpty(origin)) return true; // 非浏览器客户端（curl / 手机 App）

            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;

            // 浏览器页面必须与请求同源（scheme + host + port 一致）
            var host = head.Header("Host");
            return !string.IsNullOrEmpty(host) &&
                   uri.Authority.Equals(host, StringComparison.OrdinalIgnoreCase);
        }

        private static bool ValidateFraming(HttpRequestHead head, out int contentLength, out string error, out int status)
        {
            contentLength = 0;
            error = "";
            status = 400;

            if (head.Headers.ContainsKey("Transfer-Encoding"))
            {
                error = "transfer_encoding_not_supported";
                return false;
            }

            if (head.Headers.TryGetValue("Content-Length", out var rawLength))
            {
                if (!int.TryParse(rawLength, out contentLength) || contentLength < 0)
                {
                    error = "bad_content_length";
                    return false;
                }

                if (contentLength > HttpProtocol.MaxBodyBytes)
                {
                    error = "body_too_large";
                    status = 413;
                    return false;
                }
            }

            var bodyAllowed = head.Path.Equals("/api/pair", StringComparison.OrdinalIgnoreCase) ||
                              head.Path.Equals("/api/admin/pairing/regenerate", StringComparison.OrdinalIgnoreCase) ||
                              head.Path.Equals("/api/admin/devices/revoke", StringComparison.OrdinalIgnoreCase);

            if (contentLength > 0 && !bodyAllowed)
            {
                error = "body_not_allowed";
                return false;
            }

            return true;
        }

        // ---------------------------------------------------------------- pairing / admin

        private async Task HandlePairAsync(Stream stream, HttpRequestHead head, int contentLength,
            IPAddress? remoteAddress, CancellationToken token)
        {
            if (head.Method != "POST")
            {
                await HttpProtocol.WriteJsonAsync(stream, 405, """{"error":"method_not_allowed"}""", null, token)
                    .ConfigureAwait(false);
                return;
            }

            var body = await HttpProtocol.ReadBodyAsync(stream, contentLength, head.Leftover, token).ConfigureAwait(false);
            if (body == null || body.Length == 0)
            {
                await HttpProtocol.WriteJsonAsync(stream, 400, """{"error":"bad_body"}""", null, token)
                    .ConfigureAwait(false);
                return;
            }

            string code;
            string deviceName;

            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                code = root.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.String
                    ? NormalizePairingCode(codeElement.GetString())
                    : "";
                deviceName = root.TryGetProperty("deviceName", out var nameElement) &&
                             nameElement.ValueKind == JsonValueKind.String
                    ? SanitizeDeviceName(nameElement.GetString())
                    : SanitizeDeviceName(null);
            }
            catch
            {
                await HttpProtocol.WriteJsonAsync(stream, 400, """{"error":"bad_json"}""", null, token)
                    .ConfigureAwait(false);
                return;
            }

            var ipKey = remoteAddress?.ToString() ?? "unknown";
            var result = _pairing.TryConsume(code, ipKey);

            switch (result.Status)
            {
                case PairingConsumeStatus.RateLimited:
                case PairingConsumeStatus.Paused:
                    Interlocked.Increment(ref _rejectedRequests);
                    _log($"[auth] 配对被限速 category={result.Status} ip={ipKey} retryAfter={result.RetryAfterSeconds}s");
                    await HttpProtocol.WriteJsonAsync(stream, 429, $$"""{"error":"pair_limited","retryAfter":{{result.RetryAfterSeconds}}}""",
                        new[] { new KeyValuePair<string, string>("Retry-After", result.RetryAfterSeconds.ToString()) }, token)
                        .ConfigureAwait(false);
                    return;

                case PairingConsumeStatus.Invalid:
                    Interlocked.Increment(ref _rejectedRequests);
                    _log($"[auth] 配对失败 category=invalid ip={ipKey}");
                    await HttpProtocol.WriteJsonAsync(stream, 401, """{"error":"pair_failed"}""", null, token)
                        .ConfigureAwait(false);
                    return;
            }

            // 配对码已原子消费；下面失败只能重新生成配对码。
            var added = _devices.Add(deviceName);
            if (added.Record == null || added.Credential == null)
            {
                _log($"[auth] 配对被接受但设备保存失败 code={added.StatusCode} error={added.Error} ip={ipKey}");
                await HttpProtocol.WriteJsonAsync(stream, added.StatusCode == 409 ? 409 : 500,
                    $$"""{"error":"{{added.Error ?? "device_create_failed"}}"}""", null, token).ConfigureAwait(false);
                return;
            }

            _log($"[auth] 设备配对成功 id={added.Record.Id} name=\"{added.Record.Name}\" ip={ipKey}");

            var response = JsonSerializer.Serialize(new
            {
                ok = true,
                device = new
                {
                    id = added.Record.Id,
                    name = added.Record.Name,
                    createdAtUnixMs = added.Record.CreatedAtUnixMs,
                    expiresAtUnixMs = added.Record.ExpiresAtUnixMs
                }
            }, JsonOptions);

            var headers = new List<KeyValuePair<string, string>>
            {
                new("Set-Cookie", _auth.BuildDeviceCookie(added.Credential))
            };

            await HttpProtocol.WriteJsonAsync(stream, 200, response, headers, token).ConfigureAwait(false);
        }

        private async Task HandleAdminPageAsync(Stream stream, HttpRequestHead head, IPAddress? remoteAddress,
            CancellationToken token)
        {
            if (head.Method != "GET")
            {
                await HttpProtocol.WriteJsonAsync(stream, 405, """{"error":"method_not_allowed"}""", null, token)
                    .ConfigureAwait(false);
                return;
            }

            if (!AuthService.IsLoopbackRequest(remoteAddress))
            {
                Interlocked.Increment(ref _rejectedRequests);
                _log($"[admin] 拒绝非回环访问 /admin ip={remoteAddress}");
                await HttpProtocol.WriteJsonAsync(stream, 403, """{"error":"admin_loopback_only"}""", null, token)
                    .ConfigureAwait(false);
                return;
            }

            var headers = new List<KeyValuePair<string, string>>
            {
                new("Cache-Control", "no-store"),
                new("Referrer-Policy", "no-referrer"),
                new("X-Frame-Options", "DENY"),
                new("X-Content-Type-Options", "nosniff"),
                new("Content-Security-Policy",
                    "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
                    "connect-src 'self'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'")
            };

            await HttpProtocol.WriteTextAsync(stream, 200, "OK", "text/html; charset=utf-8", AdminHtml, headers, token)
                .ConfigureAwait(false);
        }

        private async Task HandleAdminPairingAsync(Stream stream, HttpRequestHead head, IPAddress? remoteAddress,
            CancellationToken token)
        {
            if (head.Method != "GET")
            {
                await HttpProtocol.WriteJsonAsync(stream, 405, """{"error":"method_not_allowed"}""", null, token)
                    .ConfigureAwait(false);
                return;
            }

            if (!await EnsureAdminAsync(stream, head, remoteAddress, token).ConfigureAwait(false)) return;

            await HttpProtocol.WriteJsonAsync(stream, 200, PairingJson(), null, token).ConfigureAwait(false);
        }

        private async Task HandleAdminRegenerateAsync(Stream stream, HttpRequestHead head, IPAddress? remoteAddress,
            CancellationToken token)
        {
            if (head.Method != "POST")
            {
                await HttpProtocol.WriteJsonAsync(stream, 405, """{"error":"method_not_allowed"}""", null, token)
                    .ConfigureAwait(false);
                return;
            }

            if (!await EnsureAdminAsync(stream, head, remoteAddress, token).ConfigureAwait(false)) return;

            _pairing.Regenerate();
            _log("[admin] 配对码已重新生成（旧码立即失效）");

            await HttpProtocol.WriteJsonAsync(stream, 200, PairingJson(), null, token).ConfigureAwait(false);
        }

        private async Task HandleAdminDevicesAsync(Stream stream, HttpRequestHead head, IPAddress? remoteAddress,
            CancellationToken token)
        {
            if (head.Method != "GET")
            {
                await HttpProtocol.WriteJsonAsync(stream, 405, """{"error":"method_not_allowed"}""", null, token)
                    .ConfigureAwait(false);
                return;
            }

            if (!await EnsureAdminAsync(stream, head, remoteAddress, token).ConfigureAwait(false)) return;

            _devices.RemoveExpired();
            var devices = _devices.List().Select(d => new
            {
                id = d.Id,
                name = d.Name,
                createdAtUnixMs = d.CreatedAtUnixMs,
                lastSeenAtUnixMs = d.LastSeenAtUnixMs,
                expiresAtUnixMs = d.ExpiresAtUnixMs
            });

            var json = JsonSerializer.Serialize(new { devices, maxDevices = _options.MaxDevices }, JsonOptions);
            await HttpProtocol.WriteJsonAsync(stream, 200, json, null, token).ConfigureAwait(false);
        }

        private async Task HandleAdminRevokeAsync(Stream stream, HttpRequestHead head, int contentLength,
            IPAddress? remoteAddress, CancellationToken token)
        {
            if (head.Method != "POST")
            {
                await HttpProtocol.WriteJsonAsync(stream, 405, """{"error":"method_not_allowed"}""", null, token)
                    .ConfigureAwait(false);
                return;
            }

            if (!await EnsureAdminAsync(stream, head, remoteAddress, token).ConfigureAwait(false)) return;

            var body = await HttpProtocol.ReadBodyAsync(stream, contentLength, head.Leftover, token).ConfigureAwait(false);
            if (body == null || body.Length == 0)
            {
                await HttpProtocol.WriteJsonAsync(stream, 400, """{"error":"bad_body"}""", null, token)
                    .ConfigureAwait(false);
                return;
            }

            string deviceId;
            try
            {
                using var doc = JsonDocument.Parse(body);
                deviceId = doc.RootElement.TryGetProperty("deviceId", out var element) &&
                           element.ValueKind == JsonValueKind.String
                    ? element.GetString() ?? ""
                    : "";
            }
            catch
            {
                await HttpProtocol.WriteJsonAsync(stream, 400, """{"error":"bad_json"}""", null, token)
                    .ConfigureAwait(false);
                return;
            }

            if (deviceId.Length != 16 || !deviceId.All(Uri.IsHexDigit))
            {
                await HttpProtocol.WriteJsonAsync(stream, 400, """{"error":"bad_device_id"}""", null, token)
                    .ConfigureAwait(false);
                return;
            }

            // 顺序很重要：先让凭证在服务端失效，再关闭旧连接。
            if (!_devices.Revoke(deviceId))
            {
                await HttpProtocol.WriteJsonAsync(stream, 404, """{"error":"device_not_found"}""", null, token)
                    .ConfigureAwait(false);
                return;
            }

            _log($"[admin] 已撤销设备 {deviceId}");
            await CloseSessionsForDeviceAsync(deviceId).ConfigureAwait(false);

            await HttpProtocol.WriteJsonAsync(stream, 200, """{"ok":true}""", null, token).ConfigureAwait(false);
        }

        private async Task<bool> EnsureAdminAsync(Stream stream, HttpRequestHead head, IPAddress? remoteAddress,
            CancellationToken token)
        {
            if (!AuthService.IsLoopbackRequest(remoteAddress))
            {
                Interlocked.Increment(ref _rejectedRequests);
                await HttpProtocol.WriteJsonAsync(stream, 403, """{"error":"admin_loopback_only"}""", null, token)
                    .ConfigureAwait(false);
                return false;
            }

            if (!_auth.IsAdmin(head, remoteAddress, out var retryAfterSeconds))
            {
                Interlocked.Increment(ref _rejectedRequests);

                if (retryAfterSeconds > 0)
                {
                    await HttpProtocol.WriteJsonAsync(stream, 429,
                        $$"""{"error":"admin_rate_limited","retryAfter":{{retryAfterSeconds}}}""",
                        new[] { new KeyValuePair<string, string>("Retry-After", retryAfterSeconds.ToString()) }, token)
                        .ConfigureAwait(false);
                }
                else
                {
                    await HttpProtocol.WriteJsonAsync(stream, 403, """{"error":"admin_forbidden"}""", null, token)
                        .ConfigureAwait(false);
                }

                return false;
            }

            return true;
        }

        private async Task CloseSessionsForDeviceAsync(string deviceId)
        {
            var targets = _sessions
                .Where(pair => string.Equals(pair.Value.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            foreach (var target in targets)
            {
                _sessions.TryRemove(target.Key, out _);
            }

            if (targets.Length == 0) return;

            _log($"[admin] 关闭设备 {deviceId} 的 {targets.Length} 个 WebSocket 连接");
            await Task.WhenAll(targets.Select(t => t.Value.GracefulCloseAsync(TimeSpan.FromMilliseconds(250))))
                .ConfigureAwait(false);
        }

        private string PairingJson()
        {
            var status = _pairing.GetStatus();
            var formatted = status.Code is { Length: 8 }
                ? status.Code[..4] + "-" + status.Code[4..]
                : null;

            return JsonSerializer.Serialize(new
            {
                state = status.State.ToString(),
                code = formatted,
                expiresAtUnixMs = status.ExpiresAtUtc == DateTime.MinValue
                    ? 0
                    : new DateTimeOffset(DateTime.SpecifyKind(status.ExpiresAtUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
                remainingMs = Math.Max(0, status.RemainingMs),
                deviceCount = _devices.Count,
                maxDevices = _options.MaxDevices
            }, JsonOptions);
        }

        private static string NormalizePairingCode(string? code)
        {
            if (string.IsNullOrEmpty(code)) return "";

            var buffer = new char[code.Length];
            var length = 0;
            foreach (var c in code)
            {
                if (c is '-' or ' ' or '\t') continue;
                buffer[length++] = char.ToUpperInvariant(c);
            }

            return new string(buffer, 0, length);
        }

        private static string SanitizeDeviceName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "未命名设备";

            var builder = new StringBuilder(Math.Min(name.Length, 48));
            foreach (var c in name.Trim())
            {
                if (char.IsControl(c)) continue;
                if (builder.Length >= 48) break;
                builder.Append(c);
            }

            return builder.Length == 0 ? "未命名设备" : builder.ToString();
        }

        private async Task WriteUnauthorizedAsync(Stream stream, HttpRequestHead head, CancellationToken token)
        {
            var headers = new List<KeyValuePair<string, string>>
            {
                new("WWW-Authenticate", "Bearer realm=\"LyricCast\"")
            };

            var cors = CorsHeaders(head);
            if (cors != null) headers.AddRange(cors);

            await HttpProtocol.WriteJsonAsync(stream, 401, """{"error":"unauthorized"}""", headers, token)
                .ConfigureAwait(false);
        }

        private List<KeyValuePair<string, string>>? CorsHeaders(HttpRequestHead head, bool includeMethods = false)
        {
            if (!_options.EnableCors) return null;

            var origin = head.Header("Origin");
            if (string.IsNullOrEmpty(origin)) return null;

            var headers = new List<KeyValuePair<string, string>>
            {
                new("Access-Control-Allow-Origin", origin),
                new("Vary", "Origin")
            };

            if (includeMethods)
            {
                headers.Add(new("Access-Control-Allow-Methods", "GET, OPTIONS"));
                headers.Add(new("Access-Control-Allow-Headers", "Authorization"));
                headers.Add(new("Access-Control-Max-Age", "600"));
            }

            return headers;
        }

        // ---------------------------------------------------------------- misc

        private static string AdminHtml
        {
            get
            {
                var assembly = Assembly.GetExecutingAssembly();
                using var stream = assembly.GetManifestResourceStream("LyricCast.Server.wwwroot.admin.html");
                if (stream == null) return "<!doctype html><meta charset=utf-8><title>LyricCast Admin</title><p>admin.html missing</p>";

                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }
        }

        private static string IndexHtml
        {
            get
            {
                var assembly = Assembly.GetExecutingAssembly();
                using var stream = assembly.GetManifestResourceStream("LyricCast.Server.wwwroot.index.html");
                if (stream == null) return "<!doctype html><meta charset=utf-8><title>LyricCast</title><p>index.html missing</p>";

                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }
        }

        private static List<string> GetLanAddresses()
        {
            var result = new List<string>();

            try
            {
                foreach (var address in Dns.GetHostAddresses(Dns.GetHostName()))
                {
                    if (address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(address)) continue;
                    if (!HttpProtocol.IsPrivateOrLoopback(address)) continue;

                    result.Add(address.ToString());
                }
            }
            catch
            {
                // 忽略网络枚举失败
            }

            return result;
        }
    }
}
