using BetterLyrics.Core.Extensions;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Models;
using BetterLyrics.Core.Models.Lyrics;
using LyricCast.Server;
using System.Collections.ObjectModel;
using System.Security.Cryptography;

namespace LyricCast.Plugin.Runtime
{
    /// <summary>
    /// 宿主对象 → LyricCast 不可变 DTO 快照的唯一转换点。
    /// HTTP / WebSocket 线程只读取 <see cref="Current"/>（不可变对象），绝不直接访问宿主对象。
    /// </summary>
    public sealed class SnapshotStore : ISnapshotSource
    {
        private readonly Action<string> _log;
        private readonly object _gate = new();

        private PlaybackSnapshot _current = PlaybackSnapshot.Initializing(Now());
        private IGsmtcService? _service;

        private LyricsData? _lyricsRef;
        private string _lyricsSongKey = "";

        private byte[]? _coverBytes;
        private string? _coverId;
        private string? _coverContentType;

        /// <summary>最近一次被采纳的宿主位置值；用于识别“重复上报同一个冻结值”。</summary>
        private double _hostPositionMs = double.NaN;

        /// <summary>切歌后已收到的位置采样数；头几条样本直接硬对齐。</summary>
        private int _samplesSinceSongChange = int.MaxValue;
        private string _positionSongKey = "";

        /// <summary>超过该幅度的位置变化视为 Seek（其余按插值漂移处理）。</summary>
        private const double SeekBandMs = 1500;

        /// <summary>诊断用：每忽略 60 次跟随机会打印一次偏差（约 1 分钟一条），便于观察播放器的量化相位。</summary>
        private int _ignoredFollows;

        /// <summary>
        /// 手动微调偏移（毫秒，正值 = 歌词提前），叠加在「播放器档案」的默认偏移之上。
        /// 每次 Rebuild 实时读取，改设置后无需重启。
        /// </summary>
        public Func<int>? PositionOffsetProvider { get; set; }

        /// <summary>是否按「播放器档案」自动套用默认偏移（Apple Music 1000 / 网易云 275 / 其它 0）。</summary>
        public Func<bool>? UseSourceProfileProvider { get; set; }

        /// <summary>最近一次识别到的播放器档案（诊断用）。</summary>
        public string LastSourceProfile { get; private set; } = "unknown";

        /// <summary>
        /// 位置跟随阈值（毫秒）。|宿主 − 本地预测| 小于它是自由运行、不跟随。
        /// 播放器的 SMTC 位置是 ~1s 的量化快照；连续跟随会把量化相位当成真实位置，
        /// 表现为歌词恒定偏晚约半个刷新周期（宿主的歌词视图同样采用「阈值内忽略」）。
        /// </summary>
        public Func<int>? PositionFollowThresholdProvider { get; set; }

        private long _version;

        public SnapshotStore(Action<string> log)
        {
            _log = log;
        }

        public PlaybackSnapshot Current => Volatile.Read(ref _current);

        public bool HasService
        {
            get { lock (_gate) return _service != null; }
        }

        public string? CoverId
        {
            get { lock (_gate) return _coverId; }
        }

        /// <summary>绑定宿主服务并立即生成第一份快照。</summary>
        public PlaybackSnapshot Attach(IGsmtcService service)
        {
            lock (_gate)
            {
                _service = service;
            }

            return Rebuild("attach");
        }

