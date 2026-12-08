using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using LyricCast.Server;

namespace PairingProbe;

/// <summary>
/// Step 9.2 配对与设备凭证测试：
/// - P1..P9 配对码
/// - D1..D9 设备凭证
/// - A1..A8 管理页面/接口
/// - W1..W8 WebSocket 与撤销
/// 只使用回环与本机局域网 IP，不模拟真实手机。
/// </summary>
internal static class Program
{
    private const int PortMain = 45210;
    private const int PortExpiry = 45211;
    private const int PortRate = 45212;
    private const int PortGlobal = 45213;
    private const int PortRestart = 45214;
    private const int PortCorrupt = 45215;
    private const int PortAdminLimit = 45216;
    private const int PortDeviceExpiry = 45217;

    private const string LegacyToken = "legacy-probe-token-9.2";

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        UseCookies = false,
        AllowAutoRedirect = false
    })
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    private static readonly List<string> Lines = new();
    private static int _pass;
    private static int _fail;

    private static async Task<int> Main()
    {
        var root = Path.Combine(Path.GetTempPath(), "lyriccast-pairing-probe-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        Run($"=== LyricCast Step9.2 PairingProbe ===");
        Run($"time={DateTime.Now:O} root={root} lanIp={LanIp() ?? "<none>"} legacyTokenLen={LegacyToken.Length}");

        try
        {
            await TestMainFlowAsync(root);
            await TestExpiryAsync(root);
            await TestRateLimitAsync(root);
            await TestGlobalPauseAsync(root);
            await TestRestartAsync(root);
            await TestCorruptionAsync(root);
            await TestAdminRateLimitAsync(root);
            await TestDeviceExpiryAsync(root);
        }
        catch (Exception ex)
        {
            Fail("UNHANDLED", ex.ToString());
        }

        Run($"=== SUMMARY pass={_pass} fail={_fail} ===");
        await File.WriteAllLinesAsync(Path.Combine(AppContext.BaseDirectory, "pairing-result.log"), Lines, Encoding.UTF8);
        return _fail == 0 ? 0 : 1;
    }

    // ================================================================ 主流程

    private static async Task TestMainFlowAsync(string root)
    {
        Section("主流程（P/D/A/W 基本用例）");

        var source = new FakeSource();
        var server = new LyricCastServer(source, new LyricCastServerOptions
        {
            Port = PortMain,
            AccessToken = LegacyToken,
            DataDirectory = Path.Combine(root, "main"),
            PairingCodeLifetime = TimeSpan.FromSeconds(180),
            DeviceCredentialLifetime = TimeSpan.FromDays(30)
        }, msg => Run("[srv] " + msg));

        await server.StartAsync();
        var port = PortMain;

        try
        {
            // A1 / A7 / A8：管理页
            var adminPage = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/admin");
            Check("A1 回环访问 /admin", adminPage.Status == 200 && adminPage.Body.Contains("设备配对"), adminPage.Status.ToString());
            Check("A7 /admin 防 iframe", adminPage.XFrameOptions == "DENY" &&
                (adminPage.Csp?.Contains("frame-ancestors 'none'") ?? false), $"XFO={adminPage.XFrameOptions}");
            Check("A8 /admin 禁止缓存", (adminPage.CacheControl ?? "").Contains("no-store"), adminPage.CacheControl);

            // A4：非法 Host
            var badHost = await RawStatusAsync(port,
                $"GET /api/admin/pairing HTTP/1.1\r\nHost: evil.example:{port}\r\nX-LyricCast-Admin: 1\r\nConnection: close\r\n\r\n");
            Check("A4 非法 Host 被拒", badHost == 400, badHost.ToString());

            // A5：非法 Origin
            var badOrigin = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/api/admin/pairing",
                admin: true, origin: "http://evil.example");
            Check("A5 非法 Origin 被拒", badOrigin.Status == 403, badOrigin.Status.ToString());

            // A6：缺少自定义头（跨站表单无法携带）
            var noHeader = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/api/admin/pairing");
            Check("A6 管理接口缺少自定义头被拒", noHeader.Status == 403, noHeader.Status.ToString());

            // A3：非回环访问管理接口
            var lan = LanIp();
            if (lan != null)
            {
                var lanAdmin = await SendAsync(HttpMethod.Get, $"http://{lan}:{port}/api/admin/pairing", admin: true);
                Check("A3 局域网 IP 访问管理接口被拒", lanAdmin.Status == 403, lanAdmin.Status.ToString());

                var lanPage = await SendAsync(HttpMethod.Get, $"http://{lan}:{port}/admin");
                Check("A3b 局域网 IP 访问 /admin 被拒", lanPage.Status == 403, lanPage.Status.ToString());
            }
            else
            {
                Run("[SKIP] A3 无可用局域网 IP");
            }

            // 读取配对码
            var code = await GetCodeAsync(port);
            Check("配对码为 8 位且字符集无歧义", code != null && code.Length == 8 &&
                code.All(c => "23456789ABCDEFGHJKLMNPQRSTUVWXYZ".Contains(c)), code == null ? "<null>" : MaskCode(code));

            // P2：错误配对码
            var wrong = await PairAsync(port, "AAAAAAAA", "wrong-device");
            Check("P2 错误配对码失败", wrong.Status == 401, wrong.Status.ToString());

            // P1：正确配对码
            var paired = await PairAsync(port, code!, "Probe Phone");
            var credential = CookieValue(paired, "lyriccast_device");
            Check("P1 正确配对码成功", paired.Status == 200 && credential != null, paired.Status.ToString());
            Check("Cookie 含 HttpOnly/SameSite/Max-Age=30d", paired.SetCookies.Any(c =>
                c.Contains("HttpOnly", StringComparison.OrdinalIgnoreCase) &&
                c.Contains("SameSite=Lax", StringComparison.OrdinalIgnoreCase) &&
                c.Contains("Max-Age=2592000", StringComparison.OrdinalIgnoreCase)), MaskCookies(paired.SetCookies));

            // P4 / P9：已使用配对码
            var reuse = await PairAsync(port, code!, "Reuse Device");
            Check("P4/P9 已使用配对码立即失效", reuse.Status == 401, reuse.Status.ToString());

            // D1 / D2 / D3
            var d1 = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/api/state", cookie: $"lyriccast_device={credential}");
            Check("D1 有效设备凭证通过", d1.Status == 200, d1.Status.ToString());

            var d2 = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/api/state",
                cookie: "lyriccast_device=" + new string('A', 43));
            Check("D2 伪造设备凭证失败", d2.Status == 401, d2.Status.ToString());

            var tampered = credential == null ? "" : (credential[..^1] + (credential[^1] == 'A' ? 'B' : 'A'));
            var d3 = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/api/state",
                cookie: $"lyriccast_device={tampered}");
            Check("D3 篡改设备凭证失败", d3.Status == 401, d3.Status.ToString());

            // 旧令牌：仅 Bearer / Cookie；URL 查询参数不再接受
            var legacyBearer = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/api/state", bearer: LegacyToken);
            Check("旧令牌 Bearer 兼容", legacyBearer.Status == 200, legacyBearer.Status.ToString());

            var legacyQuery = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/api/state?token={LegacyToken}");
            Check("旧令牌不再接受 URL 查询参数", legacyQuery.Status == 401, legacyQuery.Status.ToString());

            var legacyCookie = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/api/state",
                cookie: $"lyriccast_token={LegacyToken}");
            Check("旧令牌 Cookie 兼容", legacyCookie.Status == 200, legacyCookie.Status.ToString());

            // 管理设备列表不泄露凭证/摘要
            var devices = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/api/admin/devices", admin: true);
            Check("设备列表可读", devices.Status == 200 && devices.Body.Contains("Probe Phone"), devices.Status.ToString());
            Check("设备列表不含 credential/hash",
                !devices.Body.Contains("credential", StringComparison.OrdinalIgnoreCase) &&
                !devices.Body.Contains("hash", StringComparison.OrdinalIgnoreCase), Truncate(devices.Body, 80));

            // W1/W2/W3/W4
            var w1 = await TryConnectWsAsync(port, null);
            Check("W1 无凭证 WS 被拒", !w1.Ok, w1.Error);

            var w2 = await TryConnectWsAsync(port, "lyriccast_device=" + new string('B', 43));
            Check("W2 错误凭证 WS 被拒", !w2.Ok, w2.Error);

            var w3 = await TryConnectWsAsync(port, $"lyriccast_device={credential}");
            Check("W3 有效凭证 WS 握手成功", w3.Ok, w3.Error);
            if (w3.Ok && w3.Socket != null)
            {
                var hello = await TryReceiveTextAsync(w3.Socket, 3000);
                Check("W3 首帧 hello", hello != null && hello.Contains("\"type\":\"hello\""), Truncate(hello ?? "<null>", 60));
            }

            var w4 = await TryConnectWsAsync(port, $"lyriccast_device={credential}", origin: "http://evil.example");
            Check("W4 非法 Origin WS 被拒", !w4.Ok, w4.Error);

            // 撤销（D5/W5/W6）
            var deviceId = await GetDeviceIdAsync(port, "Probe Phone");
            var revoke = await AdminPostAsync(port, "/api/admin/devices/revoke",
                JsonSerializer.Serialize(new { deviceId }));
            Check("A* 撤销设备成功", revoke.Status == 200, revoke.Status.ToString());

            var d5 = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/api/state",
                cookie: $"lyriccast_device={credential}");
            Check("D5 已撤销凭证失败", d5.Status == 401, d5.Status.ToString());

            if (w3.Ok && w3.Socket != null)
            {
                var closed = await WaitForCloseAsync(w3.Socket, 2000);
                Check("W5/W6 撤销后 WS 立即关闭", closed, w3.Socket.State.ToString());
                w3.Socket.Dispose();
            }

            // W7：撤销与握手并发
            var raceCode = await GetCodeAsync(port, regenerate: true);
            var racePair = await PairAsync(port, raceCode!, "Race Device");
            var raceCredential = CookieValue(racePair, "lyriccast_device");
            var raceId = await GetDeviceIdAsync(port, "Race Device");
            var pendingConnect = TryConnectWsAsync(port, $"lyriccast_device={raceCredential}");
            _ = AdminPostAsync(port, "/api/admin/devices/revoke", JsonSerializer.Serialize(new { deviceId = raceId }));
            var raceResult = await pendingConnect;
            var raceEnded = true;
            if (raceResult.Ok && raceResult.Socket != null)
            {
                raceEnded = await WaitForCloseAsync(raceResult.Socket, 2000);
                raceResult.Socket.Dispose();
            }

            Check("W7 撤销与握手并发不会留下连接", raceEnded, raceResult.Error ?? "ok");

            // W8：先撤销再重配对
            var code3 = await GetCodeAsync(port, regenerate: true);
            var pair3 = await PairAsync(port, code3!, "Repair Device");
            var credential3 = CookieValue(pair3, "lyriccast_device");
            var w8New = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/api/state",
                cookie: $"lyriccast_device={credential3}");
            Check("W8 重新配对后新凭证有效", w8New.Status == 200, w8New.Status.ToString());

            // P5：重新生成后旧码失效
            var oldCode = await GetCodeAsync(port, regenerate: true);
            var newCode = await GetCodeAsync(port, regenerate: true);
            var oldAttempt = await PairAsync(port, oldCode!, "Old Code Device");
            Check("P5 重新生成后旧码失败", oldAttempt.Status == 401, oldAttempt.Status.ToString());
            Check("P5 新码与旧码不同", oldCode != newCode,
                MaskCode(oldCode ?? "<null>") + " -> " + MaskCode(newCode ?? "<null>"));

            var newAttempt = await PairAsync(port, newCode!, "New Code Device");
            Check("P5 新码可正常配对", newAttempt.Status == 200, newAttempt.Status.ToString());

            // P6：并发使用同一码，只能成功一次
            var concCode = await GetCodeAsync(port, regenerate: true);
            var tasks = Enumerable.Range(1, 6)
                .Select(i => PairAsync(port, concCode!, $"Concurrent {i}"))
                .ToArray();
            await Task.WhenAll(tasks);
            var successes = tasks.Count(t => t.Result.Status == 200);
            Check("P6 并发配对只成功一次", successes == 1, $"success={successes}");

            // D6：重启后设备仍有效（同一数据目录）
            var validBeforeRestart = credential3;
            await server.StopAsync();
            var server2 = new LyricCastServer(new FakeSource(), new LyricCastServerOptions
            {
                Port = port,
                AccessToken = LegacyToken,
                DataDirectory = Path.Combine(root, "main")
            }, msg => Run("[srv] " + msg));
            await server2.StartAsync();

            var d6 = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/api/state",
                cookie: $"lyriccast_device={validBeforeRestart}");
            Check("D6 重启后有效设备仍可用", d6.Status == 200, d6.Status.ToString());

            var d6revoked = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/api/state",
                cookie: $"lyriccast_device={credential}");
            Check("D6b 重启后已撤销设备仍无效", d6revoked.Status == 401, d6revoked.Status.ToString());

            var d8 = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/api/state",
                cookie: $"lyriccast_device={validBeforeRestart}");
            Check("D8 服务端记录有效即通过（Cookie 过期由浏览器决定）", d8.Status == 200, d8.Status.ToString());

            await server2.StopAsync();
            await server2.DisposeAsync();
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    // ================================================================ 配对码过期

    private static async Task TestExpiryAsync(string root)
    {
        Section("配对码过期（P3）");

        var server = new LyricCastServer(new FakeSource(), new LyricCastServerOptions
        {
            Port = PortExpiry,
            DataDirectory = Path.Combine(root, "expiry"),
            PairingCodeLifetime = TimeSpan.FromSeconds(1)
        }, msg => Run("[srv-exp] " + msg));

        await server.StartAsync();
        try
        {
            var code = await GetCodeAsync(PortExpiry);
            await Task.Delay(1300);
            var result = await PairAsync(PortExpiry, code!, "Expired Device");
            Check("P3 过期配对码失败", result.Status == 401, result.Status.ToString());

            var status = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{PortExpiry}/api/admin/pairing", admin: true);
            Check("P3 管理状态为 Expired", status.Body.Contains("\"state\":\"Expired\""), Truncate(status.Body, 80));

            var newCode = await GetCodeAsync(PortExpiry, regenerate: true);
            var success = await PairAsync(PortExpiry, newCode!, "After Expiry");
            Check("P3 重新生成后可继续配对", success.Status == 200, success.Status.ToString());
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    // ================================================================ 限速

    private static async Task TestRateLimitAsync(string root)
    {
        Section("按 IP 限速（P7/P8）");

        var server = new LyricCastServer(new FakeSource(), new LyricCastServerOptions
        {
            Port = PortRate,
            DataDirectory = Path.Combine(root, "rate"),
            MaxPairingAttemptsPerMinutePerIp = 10,
            MaxPairingFailuresPerMinuteGlobal = 100
        }, msg => Run("[srv-rate] " + msg));

        await server.StartAsync();
        try
        {
            var code = await GetCodeAsync(PortRate);
            var statuses = new List<int>();
            for (var i = 0; i < 12; i++)
            {
                var attempt = await PairAsync(PortRate, "AAAAAAAA", $"Rate {i}");
                statuses.Add(attempt.Status);
            }

            Check("P7 单 IP 连续错误被限速", statuses.Any(s => s == 429), string.Join(",", statuses));

            // 限速不应废弃当前码；但该 IP 处在封禁期，用管理接口重新生成会清空失败状态
            var regenerated = await GetCodeAsync(PortRate, regenerate: true);
            var success = await PairAsync(PortRate, regenerated!, "After Rate Limit");
            Check("P7 重新生成后可正常配对", success.Status == 200, success.Status.ToString());

            // P8：一个 IP 的错误不应让另一个 IP 无法配对
            var lan = LanIp();
            if (lan != null)
            {
                var code8 = await GetCodeAsync(PortRate, regenerate: true);
                for (var i = 0; i < 6; i++)
                {
                    await SendAsync(HttpMethod.Post, $"http://{lan}:{PortRate}/api/pair", jsonBody:
                        JsonSerializer.Serialize(new { code = "AAAAAAAA", deviceName = "Lan Attacker" }));
                }

                var loopbackTry = await PairAsync(PortRate, code8!, "Loopback User");
                Check("P8 其他 IP 的错误不影响本机配对", loopbackTry.Status == 200, loopbackTry.Status.ToString());
            }
            else
            {
                Run("[SKIP] P8 无可用局域网 IP");
            }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    // ================================================================ 全局暂停

    private static async Task TestGlobalPauseAsync(string root)
    {
        Section("全局异常暂停（不废弃配对码）");

        var lan = LanIp();
        if (lan == null)
        {
            Run("[SKIP] 无局域网 IP，无法构造多来源异常");
            return;
        }

        var server = new LyricCastServer(new FakeSource(), new LyricCastServerOptions
        {
            Port = PortGlobal,
            DataDirectory = Path.Combine(root, "global"),
            MaxPairingFailuresPerMinuteGlobal = 2,
            PairingGlobalPause = TimeSpan.FromSeconds(2),
            MaxPairingAttemptsPerMinutePerIp = 20
        }, msg => Run("[srv-global] " + msg));

        await server.StartAsync();
        try
        {
            var code = await GetCodeAsync(PortGlobal);

            await PairAsync(PortGlobal, "AAAAAAAA", "Fail Loopback");
            await SendAsync(HttpMethod.Post, $"http://{lan}:{PortGlobal}/api/pair",
                jsonBody: JsonSerializer.Serialize(new { code = "AAAAAAAA", deviceName = "Fail Lan" }));

            var paused = await PairAsync(PortGlobal, code!, "Paused Attempt");
            Check("全局异常触发短暂暂停", paused.Status == 429, paused.Status.ToString());

            await Task.Delay(2500);
            var afterPause = await PairAsync(PortGlobal, code!, "After Pause");
            Check("暂停结束后同一配对码仍可用（未被废弃）", afterPause.Status == 200, afterPause.Status.ToString());
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    // ================================================================ 重启（独立数据目录）

    private static async Task TestRestartAsync(string root)
    {
        Section("设备持久化（D6/D7）");
        var dataDir = Path.Combine(root, "restart");

        var server = new LyricCastServer(new FakeSource(), new LyricCastServerOptions
        {
            Port = PortRestart,
            DataDirectory = dataDir,
            DeviceCredentialLifetime = TimeSpan.FromDays(30)
        }, msg => Run("[srv-restart] " + msg));

        await server.StartAsync();
        var code = await GetCodeAsync(PortRestart);
        var pair = await PairAsync(PortRestart, code!, "Restart Device");
        var credential = CookieValue(pair, "lyriccast_device");
        await server.StopAsync();
        await server.DisposeAsync();

        var server2 = new LyricCastServer(new FakeSource(), new LyricCastServerOptions
        {
            Port = PortRestart,
            DataDirectory = dataDir
        }, msg => Run("[srv-restart2] " + msg));
        await server2.StartAsync();
        try
        {
            var state = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{PortRestart}/api/state",
                cookie: $"lyriccast_device={credential}");
            Check("D6 独立重启后设备有效", state.Status == 200, state.Status.ToString());
        }
        finally
        {
            await server2.DisposeAsync();
        }
    }

    // ================================================================ 损坏文件

    private static async Task TestCorruptionAsync(string root)
    {
        Section("设备文件损坏（D9）");

        var dataDir = Path.Combine(root, "corrupt");
        var devicesDir = Path.Combine(dataDir, "devices");
        Directory.CreateDirectory(devicesDir);
        var path = Path.Combine(devicesDir, "devices.json");
        await File.WriteAllTextAsync(path, "{ this is not json", Encoding.UTF8);

        var server = new LyricCastServer(new FakeSource(), new LyricCastServerOptions
        {
            Port = PortCorrupt,
            DataDirectory = dataDir
        }, msg => Run("[srv-corrupt] " + msg));

        await server.StartAsync();
        try
        {
            var devices = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{PortCorrupt}/api/admin/devices", admin: true);
            Check("D9 损坏文件不影响启动", devices.Status == 200, devices.Status.ToString());

            var backups = Directory.GetFiles(devicesDir, "devices.corrupt-*.json");
            Check("D9 损坏文件被保留而非覆盖", backups.Length == 1, string.Join(",", backups.Select(Path.GetFileName)));
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    // ================================================================ 管理接口限速

    private static async Task TestAdminRateLimitAsync(string root)
    {
        Section("管理接口限速");

        var server = new LyricCastServer(new FakeSource(), new LyricCastServerOptions
        {
            Port = PortAdminLimit,
            DataDirectory = Path.Combine(root, "admin-limit"),
            AdminRateLimitPerMinute = 10
        }, msg => Run("[srv-admin-limit] " + msg));

        await server.StartAsync();
        try
        {
            var statuses = new List<int>();
            for (var i = 0; i < 12; i++)
            {
                var response = await SendAsync(HttpMethod.Get,
                    $"http://127.0.0.1:{PortAdminLimit}/api/admin/pairing", admin: true);
                statuses.Add(response.Status);
            }

            Check("管理接口限速生效", statuses.Any(s => s == 429), string.Join(",", statuses));
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    // ================================================================ 设备凭证过期

    private static async Task TestDeviceExpiryAsync(string root)
    {
        Section("设备凭证过期（D4/D7）");

        var dataDir = Path.Combine(root, "device-expiry");
        var server = new LyricCastServer(new FakeSource(), new LyricCastServerOptions
        {
            Port = PortDeviceExpiry,
            DataDirectory = dataDir,
            DeviceCredentialLifetime = TimeSpan.FromSeconds(1)
        }, msg => Run("[srv-dev-exp] " + msg));

        await server.StartAsync();
        var code = await GetCodeAsync(PortDeviceExpiry);
        var pair = await PairAsync(PortDeviceExpiry, code!, "Expiring Device");
        var credential = CookieValue(pair, "lyriccast_device");

        await Task.Delay(1300);
        var expired = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{PortDeviceExpiry}/api/state",
            cookie: $"lyriccast_device={credential}");
        Check("D4 过期设备凭证失败", expired.Status == 401, expired.Status.ToString());

        await server.StopAsync();
        await server.DisposeAsync();

        var server2 = new LyricCastServer(new FakeSource(), new LyricCastServerOptions
        {
            Port = PortDeviceExpiry,
            DataDirectory = dataDir
        }, msg => Run("[srv-dev-exp2] " + msg));
        await server2.StartAsync();
        try
        {
            var stillExpired = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{PortDeviceExpiry}/api/state",
                cookie: $"lyriccast_device={credential}");
            Check("D7 重启后过期设备仍然无效", stillExpired.Status == 401, stillExpired.Status.ToString());
        }
        finally
        {
            await server2.DisposeAsync();
        }
    }

    // ================================================================ HTTP 辅助

    private sealed record Response(int Status, string Body, List<string> SetCookies, string? Csp, string? XFrameOptions,
        string? CacheControl, string? ReferrerPolicy);

    private static async Task<Response> SendAsync(HttpMethod method, string url, string? cookie = null,
        bool admin = false, string? origin = null, string? bearer = null, string? jsonBody = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (cookie != null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        if (admin) request.Headers.TryAddWithoutValidation("X-LyricCast-Admin", "1");
        if (origin != null) request.Headers.TryAddWithoutValidation("Origin", origin);
        if (bearer != null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        if (jsonBody != null) request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        using var response = await Http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        return new Response((int)response.StatusCode, body,
            response.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies.ToList() : new List<string>(),
            Header(response, "Content-Security-Policy"),
            Header(response, "X-Frame-Options"),
            Header(response, "Cache-Control"),
            Header(response, "Referrer-Policy"));
    }

    private static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    private static Task<Response> PairAsync(int port, string code, string deviceName)
        => SendAsync(HttpMethod.Post, $"http://127.0.0.1:{port}/api/pair",
            jsonBody: JsonSerializer.Serialize(new { code, deviceName }));

    private static Task<Response> AdminPostAsync(int port, string path, string jsonBody)
        => SendAsync(HttpMethod.Post, $"http://127.0.0.1:{port}{path}", admin: true, jsonBody: jsonBody);

    private static async Task<string?> GetCodeAsync(int port, bool regenerate = false)
    {
        var response = regenerate
            ? await AdminPostAsync(port, "/api/admin/pairing/regenerate", "{}")
            : await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/api/admin/pairing", admin: true);

        if (response.Status != 200) return null;

        using var doc = JsonDocument.Parse(response.Body);
        if (!doc.RootElement.TryGetProperty("code", out var codeElement) ||
            codeElement.ValueKind != JsonValueKind.String) return null;

        return codeElement.GetString()?.Replace("-", "");
    }

    private static async Task<string?> GetDeviceIdAsync(int port, string name)
    {
        var response = await SendAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/api/admin/devices", admin: true);
        if (response.Status != 200) return null;

        using var doc = JsonDocument.Parse(response.Body);
        if (!doc.RootElement.TryGetProperty("devices", out var devices)) return null;

        foreach (var device in devices.EnumerateArray())
        {
            if (device.TryGetProperty("name", out var nameElement) &&
                nameElement.GetString() == name &&
                device.TryGetProperty("id", out var idElement))
            {
                return idElement.GetString();
            }
        }

        return null;
    }

    private static string? CookieValue(Response response, string name)
    {
        foreach (var cookie in response.SetCookies)
        {
            var first = cookie.Split(';')[0];
            var eq = first.IndexOf('=');
            if (eq <= 0) continue;
            if (first[..eq].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return first[(eq + 1)..].Trim();
            }
        }

        return null;
    }

    // ================================================================ WS 辅助

    private static async Task<(bool Ok, ClientWebSocket? Socket, string? Error)> TryConnectWsAsync(int port,
        string? cookie, string? origin = null)
    {
        var socket = new ClientWebSocket();
        if (cookie != null) socket.Options.SetRequestHeader("Cookie", cookie);
        if (origin != null) socket.Options.SetRequestHeader("Origin", origin);

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws"), cts.Token);
            return (true, socket, null);
        }
        catch (Exception ex)
        {
            socket.Dispose();
            return (false, null, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static async Task<string?> TryReceiveTextAsync(ClientWebSocket socket, int timeoutMs)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            var buffer = new byte[64 * 1024];
            var result = await socket.ReceiveAsync(buffer, cts.Token);
            return result.MessageType == WebSocketMessageType.Text ? Encoding.UTF8.GetString(buffer, 0, result.Count) : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<bool> WaitForCloseAsync(ClientWebSocket socket, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var buffer = new byte[4096];

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var cts = new CancellationTokenSource(Math.Max(200, (int)(deadline - DateTime.UtcNow).TotalMilliseconds));
                var result = await socket.ReceiveAsync(buffer, cts.Token);
                if (result.MessageType == WebSocketMessageType.Close) return true;
            }
            catch
            {
                return socket.State != WebSocketState.Open;
            }
        }

        return socket.State != WebSocketState.Open;
    }

    // ================================================================ Raw / 其他

    private static async Task<int> RawStatusAsync(int port, string requestText)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var stream = client.GetStream();
        var bytes = Encoding.ASCII.GetBytes(requestText);
        await stream.WriteAsync(bytes);

        var buffer = new byte[4096];
        var read = await stream.ReadAsync(buffer);
        var text = Encoding.ASCII.GetString(buffer, 0, read);
        var firstLine = text.Split("\r\n")[0].Split(' ');
        return firstLine.Length >= 2 && int.TryParse(firstLine[1], out var status) ? status : -1;
    }

    private static string? LanIp()
    {
        try
        {
            foreach (var address in Dns.GetHostAddresses(Dns.GetHostName()))
            {
                if (address.AddressFamily != AddressFamily.InterNetwork) continue;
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

    private static string MaskCode(string code) => code.Length <= 2 ? "**" : code[..2] + new string('*', code.Length - 2);

    private static string MaskCookies(List<string> cookies)
        => cookies.Count == 0 ? "<none>" : string.Join(" | ", cookies.Select(c => c.Split(';')[0].Split('=')[0] + "=***"));

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max] + "…";

    private static void Section(string name)
    {
        Run("");
        Run("---- " + name + " ----");
    }

    private static void Check(string name, bool ok, string? detail)
    {
        if (ok) _pass++; else _fail++;
        Run((ok ? "[PASS] " : "[FAIL] ") + name + (string.IsNullOrEmpty(detail) ? "" : " (" + detail + ")"));
    }

    private static void Fail(string name, string detail)
    {
        _fail++;
        Run("[FAIL] " + name + " " + detail);
    }

    private static void Run(string line)
    {
        Lines.Add(line);
        Console.WriteLine(line);
        Console.Out.Flush();
    }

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
                    new LyricLineDto(0, 5000, "line one", "译一", null, false, null)
                }),
                Cover: new CoverDto("probe", "image/png", png.Length));
        }

        public PlaybackSnapshot Current => _snapshot;
        public CoverPayload? GetCover() => _cover;
    }
}
