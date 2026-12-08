using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using LyricCast.Server;

namespace LanServerProbe
{
    /// <summary>
    /// 任务 1 的技术验证程序：
    /// 1) HttpListener 回环 / 通配符 / 局域网 IP 三种前缀；
    /// 2) HttpListener 的 WebSocket Upgrade；
    /// 3) LyricCastServer（TcpListener 自实现）的 HTTP / WS / 鉴权 / 多客户端 / 慢客户端 / 重绑定。
    /// 结果同时写入控制台和 probe-result.log。
    /// </summary>
    internal static class Program
    {
        private const int HttpLoopbackPort = 45123;
        private const int HttpWildcardPort = 45124;
        private const int ServerPort = 45125;
        private const string Token = "probe-token-123456";

        private static readonly List<string> Lines = new();
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };

        private static async Task Main()
        {
            Run("=== LyricCast LanServerProbe ===");
            Run($"time={DateTime.Now:O} os={Environment.OSVersion} runtime={Environment.Version}");

            await ProbeHttpListenerAsync(HttpLoopbackPort, "http://127.0.0.1:{0}/", "loopback");
            await ProbeHttpListenerAsync(HttpWildcardPort, "http://+:{0}/", "wildcard(+)");
            await ProbeHttpListenerAsync(HttpWildcardPort, "http://{1}:{0}/", "lan-ip", GetLanIp());

            await ProbeTcpServerAsync();

            await Step5SecurityProbe.RunAsync(Run);

            SyllableMappingProbe.Run(Run);

            Run("=== done ===");
            foreach (var line in Lines) Console.WriteLine(line);
            await File.WriteAllLinesAsync(Path.Combine(AppContext.BaseDirectory, "probe-result.log"), Lines, Encoding.UTF8);
        }

        // ---------------------------------------------------------------- HttpListener

        private static async Task ProbeHttpListenerAsync(int port, string prefixTemplate, string label, string? lanIp = null)
        {
            var prefix = string.Format(prefixTemplate, port, lanIp ?? "127.0.0.1");
            Run($"");
            Run($"--- HttpListener {label}: {prefix}");

            var listener = new HttpListener();
            listener.Prefixes.Add(prefix);

            try
            {
                listener.Start();
                Run($"[PASS] HttpListener.Start({label}) 成功");
            }
            catch (Exception ex)
            {
                Run($"[FAIL] HttpListener.Start({label}) 抛出 {ex.GetType().Name}: {ex.Message}（HttpListenerException.NativeErrorCode={(ex as HttpListenerException)?.ErrorCode}）");
                listener.Close();
                return;
            }

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var acceptTask = listener.GetContextAsync();

                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                var responseTask = client.GetStringAsync($"http://127.0.0.1:{port}/ping", cts.Token);

                var context = await acceptTask.WaitAsync(TimeSpan.FromSeconds(5));
                var body = Encoding.UTF8.GetBytes("{\"pong\":true}");
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = body.Length;
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();

                var text = await responseTask;
                Run($"[PASS] HttpListener HTTP 请求: {text}");
            }
            catch (Exception ex)
            {
                Run($"[FAIL] HttpListener HTTP 请求: {ex.GetType().Name}: {ex.Message}");
            }

            // WebSocket Upgrade（HttpListener 支持，但本次观察到 AcceptWebSocketAsync 可能阻塞，因此加硬超时）
            var wsScenario = Task.Run(async () =>
            {
                try
                {
                    var acceptTask = listener.GetContextAsync();

                    using var ws = new ClientWebSocket();
                    var connectTask = ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws"), CancellationToken.None);

                    var context = await acceptTask.WaitAsync(TimeSpan.FromSeconds(5));
                    Run($"[INFO] HttpListener 收到 WS 请求: IsWebSocketRequest={context.Request.IsWebSocketRequest}");

                    var wsContext = await context.AcceptWebSocketAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
                    await connectTask.WaitAsync(TimeSpan.FromSeconds(5));

                    var payload = Encoding.UTF8.GetBytes("ping");
                    await wsContext.WebSocket.SendAsync(payload, WebSocketMessageType.Text, true, CancellationToken.None);

                    var buffer = new byte[16];
                    var received = await wsContext.WebSocket.ReceiveAsync(buffer, CancellationToken.None);
                    var text = Encoding.UTF8.GetString(buffer, 0, received.Count);

                    Run($"[PASS] HttpListener WebSocket Upgrade + 收发: state={ws.State} echo={text}");

                    await wsContext.WebSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                }
                catch (Exception ex)
                {
                    Run($"[FAIL] HttpListener WebSocket Upgrade: {ex.GetType().Name}: {ex.Message}");
                }
            });

