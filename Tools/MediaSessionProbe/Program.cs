using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace MediaSessionProbe
{
    /// <summary>
    /// 测试辅助工具：创建一个真实的 Windows SMTC 媒体会话（真实 MediaPlayer + 真实音频文件），
    /// 让 BetterLyrics 像对待普通播放器一样接收歌曲信息、播放状态与进度事件。
    /// 它不模拟宿主，宿主仍然是真实的。
    /// </summary>
    internal static class Program
    {
        private static readonly object Gate = new();
        private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "probe-tool.log");

        [STAThread]
        private static void Main(string[] args)
        {
            var continuous = args != null && args.Any(a => a.Equals("continuous", StringComparison.OrdinalIgnoreCase));

            // churn 模式：快速切换 N 次歌曲元数据（Step5：频繁切歌）
            var churnCount = 0;
            var churnIndex = args == null ? -1 : Array.FindIndex(args,
                a => a.Equals("churn", StringComparison.OrdinalIgnoreCase));
            if (churnIndex >= 0 && args!.Length > churnIndex + 1)
                int.TryParse(args[churnIndex + 1], out churnCount);

            // song 模式：固定元数据，便于验证普通 LRC / 逐字歌词的降级
            var fixedTitle = "SUPERPOWER";
            var fixedArtist = "VALORANT / KISS OF LIFE / 段宜恩";
            var songIndex = args == null ? -1 : Array.FindIndex(args,
                a => a.Equals("song", StringComparison.OrdinalIgnoreCase));
            if (songIndex >= 0 && args!.Length > songIndex + 2)
            {
                fixedTitle = args[songIndex + 1];
                fixedArtist = args[songIndex + 2];
            }

            // seek 模式：在「恢复播放」后跳到指定秒数，用于验证客户端拖动定位
            var seekSeconds = 0;
            var seekIndex = args == null ? -1 : Array.FindIndex(args,
                a => a.Equals("seek", StringComparison.OrdinalIgnoreCase));
            if (seekIndex >= 0 && args!.Length > seekIndex + 1)
                int.TryParse(args[seekIndex + 1], out seekSeconds);

            // seekplan 模式（配合 continuous）：按 "秒:位置;秒:位置" 的时间线拖动，用于验证 Seek 后的逐字状态
            var seekPlan = new List<(double At, double Pos)>();
            var planIndex = args == null ? -1 : Array.FindIndex(args,
                a => a.Equals("seekplan", StringComparison.OrdinalIgnoreCase));
            if (planIndex >= 0 && args!.Length > planIndex + 1)
            {
                foreach (var item in args[planIndex + 1].Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = item.Split(':');
                    if (parts.Length == 2 &&
                        double.TryParse(parts[0], out var at) &&
                        double.TryParse(parts[1], out var pos))
                    {
                        seekPlan.Add((at, pos));
                    }
                }
            }

            try
            {
                File.WriteAllText(LogPath, "");
                Log("tool start");

                var wavPath = Path.Combine(AppContext.BaseDirectory, "tone.wav");
                if (!File.Exists(wavPath))
                {
                    WriteWav(wavPath, seconds: 180);
                    Log("generated tone.wav");
                }

                var player = new MediaPlayer { Volume = 0.02 };
                var smtc = player.SystemMediaTransportControls;
                smtc.IsEnabled = true;

                player.MediaOpened += (_, __) =>
                {
                    Log("MediaOpened -> applying metadata");
                    SetMetadata(smtc, fixedTitle, fixedArtist, fixedTitle);
                };
                player.MediaFailed += (_, e) => Log("MediaFailed: " + e.ErrorMessage);
                player.PlaybackSession.PlaybackStateChanged += (s, __) => Log("PlaybackState=" + s.PlaybackState);

                player.Source = MediaSource.CreateFromUri(new Uri(wavPath));
                Log("calling Play()");
                player.Play();

                if (!continuous)
                {
                    _ = Task.Run(async () =>
                    {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2));
                        SetMetadata(smtc, fixedTitle, fixedArtist, fixedTitle);
                        Log("metadata applied (t+2s)");

                        if (churnCount > 0)
                        {
                            for (var i = 1; i <= churnCount; i++)
                            {
                                SetMetadata(smtc, $"Churn Song {i}", "LyricCast Step5", "Churn Album");
                                try
                                {
                                    player.PlaybackSession.Position = TimeSpan.Zero;
                                }
                                catch
                                {
                                    // 忽略 seek 失败
                                }

                                if (i % 25 == 0) Log($"churn progress {i}/{churnCount}");
                                await Task.Delay(120);
                            }

                            Log($"churn done {churnCount} 次切歌；保持播放 30s 后退出");
                            await Task.Delay(TimeSpan.FromSeconds(30));
                            Log("churn exit");
                            return;
                        }

                        await Task.Delay(TimeSpan.FromSeconds(20));
                        Log("pause");
                        player.Pause();

                        await Task.Delay(TimeSpan.FromSeconds(4));
                        Log("resume");
                        player.Play();

                        if (seekSeconds > 0)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(4));
                            Log($"seek -> {seekSeconds}s");
                            try
                            {
                                player.PlaybackSession.Position = TimeSpan.FromSeconds(seekSeconds);
                            }
                            catch (Exception ex)
                            {
                                Log("seek failed: " + ex.GetType().Name);
                            }

                            await Task.Delay(TimeSpan.FromSeconds(6));
                        }
                        else
                        {
                            await Task.Delay(TimeSpan.FromSeconds(10));
                        }
                        Log("change metadata -> Song Two + seek 0");
                        SetMetadata(smtc, "SUPERPOWER (Instrumental)", "KISS OF LIFE", "SUPERPOWER");
                        player.PlaybackSession.Position = TimeSpan.Zero;

                        await Task.Delay(TimeSpan.FromSeconds(6));
                        Log("pause again");
                        player.Pause();
                    }
                    catch (Exception ex)
                    {
                        Log("TIMELINE EXCEPTION: " + ex);
                    }
                    });
                }

                Log("alive, pid=" + Environment.ProcessId + (continuous ? " (continuous)" : ""));
                if (continuous)
                {
                    if (seekPlan.Count > 0)
                    {
                        _ = Task.Run(async () =>
                        {
                            var clock = System.Diagnostics.Stopwatch.StartNew();
                            foreach (var (at, pos) in seekPlan)
                            {
                                var delay = TimeSpan.FromSeconds(at) - clock.Elapsed;
                                if (delay > TimeSpan.Zero) await Task.Delay(delay);

                                Log($"plan seek -> {pos}s (at {at}s)");
                                try
                                {
                                    player.PlaybackSession.Position = TimeSpan.FromSeconds(pos);
                                }
                                catch (Exception ex)
                                {
                                    Log("plan seek failed: " + ex.GetType().Name);
                                }
                            }
                        });
                    }

                    // 持续播放，并周期性确保没有被系统暂停、元数据没有被系统默认值覆盖
                    for (var i = 0; i < 100; i++)
                    {
                        Thread.Sleep(TimeSpan.FromSeconds(3));

                        try
                        {
                            SetMetadata(smtc, fixedTitle, fixedArtist, fixedTitle);

                            if (player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
                            {
                                Log("keepalive Play()");
                                player.Play();
                            }
                        }
                        catch (Exception ex)
                        {
                            Log("keepalive failed: " + ex.GetType().Name);
                        }
                    }
                }
                else
                {
                    Thread.Sleep(TimeSpan.FromMinutes(3));
                }
                Log("exit");
                player.Dispose();
            }
            catch (Exception ex)
            {
                Log("FATAL: " + ex);
                throw;
            }
        }

        private static void SetMetadata(SystemMediaTransportControls smtc, string title, string artist, string album)
        {
            try
            {
                var updater = smtc.DisplayUpdater;
                updater.Type = MediaPlaybackType.Music;
                updater.MusicProperties.Title = title;
                updater.MusicProperties.Artist = artist;
                updater.MusicProperties.AlbumTitle = album;
                updater.Update();
            }
            catch (Exception ex)
            {
                Log("SetMetadata failed: " + ex);
            }
        }

        private static void Log(string message)
        {
            try
            {
                lock (Gate)
                {
                    File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}", Encoding.UTF8);
                }
            }
            catch
            {
            }
        }

        private static void WriteWav(string path, int seconds)
        {
            const int sampleRate = 44100;
            const short channels = 1;
            const short bitsPerSample = 16;
            const double frequency = 440.0;

            var sampleCount = sampleRate * seconds;

            using var stream = File.Create(path);
            using var writer = new BinaryWriter(stream);

            var dataSize = sampleCount * channels * (bitsPerSample / 8);

            writer.Write(new[] { 'R', 'I', 'F', 'F' });
            writer.Write(36 + dataSize);
            writer.Write(new[] { 'W', 'A', 'V', 'E' });
            writer.Write(new[] { 'f', 'm', 't', ' ' });
            writer.Write(16);
            writer.Write((short)1);
            writer.Write(channels);
            writer.Write(sampleRate);
            writer.Write(sampleRate * channels * (bitsPerSample / 8));
            writer.Write((short)(channels * (bitsPerSample / 8)));
            writer.Write(bitsPerSample);
            writer.Write(new[] { 'd', 'a', 't', 'a' });
            writer.Write(dataSize);

            for (var i = 0; i < sampleCount; i++)
            {
                var value = (short)(short.MaxValue * 0.2 * Math.Sin(2 * Math.PI * frequency * i / sampleRate));
                writer.Write(value);
            }
        }
    }
}


