using System;
using DeviceLink.Requests;
using Microsoft.Extensions.Logging;

namespace DeviceLink.Pipeline
{
    /// <summary>
    /// 线程安全的连接状态持有与迁移事件分发器。
    ///
    /// 单一职责：只负责状态值、状态迁移去重与事件通知；
    /// 不参与请求串行化、重连策略或心跳调度（分别由 RequestScheduler 与 ConnectionHealthMonitor 负责）。
    /// </summary>
    internal sealed class ConnectionStateMachine
    {
        private readonly object _lock = new();
        private readonly Func<string> _nameAccessor;
        private readonly ILogger _logger;
        private ConnectionState _state = ConnectionState.Disconnected;

        public ConnectionStateMachine(Func<string> nameAccessor, ILogger logger)
        {
            _nameAccessor = nameAccessor ?? throw new ArgumentNullException(nameof(nameAccessor));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        /// <summary>当前状态（线程安全读取）。</summary>
        public ConnectionState State
        {
            get
            {
                lock (_lock)
                {
                    return _state;
                }
            }
        }

        /// <summary>状态迁移事件。</summary>
        public event EventHandler<ConnectionStateChangedEventArgs>? StateChanged;

        /// <summary>切换到目标状态并触发事件（状态未变化时不触发、不返回）。</summary>
        public void Set(ConnectionState next, Exception? error, object? sender)
        {
            ConnectionState previous;
            lock (_lock)
            {
                if (_state == next) return;
                previous = _state;
                _state = next;
            }

            string name = _nameAccessor();
            if (error != null)
                _logger.LogDebug(error, "[{Scheduler}] 连接状态: {Previous} → {Current}", name, previous, next);
            else
                _logger.LogDebug("[{Scheduler}] 连接状态: {Previous} → {Current}", name, previous, next);

            var handlers = StateChanged;
            if (handlers == null) return;

            var args = new ConnectionStateChangedEventArgs(previous, next, error);
            foreach (Delegate d in handlers.GetInvocationList())
            {
                try
                {
                    ((EventHandler<ConnectionStateChangedEventArgs>)d)(sender ?? this, args);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[{Scheduler}] ConnectionStateChanged 处理器异常（已忽略）", name);
                }
            }
        }
    }
}
