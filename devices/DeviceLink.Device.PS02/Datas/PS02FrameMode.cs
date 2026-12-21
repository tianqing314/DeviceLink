namespace DeviceLink.Device.PS02;

/// <summary>
/// PS02 通信承载模式。
/// </summary>
public enum PS02FrameMode
{
    /// <summary>
    /// 经转接板：Modbus RTU over CPPI V3（默认，保持原有行为）。
    /// </summary>
    CpplV3 = 0,

    /// <summary>
    /// 纯 Modbus RTU：PS02 从设备直连（串口或透传 TCP），不经过转接板。
    /// 该模式下转接板专属指令（扫描、通道恢复、原始帧转发等）不可用。
    /// </summary>
    ModbusRtu = 1
}