        /// <summary>根据当前宿主状态重建快照（宿主事件回调线程内调用）。</summary>
        public PlaybackSnapshot Rebuild(string reason)
        {
            lock (_gate)
            {
                var now = Now();
                var service = _service;

                if (service == null)
                {
                    _version++;
                    _current = PlaybackSnapshot.Initializing(now) with { Version = _version };
                    return _current;
                }

                var (song, songKey) = ReadSong(service);
                var lyrics = BuildLyrics(service, songKey, out var lyricsState);
                var cover = UpdateCover(service);

                var isPlaying = song != null && service.CurrentIsPlaying;
                var hostPositionMs = Math.Max(0, service.CurrentPosition.TotalMilliseconds);
                var durationMs = song?.DurationMs ?? 0;

                // 播放器档案：按当前 SMTC 会话识别，给出默认偏移（宿主对 Apple Music 也这么做）
                var profile = ReadSourceProfile(service);
                var useProfile = UseSourceProfileProvider?.Invoke() ?? true;
                var profileOffset = useProfile ? profile.PositionOffsetMs : 0;
                var manualOffset = PositionOffsetProvider?.Invoke() ?? 0;
                var offsetMs = profileOffset + manualOffset;

                // 跟随阈值必须大于「被我们主动忽略的相位」，否则偏移会被当成漂移纠回去
                var followThreshold = (PositionFollowThresholdProvider?.Invoke() ?? 400) + Math.Abs(profileOffset);

                var (positionMs, positionAtUnixMs) =
                    ResolvePosition(songKey, hostPositionMs, isPlaying, now, offsetMs, followThreshold);

                if (offsetMs != 0)
                {
                    positionMs = Math.Max(0, positionMs + offsetMs);
                }

                _version++;

                _current = new PlaybackSnapshot(
                    Ready: true,
                    Version: _version,
                    UpdatedAtUnixMs: now,
                    Playback: song == null ? PlaybackState.Idle : (isPlaying ? PlaybackState.Playing : PlaybackState.Paused),
                    IsPlaying: isPlaying,
                    PositionMs: positionMs,
                    PositionAtUnixMs: positionAtUnixMs,
                    DurationMs: durationMs,
                    Song: song,
                    Lyrics: lyrics,
                    Cover: cover);
                return _current;
            }
        }

        /// <summary>
        /// 决定本次快照的位置锚点。
        ///
        /// 宿主 <c>CurrentPosition</c> 会周期性重复上报同一个值（冻结数秒后再一次跳变）。
        /// 若每次都把锚点重置到这个原始值，插值会被反复打回冻结起点，
        /// 导致服务端广播的位置持续落后真实播放，随后又突然大跳。
        /// 因此：只有切歌、或与插值预测偏差超过 <see cref="SeekBandMs"/> 的真 Seek 才重新锚定，
        /// 其余情况沿用上一条锚点继续插值，保证服务端位置连续且不倒退。
        /// </summary>
        private (double PositionMs, long PositionAtUnixMs) ResolvePosition(string songKey, double hostPositionMs,
            bool isPlaying, long now, double offsetMs, int followThresholdMs)
        {
            var previous = _current;

            // 快照里的位置已经叠加了偏移；这里的比较与返回都在「宿主坐标系」，
            // 否则偏移量会被当成漂移而被跟随逻辑吃掉（偏移越大越明显）。
            var previousHostAligned = previous.PositionMs - offsetMs;

            // 切歌 / 首帧：先以宿主当前值为起点。
            // 注意：播放器（如网易云）在切歌瞬间往往还报 0 或上一首的旧值，
            // 所以这个起点可能是错的 —— 由下面的「宿主前进即校正」在 1 秒内修回来。
            if (!string.Equals(songKey, _positionSongKey, StringComparison.Ordinal) || !previous.Ready)
            {
                _positionSongKey = songKey;
                _hostPositionMs = hostPositionMs;
                _samplesSinceSongChange = 0;
                return (hostPositionMs, now);
            }

            // 上一条锚点继续插值时，此刻应有的位置（宿主坐标系）
            var predicted = previousHostAligned + (previous.IsPlaying ? Math.Max(0, now - previous.PositionAtUnixMs) : 0);

            // 1) 宿主重复上报同一个值（SMTC 常见的“冻结数秒”）：保持插值，避免被打回冻结值
            if (Math.Abs(hostPositionMs - _hostPositionMs) < 1.0)
            {
                var carried = (!isPlaying && !previous.IsPlaying) ? previousHostAligned : predicted;
                return (Math.Max(0, carried), now);
            }

            if (_samplesSinceSongChange < int.MaxValue) _samplesSinceSongChange++;

            // 宿主给出了新值 —— 它是权威的，必须据此校正。
            // 旧实现只在 |host - predicted| >= 1500 时才重锚，导致切歌瞬间的
            // 常数偏差（例如 470ms）被永久冻结，只有用户手动 seek 才能恢复。
            _hostPositionMs = hostPositionMs;
            var delta = hostPositionMs - predicted;


            // 2) 真 Seek（大幅跳转）：一步到位，由 BroadcastProgress 转成 playback 硬重锚
            if (Math.Abs(delta) >= SeekBandMs)
            {
                _log($"[pos] seek 重锚 host={hostPositionMs:F0} 插值={predicted:F0} 偏差={delta:F0}");
                return (hostPositionMs, now);
            }

            // 3) 切歌初期：我们的起点已知可能是错的（播放器常报 0 或旧值），
            //    此时宿主一前进就直接对齐，不必等渐进收敛。
            if (_samplesSinceSongChange < 3 && Math.Abs(delta) >= 40)
            {
                _log($"[pos] 切歌对齐 host={hostPositionMs:F0} 插值={predicted:F0} 偏差={delta:F0}");
                return (hostPositionMs, now);
            }

            // 4) 阈值内：不跟随，继续本地自由运行
            //    播放器的 SMTC 时间线是稀疏采样（实测 MediaPlayer 约 10s 一次、网易云约 1s），
            //    值本身准确但带量化相位；每条都去跟随会把相位当成真实位置。
            //    宿主的歌词视图同样采用「自由运行 + 阈值内忽略」（非 Apple Music 默认 300ms）。
            //    注意 delta 是在「宿主坐标系」里算的，所以阈值必须大于要忽略的相位（见调用方）。
            if (Math.Abs(delta) < followThresholdMs)
            {
                if (++_ignoredFollows % 60 == 0)
                {
                    _log($"[pos] 忽略跟随 host={hostPositionMs:F0} 插值={predicted:F0} 偏差={delta:F0}");
                }

                return (Math.Max(0, predicted), now);
            }

            // 5) 超出阈值：确实漂了（或漏判的中等 Seek），按比例平滑收敛
            var step = delta * 0.45;
            if (step > 150) step = 150;
            if (step < -150) step = -150;

            _log($"[pos] 纠偏 host={hostPositionMs:F0} 插值={predicted:F0} 偏差={delta:F0} 本次={step:F0}");

            return (Math.Max(0, predicted + step), now);
        }

