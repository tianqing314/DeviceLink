using System;

namespace DeviceLink.Requests
{
    /// <summary>
    /// 连接状态可观测契约 —— 由请求通道按自身语义实现，向上层（如 <c>DeviceBase</c>）提供统一的连接状态与迁移事件。
    ///
    /// 实现说明：
    /// · <c>RequestScheduler</c>：状态机来自其连接生命周期管理（含 <see cref="ConnectionState.Verifying"/> 探针校验）；
    /// · <c>MqttSession</c>：协议会话自身的连接状态（建立/断开），不套用调度器的重连与心跳策略；
    /// · 其他请求通道可不实现，此时上层按 <see cref="ConnectionState.Disconnected"/> 处理。
    /// </summary>
    public interface IConnectionStateSource
    {
        /// <summary>当前连接状态（实现必须线程安全）。</summary>
        ConnectionState State { get; }

        /// <summary>连接状态迁移事件。处理器内不要阻塞；处理器异常由实现方记录并忽略。</summary>
        event EventHandler<ConnectionStateChangedEventArgs>? ConnectionStateChanged;
    }
}
