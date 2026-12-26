using System;
using System.Threading;
using System.Threading.Tasks;
using DeviceLink.Requests;
using Microsoft.Extensions.Logging;

namespace DeviceLink.Pipeline
{
    /// <summary>
    /// 连接健康监测宿主能力 —— 由 <see cref="RequestScheduler"/> 提供给监测器，
    /// 把"监测策略"与"请求串行化/锁管理/探针执行"解耦。
    /// </summary>
    internal interface IConnectionHealthHost
    {
        /// <summary>调度器名称。</summary>
        string Name { get; }

        /// <summary>调度器配置。</summary>
        RequestSchedulerOptions Options { get; }

        /// <summary>设备功能校验探针（由设备层注入，可能为 null）。</summary>
        Func<CancellationToken, Task<bool>>? ProbeAsync { get; }

        /// <summary>当前连接状态（只读）。</summary>
        ConnectionState State { get; }

        /// <summary>切换连接状态并触发事件。</summary>
        void SetState(ConnectionState state, Exception? error = null);

        /// <summary>执行探针（带超时），异常/超时返回 false；调用方取消原样抛出。</summary>
        Task<bool> ExecuteProbeAsync(int timeoutMs, CancellationToken ct);

        /// <summary>在调度器串行化保护下打开数据链路（若尚未打开）。</summary>
        Task OpenConnectionAsync(CancellationToken ct);

        /// <summary>在调度器串行化保护下关闭数据链路（吞掉关闭异常）。</summary>
        Task CloseConnectionAsync();
    }

    /// <summary>
    /// 连接健康监测器 —— 单一职责：后台心跳周期管理与失效后的指数退避自动重连。
    ///
    /// 职责边界：
    /// · 本类只做定时循环、失败计数与状态迁移编排；
    /// · 探针执行、连接打开/关闭、锁管理由 <see cref="IConnectionHealthHost"/> 承担；
    /// · 未开启 <see cref="RequestSchedulerOptions.EnableHealthMonitor"/> 或未注入探针时不启动。
    /// </summary>
    internal sealed class ConnectionHealthMonitor
    {
        private readonly IConnectionHealthHost _host;
        private readonly ILogger _logger;

        private readonly object _monitorLock = new();
        private CancellationTokenSource? _monitorCts;
        private Task? _monitorTask;

        private long _lastActivityTicks;
        private int _failures;

        public ConnectionHealthMonitor(IConnectionHealthHost host, ILogger logger)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        /// <summary>记录一次成功的收发（用于 HealthCheckIdleOnly 的空闲判定）。</summary>
        public void NotifyActivity()
        {
            Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);
        }

        /// <summary>清零连续失败计数。</summary>
        public void ResetFailures()
        {
            Interlocked.Exchange(ref _failures, 0);
        }

        /// <summary>按需启动后台监测任务（幂等）。</summary>
        public void EnsureStarted()
        {
            if (!_host.Options.EnableHealthMonitor || _host.ProbeAsync == null) return;

            lock (_monitorLock)
            {
                if (_monitorTask != null && !_monitorTask.IsCompleted) return;

                var cts = new CancellationTokenSource();
                _monitorCts = cts;
                _monitorTask = Task.Run(() => MonitorLoopAsync(cts));
            }
        }

        /// <summary>停止后台监测任务（幂等）。</summary>
        public void Stop()
        {
            lock (_monitorLock)
            {
                if (_monitorCts == null) return;
                try { _monitorCts.Cancel(); } catch { }
                _monitorCts = null;
                _monitorTask = null;
            }
        }

        /// <summary>是否已处于空闲（距最近一次成功收发超过心跳周期）。</summary>
        private bool IsIdle(int intervalMs)
        {
            long last = Interlocked.Read(ref _lastActivityTicks);
            if (last == 0) return true;
            long elapsed = DateTime.UtcNow.Ticks - last;
            return elapsed >= TimeSpan.FromMilliseconds(intervalMs).Ticks;
        }

