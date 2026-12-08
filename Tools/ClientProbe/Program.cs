using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace ClientProbe
{
    /// <summary>
    /// 多客户端测试工具：
    /// - 启动 N 个 WebSocket 客户端，统计收到的消息类型；
    /// - 每秒轮询一次 /api/state，记录状态码与关键字段（用于观察插件启停导致的可用性变化）；
    /// - --pair &lt;code&gt;：先走一次性配对码换取 HttpOnly Cookie，再用 Cookie 连接（Step5）；
    /// - --churn &lt;n&gt;：执行 n 次连接/收首帧/断开（Step5）。
    /// 用法：ClientProbe &lt;host:port&gt; [token | --config &lt;path&gt;] [seconds] [wsClients] [--pair code] [--churn n]
    /// </summary>
    internal static class Program
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

        private static async Task Main(string[] args)
        {
            var host = args.Length > 0 ? args[0] : "127.0.0.1:41234";

            // token 来源：--config <path>（从插件 config.json 读取，避免把令牌写进命令行/输出）
            string token;
            if (args.Length > 2 && args[1] == "--config")
            {
                token = ReadTokenFromConfig(args[2]);
                Console.WriteLine($"[client] token loaded from config, length={token.Length}");
            }
            else
            {
                token = args.Length > 1 ? args[1] : "";
            }

            var seconds = args.Length > 3 && int.TryParse(args[3], out var s) ? s
                : args.Length > 2 && int.TryParse(args[2], out var s2) ? s2
                : 15;

            var clients = args.Length > 4 && int.TryParse(args[4], out var c) ? c
                : args.Length > 3 && int.TryParse(args[3], out var c2) ? c2
                : 3;

            var pairCode = GetFlag(args, "--pair");
            var churn = GetFlagInt(args, "--churn");
            var cookieAuth = false;

            if (!string.IsNullOrEmpty(pairCode))
            {
                var (status, cookieToken) = await PairAsync(host, pairCode);
                if (status != 200 || string.IsNullOrEmpty(cookieToken))
                {
                    Console.WriteLine("[pair] 配对失败，终止");
                    return;
                }

                token = cookieToken;
                cookieAuth = true;
            }

            Console.WriteLine($"[client] target={host} seconds={seconds} wsClients={clients} " +
                              $"tokenLen={token.Length} cookieAuth={cookieAuth} churn={churn}");

            if (churn > 0)
            {
                await RunChurnAsync(host, token, churn, cookieAuth);
                return;
            }

            var deadline = DateTime.UtcNow.AddSeconds(seconds);

            var wsTasks = new List<Task>();
            for (var i = 0; i < clients; i++)
            {
                var index = i + 1;
                wsTasks.Add(Task.Run(() => RunWsClientAsync(host, token, index, deadline, cookieAuth)));
            }

            var pollTask = Task.Run(() => PollLoopAsync(host, token, deadline, cookieAuth));

            await Task.WhenAll(wsTasks.Append(pollTask));
            Console.WriteLine("[client] done");
        }

        private static async Task<(int Status, string? CookieToken)> PairAsync(string host, string code)
        {
            try
            {
                using var handler = new HttpClientHandler { CookieContainer = new CookieContainer() };
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

                var body = "{\"code\":\"" + code + "\",\"deviceName\":\"ClientProbe\"}";
                using var response = await client.PostAsync($"http://{host}/api/pair",
                    new StringContent(body, Encoding.UTF8, "application/json"));
                var text = await response.Content.ReadAsStringAsync();

                var cookie = handler.CookieContainer.GetCookies(new Uri($"http://{host}/"))
                    .Cast<Cookie>()
                    .FirstOrDefault(c => c.Name == "lyriccast_device");

                Console.WriteLine($"[pair] status={(int)response.StatusCode} body={text} " +
                                  $"cookieLen={cookie?.Value.Length ?? 0} httpOnly={cookie?.HttpOnly}");

                return ((int)response.StatusCode, cookie?.Value);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[pair] 异常: {ex.GetType().Name}: {ex.Message}");
                return (0, null);
            }
        }

        private static async Task RunChurnAsync(string host, string token, int count, bool cookieAuth)
        {
            var watch = Stopwatch.StartNew();
            var ok = 0;
            var failed = 0;

            for (var i = 0; i < count; i++)
            {
                try
                {
                    using var ws = new ClientWebSocket();
                    if (cookieAuth) ws.Options.SetRequestHeader("Cookie", $"lyriccast_device={token}");
                    else ws.Options.SetRequestHeader("Authorization", $"Bearer {token}");

                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var url = $"ws://{host}/ws";
                    await ws.ConnectAsync(new Uri(url), cts.Token);

                    var buffer = new byte[64 * 1024];
                    var hello = await ws.ReceiveAsync(buffer, cts.Token);
                    var text = Encoding.UTF8.GetString(buffer, 0, hello.Count);
                    if (hello.MessageType == WebSocketMessageType.Text && text.Contains("\"hello\"")) ok++;

                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
                }
                catch (Exception ex)
                {
                    failed++;
                    if (failed <= 3) Console.WriteLine($"[churn#{i + 1}] {ex.GetType().Name}: {ex.Message}");
                }
            }

            watch.Stop();
            Console.WriteLine($"[churn] count={count} ok={ok} failed={failed} elapsed={watch.ElapsedMilliseconds}ms");

            // 断开后等待服务端回收，并抽查一次 HTTP
            await Task.Delay(1000);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{host}/api/state");
                if (cookieAuth) request.Headers.Add("Cookie", $"lyriccast_device={token}");
                else request.Headers.Add("Authorization", $"Bearer {token}");

                using var response = await Http.SendAsync(request);
                Console.WriteLine($"[churn] 事后 /api/state -> {(int)response.StatusCode}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[churn] 事后 /api/state 异常 {ex.GetType().Name}");
            }
        }

        private static string? GetFlag(string[] args, string name)
        {
            for (var i = 0; i < args.Length - 1; i++)
                if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];

            return null;
        }

        private static int GetFlagInt(string[] args, string name)
        {
            var value = GetFlag(args, name);
            return value != null && int.TryParse(value, out var n) ? n : 0;
        }

        private static async Task RunWsClientAsync(string host, string token, int index, DateTime deadline,
            bool cookieAuth)
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var closeCode = "";
            var error = "";

            using var ws = new ClientWebSocket();
            try
            {
                if (cookieAuth) ws.Options.SetRequestHeader("Cookie", $"lyriccast_device={token}");
                else ws.Options.SetRequestHeader("Authorization", $"Bearer {token}");

                using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                var url = $"ws://{host}/ws";
                await ws.ConnectAsync(new Uri(url), connectCts.Token);

                var buffer = new byte[256 * 1024];
                using var deadlineCts = new CancellationTokenSource(deadline - DateTime.UtcNow);

                while (DateTime.UtcNow < deadline && ws.State == WebSocketState.Open)
                {
                    WebSocketReceiveResult result;
                    try
                    {
                        result = await ws.ReceiveAsync(buffer, deadlineCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        closeCode = $"Close({(int?)ws.CloseStatus})";
                        break;
                    }

                    var json = Encoding.UTF8.GetString(buffer, 0, result.Count);
                    var type = ExtractType(json);
                    counts[type] = counts.TryGetValue(type, out var n) ? n + 1 : 1;
                }
            }
            catch (Exception ex)
            {
                closeCode = ws.CloseStatus == null ? "" : $"Close({(int)ws.CloseStatus})";
                error = $"{ex.GetType().Name}: {ex.Message}";
            }

            var summary = string.Join(", ", counts.Select(kv => $"{kv.Key}={kv.Value}"));

            if (ws.State == WebSocketState.Open)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
                }
                catch
                {
                    // 忽略
                }
            }

            Console.WriteLine($"[ws#{index}] state={ws.State} {closeCode} msgs=[{summary}] error={error}");
        }

        private static async Task PollLoopAsync(string host, string token, DateTime deadline, bool cookieAuth)
        {
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{host}/api/state");
                    if (cookieAuth) request.Headers.Add("Cookie", $"lyriccast_device={token}");
                    else request.Headers.Add("Authorization", $"Bearer {token}");

                    using var response = await Http.SendAsync(request);
                    var text = await response.Content.ReadAsStringAsync();
                    if (!response.IsSuccessStatusCode)
                    {
                        Console.WriteLine($"[http] {DateTime.Now:HH:mm:ss.fff} {(int)response.StatusCode}");
                        await Task.Delay(1000);
                        continue;
                    }
                    using var doc = JsonDocument.Parse(text);
                    var root = doc.RootElement;

                    var ready = root.TryGetProperty("ready", out var r) && r.GetBoolean();
                    var song = "";
                    if (root.TryGetProperty("song", out var songElement) && songElement.ValueKind == JsonValueKind.Object)
                    {
                        song = songElement.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                    }

                    var lyricState = "";
                    var lineCount = 0;
                    if (root.TryGetProperty("lyrics", out var lyrics))
                    {
                        lyricState = lyrics.TryGetProperty("state", out var ls) ? ls.ToString() : "";
                        if (lyrics.TryGetProperty("lines", out var lines) && lines.ValueKind == JsonValueKind.Array)
                        {
                            lineCount = lines.GetArrayLength();
                        }
                    }

                    var pos = root.TryGetProperty("positionMs", out var p) ? p.GetDouble() : 0;

                    Console.WriteLine($"[http] {DateTime.Now:HH:mm:ss.fff} 200 ready={ready} song=\"{Truncate(song, 24)}\" " +
                                      $"lyrics={lyricState}/{lineCount} pos={pos:F0}ms len={text.Length}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[http] {DateTime.Now:HH:mm:ss.fff} ERR {ex.GetType().Name}");
                }

                await Task.Delay(1000);
            }
        }

        private static string ReadTokenFromConfig(string path)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                return doc.RootElement.TryGetProperty("AccessToken", out var value) ? value.GetString() ?? "" : "";
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[client] 读取配置失败: {ex.GetType().Name}");
                return "";
            }
        }

        private static string ExtractType(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("type", out var type) ? type.GetString() ?? "?" : "?";
            }
            catch
            {
                return "invalid";
            }
        }

        private static string Truncate(string value, int max)
            => value.Length <= max ? value : value[..max] + "…";
    }
}
