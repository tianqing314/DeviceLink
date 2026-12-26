using System;
using System.IO;
using System.IO.Ports;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace DeviceLink.Transport
{
    /// <summary>
    /// 串口传输实现 —— 封装 System.IO.Ports.SerialPort
    /// </summary>
    public class SerialPortTransport : IPhysicalTransport
    {
        private SerialPort? _serialPort;
        private volatile bool _linkBroken;
        private readonly SerialPortOptions _options;
        private readonly ILogger<SerialPortTransport>? _logger;

        /// <summary>
        /// 初始化串口传输
        /// </summary>
        /// <param name="options">串口配置选项</param>
        /// <param name="logger">日志记录器</param>
        public SerialPortTransport(SerialPortOptions options, ILogger<SerialPortTransport>? logger = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _logger = logger;
        }

        /// <summary>
        /// 初始化串口传输
        /// </summary>
        /// <param name="portName">串口名称</param>
        /// <param name="baudRate">波特率</param>
        /// <param name="dataBits">数据位</param>
        /// <param name="stopBits">停止位</param>
        /// <param name="parity">校验位</param>
        /// <param name="dtrEnable">启用 DTR 信号</param>
        /// <param name="rtsEnable">启用 RTS 信号</param>
        /// <param name="logger">日志记录器</param>
        public SerialPortTransport(string portName, int baudRate = 9600,
            int dataBits = 8, StopBits stopBits = StopBits.One, Parity parity = Parity.None,
            bool dtrEnable = false, bool rtsEnable = false,
            ILogger<SerialPortTransport>? logger = null)
            : this(new SerialPortOptions
            {
                PortName = portName,
                BaudRate = baudRate,
                DataBits = dataBits,
                StopBits = stopBits,
                Parity = parity,
                DtrEnable = dtrEnable,
                RtsEnable = rtsEnable
            }, logger)
        { }

        /// <inheritdoc/>
        public string Name => $"{_options.PortName}@{_options.BaudRate}";

        /// <inheritdoc/>
        /// <remarks>
        /// 除 <see cref="SerialPort.IsOpen"/> 外还跟踪链路是否已因底层 IO 异常标记为断开。
        /// USB 转串口热插拔、设备掉电时 <see cref="SerialPort.IsOpen"/> 可能长期保持 true，
        /// 只依赖它会让上层误判"连接仍可用"，永远不触发重连。
        /// </remarks>
        public bool IsOpen => !_linkBroken && (_serialPort?.IsOpen ?? false);

        /// <inheritdoc/>
        public Task ConnectAsync(CancellationToken ct = default)
        {
            if (IsOpen) return Task.CompletedTask;

            // 重建前先释放可能残留的旧实例（断链/半开连接），避免句柄泄漏与端口占用
            DisposePort();

            SerialPort? port = null;
            try
            {
                port = new SerialPort(
                    _options.PortName,
                    _options.BaudRate,
                    _options.Parity,
                    _options.DataBits,
                    _options.StopBits)
                {
                    ReadTimeout = _options.ReadTimeoutMs,
                    WriteTimeout = SerialPort.InfiniteTimeout,
                    ReadBufferSize = _options.ReadBufferSize > 0 ? _options.ReadBufferSize : 4096,
                    WriteBufferSize = _options.WriteBufferSize > 0 ? _options.WriteBufferSize : 2048,
                    DtrEnable = _options.DtrEnable,
                    RtsEnable = _options.RtsEnable
                };

                port.Open();
                port.ReadTimeout = _options.ReadTimeoutMs;
                _serialPort = port;
                _linkBroken = false;
                _logger?.LogInformation("串口 {PortName} 已连接", Name);
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                try { port?.Dispose(); } catch { }
                _logger?.LogError(ex, "连接串口 {PortName} 失败", Name);
                throw new ConnectionException($"连接串口 {Name} 失败: {ex.Message}", ex);
            }
        }

        /// <inheritdoc/>
        public Task CloseAsync()
        {
            if (_serialPort != null || _linkBroken)
            {
                DisposePort();
                _linkBroken = false;
                _logger?.LogInformation("串口 {PortName} 已关闭", Name);
            }
            return Task.CompletedTask;
        }

        /// <summary>释放当前串口实例（幂等，可在断链与关闭路径重复调用）。</summary>
        private void DisposePort()
        {
            var port = Interlocked.Exchange(ref _serialPort, null);
            if (port == null) return;

            try
            {
                if (port.IsOpen) port.Close();
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "关闭串口 {PortName} 时发生异常（已忽略）", Name);
            }
            finally
            {
                try { port.Dispose(); } catch { }
            }
        }

        /// <summary>标记链路断开并立即释放底层句柄，使后续 <see cref="IsOpen"/> 如实返回 false。</summary>
        private void MarkLinkBroken(Exception ex)
        {
            _linkBroken = true;
            DisposePort();
            _logger?.LogWarning(ex, "串口 {PortName} 链路已断开", Name);
        }

        /// <summary>底层 IO 异常是否表示链路/句柄已经不可用。</summary>
        private static bool IsLinkLossException(Exception ex)
        {
            return ex is IOException
                || ex is InvalidOperationException
                || ex is UnauthorizedAccessException;
        }

        /// <inheritdoc/>
        public Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct = default)
        {
            var port = _serialPort;
            if (port == null || _linkBroken || !port.IsOpen)
                return Task.FromResult(0);

            try
            {
                // SerialPort.Read() 会阻塞直到至少1个字节可读，或 ReadTimeout 超时
                // 一次最多读取 count 字节，实际读取量取决于缓冲区可用数据量
                int read = port.Read(buffer, offset, count);
                return Task.FromResult(read);
            }
            catch (TimeoutException)
            {
                return Task.FromResult(0);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (IsLinkLossException(ex))
            {
                // 底层句柄失效（USB 拔出、设备掉电、驱动异常）：标记断链并上报连接异常，
                // 让上层能识别连接失效并重建，而不是当成普通传输错误做无效重试
                MarkLinkBroken(ex);
                throw new ConnectionException($"串口 {Name} 连接已断开: {ex.Message}", ex);
            }
            catch (Exception ex)
            {
                throw new TransportException($"从串口 {Name} 读取数据失败: {ex.Message}", ex);
            }
        }

        /// <inheritdoc/>
        public Task WriteAsync(byte[] data, int offset, int count, CancellationToken ct = default)
        {
            var port = _serialPort;
            if (port == null || _linkBroken || !port.IsOpen)
                return Task.FromException(new ConnectionException($"串口 {Name} 连接已断开，无法写入"));

            try
            {
                port.Write(data, offset, count);
                _logger?.LogDebug("向串口 {PortName} 写入了 {Count} 字节", Name, count);
                return Task.CompletedTask;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (IsLinkLossException(ex))
            {
                MarkLinkBroken(ex);
                return Task.FromException(new ConnectionException($"串口 {Name} 连接已断开: {ex.Message}", ex));
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "向串口 {PortName} 写入数据失败", Name);
                return Task.FromException(new TransportException($"向串口 {Name} 写入数据失败: {ex.Message}", ex));
            }
        }

        /// <inheritdoc/>
        public Task ClearReceiveBufferAsync(CancellationToken ct = default)
        {
            var port = _serialPort;
            if (port != null && !_linkBroken && port.IsOpen)
            {
                try
                {
                    port.DiscardInBuffer();
                    _logger?.LogDebug("已清空串口 {PortName} 接收缓冲区", Name);
                }
                catch (Exception ex) when (IsLinkLossException(ex))
                {
                    // 清空阶段失败不直接抛出：标记断链，随后写入会被归类为"请求未送达"
                    MarkLinkBroken(ex);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "清空串口 {PortName} 接收缓冲区时发生异常", Name);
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