        /// <summary>读取当前播放源档案；宿主对象读取失败时退回默认（偏移 0）。</summary>
        private SourceProfile ReadSourceProfile(IGsmtcService service)
        {
            string? provider = null;
            try
            {
                provider = service.CurrentMediaSourceProviderInfo?.Provider;
            }
            catch
            {
                // 宿主属性在会话切换瞬间可能抛异常，忽略即可
            }

            var profile = SourceProfiles.For(provider);
            if (!string.Equals(profile.Name, LastSourceProfile, StringComparison.Ordinal))
            {
                LastSourceProfile = profile.Name;
                _log($"[pos] 播放器档案 {profile.Name} offset={profile.PositionOffsetMs}ms");
            }

            return profile;
        }

        public CoverPayload? GetCover()
        {
            lock (_gate)
            {
                if (_coverBytes == null || _coverId == null || _coverContentType == null) return null;
                return new CoverPayload(_coverBytes, _coverContentType, _coverId);
            }
        }

        // ---------------------------------------------------------------- 宿主读取

        private static (SongDto? Song, string SongKey) ReadSong(IGsmtcService service)
        {
            SongInfo song;
            try
            {
                song = service.CurrentSongInfo;
            }
            catch
            {
                return (null, "");
            }

            if (song == null || ReferenceEquals(song, SongInfoExtensions.Placeholder) || string.IsNullOrWhiteSpace(song.Title))
            {
                return (null, "");
            }

            var dto = new SongDto(
                Title: song.Title ?? "",
                Artist: song.Artist ?? "",
                Album: song.Album ?? "",
                DurationMs: song.DurationMs);

            // StartedAt 用于区分“同一首歌重新开始播放”
            var key = $"{dto.Title}\u001F{dto.Artist}\u001F{song.StartedAt}";
            return (dto, key);
        }

