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
                var positionMs = Math.Max(0, service.CurrentPosition.TotalMilliseconds);
                var durationMs = song?.DurationMs ?? 0;

                _version++;

                _current = new PlaybackSnapshot(
                    Ready: true,
                    Version: _version,
                    UpdatedAtUnixMs: now,
                    Playback: song == null ? PlaybackState.Idle : (isPlaying ? PlaybackState.Playing : PlaybackState.Paused),
                    IsPlaying: isPlaying,
                    PositionMs: positionMs,
                    PositionAtUnixMs: now,
                    DurationMs: durationMs,
                    Song: song,
                    Lyrics: lyrics,
                    Cover: cover);
                return _current;
            }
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
