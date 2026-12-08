using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using LyricCast.Server;

namespace LanServerProbe
{
    /// <summary>
    /// 网络安全回归：用裸 TCP 构造畸形/超限/越权报文，验证服务端的拒绝策略，
    /// 并覆盖 Step 9.2 的新认证模型（8 位一次性配对码、设备 Cookie、管理接口、撤销）。
    /// 说明：这里全部是本机回环测试，不代表真实手机/平板访问结果。
    /// </summary>
    internal static class Step5SecurityProbe
    {
        private const int Port = 45126;
        private const string Token = "step5-token-abcdef";
        private const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";

        private static Action<string> _log = _ => { };

        public static async Task RunAsync(Action<string> log)
        {
            _log = log;

            log("");
            log($"--- 安全回归（裸 TCP / 回环）port={Port}");

            var dataDirectory = Path.Combine(Path.GetTempPath(), "lyriccast-step5-" + Guid.NewGuid().ToString("N"));
            var source = new ProbeSource();
            var server = new LyricCastServer(source, new LyricCastServerOptions
            {
                Port = Port,
                AccessToken = Token,
                MaxWebSocketClients = 8,
                ClientQueueCapacity = 32,
                DataDirectory = dataDirectory
            }, msg => _log("[srv] " + msg));

            try
            {
                await server.StartAsync();
            }
            catch (Exception ex)
            {
                log($"[FAIL] 安全回归 server 启动失败: {ex.GetType().Name}: {ex.Message}");
                return;
            }

            try
            {
                await FramingAsync();
                await LimitsAsync();
                await HostAndOriginAsync();
                await AdminPageAsync();
                await PairingFlowAsync(server);
                await LegacyTokenMigrationAsync();
                await InvalidWebSocketFrameAsync(server);
                await ConnectionChurnAsync(server);
            }
            catch (Exception ex)
            {
                log($"[FAIL] 安全回归异常中断: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                await server.StopAsync();
                await server.DisposeAsync();
                log($"[INFO] 安全回归结束统计: {server.StatsSnapshot()}");

                try
                {
                    Directory.Delete(dataDirectory, recursive: true);
                }
                catch
                {
                    // 忽略：临时目录清理失败不影响结论
                }
            }
        }

        // ---------------------------------------------------------------- 1. 报文框架

        private static async Task FramingAsync()
        {
            _log("");
            _log("[case] 报文框架：重复 Content-Length / Transfer-Encoding / 请求体");

            var duplicate = await SendRawAsync(Raw("POST", "/api/pair",
                "Content-Length: 5\r\nContent-Length: 6\r\nContent-Type: application/json"));
            ExpectClosedWithoutResponse("重复 Content-Length", duplicate);

            var chunked = await SendRawAsync(Raw("POST", "/api/pair", "Transfer-Encoding: chunked"));
            ExpectStatus("非法 Transfer-Encoding", chunked, 400, "transfer_encoding_not_supported");

            var bigBody = await SendRawAsync(Raw("POST", "/api/pair",
                "Content-Length: 2048\r\nContent-Type: application/json"));
            ExpectStatus("请求体超限", bigBody, 413, "body_too_large");

            var bodyOnGet = await SendRawAsync(Raw("GET", "/api/state", null, "{\"a\":1}"));
            ExpectStatus("非配对接口携带请求体", bodyOnGet, 400, "body_not_allowed");

            var badLength = await SendRawAsync(Raw("POST", "/api/pair", "Content-Length: abc"));
            ExpectStatus("非法 Content-Length", badLength, 400, "bad_content_length");
        }

        // ---------------------------------------------------------------- 2. 长度与超时

        private static async Task LimitsAsync()
        {
            _log("");
            _log("[case] 长度上限与慢/不完整客户端");

            var longLine = await SendRawAsync(Encoding.ASCII.GetBytes(
                $"GET /{new string('a', 3000)} HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\n\r\n"));
            ExpectClosedWithoutResponse("超长请求行(>2KB)", longLine);

            var longHeaders = new StringBuilder();
            longHeaders.Append($"GET /api/state HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\n");
            for (var i = 0; i < 400; i++) longHeaders.Append($"X-Pad-{i}: {new string('b', 48)}\r\n");
            longHeaders.Append("\r\n");
            var oversizedHead = await SendRawAsync(Encoding.ASCII.GetBytes(longHeaders.ToString()));
            ExpectClosedWithoutResponse("超长请求头(>16KB)", oversizedHead);

            var traversal = await SendRawAsync(Raw("GET", "/../settings.json"));
            ExpectClosedWithoutResponse("路径穿越(/../)", traversal);

            var encodedTraversal = await SendRawAsync(Raw("GET", "/%2e%2e/%2e%2e/etc/passwd"));
            ExpectClosedWithoutResponse("编码路径穿越(%2e%2e)", encodedTraversal);

            var incomplete = await SendRawAsync(Encoding.ASCII.GetBytes(
                $"GET /api/state HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\n"), timeoutMs: 15000);
            ExpectClosedWithoutResponse("不完整请求（10s 头部超时）", incomplete);
            _log($"[info] 不完整请求耗时约 {incomplete.ElapsedMs} ms");

            var silent = await SendRawAsync(Array.Empty<byte>(), timeoutMs: 15000);
            ExpectClosedWithoutResponse("长时间不发送数据", silent);
            _log($"[info] 静默连接耗时约 {silent.ElapsedMs} ms");
        }

        // ---------------------------------------------------------------- 3. Host / Origin

        private static async Task HostAndOriginAsync()
        {
            _log("");
            _log("[case] Host / Origin 校验");

            var badHost = await SendRawAsync(Encoding.ASCII.GetBytes(
                $"GET /api/state HTTP/1.1\r\nHost: evil.example:{Port}\r\n" +
                $"Authorization: Bearer {Token}\r\n\r\n"));
            ExpectStatus("Host 非本机地址（DNS rebinding）", badHost, 400, "bad_host");

            var wrongPort = await SendRawAsync(Encoding.ASCII.GetBytes(
                $"GET /api/state HTTP/1.1\r\nHost: 127.0.0.1:1\r\n" +
                $"Authorization: Bearer {Token}\r\n\r\n"));
            ExpectStatus("Host 端口不匹配", wrongPort, 400, "bad_host");

            var missingHost = await SendRawAsync(Encoding.ASCII.GetBytes("GET /api/state HTTP/1.1\r\n\r\n"));
            ExpectStatus("缺少 Host", missingHost, 400, "bad_host");

            var crossOrigin = await SendRawAsync(Raw("GET", "/api/state",
                $"Origin: http://evil.example\r\nAuthorization: Bearer {Token}"));
            ExpectStatus("跨站 Origin", crossOrigin, 403, "origin_not_allowed");

            var sameOrigin = await SendRawAsync(Raw("GET", "/api/state",
                $"Origin: http://127.0.0.1:{Port}\r\nAuthorization: Bearer {Token}"));
            ExpectStatus("同源 Origin", sameOrigin, 200, null);

            var queryToken = await SendRawAsync(Raw("GET", $"/api/state?token={Token}"));
            ExpectStatus("URL 查询参数令牌已关闭", queryToken, 401, "unauthorized");

            var badToken = await SendRawAsync(Raw("GET", "/api/state", "Authorization: Bearer wrong"));
            ExpectStatus("错误令牌", badToken, 401, "unauthorized");
        }

        // ---------------------------------------------------------------- 4. 管理页安全头

        private static async Task AdminPageAsync()
        {
            _log("");
            _log("[case] 管理页 /admin 安全响应头");

            var response = await SendRawAsync(Raw("GET", "/admin"));
            ExpectStatus("管理页可访问", response, 200, null);

            var csp = FindHeader(response.Head, "Content-Security-Policy");
            var xfo = FindHeader(response.Head, "X-Frame-Options");
            var cache = FindHeader(response.Head, "Cache-Control");
            var referrer = FindHeader(response.Head, "Referrer-Policy");
            var nosniff = FindHeader(response.Head, "X-Content-Type-Options");

            var cspOk = csp != null &&
                        csp.Contains("frame-ancestors 'none'", StringComparison.OrdinalIgnoreCase) &&
                        csp.Contains("default-src 'none'", StringComparison.OrdinalIgnoreCase);
            _log(cspOk ? "[PASS] CSP 含 default-src 'none' 与 frame-ancestors 'none'" : $"[FAIL] CSP 不符合预期: {csp}");
            _log(string.Equals(xfo, "DENY", StringComparison.OrdinalIgnoreCase)
                ? "[PASS] X-Frame-Options=DENY"
                : $"[FAIL] X-Frame-Options={xfo}");
            _log(cache != null && cache.Contains("no-store", StringComparison.OrdinalIgnoreCase)
                ? "[PASS] Cache-Control=no-store"
                : $"[FAIL] Cache-Control={cache}");
            _log(string.Equals(referrer, "no-referrer", StringComparison.OrdinalIgnoreCase)
                ? "[PASS] Referrer-Policy=no-referrer"
                : $"[FAIL] Referrer-Policy={referrer}");
            _log(string.Equals(nosniff, "nosniff", StringComparison.OrdinalIgnoreCase)
                ? "[PASS] X-Content-Type-Options=nosniff"
                : $"[FAIL] X-Content-Type-Options={nosniff}");
        }

        // ---------------------------------------------------------------- 5. 配对 / 设备 / 管理

        private static async Task PairingFlowAsync(LyricCastServer server)
        {
            _log("");
            _log("[case] 一次性配对码 + 设备凭证 + 管理接口");

            var code = server.PairingCode ?? string.Empty;
            var formatOk = code.Length == 8 && code.All(c => Alphabet.Contains(c));
            _log(formatOk
                ? "[PASS] 配对码长度 8、字符集符合预期（值不写入日志）"
                : $"[FAIL] 配对码格式异常 len={code.Length}");
            _log($"[info] 配对码过期时间={server.PairingCodeExpiresUtc:O}");

            // 管理接口：缺少自定义头
            var adminNoHeader = await SendRawAsync(Raw("GET", "/api/admin/pairing"));
            ExpectStatus("管理接口缺少 X-LyricCast-Admin", adminNoHeader, 403, "admin_forbidden");

            // 管理接口：带自定义头，读取配对码
            var adminPairing = await SendRawAsync(Raw("GET", "/api/admin/pairing", AdminHeader()));
            ExpectStatus("管理接口读取配对状态", adminPairing, 200, null);

            var shownCode = ReadString(adminPairing.Body, "code");
            var state = ReadString(adminPairing.Body, "state");
            var displayOk = shownCode is { Length: 9 } && shownCode[4] == '-' &&
                            Normalize(shownCode) == code;
            _log(displayOk
                ? "[PASS] 管理页展示 4-4 分隔格式且与服务端一致"
                : $"[FAIL] 管理页展示配对码异常 state={state} len={shownCode?.Length}");

            // 错误配对码
            var wrongCode = BreakCode(code!);
            var wrong = await SendRawAsync(PairRequest(wrongCode));
            ExpectStatus("错误配对码", wrong, 401, "pair_failed");

            // 正确配对码
            var ok = await SendRawAsync(PairRequest(code!));
            ExpectStatus("正确配对码", ok, 200, null);

            var setCookie = FindHeader(ok.Head, "Set-Cookie");
            var credential = ExtractCookieValue(setCookie, "lyriccast_device");
            var cookieOk = setCookie != null &&
                           setCookie.Contains("HttpOnly", StringComparison.OrdinalIgnoreCase) &&
                           setCookie.Contains("SameSite=Lax", StringComparison.OrdinalIgnoreCase) &&
                           setCookie.Contains("Path=/", StringComparison.OrdinalIgnoreCase) &&
                           setCookie.Contains("Max-Age=", StringComparison.OrdinalIgnoreCase);
            _log(setCookie != null
                ? $"[INFO] Set-Cookie: {MaskCookie(setCookie)}"
                : "[FAIL] 配对成功但缺少 Set-Cookie");
            _log(cookieOk ? "[PASS] 设备 Cookie 含 HttpOnly / SameSite=Lax / Path=/ / Max-Age" : "[FAIL] 设备 Cookie 属性不完整");
            _log(credential is { Length: 43 } && credential.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                ? "[PASS] 设备凭证为 43 字符 Base64Url"
                : $"[FAIL] 设备凭证格式异常 len={credential?.Length}");

            // 设备 Cookie 访问 API
            var withCookie = await SendRawAsync(Raw("GET", "/api/state", Cookie(credential)));
            ExpectStatus("设备 Cookie 鉴权 /api/state", withCookie, 200, null);

            // 配对码一次性：重复提交
            var reuse = await SendRawAsync(PairRequest(code!));
            ExpectStatus("同一配对码重复使用", reuse, 401, "pair_failed");

            // 重复提交后状态应为 Consumed
            var afterConsume = await SendRawAsync(Raw("GET", "/api/admin/pairing", AdminHeader()));
            var consumedState = ReadString(afterConsume.Body, "state");
            _log(consumedState == "Consumed"
                ? "[PASS] 配对码状态变为 Consumed"
                : $"[FAIL] 配对码状态={consumedState}（期望 Consumed）");

            // 重新生成：旧码失效
            var regenerate = await SendRawAsync(Raw("POST", "/api/admin/pairing/regenerate", AdminHeader()));
            ExpectStatus("重新生成配对码", regenerate, 200, null);
            var newCode = server.PairingCode;
            _log(newCode is { Length: 8 } && newCode != code
                ? "[PASS] 重新生成后码已变化"
                : "[FAIL] 重新生成后码未变化");

            var oldAfterRegenerate = await SendRawAsync(PairRequest(code!));
            ExpectStatus("重新生成后旧码失效", oldAfterRegenerate, 401, "pair_failed");

            // 限速：同一 IP 连续错误
            var limited = 0;
            var invalid = 0;
            var badCode = BreakCode(newCode!);
            for (var i = 0; i < 12; i++)
            {
                var response = await SendRawAsync(PairRequest(badCode));
                if (response.Status == 429) limited++;
                else if (response.Status == 401) invalid++;
            }

            _log(limited > 0
                ? $"[PASS] 连续错误触发限速（401={invalid} 429={limited}）"
                : $"[FAIL] 连续 12 次错误未触发限速（401={invalid}）");

            // 清理限速状态（重新生成会清空失败计数与暂停）
            await SendRawAsync(Raw("POST", "/api/admin/pairing/regenerate", AdminHeader()));

            // 设备列表
            var devices = await SendRawAsync(Raw("GET", "/api/admin/devices", AdminHeader()));
            ExpectStatus("管理接口列出设备", devices, 200, null);
            var deviceId = ReadFirstDeviceId(devices.Body);
            _log(deviceId is { Length: 16 }
                ? "[PASS] 设备列表包含 16 位 hex 设备 id"
                : $"[FAIL] 设备列表缺少有效 id body={Truncate(devices.Body, 120)}");
            _log(devices.Body.Contains("credentialHash", StringComparison.OrdinalIgnoreCase)
                ? "[FAIL] 设备列表泄露 credentialHash"
                : "[PASS] 设备列表不含凭证摘要");

            // 撤销：先确认 WS 连接建立，再撤销，验证连接被关闭且新连接 401
            var wsClosed = false;
            if (deviceId != null && credential != null)
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, Port);
                using var stream = client.GetStream();

                var handshake = Encoding.ASCII.GetBytes(
                    $"GET /ws HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                    "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n" +
                    $"Cookie: lyriccast_device={credential}\r\n\r\n");
                await stream.WriteAsync(handshake);
                await stream.FlushAsync();

                var head = await ReadUntilAsync(stream, "\r\n\r\n", 3000);
                var upgraded = head?.StartsWith("HTTP/1.1 101", StringComparison.Ordinal) == true;
                _log(upgraded ? "[PASS] 设备 Cookie 鉴权 WS 握手 101" : "[FAIL] 设备 Cookie 鉴权 WS 握手失败");

                var revokeBody = "{\"deviceId\":\"" + deviceId + "\"}";
                var revoke = await SendRawAsync(Raw("POST", "/api/admin/devices/revoke", AdminHeader(), revokeBody));
                ExpectStatus("撤销设备", revoke, 200, null);

                // 撤销后已建立的连接应被服务端关闭
                wsClosed = await WaitForCloseAsync(stream, 5000);
                _log(wsClosed ? "[PASS] 撤销后已建立的 WS 连接被关闭" : "[FAIL] 撤销后 WS 连接仍然存在");

                // 撤销后重新握手必须 401
                var reHandshake = await SendRawAsync(Raw("GET", "/ws",
                    $"Upgrade: websocket\r\nConnection: Upgrade\r\n" +
                    "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n" +
                    $"Cookie: lyriccast_device={credential}"));
                ExpectStatus("撤销后 WS 握手被拒", reHandshake, 401, "unauthorized");

                // 撤销后 API 也必须 401
                var revokedState = await SendRawAsync(Raw("GET", "/api/state", Cookie(credential)));
                ExpectStatus("撤销后设备 Cookie 失效", revokedState, 401, "unauthorized");
            }
        }

