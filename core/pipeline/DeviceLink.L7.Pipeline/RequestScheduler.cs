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
    /// · <b>请求超时与异常映射</b>：把下层异常映射为统一的请求/会话异常；
    /// · <b>连接状态可观测</b>：实现 <see cref="IConnectionStateSource"/>，
    ///   由内部协作组件 <see cref="ConnectionStateMachine"/> 维护状态、<see cref="ConnectionHealthMonitor"/>
    ///   负责可选心跳与自动重连策略。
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
    public class RequestScheduler : IRequestChannel, IConnectionStateSource
    {
        private readonly IDataLink _dataLink;
        private readonly RequestSchedulerOptions _options;
        private readonly ILogger _logger;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private bool _disposed;

        /// <summary>连接状态持有与事件分发器（单一职责：状态与事件）。</summary>
        private readonly ConnectionStateMachine _stateMachine;

        /// <summary>连接健康监测器（单一职责：心跳循环与自动重连策略）。</summary>
        private readonly ConnectionHealthMonitor _healthMonitor;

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

            _stateMachine = new ConnectionStateMachine(() => Name, _logger);
            _healthMonitor = new ConnectionHealthMonitor(new HealthHost(this), _logger);
        }

        /// <inheritdoc/>
        public string Name { get; set; } = "RequestScheduler";

        /// <summary>当前请求调度配置（可在构造后调整重连/超时参数，对后续请求生效）。</summary>
        public RequestSchedulerOptions Options => _options;

        /// <inheritdoc/>
        public bool IsOpen => _dataLink.IsOpen;

        /// <inheritdoc/>
        public ConnectionState State => _stateMachine.State;

        /// <inheritdoc/>
        public event EventHandler<ConnectionStateChangedEventArgs>? ConnectionStateChanged
        {
            add => _stateMachine.StateChanged += value;
            remove => _stateMachine.StateChanged -= value;
        }

        /// <summary>
        /// 设备功能校验探针（由设备层注入，如 <c>DeviceBase</c> 的 <c>VerifyConnectionAsync</c>）。
        ///
        /// · 在 <see cref="OpenAsync"/> 与自动重连时用于 "Verifying" 状态的功能校验；
        /// · 在 <see cref="RequestSchedulerOptions.EnableHealthMonitor"/> 开启时作为周期性心跳；
        /// · 为 null 时不做功能校验，健康监测也不会启动。
        /// 探针会通过正常请求路径执行，不持有调度器锁，因此内部可以安全地调用设备发送方法。
        /// </summary>
        public Func<CancellationToken, Task<bool>>? ProbeAsync { get; set; }

        /// <inheritdoc/>
        public async Task OpenAsync(CancellationToken ct = default)
        {
            if (_dataLink.IsOpen && State == ConnectionState.Connected)
            {
                _healthMonitor.EnsureStarted();
                return;
            }

            await OpenAndVerifyAsync(ct).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async Task CloseAsync()
        {
            _healthMonitor.Stop();
            await _dataLink.CloseAsync().ConfigureAwait(false);
            SetState(ConnectionState.Disconnected);
        }

        /// <summary>
        /// 建立连接并执行功能校验（如已配置探针）。
        /// 校验失败时关闭连接、进入 Faulted 并抛出 <see cref="RequestConnectionException"/>。
        /// </summary>
        private async Task OpenAndVerifyAsync(CancellationToken ct)
        {
            SetState(ConnectionState.Connecting);
            try
            {
                await OpenUnderGateAsync(ct).ConfigureAwait(false);

                bool verified = true;
                if (ProbeAsync != null)
                {
                    SetState(ConnectionState.Verifying);
                    verified = await ExecuteProbeAsync(_options.VerifyTimeoutMs, ct).ConfigureAwait(false);
                }

                if (!verified)
                {
                    await CloseUnderGateAsync().ConfigureAwait(false);
                    var verifyError = new RequestConnectionException("连接已建立但设备功能校验失败");
                    SetState(ConnectionState.Faulted, verifyError);
                    throw verifyError;
                }

                _healthMonitor.ResetFailures();
                SetState(ConnectionState.Connected);
            }
            catch (RequestConnectionException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                await CloseUnderGateAsync().ConfigureAwait(false);
                SetState(ConnectionState.Disconnected);
                throw;
            }
            catch (Exception ex)
            {
                await CloseUnderGateAsync().ConfigureAwait(false);
                SetState(ConnectionState.Faulted, ex);
                throw;
            }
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
                        {
                            SetState(ConnectionState.Connecting);
                            try
                            {
                                await _dataLink.OpenAsync(ct).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception openEx)
                            {
                                // 连接建立失败：请求尚未发出，确定为"未送达"，
                                // 包装为 RequestNotSentException 供上层安全重连重发
                                throw new RequestNotSentException(
                                    $"连接未建立，请求未发送: {openEx.Message}", openEx);
                            }

                            if (!_dataLink.IsOpen)
                                throw new RequestNotSentException("连接未建立，请求未发送");
                        }

                        var response = await SendOnceAsync(request, ct).ConfigureAwait(false);

                        _healthMonitor.NotifyActivity();
                        if (State == ConnectionState.Connecting)
                        {
                            // 懒重连后的首个请求成功即功能验证通过；其余状态的 Connected 由状态机拥有者负责
                            _healthMonitor.ResetFailures();
                            SetState(ConnectionState.Connected);
                        }

                        return response;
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
                        // 注意：读响应阶段抛出的 ConnectionException 说明请求可能已送达，
                        // 不在此重发（避免写命令被执行两次）。
                        if (IsRequestNotDelivered(ex) && attempt < maxAttempts)
                        {
                            await SafeCloseAsync().ConfigureAwait(false);
                            int delayMs = _options.GetReconnectDelayMs(attempt);
                            _logger.LogDebug(
                                "[{Scheduler}] 将在 {Delay}ms 后重连重发（第 {Attempt}/{MaxAttempts} 次）",
                                Name, delayMs, attempt, maxAttempts);
                            await DelayAsync(delayMs, ct).ConfigureAwait(false);
                            continue;
                        }

                        bool connectionLost = IsConnectionLost(ex);
                        if (connectionLost)
                        {
                            await SafeCloseAsync().ConfigureAwait(false);
                            SetState(ConnectionState.Faulted, ex);
                        }
                        else if (_options.ReconnectOnFailure)
                        {
                            await SafeCloseAsync().ConfigureAwait(false);
                            SetState(ConnectionState.Disconnected, ex);
                        }
                        else if (State == ConnectionState.Connecting && _dataLink.IsOpen)
                        {
                            // 懒重连打开成功但本次请求非连接类失败（如响应超时），物理连接仍可用
                            SetState(ConnectionState.Connected, ex);
                        }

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
        /// 只有下层明确抛出 <see cref="RequestNotSentException"/> 才成立；
        /// 读阶段断链（<see cref="ConnectionException"/>）时请求可能已送达，一律不重发。
        /// </summary>
        private static bool IsRequestNotDelivered(Exception ex)
        {
            return ex is RequestNotSentException;
        }

        /// <summary>异常是否表示连接已经失效（需要进入 Faulted 并重建）。</summary>
        private static bool IsConnectionLost(Exception ex)
        {
            return ex is RequestNotSentException
                || ex is ConnectionException
                || ex is RequestConnectionException;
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

        /// <summary>在持有 <see cref="_gate"/> 的路径之外安全关闭连接。</summary>
        private async Task CloseUnderGateAsync()
        {
            try
            {
                await _gate.WaitAsync().ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            try
            {
                await SafeCloseAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>在持有 <see cref="_gate"/> 的路径之外打开连接（供健康监测重连使用）。</summary>
        private async Task OpenUnderGateAsync(CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!_dataLink.IsOpen)
                    await _dataLink.OpenAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>切换连接状态并触发 <see cref="ConnectionStateChanged"/>；进入 Connected 时确保监测已启动。</summary>
        private void SetState(ConnectionState next, Exception? error = null)
        {
            _stateMachine.Set(next, error, this);
            if (next == ConnectionState.Connected)
                _healthMonitor.EnsureStarted();
        }

        /// <summary>执行探针（带超时），异常/超时一律返回 false；调用方取消原样抛出。</summary>
        private async Task<bool> ExecuteProbeAsync(int timeoutMs, CancellationToken ct)
        {
            var probe = ProbeAsync;
            if (probe == null) return true;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeoutMs > 0)
                timeoutCts.CancelAfter(timeoutMs);

            try
            {
                return await probe(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("[{Scheduler}] 探针超时（{Timeout}ms）", Name, timeoutMs);
                return false;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[{Scheduler}] 探针异常: {Error}", Name, ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 健康监测宿主适配器：把 <see cref="ConnectionHealthMonitor"/> 与调度器的锁/探针/状态能力连接起来，
        /// 避免监测器直接依赖调度器的请求串行化细节。
        /// </summary>
        private sealed class HealthHost : IConnectionHealthHost
        {
            private readonly RequestScheduler _scheduler;

            public HealthHost(RequestScheduler scheduler)
            {
                _scheduler = scheduler;
            }

            public string Name => _scheduler.Name;
            public RequestSchedulerOptions Options => _scheduler.Options;
            public Func<CancellationToken, Task<bool>>? ProbeAsync => _scheduler.ProbeAsync;
            public ConnectionState State => _scheduler.State;

            public void SetState(ConnectionState state, Exception? error = null)
                => _scheduler.SetState(state, error);

            public Task<bool> ExecuteProbeAsync(int timeoutMs, CancellationToken ct)
                => _scheduler.ExecuteProbeAsync(timeoutMs, ct);

            public Task OpenConnectionAsync(CancellationToken ct)
                => _scheduler.OpenUnderGateAsync(ct);

            public Task CloseConnectionAsync()
                => _scheduler.CloseUnderGateAsync();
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
            _healthMonitor.Stop();
            _gate.Dispose();
            _dataLink.Dispose();
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            _healthMonitor.Stop();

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
