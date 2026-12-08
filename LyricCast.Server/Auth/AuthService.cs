using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace LyricCast.Server
{
    public enum AuthKind
    {
        None,
        Device,
        Legacy
    }

    public readonly record struct AuthIdentity(AuthKind Kind, string? DeviceId, string? DeviceName)
    {
        public static readonly AuthIdentity Anonymous = new(AuthKind.None, null, null);
    }

    /// <summary>
    /// 统一认证入口：设备凭证（Cookie）与旧 AccessToken（兼容）只在这里解析，
    /// HTTP 与 WebSocket 共用同一套规则；管理接口另做回环 + 自定义头的严格校验。
    /// </summary>
    internal sealed class AuthService
    {
        public const string DeviceCookieName = "lyriccast_device";
        public const string LegacyCookieName = "lyriccast_token";
        public const string AdminHeaderName = "X-LyricCast-Admin";

        private readonly LyricCastServerOptions _options;
        private readonly DeviceStore _devices;
        private readonly object _adminGate = new();
        private readonly Dictionary<string, AdminWindow> _adminWindows = new(StringComparer.Ordinal);

        public AuthService(LyricCastServerOptions options, DeviceStore devices)
        {
            _options = options;
            _devices = devices;
        }

        public bool HasLegacyToken => !string.IsNullOrEmpty(_options.AccessToken);

        /// <summary>设备 Cookie 优先；失败后回退旧 AccessToken（Cookie / Bearer）；不接受 URL 查询参数。</summary>
        public bool TryAuthenticate(HttpRequestHead head, out AuthIdentity identity)
        {
            identity = AuthIdentity.Anonymous;

            var deviceCredential = GetCookie(head.Header("Cookie"), DeviceCookieName);
            if (!string.IsNullOrEmpty(deviceCredential))
            {
                if (_devices.Validate(deviceCredential, out var record) == DeviceValidationStatus.Valid && record != null)
                {
                    identity = new AuthIdentity(AuthKind.Device, record.Id, record.Name);
                    return true;
                }

                // 携带了设备 Cookie 但无效：不再回退旧令牌，避免造成“设备已撤销却仍能访问”的错觉。
                return false;
            }

            if (HasLegacyToken)
            {
                var legacy = GetCookie(head.Header("Cookie"), LegacyCookieName) ?? GetBearer(head.Header("Authorization"));
                if (!string.IsNullOrEmpty(legacy) && FixedTimeEquals(legacy, _options.AccessToken))
                {
                    identity = new AuthIdentity(AuthKind.Legacy, null, null);
                    return true;
                }
            }

            return false;
        }

        /// <summary>管理接口：仅回环 + 自定义请求头 + 每分钟限速。回环不等于“只有当前用户”。</summary>
        public bool IsAdmin(HttpRequestHead head, IPAddress? remoteAddress, out int retryAfterSeconds)
        {
            retryAfterSeconds = 0;

            if (remoteAddress == null || !IPAddress.IsLoopback(remoteAddress)) return false;

            var marker = head.Header(AdminHeaderName);
            if (!string.Equals(marker, "1", StringComparison.Ordinal)) return false;

            return CheckAdminRateLimit(remoteAddress.ToString(), out retryAfterSeconds);
        }

        public static bool IsLoopbackRequest(IPAddress? remoteAddress)
            => remoteAddress != null && IPAddress.IsLoopback(remoteAddress);

        public string BuildDeviceCookie(string credential)
        {
            var maxAge = (int)Math.Max(60, _options.DeviceCredentialLifetime.TotalSeconds);
            return $"{DeviceCookieName}={credential}; HttpOnly; SameSite=Lax; Path=/; Max-Age={maxAge}";
        }

        public string BuildLegacyCookie(string token)
        {
            return $"{LegacyCookieName}={token}; HttpOnly; SameSite=Lax; Path=/; Max-Age=31536000";
        }

        // ---------------------------------------------------------------- cookies / headers

        public static string? GetCookie(string? cookieHeader, string name)
        {
            if (string.IsNullOrEmpty(cookieHeader)) return null;

            foreach (var part in cookieHeader.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0) continue;

                if (part.AsSpan(0, eq).Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return part[(eq + 1)..].Trim();
                }
            }

            return null;
        }

        private static string? GetBearer(string? authorization)
        {
            if (string.IsNullOrEmpty(authorization)) return null;
            if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
            return authorization["Bearer ".Length..].Trim();
        }

        private bool CheckAdminRateLimit(string key, out int retryAfterSeconds)
        {
            retryAfterSeconds = 0;
            var now = DateTime.UtcNow;

            lock (_adminGate)
            {
                if (!_adminWindows.TryGetValue(key, out var window) || now - window.StartUtc >= TimeSpan.FromMinutes(1))
                {
                    _adminWindows[key] = new AdminWindow { StartUtc = now, Count = 1 };
                    return true;
                }

                window.Count++;
                if (window.Count <= Math.Max(10, _options.AdminRateLimitPerMinute)) return true;

                retryAfterSeconds = (int)Math.Ceiling((window.StartUtc.AddMinutes(1) - now).TotalSeconds);
                if (retryAfterSeconds < 1) retryAfterSeconds = 1;
                return false;
            }
        }

        private static bool FixedTimeEquals(string? a, string? b)
        {
            if (a == null || b == null) return false;

            var bytesA = Encoding.UTF8.GetBytes(a);
            var bytesB = Encoding.UTF8.GetBytes(b);
            return bytesA.Length == bytesB.Length && CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
        }

        private sealed class AdminWindow
        {
            public DateTime StartUtc { get; set; }
            public int Count { get; set; }
        }
    }
}
