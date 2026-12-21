using DeviceLink.DataLink;
using DeviceLink.Session;
using DeviceLink.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Threading;
using System.Threading.Tasks;
using DeviceLink.Requests;

namespace DeviceLink.Pipeline
{
    /// <summary>
    /// 请求调度器 —— 面向请求/响应型协议的<strong>应用层基础设施</strong>。
    ///
    /// 它把每个设备类都要重复实现的横切能力集中做一次：
    /// · <b>并发串行化</b>：同一时刻只允许一个请求在途，保证"一个请求对应一个响应"；
    /// · <b>连接生命周期与安全重连</b>：断线或连接未建立时重建连接；
    /// · <b>请求超时与异常映射</b>：把下层异常映射为统一的请求/会话异常。
    ///
    /// 定位说明：
    /// · Modbus RTU / Modbus TCP / SCPI / ConST 等协议规范中<b>没有会话层</b>，
    ///   连接生命周期、请求超时与重连属于应用层策略，本类是框架提供的共享实现，
    ///   <b>不参与协议层次校验</b>（OSI 报告不会把它算作 L5）；
    /// · 只有 MQTT 这类协议规范自身定义会话语义的实现（<see cref="MqttSession"/>）
    ///   才作为协议会话层参与校验；
    /// · "幂等读收到坏帧/超时后是否重试、重试几次"由 DeviceBase 的 RetryOptions 统一处理，
    ///   特殊设备策略仍可在设备类定制；本类只做"确定未送达"时的安全重连重发。
    /// </summary>
    public class RequestScheduler : IRequestChannel
    {
        private readonly IDataLink _dataLink;
        private readonly RequestSchedulerOptions _options;
        private readonly ILogger _logger;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private bool _disposed;

        /// <summary>
        /// 初始化请求调度器
        /// </summary>
        /// <param name="dataLink">数据链路层</param>
        /// <param name="options">配置选项</param>
        /// <param name="logger">日志记录器</param>
        public RequestScheduler(
            IDataLink dataLink,
            RequestSchedulerOptions? options = null,
            ILogger? logger = null)
        {
            _dataLink = dataLink ?? throw new ArgumentNullException(nameof(dataLink));
            _options = options ?? new RequestSchedulerOptions();
            _logger = logger ?? NullLogger<RequestScheduler>.Instance;
        }

        /// <summary>
        /// 初始化请求调度器
        /// </summary>
        /// <param name="dataLink">数据链路层</param>
        /// <param name="name">调度器名称</param>
        /// <param name="options">配置选项</param>
        /// <param name="logger">日志记录器</param>
        public RequestScheduler(
            IDataLink dataLink,
            string name,
            RequestSchedulerOptions? options = null,
            ILogger? logger = null)
            : this(dataLink, options, logger)
        {
            Name = name;
        }

        /// <inheritdoc/>
        public string Name { get; set; } = "RequestScheduler";

        /// <summary>当前请求调度配置（可在构造后调整重连/超时参数，对后续请求生效）。</summary>
        public RequestSchedulerOptions Options => _options;

        /// <inheritdoc/>
        public bool IsOpen => _dataLink.IsOpen;

