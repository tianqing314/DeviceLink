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
        /// 重连退避倍率（默认 2.0，即第 n 次重连等待 ReconnectDelayMs × 倍率^(n-1)）。
        /// 1.0 表示固定间隔；小于等于 0 时按 1.0 处理。
        /// </summary>
        public double ReconnectBackoffMultiplier { get; set; } = 2.0;

        /// <summary>重连退避上限（毫秒）。0 表示不限制，默认 30000。</summary>
        public int MaxReconnectDelayMs { get; set; } = 30000;

        /// <summary>
        /// 请求失败后是否关闭连接，使下一次调用重新建立连接。
        /// 默认 false。长连接设备（Modbus TCP、SCPI over TCP）在超时后建议开启，
        /// 避免在一条已被对端半关闭的 socket 上继续收发。
        /// </summary>
        public bool ReconnectOnFailure { get; set; } = false;

        /// <summary>
        /// 建立连接后的功能校验超时（毫秒）。0 表示不单独设置超时。
        /// 仅当调度器配置了 <see cref="RequestScheduler.ProbeAsync"/> 探针时生效。
        /// </summary>
        public int VerifyTimeoutMs { get; set; } = 2000;

        /// <summary>
        /// 是否启用连接健康监测（心跳 + 断线自动重连）。
        /// 默认 false 保持旧行为；需要长期无人值守运行时开启，并确保设备实现了探针。
        /// </summary>
        public bool EnableHealthMonitor { get; set; } = false;

        /// <summary>健康检查（心跳）周期（毫秒），默认 5000。</summary>
        public int HealthCheckIntervalMs { get; set; } = 5000;

        /// <summary>单次健康检查超时（毫秒），默认 2000。</summary>
        public int HealthCheckTimeoutMs { get; set; } = 2000;

        /// <summary>连续健康检查失败多少次判定连接失效，默认 2。小于等于 1 时按 1 处理。</summary>
        public int HealthCheckFailureThreshold { get; set; } = 2;

        /// <summary>
        /// 是否仅在没有近期业务收发时才发心跳（默认 true）。
        /// 业务请求成功本身即功能验证，避免与业务流量叠加。
        /// </summary>
        public bool HealthCheckIdleOnly { get; set; } = true;

        /// <summary>
        /// 计算第 <paramref name="attempt"/> 次重连（1 起）的退避等待时间（毫秒）。
        /// </summary>
        /// <param name="attempt">重连序号（1 表示第一次重连）</param>
        /// <returns>等待毫秒数</returns>
        public int GetReconnectDelayMs(int attempt)
        {
            if (ReconnectDelayMs <= 0) return 0;

            double multiplier = ReconnectBackoffMultiplier > 0 ? ReconnectBackoffMultiplier : 1.0;
            double delay = ReconnectDelayMs * Math.Pow(multiplier, Math.Max(0, attempt - 1));

            if (MaxReconnectDelayMs > 0 && delay > MaxReconnectDelayMs)
                delay = MaxReconnectDelayMs;

            if (delay <= 0) return 0;
            return delay >= int.MaxValue ? int.MaxValue : (int)Math.Round(delay);
        }
    }
}
