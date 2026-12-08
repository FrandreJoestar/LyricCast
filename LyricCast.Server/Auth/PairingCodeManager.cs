using System.Security.Cryptography;

namespace LyricCast.Server
{
    public enum PairingCodeState
    {
        NotGenerated,
        Active,
        Consumed,
        Expired,
        Revoked
    }

    public enum PairingConsumeStatus
    {
        Success,
        Invalid,
        RateLimited,
        Paused
    }

    public readonly record struct PairingConsumeResult(PairingConsumeStatus Status, int RetryAfterSeconds);

    public sealed record PairingStatus(PairingCodeState State, string? Code, DateTime ExpiresAtUtc, long RemainingMs);

    /// <summary>
    /// 一次性配对码：8 位、180 秒、单次使用、按 IP 限速。全部状态只在内存中，
    /// 不写文件、不写日志、不通过普通 API 暴露（只有本机管理接口能读到明文）。
    /// </summary>
    public sealed class PairingCodeManager
    {
        // 32 个无歧义字符：数字从 2 开始（排除 0/1），字母排除 I/O。
        private const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
        private const int CodeLength = 8;

        private readonly object _gate = new();
        private readonly TimeSpan _lifetime;
        private readonly int _maxAttemptsPerMinutePerIp;
        private readonly int _maxFailuresPerMinuteGlobal;
        private readonly TimeSpan _globalPauseDuration;

        private readonly Dictionary<string, IpState> _ipStates = new(StringComparer.Ordinal);
        private readonly Queue<DateTime> _globalFailures = new();

        private string? _code;
        private DateTime _expiresUtc = DateTime.MinValue;
        private PairingCodeState _state = PairingCodeState.NotGenerated;
        private DateTime _pauseUntilUtc = DateTime.MinValue;

        public PairingCodeManager(
            TimeSpan lifetime,
            int maxAttemptsPerMinutePerIp = 10,
            int maxFailuresPerMinuteGlobal = 30,
            TimeSpan? globalPauseDuration = null)
        {
            _lifetime = lifetime <= TimeSpan.Zero ? TimeSpan.FromSeconds(180) : lifetime;
            _maxAttemptsPerMinutePerIp = Math.Clamp(maxAttemptsPerMinutePerIp, 3, 100);
            _maxFailuresPerMinuteGlobal = Math.Clamp(maxFailuresPerMinuteGlobal, 1, 1000);
            _globalPauseDuration = globalPauseDuration ?? TimeSpan.FromSeconds(60);
        }

        /// <summary>生成新码；旧码立即失效。</summary>
        public PairingStatus Regenerate()
        {
            lock (_gate)
            {
                _code = GenerateCode();
                _expiresUtc = DateTime.UtcNow.Add(_lifetime);
                _state = PairingCodeState.Active;
                _ipStates.Clear();
                _globalFailures.Clear();
                _pauseUntilUtc = DateTime.MinValue;

                return Snapshot();
            }
        }

        /// <summary>停止服务时清空（包括失败计数与暂停状态）。</summary>
        public void Clear()
        {
            lock (_gate)
            {
                _code = null;
                _expiresUtc = DateTime.MinValue;
                _state = PairingCodeState.NotGenerated;
                _ipStates.Clear();
                _globalFailures.Clear();
                _pauseUntilUtc = DateTime.MinValue;
            }
        }

        /// <summary>本机管理页读取的状态（只在 Active 时返回明文码）。</summary>
        public PairingStatus GetStatus()
        {
            lock (_gate)
            {
                EvaluateExpiry(DateTime.UtcNow);
                return Snapshot();
            }
        }

