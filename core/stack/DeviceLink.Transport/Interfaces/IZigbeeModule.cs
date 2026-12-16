using System.Threading;
using System.Threading.Tasks;

namespace DeviceLink.Transport
{
    /// <summary>
    /// Zigbee 模块抽象 —— 只描述模块身份；具体配置能力由 <see cref="IZigbeeConfigurator"/> 承担。
    /// 模块的数据组帧/解析如确有协议格式，应实现为数据链路层的 IFrameStrategy，而不是混在传输层。
    /// </summary>
    public interface IZigbeeModule
    {
        /// <summary>模块名称（用于日志和调试），如 "XBee" / "CC2530" / "ZM32"</summary>
        string Name { get; }
    }

    /// <summary>Zigbee 模块初始化配置能力（AT 配置 / 私有配置指令），与 L1 字节传输分离。</summary>
    public interface IZigbeeConfigurator
    {
        /// <summary>对已打开的物理传输执行模块配置。</summary>
        /// <param name="transport">已打开的物理传输（通常为串口）</param>
        /// <param name="ct">取消令牌</param>
        Task ConfigureAsync(IPhysicalTransport transport, CancellationToken ct = default);
    }
}
