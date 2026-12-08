using System.Net.WebSockets;
using System.Threading.Channels;

namespace LyricCast.Server
{
    /// <summary>
    /// 单个 WebSocket 客户端：独立有界发送队列 + 独立写循环。
    /// 慢客户端只会让自己被断开，不会阻塞广播线程或其他客户端。
    /// </summary>
    internal sealed class WebSocketSession : IAsyncDisposable
    {
        private readonly WebSocket _socket;
        private readonly Channel<byte[]> _queue;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _writer;
        private readonly Action<string> _log;
        private int _disposed;

        public WebSocketSession(string id, WebSocket socket, int queueCapacity, Action<string> log,
            string? deviceId = null)
        {
            Id = id;
            _socket = socket;
            _log = log;
            DeviceId = deviceId;

            // FullMode 使用 Wait，配合 TryWrite：队列满时 TryWrite 返回 false，可精确识别慢客户端
            _queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(queueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });

            _writer = Task.Run(WriterLoopAsync);
        }

        public string Id { get; }

        /// <summary>所属设备；旧 AccessToken 连接为 null（无法按设备撤销）。</summary>
        public string? DeviceId { get; }

        public Task WriterCompletion => _writer;

        public bool TrySend(byte[] payload)
        {
            if (Volatile.Read(ref _disposed) == 1) return false;
            return _queue.Writer.TryWrite(payload);
        }

        private async Task WriterLoopAsync()
        {
            try
            {
                await foreach (var payload in _queue.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
                {
                    await _socket.SendAsync(payload, WebSocketMessageType.Text, true, _cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // 正常关闭
            }
            catch (Exception ex)
            {
                _log($"[ws] 客户端 {Id} 发送失败: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                try
                {
                    if (_socket.State == WebSocketState.Open || _socket.State == WebSocketState.CloseReceived)
                    {
                        // 必须有超时：对端掉线/处于后台时 CloseAsync 可能永远等不到回应
                        using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                        await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "server closing",
                            closeCts.Token).ConfigureAwait(false);
                    }
                }
                catch
                {
                    try
                    {
                        _socket.Abort();
                    }
                    catch
                    {
                        // 忽略
                    }
                }

                try
                {
                    _socket.Dispose();
                }
                catch
                {
                    // 忽略
                }
            }
        }

        /// <summary>
        /// 上层触发关闭：只发送 Close 帧并停止投递新消息，等待对端回应；
        /// 真正的释放由接收循环（收到 Close 或连接异常）或后续 DisposeAsync 完成。
        /// </summary>
        public async Task RequestCloseAsync(TimeSpan timeout)
        {
            _queue.Writer.TryComplete();

            try
            {
                if (_socket.State == WebSocketState.Open)
                {
                    using var cts = new CancellationTokenSource(timeout);
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "server stopping", cts.Token)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _log($"[ws] 客户端 {Id} 发送 Close 失败: {ex.GetType().Name}");
            }
        }

        /// <summary>
        /// 优雅关闭：Close 帧 → 等待对端回应 → 释放。
        /// </summary>
        public async Task GracefulCloseAsync(TimeSpan timeout)
        {
            if (Volatile.Read(ref _disposed) == 1) return;

            await RequestCloseAsync(timeout).ConfigureAwait(false);

            try
            {
                var buffer = new byte[256];
                while (_socket.State == WebSocketState.CloseSent)
                {
                    using var receiveCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
                    var result = await _socket.ReceiveAsync(buffer, receiveCts.Token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) break;
                }
            }
            catch (Exception)
            {
                // 对端未回应或已断开
            }

            await DisposeAsync().ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            await DisposeCoreAsync().ConfigureAwait(false);
        }

        private async Task DisposeCoreAsync()
        {
            _queue.Writer.TryComplete();

            try
            {
                _cts.Cancel();
            }
            catch
            {
                // 忽略
            }

            try
            {
                await _writer.WaitAsync(TimeSpan.FromMilliseconds(800)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log($"[ws] 客户端 {Id} 写循环未在 800ms 内退出: {ex.GetType().Name}");
                try
                {
                    _socket.Abort();
                }
                catch
                {
                    // 忽略
                }
            }

            _cts.Dispose();
        }
    }
}
