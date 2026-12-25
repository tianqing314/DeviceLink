using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace DeviceLink.Transport
{
    /// <summary>
    /// TCP 传输实现 —— 封装 System.Net.Sockets.TcpClient
    /// </summary>
    public class TcpTransport : IPhysicalTransport
    {
        private TcpClient? _client;
        private NetworkStream? _stream;
        private volatile bool _isConnected;
        private readonly TcpOptions _options;
        private readonly ILogger<TcpTransport>? _logger;

        /// <summary>
        /// 初始化TCP传输
        /// </summary>
        /// <param name="options">TCP配置选项</param>
        /// <param name="logger">日志记录器</param>
        public TcpTransport(TcpOptions options, ILogger<TcpTransport>? logger = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _logger = logger;
        }

        /// <summary>
        /// 初始化TCP传输
        /// </summary>
        /// <param name="host">主机地址</param>
        /// <param name="port">端口号</param>
        /// <param name="connectTimeoutMs">连接超时时间（毫秒）</param>
        /// <param name="logger">日志记录器</param>
        public TcpTransport(string host, int port, int connectTimeoutMs = 5000,
            ILogger<TcpTransport>? logger = null)
            : this(new TcpOptions
            {
                Host = host,
                Port = port,
                ConnectTimeoutMs = connectTimeoutMs
            }, logger)
        { }

        /// <inheritdoc/>
        public string Name => $"{_options.Host}:{_options.Port}";

        /// <inheritdoc/>
        /// <remarks>
        /// TCP 同样是"软状态"：对端掉电、网线断开、NAT 超时时 <c>_isConnected</c> 可能仍为 true。
        /// 只有读到 EOF / 底层 IO 异常时才置为 false，并抛出 <see cref="ConnectionException"/>
        /// 供上层识别连接失效（而不是当成普通传输错误做无效重试）。
        /// </remarks>
        public bool IsOpen => _isConnected;

        /// <inheritdoc/>
        public async Task ConnectAsync(CancellationToken ct = default)
        {
            if (IsOpen) return;

            // 重建前先释放残留的旧连接（半开/异常状态），避免流与 socket 泄漏
            DisposeClient();

            TcpClient? client = null;
            try
            {
                client = new TcpClient
                {
                    NoDelay = true,  // 禁用 Nagle 算法，确保小数据包立即发送
                    ReceiveBufferSize = _options.ReadBufferSize > 0 ? _options.ReadBufferSize : 8192,
                    SendBufferSize = _options.WriteBufferSize > 0 ? _options.WriteBufferSize : 4096,
                    ReceiveTimeout = 0,
                    SendTimeout = 0
                };

                using var timeoutCts = new CancellationTokenSource(
                    TimeSpan.FromMilliseconds(_options.ConnectTimeoutMs));
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

                // 注意：TcpClient.ConnectAsync(host, port) 不接受取消令牌（netstandard2.0 无三参重载），
                // 因此超时必须靠"和取消任务赛跑"来实现。
                // 旧实现只创建了 linkedCts 却从未使用，ConnectTimeoutMs 实际上被静默忽略 ——
                // 连接失败时只能等操作系统的默认超时（约 21 秒），产线上表现为"点连接卡住"。
                var connectTask = client.ConnectAsync(_options.Host, _options.Port);
                var cancelTask = Task.Delay(Timeout.Infinite, linkedCts.Token);

                if (await Task.WhenAny(connectTask, cancelTask).ConfigureAwait(false) != connectTask)
                {
                    // 超时后底层连接仍可能在后台完成，必须观察其异常，否则会变成未处理的任务异常
                    _ = connectTask.ContinueWith(
                        t => _ = t.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted,
                        TaskScheduler.Default);

                    try { client.Dispose(); } catch { }

                    ct.ThrowIfCancellationRequested();

                    throw new TransportTimeoutException(
                        $"TCP 连接超时 ({_options.ConnectTimeoutMs}ms): {Name}");
                }

                // 连接成功完成：异常在这里原样传播（会被下方 catch 包装成 ConnectionException）
                await connectTask.ConfigureAwait(false);

                _client = client;
                _stream = client.GetStream();
                _isConnected = true;
                _logger?.LogInformation("TCP {Name} 已连接", Name);
            }
            catch (Exception ex) when (ex is not TransportTimeoutException)
            {
                try { client?.Dispose(); } catch { }
                DisposeClient();
                _logger?.LogError(ex, "连接TCP {Name} 失败", Name);
                throw new ConnectionException($"连接TCP {Name} 失败: {ex.Message}", ex);
            }
        }

        /// <inheritdoc/>
        public Task CloseAsync()
        {
            DisposeClient();
            _logger?.LogInformation("TCP {Name} 已关闭", Name);
            return Task.CompletedTask;
        }

        /// <summary>释放旧连接资源（幂等）。</summary>
        private void DisposeClient()
        {
            _isConnected = false;

            var stream = Interlocked.Exchange(ref _stream, null);
            if (stream != null)
            {
                try { stream.Close(); } catch { }
                try { stream.Dispose(); } catch { }
            }

            var client = Interlocked.Exchange(ref _client, null);
            if (client != null)
            {
                try { client.Close(); } catch { }
                try { client.Dispose(); } catch { }
            }
        }

        /// <summary>标记连接断开（对端关闭 / 底层 IO 异常）。</summary>
        private void MarkDisconnected(string reason, Exception? ex = null)
        {
            _isConnected = false;
            if (ex != null)
                _logger?.LogWarning(ex, "TCP {Name} 连接已断开: {Reason}", Name, reason);
            else
                _logger?.LogWarning("TCP {Name} 连接已断开: {Reason}", Name, reason);
        }

        /// <inheritdoc/>
        public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct = default)
        {
            var client = _client;
            var stream = _stream;
            if (client == null || !_isConnected || stream == null)
                return 0;

            try
            {
                // 先检查是否有数据可用
                int available = Math.Min(client.Available, count);
                if (available > 0)
                {
                    int read = await stream.ReadAsync(buffer, offset, available, ct);
                    if (read == 0)
                    {
                        // 读到 0 字节：对端优雅关闭连接（EOF），不能当成"暂无数据"
                        MarkDisconnected("对端关闭连接");
                        throw new ConnectionException($"TCP {Name} 连接已断开（对端关闭）");
                    }
                    _logger?.LogDebug("从TCP {Name} 读取了 {Count} 字节", Name, read);
                    return read;
                }

                // 没有数据时：短暂等待（最多50ms）等待数据到达，避免轮询竞态
                try
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readCts.CancelAfter(50);
                    int read = await stream.ReadAsync(buffer, offset, 1, readCts.Token);
                    if (read == 0)
                    {
                        MarkDisconnected("对端关闭连接");
                        throw new ConnectionException($"TCP {Name} 连接已断开（对端关闭）");
                    }

                    // 读完第1字节后，立即读取剩余可用数据
                    int remaining = Math.Min(client.Available, count - 1);
                    if (remaining > 0)
                    {
                        int more = await stream.ReadAsync(buffer, offset + 1, remaining, ct);
                        return read + more;
                    }
                    return read;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // 内部 50ms 等待到期（非外部取消）—— 交给上层的接收循环处理
                }

                return 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // CancellationToken 取消，直接向上传播（不包装）
                throw;
            }
            catch (ConnectionException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException || ex is SocketException
                || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                MarkDisconnected("读取失败", ex);
                throw new ConnectionException($"TCP {Name} 连接已断开: {ex.Message}", ex);
            }
            catch (Exception ex)
            {
                MarkDisconnected("读取失败", ex);
                _logger?.LogError(ex, "从TCP {Name} 读取数据失败", Name);
                throw new TransportException($"从TCP {Name} 读取数据失败: {ex.Message}", ex);
            }
        }

        /// <inheritdoc/>
        public async Task WriteAsync(byte[] data, int offset, int count, CancellationToken ct = default)
        {
            var stream = _stream;
            if (stream == null || !_isConnected)
                throw new ConnectionException($"TCP {Name} 连接未建立或已断开，无法写入");

            try
            {
                await stream.WriteAsync(data, offset, count, ct);
                await stream.FlushAsync(ct);
                _logger?.LogDebug("向TCP {Name} 写入了 {Count} 字节", Name, count);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException || ex is SocketException
                || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                MarkDisconnected("写入失败", ex);
                throw new ConnectionException($"TCP {Name} 连接已断开: {ex.Message}", ex);
            }
            catch (Exception ex)
            {
                MarkDisconnected("写入失败", ex);
                _logger?.LogError(ex, "向TCP {Name} 写入数据失败", Name);
                throw new TransportException($"向TCP {Name} 写入数据失败: {ex.Message}", ex);
            }
        }

        /// <inheritdoc/>
        public Task ClearReceiveBufferAsync(CancellationToken ct = default)
        {
            var client = _client;
            var stream = _stream;
            if (client != null && stream != null && _isConnected && client.Available > 0)
            {
                try
                {
                    var dummy = new byte[Math.Min(client.Available, 4096)];
                    stream.Read(dummy, 0, dummy.Length);
                    _logger?.LogDebug("已清空TCP {Name} 接收缓冲区", Name);
                }
                catch (Exception ex) when (ex is IOException || ex is SocketException
                    || ex is ObjectDisposedException || ex is InvalidOperationException)
                {
                    MarkDisconnected("清空缓冲区失败", ex);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "清空TCP {Name} 接收缓冲区时发生异常", Name);
                }
            }
            return Task.CompletedTask;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            try
            {
                CloseAsync().GetAwaiter().GetResult();
            }
            catch
            {
                // 释放阶段的失败不应向上传播
            }
        }
    }

}
