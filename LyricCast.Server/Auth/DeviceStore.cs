using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LyricCast.Server
{
    public sealed class DeviceRecord
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("credentialHash")] public string CredentialHash { get; set; } = "";
        [JsonPropertyName("createdAtUnixMs")] public long CreatedAtUnixMs { get; set; }
        [JsonPropertyName("lastSeenAtUnixMs")] public long LastSeenAtUnixMs { get; set; }
        [JsonPropertyName("expiresAtUnixMs")] public long ExpiresAtUnixMs { get; set; }
    }

    public enum DeviceValidationStatus
    {
        Valid,
        Invalid,
        Expired
    }

    public readonly record struct DeviceAddResult(DeviceRecord? Record, string? Credential, int StatusCode, string? Error);

    /// <summary>
    /// 设备授权存储：磁盘上只保存 SHA-256 摘要，不保存凭证明文。
    /// 写入采用临时文件 + 原子替换；文件损坏时保留原文件并改用空列表启动。
    /// </summary>
    public sealed class DeviceStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
        {
            WriteIndented = true
        };

        private readonly object _gate = new();
        private readonly string _path;
        private readonly string _directory;
        private readonly Action<string> _log;
        private readonly TimeSpan _credentialLifetime;
        private readonly int _maxDevices;

        private List<DeviceRecord>? _devices;
        private DateTime _lastPersistedUtc = DateTime.MinValue;

        public DeviceStore(string path, TimeSpan credentialLifetime, int maxDevices, Action<string> log)
        {
            _path = path;
            _directory = Path.GetDirectoryName(path) ?? ".";
            _credentialLifetime = credentialLifetime;
            _maxDevices = Math.Clamp(maxDevices, 1, 128);
            _log = log;
        }

        public string FilePath => _path;

        public int Count
        {
            get
            {
                lock (_gate) return Load().Count;
            }
        }

        /// <summary>创建新设备；凭证明文只在此返回值中出现一次。</summary>
        public DeviceAddResult Add(string name)
        {
            var credentialBytes = RandomNumberGenerator.GetBytes(32);
            var credential = Base64UrlEncode(credentialBytes);
            var hash = SHA256.HashData(credentialBytes);
            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var record = new DeviceRecord
            {
                Id = id,
                Name = name,
                CredentialHash = Convert.ToBase64String(hash),
                CreatedAtUnixMs = now,
                LastSeenAtUnixMs = now,
                ExpiresAtUnixMs = now + (long)_credentialLifetime.TotalMilliseconds
            };

            lock (_gate)
            {
                var devices = Load();
                if (devices.Count >= _maxDevices)
                {
                    return new DeviceAddResult(null, null, 409, "too_many_devices");
                }

                devices.Add(record);
                if (!SaveLocked())
                {
                    devices.Remove(record);
                    return new DeviceAddResult(null, null, 500, "store_write_failed");
                }
            }

            return new DeviceAddResult(record, credential, 200, null);
        }

        public DeviceValidationStatus Validate(string? credential, out DeviceRecord? record)
        {
            record = null;

            if (string.IsNullOrEmpty(credential) || credential.Length != 43 || !IsBase64Url(credential))
            {
                return DeviceValidationStatus.Invalid;
            }

            var hash = SHA256.HashData(Base64UrlDecode(credential));
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            lock (_gate)
            {
                var devices = Load();

                foreach (var candidate in devices)
                {
                    if (!TryDecodeHash(candidate.CredentialHash, out var storedHash)) continue;
                    if (!CryptographicOperations.FixedTimeEquals(hash, storedHash)) continue;

                    if (candidate.ExpiresAtUnixMs <= now)
                    {
                        return DeviceValidationStatus.Expired;
                    }

                    candidate.LastSeenAtUnixMs = now;
                    record = candidate;
                    PersistLastSeenLocked();
                    return DeviceValidationStatus.Valid;
                }
            }

            return DeviceValidationStatus.Invalid;
        }

        public bool Revoke(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId)) return false;

            lock (_gate)
            {
                var devices = Load();
                var removed = devices.RemoveAll(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
                if (removed == 0) return false;

                SaveLocked();
                return true;
            }
        }

        public IReadOnlyList<DeviceRecord> List()
        {
            lock (_gate)
            {
                return Load().Select(Clone).ToList();
            }
        }

        /// <summary>删除已经过期的记录（管理页刷新时调用；不会删除仍然有效的设备）。</summary>
        public int RemoveExpired()
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            lock (_gate)
            {
                var devices = Load();
                var removed = devices.RemoveAll(d => d.ExpiresAtUnixMs <= now);
                if (removed > 0) SaveLocked();
                return removed;
            }
        }

        // ---------------------------------------------------------------- 持久化

        private List<DeviceRecord> Load()
        {
            if (_devices != null) return _devices;

            try
            {
                Directory.CreateDirectory(_directory);
            }
            catch (Exception ex)
            {
                _log($"[devices] 创建设备目录失败: {ex.GetType().Name}: {ex.Message}");
            }

            if (!File.Exists(_path))
            {
                _devices = new List<DeviceRecord>();
                return _devices;
            }

            try
            {
                var json = File.ReadAllText(_path, Encoding.UTF8);
                var list = JsonSerializer.Deserialize<List<DeviceRecord>>(json, JsonOptions) ?? new List<DeviceRecord>();
                list.RemoveAll(d => !IsValidRecord(d));
                _devices = list;
                _log($"[devices] 已加载 {list.Count} 台设备");
            }
            catch (Exception ex)
            {
                // 不覆盖损坏文件：改名保留，然后用空列表启动。
                var backup = Path.Combine(_directory, $"devices.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}.json");
                try
                {
                    File.Move(_path, backup);
                    _log($"[devices] 设备文件损坏，已保留为 {Path.GetFileName(backup)}: {ex.GetType().Name}");
                }
                catch (Exception moveEx)
                {
                    _log($"[devices] 设备文件损坏且无法改名（将不写入原文件）: {moveEx.GetType().Name}");
                }

                _devices = new List<DeviceRecord>();
            }

            return _devices;
        }

        private bool SaveLocked()
        {
            try
            {
                Directory.CreateDirectory(_directory);

                var json = JsonSerializer.Serialize(_devices ?? new List<DeviceRecord>(), JsonOptions);
                var temp = _path + ".tmp";
                File.WriteAllText(temp, json, Encoding.UTF8);

                if (File.Exists(_path))
                {
                    File.Replace(temp, _path, null);
                }
                else
                {
                    File.Move(temp, _path);
                }

                _lastPersistedUtc = DateTime.UtcNow;
                return true;
            }
            catch (Exception ex)
            {
                _log($"[devices] 保存设备失败: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        private void PersistLastSeenLocked()
        {
            // 避免每个请求都写盘：最多每分钟持久化一次 LastSeenAt。
            if (DateTime.UtcNow - _lastPersistedUtc < TimeSpan.FromMinutes(1)) return;
            SaveLocked();
        }

        private static bool IsValidRecord(DeviceRecord record)
        {
            if (string.IsNullOrEmpty(record.Id) || record.Id.Length != 16) return false;
            if (!record.Id.All(c => Uri.IsHexDigit(c))) return false;
            if (string.IsNullOrEmpty(record.Name)) return false;
            if (!TryDecodeHash(record.CredentialHash, out _)) return false;
            if (record.ExpiresAtUnixMs <= 0) return false;
            return true;
        }

        private static bool TryDecodeHash(string? value, out byte[] hash)
        {
            hash = Array.Empty<byte>();
            if (string.IsNullOrEmpty(value)) return false;

            try
            {
                var bytes = Convert.FromBase64String(value);
                if (bytes.Length != 32) return false;
                hash = bytes;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static DeviceRecord Clone(DeviceRecord source) => new()
        {
            Id = source.Id,
            Name = source.Name,
            CredentialHash = source.CredentialHash,
            CreatedAtUnixMs = source.CreatedAtUnixMs,
            LastSeenAtUnixMs = source.LastSeenAtUnixMs,
            ExpiresAtUnixMs = source.ExpiresAtUnixMs
        };

        private static bool IsBase64Url(string value)
        {
            foreach (var c in value)
            {
                if (char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_') continue;
                return false;
            }

            return true;
        }

        private static string Base64UrlEncode(byte[] bytes)
            => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static byte[] Base64UrlDecode(string value)
        {
            var text = value.Replace('-', '+').Replace('_', '/');
            switch (text.Length % 4)
            {
                case 2: text += "=="; break;
                case 3: text += "="; break;
            }

            return Convert.FromBase64String(text);
        }
    }
}
