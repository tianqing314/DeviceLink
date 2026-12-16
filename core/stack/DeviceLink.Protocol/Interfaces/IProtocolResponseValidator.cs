namespace DeviceLink.Protocol
{
    /// <summary>
    /// 可选的响应校验契约 —— 协议编解码器可对收到的原始响应做语义一致性校验
    /// （如 Modbus TCP 的事务标识/单元标识匹配），校验失败时由 DeviceBase 在解码前拦截。
    /// </summary>
    public interface IProtocolResponseValidator
    {
        /// <summary>校验响应是否属于当前请求；不匹配返回 false 并给出原因。</summary>
        /// <param name="raw">收到的原始响应字节</param>
        /// <param name="reason">不匹配原因</param>
        /// <returns>true 表示响应可接受</returns>
        bool ValidateResponse(byte[] raw, out string reason);
    }
}
