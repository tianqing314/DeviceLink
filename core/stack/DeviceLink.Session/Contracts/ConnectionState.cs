using System;

namespace DeviceLink.Requests
{
    /// <summary>
    /// 连接生命周期状态（由实现了 <see cref="IConnectionStateSource"/> 的请求通道维护，如
    /// <c>RequestScheduler</c> 与 <c>MqttSession</c>）。
    ///
    /// 状态语义：
    /// · <see cref="Disconnected"/>：未连接或已被显式关闭；
    /// · <see cref="Connecting"/>：正在建立物理/会话连接；
    /// · <see cref="Verifying"/>：连接已建立，正在执行设备功能校验（探针）；
    /// · <see cref="Connected"/>：连接可用；
    /// · <see cref="Faulted"/>：连接失效（连接失败/健康检查失败/IO 断链/对端断开），等待重建。
    /// </summary>
    public enum ConnectionState
    {
        /// <summary>未连接或已被显式关闭。</summary>
        Disconnected = 0,

        /// <summary>正在建立连接。</summary>
        Connecting = 1,

        /// <summary>连接已建立，正在执行设备功能校验。</summary>
        Verifying = 2,

        /// <summary>连接可用。</summary>
        Connected = 3,

        /// <summary>连接失效，等待重建。</summary>
        Faulted = 4
    }

    /// <summary>连接状态迁移事件参数。</summary>
    public sealed class ConnectionStateChangedEventArgs : EventArgs
    {
        /// <summary>迁移前的状态。</summary>
        public ConnectionState Previous { get; }

        /// <summary>迁移后的状态。</summary>
        public ConnectionState Current { get; }

        /// <summary>触发本次迁移的异常（如有）。</summary>
        public Exception? Error { get; }

        /// <summary>初始化连接状态迁移事件参数。</summary>
        /// <param name="previous">迁移前的状态</param>
        /// <param name="current">迁移后的状态</param>
        /// <param name="error">触发本次迁移的异常（可选）</param>
        public ConnectionStateChangedEventArgs(ConnectionState previous, ConnectionState current, Exception? error = null)
        {
            Previous = previous;
            Current = current;
            Error = error;
        }
    }
}
