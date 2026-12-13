using BetterLyrics.Sdk.Abstractions.Plugins;
using BetterLyrics.Sdk.Interfaces.Plugins;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace LyricCast.Plugin
{
    /// <summary>
    /// 插件配置。
    /// 注意：宿主 PluginConfigurator 读取 config.json 时，值会被反序列化成 JsonElement，
    /// SDK 的 PluginConfigBase.Get&lt;T&gt; 用 Convert.ChangeType 转换会抛 InvalidCastException 并回退默认值
    /// （JsonElement 不实现 IConvertible，实测于 1.3.551.0）。
    /// 因此这里直接持有 IConfigurator，自行解析 JsonElement。
    /// </summary>
    public class Config : PluginConfigBase
    {
        private IConfigurator? _raw;

        /// <summary>每次插件初始化时由 Plugin 绑定（宿主每次初始化都会创建新的 Configurator）。</summary>
        internal void BindRaw(IConfigurator configurator)
        {
            _raw = configurator;
        }

        /// <summary>合法端口范围。0 与 &gt;65535 都会被夹到边界，避免宿主 NumberBox 传入 NaN/越界值后服务起不来。</summary>
        public const int MinPort = 1;
        public const int MaxPort = 65535;

        [Display(Name = "HTTP / WebSocket 端口", Description = "局域网访问端口（1–65535），默认 41234。修改后需重新启用插件。")]
        public int Port
        {
            get
            {
                var value = ReadSetting("Port", 41234);
                return value is >= MinPort and <= MaxPort ? value : 41234;
            }
            set => Set(value is >= MinPort and <= MaxPort ? value : 41234);
        }

        [Display(Name = "访问令牌", Description = "留空时插件会自动生成；手机端首次访问需要输入该令牌。")]
        public string AccessToken
        {
            get => ReadSetting("AccessToken", "");
            set => Set(value);
        }

        [Display(Name = "允许跨域访问", Description = "默认关闭。仅在需要从其他网页调用接口时开启。")]
        public bool EnableCors
        {
            get => ReadSetting("EnableCors", false);
            set => Set(value);
        }

        /// <summary>与网络层 Math.Clamp 上限保持一致。</summary>
        public const int MinWebSocketClients = 1;
        public const int MaxWebSocketClientsLimit = 32;

        [Display(Name = "最大 WebSocket 客户端数", Description = "超过该数量后新连接会被拒绝（503），范围 1–32。")]
        public int MaxWebSocketClients
        {
            get
            {
                var value = ReadSetting("MaxWebSocketClients", 8);
                return value is >= MinWebSocketClients and <= MaxWebSocketClientsLimit ? value : 8;
            }
            set => Set(value is >= MinWebSocketClients and <= MaxWebSocketClientsLimit ? value : 8);
        }

        /// <summary>
        /// 播放位置补偿（毫秒）。正值 = 歌词提前。
        ///
        /// 某些播放器（实测网易云）的 SMTC 上报位置比实际出声略慢，
        /// 表现为「歌词固定晚一点」，且无法从客户端探测（闭环会把偏差压成 0）。
        /// 这里给一个全局偏移，一次校准、所有设备受益；客户端的 trim 仍可在此基础上微调。
        /// </summary>
        public const int MinPositionOffsetMs = -2000;
        public const int MaxPositionOffsetMs = 2000;

        [Display(Name = "歌词偏移（毫秒）",
            Description = "正值 = 歌词提前，负值 = 延后，范围 -2000–2000。用于抵消播放器上报位置的滞后（例如网易云）。修改后立即生效。")]
        public int PositionOffsetMs
        {
            get
            {
                var value = ReadSetting("PositionOffsetMs", 0);
                return value is >= MinPositionOffsetMs and <= MaxPositionOffsetMs ? value : 0;
            }
            set => Set(value is >= MinPositionOffsetMs and <= MaxPositionOffsetMs ? value : 0);
        }

        /// <summary>
        /// 是否按「播放器档案」自动套用默认偏移：
        /// Apple Music +1000ms、网易云家族 +275ms（实测）、其它 0。
        /// </summary>
        [Display(Name = "按播放器自动偏移",
            Description = "默认开启。按当前播放器套用内置默认偏移（Apple Music +1000ms、网易云 +275ms、其它 0），"
                        + "参照宿主 BetterLyrics 的做法。手动「歌词偏移」会叠加在这之上。")]
        public bool UseSourceProfile
        {
            get => ReadSetting("UseSourceProfile", true);
            set => Set(value);
        }

        /// <summary>
        /// 位置跟随阈值（毫秒）。|宿主位置 − 本地预测| 小于该值时**不跟随**，继续自由运行。
        ///
        /// 播放器的 SMTC 时间线是 ~1s 一次的量化快照（值对应刷新时刻）。若每条消息都去跟随，
        /// 就会把量化相位当成真实位置，表现为歌词恒定偏晚约半个刷新周期。
        /// 宿主自己的歌词视图正是「自由运行 + 阈值内忽略」（非 Apple Music 默认 300ms），
        /// 这里默认 400ms；设为 0 则恢复旧的「总是跟随」行为。
        /// </summary>
        public const int MinFollowThresholdMs = 0;
        public const int MaxFollowThresholdMs = 3000;

        [Display(Name = "位置跟随阈值（毫秒）",
            Description = "默认 400。小于该偏差时不跟随播放器上报的位置，改为本地自由运行；"
                        + "可避免把播放器的量化上报（约每 1 秒一次）当成真实位置而导致的恒定偏晚。0 = 总是跟随。")]
        public int PositionFollowThresholdMs
        {
            get
            {
                var value = ReadSetting("PositionFollowThresholdMs", 400);
                return value is >= MinFollowThresholdMs and <= MaxFollowThresholdMs ? value : 400;
            }
            set => Set(value is >= MinFollowThresholdMs and <= MaxFollowThresholdMs ? value : 400);
        }

        private T ReadSetting<T>(string key, T fallback)
        {
            try
            {
                return Coerce(_raw?.Get(key, fallback), fallback);
            }
            catch
            {
                return fallback;
            }
        }

        private static T Coerce<T>(object? raw, T fallback)
        {
            switch (raw)
            {
                case null:
                    return fallback;

                case T typed:
                    return typed;

                case JsonElement element:
                    try
                    {
                        return element.Deserialize<T>() ?? fallback;
                    }
                    catch
                    {
                        return fallback;
                    }

                default:
                    try
                    {
                        return (T)Convert.ChangeType(raw, typeof(T));
                    }
                    catch
                    {
                        return fallback;
                    }
            }
        }
    }
}
