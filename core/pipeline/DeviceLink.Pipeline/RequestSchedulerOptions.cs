using System;

namespace DeviceLink.Pipeline
{
    /// <summary>
    /// 应用层请求调度配置（供 <see cref="RequestScheduler"/> 使用）。
    ///
    /// 注意：这不是协议会话层配置；Modbus RTU / Modbus TCP / SCPI / ConST 等协议没有会话层。
    /// 只负责“请求确定未送达”时的安全重连重发、请求级超时与并发调度策略。
    /// MQTT 等真正有协议会话语义的实现使用各自的会话配置（如 MqttSessionOptions）。
    /// </summary>
    public class RequestSchedulerOptions
    {
        /// <summary>
        /// 请求级超时时间（毫秒）。0 表示禁用（默认），由数据链路层的 ReceiveTimeoutMs 控制超时。
        /// </summary>
        public int RequestTimeoutMs { get; set; } = 0;

        /// <summary>
        /// 连接建立失败或连接已断开时的最大重连次数。默认 0，失败即抛出。
        ///
        /// 只有"请求确定未送达"时才会重连重发：
        /// · 连接建立失败 → 请求尚未发出 → 重连后重发是安全的；
        /// · 已发出但读超时 → 设备可能已执行 → <b>不重发</b>，只断开连接。
        /// </summary>
        public int MaxConnectRetries { get; set; } = 0;

        /// <summary>重连间隔（毫秒），仅在 <see cref="MaxConnectRetries"/> 大于 0 时生效。</summary>
        public int ReconnectDelayMs { get; set; } = 300;

        /// <summary>
        /// 请求失败后是否关闭连接，使下一次调用重新建立连接。
        /// 默认 false。长连接设备（Modbus TCP、SCPI over TCP）在超时后建议开启，
        /// 避免在一条已被对端半关闭的 socket 上继续收发。
        /// </summary>
        public bool ReconnectOnFailure { get; set; } = false;
    }
}