        /// <summary>原子操作：校验成功时立即把码置为 Consumed，两个并发请求只有一个成功。</summary>
        public PairingConsumeResult TryConsume(string? code, string clientKey)
        {
            var now = DateTime.UtcNow;

            lock (_gate)
            {
                EvaluateExpiry(now);

                if (_pauseUntilUtc > now)
                {
                    return new PairingConsumeResult(PairingConsumeStatus.Paused, SecondsUntil(_pauseUntilUtc, now));
                }

                if (_state != PairingCodeState.Active)
                {
                    return new PairingConsumeResult(PairingConsumeStatus.Invalid, 0);
                }

                var ip = GetIpState(clientKey);
                PruneIpFailures(ip, now);

                if (ip.BlockedUntilUtc > now)
                {
                    return new PairingConsumeResult(PairingConsumeStatus.RateLimited, SecondsUntil(ip.BlockedUntilUtc, now));
                }

                if (string.IsNullOrEmpty(code) || !FixedTimeEquals(code, _code))
                {
                    RecordFailure(ip, now);
                    return ip.BlockedUntilUtc > now
                        ? new PairingConsumeResult(PairingConsumeStatus.RateLimited, SecondsUntil(ip.BlockedUntilUtc, now))
                        : new PairingConsumeResult(PairingConsumeStatus.Invalid, 0);
                }

                // 成功：一次性消费
                _state = PairingCodeState.Consumed;
                _code = null;
                _expiresUtc = DateTime.MinValue;
                _ipStates.Remove(clientKey);
                _globalFailures.Clear();

                return new PairingConsumeResult(PairingConsumeStatus.Success, 0);
            }
        }

        // ---------------------------------------------------------------- 内部

        private void EvaluateExpiry(DateTime now)
        {
            if (_state == PairingCodeState.Active && now >= _expiresUtc)
            {
                _state = PairingCodeState.Expired;
                _code = null;
            }
        }

        private PairingStatus Snapshot()
        {
            var now = DateTime.UtcNow;
            var remaining = _state == PairingCodeState.Active && _expiresUtc > now
                ? (long)(_expiresUtc - now).TotalMilliseconds
                : 0;

            return new PairingStatus(_state, _state == PairingCodeState.Active ? _code : null, _expiresUtc, remaining);
        }

        private IpState GetIpState(string key)
        {
            if (!_ipStates.TryGetValue(key, out var state))
            {
                state = new IpState();
                _ipStates[key] = state;
            }

            return state;
        }

        private void PruneIpFailures(IpState state, DateTime now)
        {
            var threshold = now.AddMinutes(-1);
            state.Failures.RemoveAll(t => t < threshold);
        }

        private void RecordFailure(IpState ip, DateTime now)
        {
            ip.Failures.Add(now);
            ip.ConsecutiveFailures++;

            // 连续失败逐步延迟（200ms → 2s），避免高频试探；达到每分钟上限后短暂封禁。
            if (ip.ConsecutiveFailures >= 3)
            {
                var delayMs = Math.Min(200 * (1 << Math.Min(ip.ConsecutiveFailures - 3, 4)), 2000);
                ip.BlockedUntilUtc = now.AddMilliseconds(delayMs);
            }

            if (ip.Failures.Count >= _maxAttemptsPerMinutePerIp)
            {
                ip.BlockedUntilUtc = now.AddSeconds(60);
            }

            _globalFailures.Enqueue(now);
            var globalThreshold = now.AddMinutes(-1);
            while (_globalFailures.Count > 0 && _globalFailures.Peek() < globalThreshold)
            {
                _globalFailures.Dequeue();
            }

            if (_globalFailures.Count >= _maxFailuresPerMinuteGlobal)
            {
                // 全局只做短暂暂停，不废弃当前配对码；暂停结束后同一个码仍可继续使用。
                _pauseUntilUtc = now.Add(_globalPauseDuration);
                _globalFailures.Clear();
            }
        }

        private static int SecondsUntil(DateTime until, DateTime now)
        {
            var seconds = (int)Math.Ceiling((until - now).TotalSeconds);
            return Math.Clamp(seconds, 1, 3600);
        }

        private static string GenerateCode()
        {
            Span<char> chars = stackalloc char[CodeLength];
            for (var i = 0; i < CodeLength; i++)
            {
                // RandomNumberGenerator.GetInt32 内部使用拒绝采样，无模数偏差。
                chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
            }

            return new string(chars);
        }

        private static bool FixedTimeEquals(string? a, string? b)
        {
            if (a == null || b == null) return false;

            var bytesA = System.Text.Encoding.UTF8.GetBytes(a);
            var bytesB = System.Text.Encoding.UTF8.GetBytes(b);
            return bytesA.Length == bytesB.Length && CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
        }

        private sealed class IpState
        {
            public List<DateTime> Failures { get; } = new();
            public int ConsecutiveFailures { get; set; }
            public DateTime BlockedUntilUtc { get; set; } = DateTime.MinValue;
        }
    }
}