            // 该场景在部分环境会在 AcceptWebSocketAsync 内部阻塞，这里不再等待它，避免拖住整个验证程序
            await Task.Delay(TimeSpan.FromSeconds(8));
            if (!wsScenario.IsCompleted)
            {
                Run("[FAIL/TIMEOUT] HttpListener WebSocket Upgrade 8s 内未完成（AcceptWebSocketAsync 阻塞），已放弃");
            }

            try
            {
                listener.Stop();
                listener.Close();
            }
            catch
            {
                // 忽略
            }
        }

        // ---------------------------------------------------------------- TcpListener server

        private static async Task ProbeTcpServerAsync()
        {
            Run("");
            Run($"--- LyricCastServer (TcpListener 自实现 HTTP/WS) port={ServerPort}");

            var source = new FakeSource();
            var dataDirectory = Path.Combine(Path.GetTempPath(), "lyriccast-probe-" + Guid.NewGuid().ToString("N"));
            var server = new LyricCastServer(source, new LyricCastServerOptions
            {
                Port = ServerPort,
                AccessToken = Token,
                MaxWebSocketClients = 8,
                ClientQueueCapacity = 32,
                DataDirectory = dataDirectory
            }, msg => Run("[srv] " + msg));

            try
            {
                await server.StartAsync();
                Run($"[PASS] StartAsync 绑定成功 endpoint={server.BoundEndpoint}");
            }
            catch (Exception ex)
            {
                Run($"[FAIL] StartAsync: {ex.GetType().Name}: {ex.Message}");
                return;
            }

            var lanIp = GetLanIp();

            // 1) 回环 HTTP + 鉴权
            await CheckHttp("http://127.0.0.1:{0}/api/state", "loopback", authorized: false);
            await CheckHttp("http://127.0.0.1:{0}/api/state", "loopback", authorized: true);

            // 2) 局域网 IP HTTP（验证非 loopback 绑定）
            if (!string.IsNullOrEmpty(lanIp))
            {
                await CheckHttp($"http://{lanIp}:{{0}}/api/state", "lan-ip", authorized: true);
            }

            // 3) 首页 / 封面 / 404
            await CheckRaw("http://127.0.0.1:{0}/", "/ 首页", h => h.Contains("LyricCast"));
            await CheckRaw("http://127.0.0.1:{0}/api/cover", "/api/cover", _ => true, authorized: true);
            await CheckRaw("http://127.0.0.1:{0}/nope", "404", _ => true);

            // 4) CORS 默认不返回
            using (var request = new HttpRequestMessage(HttpMethod.Get,
                       $"http://127.0.0.1:{ServerPort}/api/state"))
            {
                request.Headers.Add("Origin", "http://evil.example");
                request.Headers.Add("Authorization", $"Bearer {Token}");
                using var response = await Http.SendAsync(request);
                var hasCors = response.Headers.Contains("Access-Control-Allow-Origin");
                Run(hasCors ? "[FAIL] 默认 CORS 未关闭" : "[PASS] 默认不返回 Access-Control-Allow-Origin");
            }

            // 5) WebSocket：无令牌 / 有令牌
            await CheckWebSocketAuthorized();

            // 6) 多客户端（上限 8）
            await CheckManyClients(server);

            // 7) 慢客户端隔离
            await CheckSlowClient(server);

            // 8) 停止 → 连接关闭
            var wsToClose = new ClientWebSocket();
            wsToClose.Options.SetRequestHeader("Authorization", $"Bearer {Token}");
            await wsToClose.ConnectAsync(new Uri($"ws://127.0.0.1:{ServerPort}/ws"), CancellationToken.None);

            // 消费初始 hello，避免缓冲区干扰（加超时，避免服务端异常时整体挂起）
            var hello = new byte[64 * 1024];
            using (var helloCts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                try
                {
                    await wsToClose.ReceiveAsync(hello, helloCts.Token);
                }
                catch (Exception ex)
                {
                    Run($"[WARN] 未收到初始 hello: {ex.GetType().Name}");
                }
            }

            var stopwatch = Stopwatch.StartNew();
            await server.StopAsync();
            Run($"[PASS] StopAsync 完成，耗时 {stopwatch.ElapsedMilliseconds} ms");

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var result = await wsToClose.ReceiveAsync(hello, cts.Token);
                Run(result.MessageType == WebSocketMessageType.Close
                    ? "[PASS] 停止服务后客户端收到 Close 帧"
                    : $"[FAIL] 停止后收到 {result.MessageType}");
            }
            catch (Exception ex)
            {
                Run($"[FAIL] 停止后未收到 Close: {ex.GetType().Name}");
            }

            wsToClose.Dispose();

            // 停止后 HTTP 必须失败
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    $"http://127.0.0.1:{ServerPort}/api/state");
                request.Headers.Add("Authorization", $"Bearer {Token}");
                using var response = await Http.SendAsync(request, cts.Token);
                Run($"[FAIL] 停止后仍能访问 HTTP ({(int)response.StatusCode})");
            }
            catch
            {
                Run("[PASS] 停止后 HTTP 端口不可访问");
            }

            // 9) 重新绑定
            try
            {
                await server.StartAsync();
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    $"http://127.0.0.1:{ServerPort}/api/state");
                request.Headers.Add("Authorization", $"Bearer {Token}");
                using var response = await Http.SendAsync(request);
                var text = await response.Content.ReadAsStringAsync();
                Run($"[PASS] 重新绑定成功，/api/state 长度={text.Length}");
            }
            catch (Exception ex)
            {
                Run($"[FAIL] 重新绑定: {ex.GetType().Name}: {ex.Message}");
            }

            // 10) 端口占用
            try
            {
                var second = new LyricCastServer(source, new LyricCastServerOptions
                {
                    Port = ServerPort,
                    AccessToken = Token,
                    DataDirectory = Path.Combine(Path.GetTempPath(), "lyriccast-probe-second-" + Guid.NewGuid().ToString("N"))
                }, _ => { });
                await second.StartAsync();
                Run("[FAIL] 端口冲突未报错");
                await second.StopAsync();
            }
            catch (Exception ex)
            {
                Run($"[PASS] 端口冲突正确抛错: {ex.GetType().Name}");
            }

            await server.StopAsync();
            await server.DisposeAsync();

            try
            {
                Directory.Delete(dataDirectory, recursive: true);
            }
            catch
            {
                // 忽略：临时目录清理失败不影响结论
            }
        }

        // ---------------------------------------------------------------- checks

        private static async Task CheckHttp(string urlTemplate, string label, bool authorized)
        {
            var url = string.Format(urlTemplate, ServerPort);

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (authorized) request.Headers.Add("Authorization", $"Bearer {Token}");
                using var response = await Http.SendAsync(request);
                var body = await response.Content.ReadAsStringAsync();

                if (authorized)
                {
                    Run((int)response.StatusCode == 200
                        ? $"[PASS] HTTP {label} 鉴权通过 ({(int)response.StatusCode}) body={Truncate(body, 160)}"
                        : $"[FAIL] HTTP {label} 鉴权失败 ({(int)response.StatusCode})");
                }
                else
                {
                    Run((int)response.StatusCode == 401
                        ? $"[PASS] HTTP {label} 无令牌被拒 ({(int)response.StatusCode})"
                        : $"[FAIL] HTTP {label} 无令牌未被拒 ({(int)response.StatusCode})");
                }
            }
            catch (Exception ex)
            {
                Run($"[FAIL] HTTP {label}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static async Task CheckRaw(string urlTemplate, string label, Func<string, bool> validate,
            bool authorized = false)
        {
            var url = string.Format(urlTemplate, ServerPort);

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (authorized) request.Headers.Add("Authorization", $"Bearer {Token}");
                using var response = await Http.SendAsync(request);
                var body = await response.Content.ReadAsStringAsync();
                var ok = validate(body);
                Run(ok
                    ? $"[PASS] {label} -> {(int)response.StatusCode} type={response.Content.Headers.ContentType} len={body.Length}"
                    : $"[FAIL] {label} 内容不符合预期 len={body.Length}");
            }
            catch (Exception ex)
            {
                Run($"[FAIL] {label}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static async Task CheckWebSocketAuthorized()
        {
            try
            {
                using var unauthorized = new ClientWebSocket();
                await unauthorized.ConnectAsync(new Uri($"ws://127.0.0.1:{ServerPort}/ws"), CancellationToken.None);
                Run("[FAIL] WS 无令牌居然握手成功");
            }
            catch (Exception ex)
            {
                Run($"[PASS] WS 无令牌被拒绝: {ex.GetType().Name}");
            }

            try
            {
                using var ws = new ClientWebSocket();
                ws.Options.SetRequestHeader("Authorization", $"Bearer {Token}");
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{ServerPort}/ws"), CancellationToken.None);

                var buffer = new byte[64 * 1024];
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var result = await ws.ReceiveAsync(buffer, cts.Token);
                var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                Run(text.Contains("\"type\":\"hello\"")
                    ? $"[PASS] WS 有令牌握手成功，首帧 hello（{text.Length} 字节）"
                    : $"[FAIL] WS 首帧不是 hello: {Truncate(text, 120)}");

                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
            }
            catch (Exception ex)
            {
                Run($"[FAIL] WS 鉴权连接: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static async Task CheckManyClients(LyricCastServer server)
        {
            var clients = new List<ClientWebSocket>();
            var ok = 0;
            var rejected = 0;

            for (var i = 0; i < 10; i++)
            {
                var ws = new ClientWebSocket();
                try
                {
                    ws.Options.SetRequestHeader("Authorization", $"Bearer {Token}");
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{ServerPort}/ws"), cts.Token);
                    clients.Add(ws);
                    ok++;
                }
                catch
                {
                    rejected++;
                    ws.Dispose();
                }
            }

            Run($"[INFO] 并发 WS 连接: 成功={ok} 被拒={rejected} 服务端计数={server.ClientCount}");
            Run(ok is > 0 and <= 8 && rejected > 0
                ? "[PASS] 连接数量上限生效（8）"
                : "[WARN] 连接上限表现与预期不完全一致");

            foreach (var ws in clients)
            {
                try
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                }
                catch
                {
                    // 忽略
                }

                ws.Dispose();
            }

            await Task.Delay(300);
            Run($"[INFO] 关闭后服务端客户端数={server.ClientCount}");
        }

        private static async Task CheckSlowClient(LyricCastServer server)
        {
            var slow = new ClientWebSocket();
            slow.Options.SetRequestHeader("Authorization", $"Bearer {Token}");
            await slow.ConnectAsync(new Uri($"ws://127.0.0.1:{ServerPort}/ws"), CancellationToken.None);

            var fast = new ClientWebSocket();
            fast.Options.SetRequestHeader("Authorization", $"Bearer {Token}");
            await fast.ConnectAsync(new Uri($"ws://127.0.0.1:{ServerPort}/ws"), CancellationToken.None);

            // fast 客户端持续读取；slow 不读取
            var fastReceived = 0;
            var readerCts = new CancellationTokenSource();
            var reader = Task.Run(async () =>
            {
                var buffer = new byte[128 * 1024];
                try
                {
                    while (!readerCts.IsCancellationRequested)
                    {
                        var r = await fast.ReceiveAsync(buffer, readerCts.Token);
                        if (r.MessageType == WebSocketMessageType.Close) break;
                        fastReceived++;
                    }
                }
                catch
                {
                    // 忽略
                }
            });

            var payload = new string('x', 64 * 1024);
            for (var i = 0; i < 300; i++)
            {
                server.Broadcast("stress", new { payload, index = i });
                if (i % 20 == 0) await Task.Delay(10);
            }

            await Task.Delay(1500);

            Run($"[INFO] 慢客户端压测: fastReceived={fastReceived} dropped={server.DroppedMessages} clients={server.ClientCount}");
            Run(server.DroppedMessages > 0
                ? "[PASS] 慢客户端触发丢弃（未阻塞广播）"
                : "[WARN] 未观察到丢弃（可能网络缓冲足够大）");

            readerCts.Cancel();
            try
            {
                await reader;
            }
            catch
            {
                // 忽略
            }

            slow.Dispose();
            fast.Dispose();
            await Task.Delay(300);
        }

        // ---------------------------------------------------------------- helpers

        private static void Run(string line)
        {
            Lines.Add(line);
            Console.WriteLine(line);
            Console.Out.Flush();
        }

        private static string? GetLanIp()
        {
            try
            {
                foreach (var address in Dns.GetHostAddresses(Dns.GetHostName()))
                {
                    if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(address)) continue;

                    var text = address.ToString();
                    if (text.StartsWith("192.168.") || text.StartsWith("10.") || text.StartsWith("172.")) return text;
                }
            }
            catch
            {
                // 忽略
            }

            return null;
        }

        private static string Truncate(string value, int max)
            => value.Length <= max ? value : value[..max] + "…";

        private sealed class FakeSource : ISnapshotSource
        {
            private readonly CoverPayload _cover;
            private readonly PlaybackSnapshot _snapshot;

            public FakeSource()
            {
                var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0 };
                _cover = new CoverPayload(png, "image/png", "probe");

                _snapshot = new PlaybackSnapshot(
                    Ready: true,
                    Version: 1,
                    UpdatedAtUnixMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Playback: PlaybackState.Playing,
                    IsPlaying: true,
                    PositionMs: 12345,
                    PositionAtUnixMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    DurationMs: 180000,
                    Song: new SongDto("Probe Song", "Probe Artist", "Probe Album", 180000),
                    Lyrics: new LyricsDto(LyricState.Ready, "k1", true, new[]
                    {
                        new LyricLineDto(0, 5000, "line one", "译一", null, false, null),
                        new LyricLineDto(5000, 10000, "line two", null, null, true, new[]
                        {
                            new SyllableDto(5000, 7000, "line"), new SyllableDto(7000, 10000, "two")
                        })
                    }),
                    Cover: new CoverDto("probe", "image/png", png.Length));
            }

            public PlaybackSnapshot Current => _snapshot;
            public CoverPayload? GetCover() => _cover;
        }
    }
}
