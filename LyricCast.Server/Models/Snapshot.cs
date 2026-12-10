namespace LyricCast.Server
{
    /// <summary>播放状态（与宿主无关的 LyricCast 自有枚举）。</summary>
    public enum PlaybackState
    {
        Idle = 0,
        Playing = 1,
        Paused = 2
    }

    /// <summary>歌词状态：必须能区分“没有歌曲 / 加载中 / 未找到 / 就绪”。</summary>
    public enum LyricState
    {
        None = 0,
        Loading = 1,
        NotFound = 2,
        Ready = 3
    }

    public sealed record SongDto(string Title, string Artist, string Album, double DurationMs);

    public sealed record SyllableDto(double StartMs, double EndMs, string Text);

    /// <summary>一行歌词；逐字信息在宿主提供时才包含。</summary>
    public sealed record LyricLineDto(
        double StartMs,
        double? EndMs,
        string Primary,
        string? Secondary,
        string? Tertiary,
        bool HasWordByWord,
        IReadOnlyList<SyllableDto>? PrimarySyllables);

    /// <summary>
    /// 歌词块。SongKey 用于识别“歌曲已切换但歌词还是上一首”的不一致状态；
    /// MatchesCurrentSong=false 时客户端应把歌词视为 stale（通常此时 State 也是 Loading）。
    /// </summary>
    public sealed record LyricsDto(
        LyricState State,
        string? SongKey,
        bool MatchesCurrentSong,
        IReadOnlyList<LyricLineDto> Lines);

    /// <summary>封面元数据；Id 变化即代表封面变化，可作为缓存键。</summary>
    public sealed record CoverDto(string? Id, string? ContentType, int Size)
    {
        public static readonly CoverDto Empty = new(null, null, 0);
    }

    /// <summary>
    /// 不可变播放快照。所有字段在构造后不再变化，HTTP / WebSocket 线程只读取它。
    /// PositionMs 是 UpdatedAtUnixMs 时刻的位置；客户端自行按 IsPlaying 插值。
    /// </summary>
    public sealed record PlaybackSnapshot(
        bool Ready,
        long Version,
        long UpdatedAtUnixMs,
        PlaybackState Playback,
        bool IsPlaying,
        double PositionMs,
        long PositionAtUnixMs,
        double DurationMs,
        SongDto? Song,
        LyricsDto Lyrics,
        CoverDto Cover)
    {
        public static PlaybackSnapshot Initializing(long atUnixMs) => new(
            Ready: false,
            Version: 0,
            UpdatedAtUnixMs: atUnixMs,
            Playback: PlaybackState.Idle,
            IsPlaying: false,
            PositionMs: 0,
            PositionAtUnixMs: atUnixMs,
            DurationMs: 0,
            Song: null,
            Lyrics: new LyricsDto(LyricState.None, null, false, Array.Empty<LyricLineDto>()),
            Cover: CoverDto.Empty);

        /// <summary>
        /// 把快照的播放位置投射到 <paramref name="nowUnixMs"/> 时刻。
        ///
        /// 快照只在宿主事件发生时重建，可能已过期数秒；
        /// hello / state / GET /api/state 必须发送“此刻”的位置，
        /// 否则客户端会把陈旧位置当作当前位置（表现为连接/重连后歌词突然跳一段）。
        /// </summary>
        public PlaybackSnapshot Project(long nowUnixMs)
        {
            if (!IsPlaying) return this;

            var delta = nowUnixMs - PositionAtUnixMs;
            if (delta <= 0) return this;

            var position = PositionMs + delta;
            if (DurationMs > 0 && position > DurationMs) position = DurationMs;

            return this with { PositionMs = position, PositionAtUnixMs = nowUnixMs };
        }
    }

    /// <summary>封面字节（供 /api/cover 直接输出）。</summary>
    public sealed record CoverPayload(byte[] Bytes, string ContentType, string Tag);

    /// <summary>服务端读取数据的唯一入口（由插件实现，网络层不接触宿主对象）。</summary>
    public interface ISnapshotSource
    {
        PlaybackSnapshot Current { get; }
        CoverPayload? GetCover();
    }

    /// <summary>服务端推送的消息（data 为任意可序列化 DTO）。</summary>
    public sealed record ServerMessage(string Type, object? Data);
}