        // ---------------------------------------------------------------- 6. 旧链接迁移

        private static async Task LegacyTokenMigrationAsync()
        {
            _log("");
            _log("[case] 旧链接 /?token= 迁移为 Cookie（仅首页）");

            var response = await SendRawAsync(Raw("GET", $"/?token={Token}"));
            var location = FindHeader(response.Head, "Location");
            var setCookie = FindHeader(response.Head, "Set-Cookie");

            _log(response.Status == 302 && location == "/" &&
                 setCookie != null &&
                 setCookie.Contains("lyriccast_token=", StringComparison.OrdinalIgnoreCase)
                ? "[PASS] 旧 token 链接返回 302 → / 并下发旧令牌 Cookie"
                : $"[FAIL] 迁移响应不符合预期 status={response.Status} location={location} cookie={(setCookie != null)}");

            var badQuery = await SendRawAsync(Raw("GET", "/?token=wrong"));
            ExpectStatus("旧链接错误 token 不迁移（仍返回首页）", badQuery, 200, null);

            var legacyCookie = await SendRawAsync(Raw("GET", "/api/state", $"Cookie: lyriccast_token={Token}"));
            ExpectStatus("旧令牌 Cookie 仍可访问 API", legacyCookie, 200, null);
        }

        // ---------------------------------------------------------------- 7. 非法 WS 帧

