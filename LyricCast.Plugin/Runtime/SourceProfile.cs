// 播放器档案：按 SMTC 会话/应用标识给出「位置偏移」与「跟随阈值」的默认值。
//
// 参照宿主（BetterLyrics）的做法：它对 Apple Music 硬编码了 TimelineSyncThreshold=1000、
// PositionOffset=1000，其它播放器 300/0。我们沿用同样的思路，只是把网易云家族的实测值补上。
//
// 为什么需要偏移：播放器上报的 SMTC 时间线是稀疏且带量化相位的采样，
// 各播放器的相位不同（网易云实测固定落后约 275ms）。偏移用于把这部分相位补回来，
// 跟随阈值则要**大于**这个相位，否则「跟随判定」会把偏移当成漂移而纠回去。

using BetterLyrics.Core.Helpers;

namespace LyricCast.Plugin.Runtime
{
    /// <summary>当前播放源的位置档案。</summary>
    internal readonly record struct SourceProfile(int PositionOffsetMs, string Name)
    {
        public static SourceProfile Default => new(0, "unknown");
    }

    internal static class SourceProfiles
    {
        /// <summary>网易云家族实测：上报位置固定落后约 275ms（2026-12-13 真机复测）。</summary>
        public const int NeteaseOffsetMs = 275;

        /// <summary>Apple Music：沿用宿主的 1000ms（宿主同样给它 1000ms 偏移 + 1000ms 阈值）。</summary>
        public const int AppleMusicOffsetMs = 1000;

        /// <summary>按播放源标识给出默认偏移。无法识别时返回 0。</summary>
        public static SourceProfile For(string? provider)
        {
            if (string.IsNullOrEmpty(provider)) return SourceProfile.Default;

            // 顺序有意义：Apple Music 的标识也可能被其它规则宽松匹配，先判它。
            if (PlayerIdHelper.IsAppleMusic(provider)) return new(AppleMusicOffsetMs, "apple-music");
            if (PlayerIdHelper.IsNeteaseFamily(provider)) return new(NeteaseOffsetMs, "netease");
            if (PlayerIdHelper.IsBetterLyrics(provider)) return new(0, "betterlyrics");
            if (PlayerIdHelper.IsQQFamily(provider)) return new(0, "qq");
            if (PlayerIdHelper.IsLXMusic(provider)) return new(0, "lx-music");

            return SourceProfile.Default;
        }
    }
}
