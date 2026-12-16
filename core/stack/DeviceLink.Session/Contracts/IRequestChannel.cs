using System;
using System.Threading;
using System.Threading.Tasks;

namespace DeviceLink.Requests
{
    /// <summary>
    /// 请求/响应通道契约 —— 统一所有面向请求-响应的通信实现。
    ///
    /// 实现分两类：
    /// · <b>协议会话</b>：MQTT 等协议规范自身定义了会话语义的实现（<c>MqttSession</c>）；
    /// · <b>应用层基础设施</b>：框架的 <c>RequestScheduler</c>，为 Modbus RTU/SCPI 等
    ///   无会话层协议提供串行化、连接生命周期与安全重连。
    ///
    /// <b>线程安全契约（实现方必须满足）</b>：
    /// 同一个通道实例被多个线程并发调用时，实现必须自行串行化请求，
    /// 保证"一个请求对应一个响应"不会错配。调用方不需要自己加锁。
    ///
    /// <b>异常契约</b>：
    /// · 超时抛 <see cref="RequestTimeoutException"/>；
    /// · 连接无法建立抛 <see cref="RequestConnectionException"/>；
    /// · 其余失败抛 <see cref="RequestException"/>。
    /// </summary>
    public interface IRequestChannel : IDisposable, IAsyncDisposable
    {
        /// <summary>通道名称（用于日志）</summary>
        string Name { get; }

        /// <summary>通道是否已打开</summary>
        bool IsOpen { get; }

        /// <summary>打开通道</summary>
        /// <param name="ct">取消令牌</param>
        Task OpenAsync(CancellationToken ct = default);

        /// <summary>关闭通道</summary>
        Task CloseAsync();

        /// <summary>发送请求并等待响应。</summary>
        /// <param name="request">请求数据</param>
        /// <param name="ct">取消令牌</param>
        /// <returns>响应数据</returns>
        Task<byte[]> SendAndReceiveAsync(byte[] request, CancellationToken ct = default);

        /// <summary>单向发送（不等待响应）</summary>
        /// <param name="request">请求数据</param>
        /// <param name="ct">取消令牌</param>
        Task SendOnlyAsync(byte[] request, CancellationToken ct = default);

        /// <summary>仅接收（不发送命令，等待数据到达）</summary>
        /// <param name="ct">取消令牌</param>
        /// <returns>接收到的数据</returns>
        Task<byte[]> ReceiveOnlyAsync(CancellationToken ct = default);
    }
}