        /// <summary>后台监测主循环：Connected 时心跳；Faulted 时自动重连。</summary>
        private async Task MonitorLoopAsync(CancellationTokenSource cts)
        {
            var ct = cts.Token;
            var options = _host.Options;
            int interval = options.HealthCheckIntervalMs > 0 ? options.HealthCheckIntervalMs : 5000;

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(interval, ct).ConfigureAwait(false);

                    if (_host.State == ConnectionState.Connected)
                    {
                        if (options.HealthCheckIdleOnly && !IsIdle(interval))
                            continue;

                        bool ok = await _host.ExecuteProbeAsync(options.HealthCheckTimeoutMs, ct).ConfigureAwait(false);
                        if (ok)
                        {
                            ResetFailures();
                            continue;
                        }

                        int failures = Interlocked.Increment(ref _failures);
                        int threshold = options.HealthCheckFailureThreshold <= 0
                            ? 1 : options.HealthCheckFailureThreshold;

                        _logger.LogDebug("[{Scheduler}] 健康检查失败（{Failures}/{Threshold} 次）",
                            _host.Name, failures, threshold);

                        if (failures >= threshold)
                        {
                            _logger.LogWarning(
                                "[{Scheduler}] 连续健康检查失败 {Failures} 次，判定连接失效并准备重连",
                                _host.Name, failures);

                            await _host.CloseConnectionAsync().ConfigureAwait(false);
                            _host.SetState(ConnectionState.Faulted, new RequestConnectionException("健康检查失败"));
                        }
                        continue;
                    }

                    if (_host.State == ConnectionState.Faulted)
                        await ReconnectLoopAsync(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // 主动停止监测
            }
            finally
            {
                cts.Dispose();
            }
        }

        /// <summary>
        /// 自动重连循环：指数退避 → 物理连接 → 探针校验 → Connected。
        /// 校验不通过或连接失败都会回到 Faulted 并继续退避重试，直到成功或监测被停止。
        /// </summary>
        private async Task ReconnectLoopAsync(CancellationToken ct)
        {
            var options = _host.Options;
            int attempt = 0;
            while (!ct.IsCancellationRequested && _host.State == ConnectionState.Faulted)
            {
                int delayMs = options.GetReconnectDelayMs(attempt + 1);
                attempt++;
                await DelayAsync(delayMs, ct).ConfigureAwait(false);
                if (_host.State != ConnectionState.Faulted) break;

                _host.SetState(ConnectionState.Connecting);
                try
                {
                    await _host.OpenConnectionAsync(ct).ConfigureAwait(false);

                    _host.SetState(ConnectionState.Verifying);
                    bool verified = await _host.ExecuteProbeAsync(options.VerifyTimeoutMs, ct).ConfigureAwait(false);
                    if (!verified)
                    {
                        _logger.LogWarning("[{Scheduler}] 重连后功能校验失败（第 {Attempt} 次）", _host.Name, attempt);
                        await _host.CloseConnectionAsync().ConfigureAwait(false);
                        _host.SetState(ConnectionState.Faulted, new RequestConnectionException("重连后功能校验失败"));
                        continue;
                    }

                    ResetFailures();
                    _host.SetState(ConnectionState.Connected);
                    _logger.LogInformation("[{Scheduler}] 重连成功（第 {Attempt} 次尝试）", _host.Name, attempt);
                    return;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[{Scheduler}] 第 {Attempt} 次重连失败: {Error}", _host.Name, attempt, ex.Message);
                    await _host.CloseConnectionAsync().ConfigureAwait(false);
                    _host.SetState(ConnectionState.Faulted, ex);
                }
            }
        }

        private static async Task DelayAsync(int milliseconds, CancellationToken ct)
        {
            if (milliseconds <= 0) return;
            await Task.Delay(milliseconds, ct).ConfigureAwait(false);
        }
    }
}
