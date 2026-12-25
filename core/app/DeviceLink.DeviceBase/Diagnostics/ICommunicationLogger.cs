using System;

namespace DeviceLink.DeviceBase
{
    /// <summary>
    /// 设备通信日志记录器契约 —— 与协议无关的收发/错误/调试日志出口。
    ///
    /// 设备基类默认使用 <see cref="HtmlFileCommunicationLogger"/>（兼容既有 HTML 文件日志），
    /// 应用层或测试可通过替换 <c>DeviceBase.CommunicationLogger</c> 注入自定义实现
    /// （结构化日志、ILogger 适配、内存捕获等），设备层代码无需改动。
    /// </summary>
    public interface ICommunicationLogger
    {
        /// <summary>记录发送指令。</summary>
        /// <param name="deviceName">设备名称</param>
        /// <param name="commandId">逻辑命令 ID</param>
        /// <param name="commandKind">命令类型（Read/Write/NonQuery）</param>
        /// <param name="commandString">用于日志的文本视图</param>
        /// <param name="bytes">实际发送字节</param>
        void LogSend(string deviceName, string commandId, string commandKind, string commandString, byte[] bytes);

        /// <summary>记录接收响应。</summary>
        /// <param name="deviceName">设备名称</param>
        /// <param name="elapsedMs">本次请求耗时（毫秒）</param>
        /// <param name="responseBytes">响应字节</param>
        /// <param name="responseText">用于日志的文本视图</param>
        void LogReceive(string deviceName, long elapsedMs, byte[] responseBytes, string responseText);

        /// <summary>记录错误（可附带异常）。</summary>
        /// <param name="deviceName">设备名称</param>
        /// <param name="message">错误描述</param>
        /// <param name="exception">异常（可选）</param>
        void LogError(string deviceName, string message, Exception? exception = null);

        /// <summary>记录信息日志。</summary>
        /// <param name="deviceName">设备名称</param>
        /// <param name="message">信息文本</param>
        void LogInfo(string deviceName, string message);

        /// <summary>记录原始帧调试数据。</summary>
        /// <param name="deviceName">设备名称</param>
        /// <param name="direction">方向/描述（如 ">>> ..." / "&lt;&lt;&lt; ..."）</param>
        /// <param name="data">原始字节</param>
        void LogRaw(string deviceName, string direction, byte[] data);
    }

    /// <summary>
    /// 默认通信日志实现：适配既有静态 HTML 文件日志
    /// （<see cref="DeviceLink.Transport.CommunicationLogger"/>），保持落盘位置与格式不变。
    /// </summary>
    public sealed class HtmlFileCommunicationLogger : ICommunicationLogger
    {
        /// <summary>默认单例实例（与既有静态日志共享同一输出配置）。</summary>
        public static HtmlFileCommunicationLogger Instance { get; } = new();

        private HtmlFileCommunicationLogger()
        {
        }

        /// <inheritdoc/>
        public void LogSend(string deviceName, string commandId, string commandKind, string commandString, byte[] bytes)
            => DeviceLink.Transport.CommunicationLogger.LogSend(deviceName, commandId, commandKind, commandString, bytes);

        /// <inheritdoc/>
        public void LogReceive(string deviceName, long elapsedMs, byte[] responseBytes, string responseText)
            => DeviceLink.Transport.CommunicationLogger.LogReceive(deviceName, elapsedMs, responseBytes, responseText);

        /// <inheritdoc/>
        public void LogError(string deviceName, string message, Exception? exception = null)
            => DeviceLink.Transport.CommunicationLogger.LogError(deviceName, message, exception);

        /// <inheritdoc/>
        public void LogInfo(string deviceName, string message)
            => DeviceLink.Transport.CommunicationLogger.LogInfo(deviceName, message);

        /// <inheritdoc/>
        public void LogRaw(string deviceName, string direction, byte[] data)
            => DeviceLink.Transport.CommunicationLogger.LogRaw(deviceName, direction, data);
    }
}