        private static async Task InvalidWebSocketFrameAsync(LyricCastServer server)
        {
            _log("");
            _log("[case] 非法 WebSocket 帧");

            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, Port);
            using var stream = client.GetStream();

            var handshake = Encoding.ASCII.GetBytes(
                $"GET /ws HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n" +
                $"Authorization: Bearer {Token}\r\n\r\n");
            await stream.WriteAsync(handshake);
            await stream.FlushAsync();

            var head = await ReadUntilAsync(stream, "\r\n\r\n", 3000);
            var upgraded = head?.StartsWith("HTTP/1.1 101", StringComparison.Ordinal) == true;
            _log(upgraded ? "[PASS] 旧令牌 Bearer 鉴权 WS 握手 101" : "[FAIL] 旧令牌 Bearer 鉴权 WS 握手失败");

            await Task.Delay(200);

            // 非法帧：FIN + 保留 opcode 0x3（必须 masked）
            await stream.WriteAsync(new byte[] { 0x83, 0x80, 0x01, 0x02, 0x03, 0x04 });
            await stream.FlushAsync();

            var closed = await WaitForCloseAsync(stream, 5000);
            _log(closed
                ? "[PASS] 非法 WS 帧导致服务端断开"
                : "[FAIL] 非法 WS 帧后连接未关闭");