        /// <inheritdoc/>
        public async Task OpenAsync(CancellationToken ct = default)
        {
            if (!_dataLink.IsOpen)
                await _dataLink.OpenAsync(ct).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async Task CloseAsync()
        {
            await _dataLink.CloseAsync().ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async Task<byte[]> SendAndReceiveAsync(byte[] request, CancellationToken ct = default)
        {
            if (request == null || request.Length == 0)
                throw new ArgumentException("请求数据为空", nameof(request));

            // 由调度器保证串行化，不依赖下层实现细节
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // 注意：这个循环不是应用层重试（统一由 DeviceBase.RetryOptions 负责），
                // 而是连接生命周期管理的一部分——仅在"请求确定未送达"时先重连再重发，
                // 允许的重试次数即 MaxConnectRetries（默认 0，即不重连重发）。
                int maxAttempts = (_options.MaxConnectRetries < 0 ? 0 : _options.MaxConnectRetries) + 1;

                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    try
                    {
                        if (!_dataLink.IsOpen)
                            await _dataLink.OpenAsync(ct).ConfigureAwait(false);

                        return await SendOnceAsync(request, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // 调用方取消，直接向上传播
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex,
                            "[{Scheduler}] 请求失败（第 {Attempt}/{MaxAttempts} 次）: {Error}",
                            Name, attempt, maxAttempts, ex.Message);

                        // 安全重发的唯一判据：下层用异常类型明确告知"请求确定未送达"。
                        // 不再靠 !IsOpen 事后推断 —— 那个信号在写失败、半关闭等场景会漏判。
                        if (IsRequestNotDelivered(ex) && attempt < maxAttempts)
                        {
                            await SafeCloseAsync().ConfigureAwait(false);
                            await DelayAsync(_options.ReconnectDelayMs, ct).ConfigureAwait(false);
                            continue;
                        }

                        if (_options.ReconnectOnFailure)
                            await SafeCloseAsync().ConfigureAwait(false);

                        throw MapException(ex);
                    }
                }

                // 循环内必然 return 或 throw，此处仅为编译器可达性检查
                throw new InvalidOperationException("请求调度器未返回响应");
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// 请求是否确定未被送达 —— 决定能否在重连后安全重发。
        /// </summary>
        private static bool IsRequestNotDelivered(Exception ex)
        {
            return ex is RequestNotSentException || ex is ConnectionException;
        }

        /// <summary>
        /// 单次请求 —— 仅在显式配置 RequestTimeoutMs (&gt;0) 时启用请求级超时；
        /// 默认 0 表示禁用，由数据链路层的 ReceiveTimeoutMs 负责超时控制。
        /// </summary>
        private async Task<byte[]> SendOnceAsync(byte[] request, CancellationToken ct)
        {
            if (_options.RequestTimeoutMs <= 0)
                return await _dataLink.SendAndReceiveFrameAsync(request, ct).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_options.RequestTimeoutMs);
            try
            {
                return await _dataLink.SendAndReceiveFrameAsync(request, timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new RequestTimeoutException(
                    $"请求超时（应用层调度超时 {_options.RequestTimeoutMs}ms）");
            }
        }

        /// <summary>
        /// 将下层异常映射为统一的请求异常，保留超时/连接语义。
        /// 所有映射结果都继承 <see cref="RequestException"/>，原有 catch 调用方不受影响。
        /// </summary>
        private static RequestException MapException(Exception ex)
        {
            if (ex is RequestException sessionEx)
                return sessionEx;

            if (ex is RequestNotSentException || ex is ConnectionException)
                return new RequestConnectionException($"连接不可用: {ex.Message}", ex);

            if (ex is FrameTimeoutException)
                return new RequestTimeoutException($"请求超时: {ex.Message}", ex);

            return new RequestException($"请求失败: {ex.Message}", ex);
        }

        private static async Task DelayAsync(int milliseconds, CancellationToken ct)
        {
            if (milliseconds <= 0) return;
            await Task.Delay(milliseconds, ct).ConfigureAwait(false);
        }

        /// <summary>关闭连接并吞掉关闭过程中的异常 —— 关闭失败不应掩盖原始错误。</summary>
        private async Task SafeCloseAsync()
        {
            try
            {
                await _dataLink.CloseAsync().ConfigureAwait(false);
            }
            catch (Exception closeEx)
            {
                _logger.LogDebug(closeEx, "[{Scheduler}] 关闭连接时发生异常（已忽略）", Name);
            }
        }

        /// <inheritdoc/>
        public async Task SendOnlyAsync(byte[] request, CancellationToken ct = default)
        {
            if (request == null || request.Length == 0)
                return;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _dataLink.SendFrameAsync(request, ct).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <inheritdoc/>
        public async Task<byte[]> ReceiveOnlyAsync(CancellationToken ct = default)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await _dataLink.ReceiveFrameAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _gate.Dispose();
            _dataLink.Dispose();
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                await _dataLink.CloseAsync().ConfigureAwait(false);
            }
            catch
            {
                // 关闭失败不影响释放
            }

            _gate.Dispose();
            _dataLink.Dispose();
        }
    }
}
