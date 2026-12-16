using System;

namespace DeviceLink.DeviceBase
{
    /// <summary>
    /// 应用层事务重试配置。
    ///
    /// 说明：
    /// · 只对幂等的<b>读</b>命令默认生效（<see cref="DeviceLink.Protocol.CommandKind.Read"/>）；
    ///   写命令与单向命令默认绝不重试，避免重复执行设备动作；
    /// · 与 <c>RequestScheduler</c> 的"确定未送达才重连重发"不同，这里的重试针对
    ///   已发出但响应超时/坏帧/响应内容无效等瞬时通信与解析失败；
    /// · 是否属于可重试错误可由设备类重写 <c>DeviceBase.IsRetryableReadException</c> 定制。
    /// </summary>
    public sealed class RetryOptions
    {
        /// <summary>总尝试次数（含首次尝试），最小 1。默认 3。</summary>
        public int MaxAttempts { get; set; } = 3;

        /// <summary>重试间隔（毫秒），默认 500。</summary>
        public int DelayMs { get; set; } = 500;

        /// <summary>规范化后的尝试次数（至少 1 次）。</summary>
        internal int EffectiveMaxAttempts => MaxAttempts < 1 ? 1 : MaxAttempts;

        /// <summary>规范化后的重试间隔（不小于 0）。</summary>
        internal int EffectiveDelayMs => DelayMs < 0 ? 0 : DelayMs;
    }
}