            await Task.Delay(500);
            _log($"[info] 非法帧后服务端客户端数={server.ClientCount}");
        }

        // ---------------------------------------------------------------- 8. 连接抖动

        private static async Task ConnectionChurnAsync(LyricCastServer server)
        {
            _log("");
            _log("[case] 100 次客户端连接 / 断开");

            var watch = Stopwatch.StartNew();
            var ok = 0;
            var failed = 0;

            for (var i = 0; i < 100; i++)
            {
                try
                {
                    using var ws = new ClientWebSocket();
                    ws.Options.SetRequestHeader("Authorization", $"Bearer {Token}");
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{Port}/ws"), cts.Token);

                    var buffer = new byte[64 * 1024];
                    var hello = await ws.ReceiveAsync(buffer, cts.Token);
                    if (hello.MessageType == WebSocketMessageType.Text) ok++;

                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
                }
                catch
                {
                    failed++;
                }
            }

            await Task.Delay(1000);
            watch.Stop();

            _log($"[info] 100 次连接：成功={ok} 失败={failed} 耗时={watch.ElapsedMilliseconds}ms " +
                 $"服务端残留={server.ClientCount} {server.StatsSnapshot()}");

            _log(ok == 100 && server.ClientCount == 0
                ? "[PASS] 100 次连接/断开后无残留 Session"
                : $"[FAIL] 连接抖动存在异常（成功={ok} 残留={server.ClientCount}）");
        }

        // ---------------------------------------------------------------- helpers

        private sealed record RawResult(string Head, string Body, int Status, bool Closed, int ElapsedMs);

        private static string AdminHeader() => "X-LyricCast-Admin: 1";

        private static string Cookie(string? credential) => $"Cookie: lyriccast_device={credential}";

        /// <summary>构造带 Host 的原始请求；附加头以 CRLF 分隔。</summary>
        private static byte[] Raw(string method, string path, string? extraHeaders = null, string? jsonBody = null)
        {
            var bodyBytes = jsonBody == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(jsonBody);

            var builder = new StringBuilder();
            builder.Append(method).Append(' ').Append(path).Append(" HTTP/1.1\r\n");
            builder.Append("Host: 127.0.0.1:").Append(Port).Append("\r\n");

            if (!string.IsNullOrEmpty(extraHeaders))
            {
                builder.Append(extraHeaders);
                if (!extraHeaders.EndsWith("\r\n", StringComparison.Ordinal)) builder.Append("\r\n");
            }

            if (jsonBody != null)
            {
                if (extraHeaders == null ||
                    !extraHeaders.Contains("Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    builder.Append("Content-Type: application/json\r\n");
                }

                builder.Append("Content-Length: ").Append(bodyBytes.Length).Append("\r\n");
            }

            builder.Append("\r\n");

            return Encoding.ASCII.GetBytes(builder.ToString()).Concat(bodyBytes).ToArray();
        }

        private static byte[] PairRequest(string code)
            => Raw("POST", "/api/pair", null, "{\"code\":\"" + code + "\",\"deviceName\":\"Step5Probe\"}");

        /// <summary>把正确码改成一定不同的错误码（只改第一个字符）。</summary>
        private static string BreakCode(string code)
        {
            if (string.IsNullOrEmpty(code)) return "AAAAAAAA";

            var first = code[0];
            var replacement = Alphabet.FirstOrDefault(c => c != first);
            return replacement == default ? code : replacement + code[1..];
        }

        private static string Normalize(string code)
            => new(code.Where(c => c is not ('-' or ' ' or '\t')).Select(char.ToUpperInvariant).ToArray());

        private static string? ExtractCookieValue(string? setCookie, string name)
        {
            if (setCookie == null) return null;

            var marker = name + "=";
            var index = setCookie.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return null;

            var start = index + marker.Length;
            var end = setCookie.IndexOf(';', start);
            return end < 0 ? setCookie[start..] : setCookie[start..end];
        }

        private static string? ReadString(string json, string property)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty(property, out var element) &&
                       element.ValueKind == JsonValueKind.String
                    ? element.GetString()
                    : null;
            }
            catch
            {
                return null;
            }
        }

        private static string? ReadFirstDeviceId(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("devices", out var devices) ||
                    devices.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                foreach (var device in devices.EnumerateArray())
                {
                    if (device.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    {
                        return id.GetString();
                    }
                }
            }
            catch
            {
                // 忽略
            }

            return null;
        }

        private static async Task<RawResult> SendRawAsync(byte[] request, int timeoutMs = 4000)
        {
            var watch = Stopwatch.StartNew();

            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, Port);
            using var stream = client.GetStream();

            if (request.Length > 0)
            {
                await stream.WriteAsync(request);
                await stream.FlushAsync();
            }

            var buffer = new MemoryStream();
            var chunk = new byte[8192];
            var closed = false;

            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                while (true)
                {
                    var read = await stream.ReadAsync(chunk.AsMemory(), cts.Token);
                    if (read <= 0)
                    {
                        closed = true;
                        break;
                    }

                    buffer.Write(chunk, 0, read);
                }
            }
            catch (OperationCanceledException)
            {
                // 超时未关闭
            }
            catch (IOException)
            {
                closed = true;
            }

            watch.Stop();

            var text = Encoding.UTF8.GetString(buffer.ToArray());
            var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            var head = split >= 0 ? text[..split] : text;
            var body = split >= 0 ? text[(split + 4)..] : "";

            var status = 0;
            var firstLine = head.Split("\r\n").FirstOrDefault() ?? "";
            var parts = firstLine.Split(' ');
            if (parts.Length >= 2) int.TryParse(parts[1], out status);

            return new RawResult(head, body, status, closed, (int)watch.ElapsedMilliseconds);
        }

        private static async Task<string?> ReadUntilAsync(Stream stream, string terminator, int timeoutMs)
        {
            var buffer = new MemoryStream();
            var chunk = new byte[4096];
            using var cts = new CancellationTokenSource(timeoutMs);

            try
            {
                while (!Encoding.ASCII.GetString(buffer.ToArray()).Contains(terminator))
                {
                    var read = await stream.ReadAsync(chunk.AsMemory(), cts.Token);
                    if (read <= 0) break;
                    buffer.Write(chunk, 0, read);
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            return Encoding.ASCII.GetString(buffer.ToArray());
        }

        private static async Task<bool> WaitForCloseAsync(Stream stream, int timeoutMs)
        {
            var chunk = new byte[4096];
            using var cts = new CancellationTokenSource(timeoutMs);

            try
            {
                while (true)
                {
                    var read = await stream.ReadAsync(chunk.AsMemory(), cts.Token);
                    if (read <= 0) return true;
                }
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (IOException)
            {
                return true;
            }
        }

        private static string? FindHeader(string head, string name)
        {
            foreach (var line in head.Split("\r\n"))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                if (!line[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                return line[(colon + 1)..].Trim();
            }

            return null;
        }

        private static string MaskCookie(string cookie)
        {
            var start = cookie.IndexOf('=');
            var end = cookie.IndexOf(';');
            if (start < 0) return cookie;
            if (end < 0) end = cookie.Length;
            return cookie[..(start + 1)] + "***" + cookie[end..];
        }

        private static void ExpectStatus(string label, RawResult result, int expected, string? bodyContains)
        {
            var bodyOk = bodyContains == null || result.Body.Contains(bodyContains, StringComparison.Ordinal);
            var ok = result.Status == expected && bodyOk;

            _log(ok
                ? $"[PASS] {label} -> {result.Status}（{result.ElapsedMs}ms）"
                : $"[FAIL] {label} -> {result.Status} body={Truncate(result.Body, 100)}（期望 {expected}）");
        }

        private static void ExpectClosedWithoutResponse(string label, RawResult result)
        {
            var ok = result.Status == 0 && result.Body.Length == 0 && result.Closed;

            _log(ok
                ? $"[PASS] {label} -> 连接被直接关闭（{result.ElapsedMs}ms）"
                : $"[FAIL] {label} -> status={result.Status} body={Truncate(result.Body, 100)} closed={result.Closed}");
        }

        private static string Truncate(string value, int max)
            => value.Length <= max ? value : value[..max] + "…";

        private sealed class ProbeSource : ISnapshotSource
        {
            private readonly CoverPayload _cover;
            private readonly PlaybackSnapshot _snapshot;

            public ProbeSource()
            {
                var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0 };
                _cover = new CoverPayload(png, "image/png", "step5");

                _snapshot = new PlaybackSnapshot(
                    Ready: true,
                    Version: 1,
                    UpdatedAtUnixMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Playback: PlaybackState.Playing,
                    IsPlaying: true,
                    PositionMs: 1000,
                    PositionAtUnixMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    DurationMs: 200000,
                    Song: new SongDto("Step5 Song", "Step5 Artist", "Step5 Album", 200000),
                    Lyrics: new LyricsDto(LyricState.Ready, "step5", false, Array.Empty<LyricLineDto>()),
                    Cover: new CoverDto("step5", "image/png", png.Length));
            }

            public PlaybackSnapshot Current => _snapshot;
            public CoverPayload? GetCover() => _cover;
        }
    }
}
