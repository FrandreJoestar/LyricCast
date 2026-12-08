using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace LyricCast.Server
{
    internal sealed class HttpRequestHead
    {
        public string Method { get; init; } = "";
        public string Target { get; init; } = "";
        public string Path { get; init; } = "";
        public Dictionary<string, string> Query { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>读取头部时顺带读到的、属于请求体开头的字节（同一 TCP 段到达时）。</summary>
        public byte[] Leftover { get; init; } = Array.Empty<byte>();

        public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
    }

    internal static class HttpProtocol
    {
        public const int MaxHeadBytes = 16 * 1024;
        public const int MaxRequestLineBytes = 2 * 1024;
        public const int MaxBodyBytes = 1024;
        private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

        /// <summary>读取并解析请求头；超过上限、格式错误或路径非法返回 null。</summary>
        public static async Task<HttpRequestHead?> ReadHeadAsync(Stream stream, CancellationToken token)
        {
            var buffer = new byte[MaxHeadBytes];
            var total = 0;
            var endIndex = -1;

            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), token).ConfigureAwait(false);
                if (read <= 0) return null;

                total += read;

                var span = buffer.AsSpan(0, total);
                var idx = span.IndexOf("\r\n\r\n"u8);
                if (idx >= 0)
                {
                    endIndex = idx;
                    break;
                }
            }

            if (endIndex < 0) return null;

            var headText = Encoding.UTF8.GetString(buffer, 0, endIndex);
            var lines = headText.Split("\r\n", StringSplitOptions.None);
            if (lines.Length == 0) return null;

            // 请求行长度限制（防超长请求行）
            if (lines[0].Length > MaxRequestLineBytes) return null;

            var requestLine = lines[0].Split(' ');
            if (requestLine.Length != 3) return null;

            var method = requestLine[0];
            if (method.Length == 0 || method.Length > 16) return null;

            var target = requestLine[1];
            if (!target.StartsWith('/')) return null;

            var queryIndex = target.IndexOf('?');
            var path = queryIndex >= 0 ? target[..queryIndex] : target;
            var query = queryIndex >= 0 ? target[(queryIndex + 1)..] : "";

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 1; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.Length == 0) continue;

                var colon = line.IndexOf(':');
                if (colon <= 0) return null; // 非法头

                var name = line[..colon].Trim();
                if (name.Length == 0) return null;

                var value = line[(colon + 1)..].Trim();

                // 同名头重复：仅允许 Cookie（其它一律拒绝，避免 Content-Length 冲突等走私风险）
                if (headers.ContainsKey(name) && !name.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                headers[name] = value;
            }

            string decodedPath;
            try
            {
                decodedPath = Uri.UnescapeDataString(path);
            }
            catch
            {
                return null;
            }

            if (!IsSafePath(decodedPath)) return null;

            // 头部之后可能已经读到了请求体开头，必须保留给 ReadBodyAsync
            var leftoverStart = endIndex + 4;
            var leftover = leftoverStart < total
                ? buffer[leftoverStart..total]
                : Array.Empty<byte>();

            var head = new HttpRequestHead
            {
                Method = method.ToUpperInvariant(),
                Target = target,
                Path = decodedPath,
                Leftover = leftover
            };

            foreach (var pair in headers) head.Headers[pair.Key] = pair.Value;

            if (query.Length > 0)
            {
                foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    if (eq < 0) head.Query[Uri.UnescapeDataString(pair)] = "";
                    else head.Query[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
                }
            }

            return head;
        }

        /// <summary>路径安全校验：禁止路径穿越、反斜杠、空字节、重复斜杠。</summary>
        public static bool IsSafePath(string path)
        {
            if (string.IsNullOrEmpty(path) || path[0] != '/') return false;
            if (path.Length > 512) return false;
            if (path.Contains("..", StringComparison.Ordinal)) return false;
            if (path.Contains('\\') || path.Contains('\0')) return false;
            if (path.Contains("//", StringComparison.Ordinal)) return false;
            return true;
        }

        /// <summary>读取指定长度的请求体（仅配对接口使用）。prefix 是头部读取时已顺带读到的字节。</summary>
        public static async Task<byte[]?> ReadBodyAsync(Stream stream, int length, ReadOnlyMemory<byte> prefix,
            CancellationToken token)
        {
            if (length <= 0) return Array.Empty<byte>();
            if (length > MaxBodyBytes) return null;

            var body = new byte[length];
            var offset = Math.Min(length, prefix.Length);
            if (offset > 0) prefix.Span[..offset].CopyTo(body);

            while (offset < length)
            {
                var read = await stream.ReadAsync(body.AsMemory(offset, length - offset), token).ConfigureAwait(false);
                if (read <= 0) return null;
                offset += read;
            }

            return body;
        }

        public static async Task WriteAsync(
            Stream stream,
            int statusCode,
            string reason,
            string contentType,
            ReadOnlyMemory<byte> body,
            IEnumerable<KeyValuePair<string, string>>? extraHeaders,
            CancellationToken token)
        {
            var builder = new StringBuilder();
            builder.Append("HTTP/1.1 ").Append(statusCode).Append(' ').Append(reason).Append("\r\n");
            builder.Append("Content-Type: ").Append(contentType).Append("\r\n");
            builder.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            builder.Append("Connection: close\r\n");

            var hasCacheControl = extraHeaders != null &&
                                  extraHeaders.Any(h => h.Key.Equals("Cache-Control", StringComparison.OrdinalIgnoreCase));
            if (!hasCacheControl) builder.Append("Cache-Control: no-store\r\n");

            if (extraHeaders != null)
            {
                foreach (var header in extraHeaders)
                {
                    builder.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
                }
            }

            builder.Append("\r\n");

            var headBytes = Encoding.ASCII.GetBytes(builder.ToString());
            await stream.WriteAsync(headBytes, token).ConfigureAwait(false);
            if (body.Length > 0) await stream.WriteAsync(body, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }

        public static Task WriteTextAsync(Stream stream, int statusCode, string reason, string contentType, string body,
            IEnumerable<KeyValuePair<string, string>>? extraHeaders, CancellationToken token)
            => WriteAsync(stream, statusCode, reason, contentType, Encoding.UTF8.GetBytes(body), extraHeaders, token);

        public static Task WriteJsonAsync(Stream stream, int statusCode, string json,
            IEnumerable<KeyValuePair<string, string>>? extraHeaders, CancellationToken token)
            => WriteTextAsync(stream, statusCode, ReasonPhrase(statusCode), "application/json; charset=utf-8", json,
                extraHeaders, token);

        public static string ReasonPhrase(int statusCode) => statusCode switch
        {
            200 => "OK",
            204 => "No Content",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            409 => "Conflict",
            413 => "Payload Too Large",
            416 => "Range Not Satisfiable",
            429 => "Too Many Requests",
            500 => "Internal Server Error",
            503 => "Service Unavailable",
            _ => "OK"
        };

        /// <summary>WebSocket 握手 Accept 计算。</summary>
        public static string ComputeWebSocketAccept(string secWebSocketKey)
        {
            var combined = secWebSocketKey + WebSocketGuid;
            var hash = SHA1.HashData(Encoding.ASCII.GetBytes(combined));
            return Convert.ToBase64String(hash);
        }

        public static async Task WriteWebSocketUpgradeAsync(Stream stream, string accept, string? protocol,
            CancellationToken token)
        {
            var builder = new StringBuilder();
            builder.Append("HTTP/1.1 101 Switching Protocols\r\n");
            builder.Append("Upgrade: websocket\r\n");
            builder.Append("Connection: Upgrade\r\n");
            builder.Append("Sec-WebSocket-Accept: ").Append(accept).Append("\r\n");
            if (!string.IsNullOrEmpty(protocol)) builder.Append("Sec-WebSocket-Protocol: ").Append(protocol).Append("\r\n");
            builder.Append("\r\n");

            await stream.WriteAsync(Encoding.ASCII.GetBytes(builder.ToString()), token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }

        /// <summary>常量时间字符串比较（避免令牌时序侧信道）。</summary>
        public static bool FixedTimeEquals(string? a, string? b)
        {
            if (a == null || b == null) return false;

            var bytesA = Encoding.UTF8.GetBytes(a);
            var bytesB = Encoding.UTF8.GetBytes(b);
            return bytesA.Length == bytesB.Length && CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
        }

        /// <summary>只允许私网 / 回环地址访问（“默认只提供局域网服务”的实现手段之一）。</summary>
        public static bool IsPrivateOrLoopback(IPAddress address)
        {
            if (IPAddress.IsLoopback(address)) return true;

            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                var b = address.GetAddressBytes();
                if (b[0] == 10) return true;
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
                if (b[0] == 192 && b[1] == 168) return true;
                if (b[0] == 169 && b[1] == 254) return true;
                return false;
            }

            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal) return true;
                var b = address.GetAddressBytes();
                if ((b[0] & 0xFE) == 0xFC) return true; // fc00::/7
                return false;
            }

            return false;
        }
    }
}
