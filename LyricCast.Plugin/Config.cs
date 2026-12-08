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