        private LyricsDto BuildLyrics(IGsmtcService service, string songKey, out LyricState state)
        {
            LyricsData? data;
            try
            {
                data = service.CurrentLyricsData;
            }
            catch
            {
                data = null;
            }

            if (!ReferenceEquals(data, _lyricsRef))
            {
                _lyricsRef = data;
                _lyricsSongKey = songKey;
            }

            var matches = !string.IsNullOrEmpty(songKey) && _lyricsSongKey == songKey;

            if (data == null)
            {
                state = songKey.Length == 0 ? LyricState.None : LyricState.Loading;
                return new LyricsDto(state, NullIfEmpty(_lyricsSongKey), matches, Array.Empty<LyricLineDto>());
            }

            if (ReferenceEquals(data, LyricsDataExtensions.NotFoundPlaceholder))
            {
                state = LyricState.NotFound;
                return new LyricsDto(state, NullIfEmpty(_lyricsSongKey), matches, Array.Empty<LyricLineDto>());
            }

            if (IsLoadingPlaceholder(data))
            {
                state = LyricState.Loading;
                return new LyricsDto(state, NullIfEmpty(_lyricsSongKey), matches, Array.Empty<LyricLineDto>());
            }

            var lines = new List<LyricLineDto>(data.LyricsLines.Count);
            foreach (var line in data.LyricsLines)
            {
                var hasWordByWord = line.IsPrimaryHasRealSyllableInfo && line.PrimarySyllables.Count > 0;

                IReadOnlyList<SyllableDto>? syllables = null;
                if (hasWordByWord)
                {
                    var inputs = new List<SyllableInput>(line.PrimarySyllables.Count);
                    foreach (var syllable in line.PrimarySyllables)
                    {
                        inputs.Add(new SyllableInput(syllable.StartMs, syllable.EndMs, syllable.Text ?? ""));
                    }

                    syllables = SyllableMapping.Map(inputs, line.EndMs);
                }

                lines.Add(new LyricLineDto(
                    StartMs: line.StartMs,
                    EndMs: line.EndMs,
                    Primary: line.PrimaryText ?? "",
                    Secondary: NullIfEmpty(line.SecondaryText),
                    Tertiary: NullIfEmpty(line.TertiaryText),
                    HasWordByWord: hasWordByWord,
                    PrimarySyllables: syllables));
            }

            state = lines.Count == 0 ? LyricState.NotFound : LyricState.Ready;
            return new LyricsDto(state, NullIfEmpty(_lyricsSongKey), matches,
                new ReadOnlyCollection<LyricLineDto>(lines));
        }

        /// <summary>
        /// 宿主没有公开“加载中”标记：加载占位符是 1 行、0~30s、无 Provider 的对象
        /// （见 LyricsDataExtensions.GetLoadingPlaceholder）。这是启发式判断，已在文档中标注。
        /// </summary>
        private static bool IsLoadingPlaceholder(LyricsData data)
        {
            if (data.LyricsLines.Count != 1) return false;
            if (data.Provider != null) return false;

            var line = data.LyricsLines[0];
            return line.StartMs == 0 && line.EndMs == 30_000;
        }

        private CoverDto UpdateCover(IGsmtcService service)
        {
            byte[]? bytes;
            try
            {
                bytes = service.AlbumArtBytes;
            }
            catch
            {
                bytes = null;
            }

            if (bytes == null || bytes.Length == 0)
            {
                _coverBytes = null;
                _coverId = null;
                _coverContentType = null;
                return CoverDto.Empty;
            }

            if (!ReferenceEquals(bytes, _coverBytes))
            {
                // 冻结一份副本：保证对外暴露的 byte[] 永不被后续宿主替换/复用影响
                _coverBytes = (byte[])bytes.Clone();
                _coverId = Convert.ToHexString(SHA256.HashData(_coverBytes))[..16].ToLowerInvariant();
                _coverContentType = DetectContentType(_coverBytes);
            }

            return new CoverDto(_coverId, _coverContentType, _coverBytes.Length);
        }

        private static string DetectContentType(byte[] bytes)
        {
            if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return "image/jpeg";
            if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return "image/png";
            if (bytes.Length >= 6 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46) return "image/gif";
            if (bytes.Length >= 12 &&
                bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
                bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
            {
                return "image/webp";
            }

            return "application/octet-stream";
        }

        private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

        private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }
}
