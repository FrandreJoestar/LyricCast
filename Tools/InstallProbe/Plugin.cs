using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Sdk.Abstractions.Plugins;
using CommunityToolkit.Mvvm.DependencyInjection;

namespace LyricCast.InstallProbe
{
    /// <summary>
    /// 安装流程验证插件：调用宿主真实安装管线 IPluginService.InstallPlugin(.blp)，
    /// 再调用 IWindowManagerProvider.RestartApp()，与“设置页安装按钮”只有文件选择方式不同。
    /// </summary>
    public sealed class Plugin : PluginBase<Config>
    {
        public override string Title { get; set; } = "LyricCast InstallProbe";

        protected override async Task OnInitializeAsync()
        {
            var dir = Context.PluginDirectory;
            var logPath = Path.Combine(dir, "installprobe.log");

            void Log(string message)
            {
                try
                {
                    File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
                }
                catch
                {
                }
            }

            try
            {
                Log($"=== install probe start; dir={dir}");
                Log($"IPlugin asm={typeof(BetterLyrics.Sdk.Interfaces.Plugins.IPlugin).Assembly.Location}");
                Log($"IPluginService asm={typeof(IPluginService).Assembly.Location}");

                var blp = Directory.GetFiles(dir, "*.blp").FirstOrDefault();
                Log($"target blp={blp}");
                if (blp == null) return;

                if (Ioc.Default.GetService(typeof(IPluginService)) is not IPluginService pluginService)
                {
                    Log("IPluginService == null，终止");
                    return;
                }

                pluginService.InstallPlugin(blp);
                Log("InstallPlugin 返回成功");

                var pendingRoot = Path.Combine(PathHelper.LocalFolderPath, "plugins-pending");
                if (Directory.Exists(pendingRoot))
                {
                    foreach (var pending in Directory.GetDirectories(pendingRoot))
                    {
                        Log($"pending 目录: {pending}");
                        foreach (var file in Directory.GetFiles(pending, "*", SearchOption.AllDirectories))
                        {
                            Log($"  pending file: {Path.GetFileName(file)} ({new FileInfo(file).Length} bytes)");
                        }
                    }
                }
                else
                {
                    Log("plugins-pending 不存在");
                }

                await Task.Delay(1500);

                if (Ioc.Default.GetService(typeof(IWindowManagerProvider)) is IWindowManagerProvider windowManager)
                {
                    Log("调用 RestartApp()");
                    windowManager.RestartApp();
                }
                else
                {
                    Log("IWindowManagerProvider == null，未重启");
                }
            }
            catch (Exception ex)
            {
                Log("EXCEPTION: " + ex);
            }
        }
    }
}
