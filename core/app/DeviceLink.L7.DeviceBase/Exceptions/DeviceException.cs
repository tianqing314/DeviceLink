using System;

namespace DeviceLink.DeviceBase
{
    /// <summary>
    /// 设备异常
    /// </summary>
    public class DeviceException : Exception
    {
        /// <summary>
        /// 初始化设备异常
        /// </summary>
        public DeviceException() : base()
        {
        }

        /// <summary>
        /// 初始化设备异常
        /// </summary>
        /// <param name="message">错误消息</param>
        public DeviceException(string message) : base(message)
        {
        }

        /// <summary>
        /// 初始化设备异常
        /// </summary>
        /// <param name="message">错误消息</param>
        /// <param name="innerException">内部异常</param>
        public DeviceException(string message, Exception innerException) : base(message, innerException)
        {
        }
    }

    /// <summary>
    /// 设备协议错误响应异常 —— 设备已明确返回错误（如 Modbus 异常码）。
    /// 属于确定性错误，默认不参与应用层重试。
    /// </summary>
    public class DeviceProtocolException : DeviceException
    {
        /// <inheritdoc/>
        public DeviceProtocolException() : base() { }
        /// <inheritdoc/>
        public DeviceProtocolException(string message) : base(message) { }
        /// <inheritdoc/>
        public DeviceProtocolException(string message, Exception innerException) : base(message, innerException) { }
    }

    /// <summary>
    /// 设备响应解析异常 —— 收到的响应无法解析为有效业务数据。
    /// 对幂等读命令属于可重试的瞬时错误。
    /// </summary>
    public class DeviceDecodeException : DeviceException
    {
        /// <inheritdoc/>
        public DeviceDecodeException() : base() { }
        /// <inheritdoc/>
        public DeviceDecodeException(string message) : base(message) { }
        /// <inheritdoc/>
        public DeviceDecodeException(string message, Exception innerException) : base(message, innerException) { }
    }
}
