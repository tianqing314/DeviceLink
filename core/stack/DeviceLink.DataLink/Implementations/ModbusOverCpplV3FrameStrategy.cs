using System;

namespace DeviceLink.DataLink
{
    /// <summary>
    /// Modbus RTU over CPPI V3 组合帧策略。
    ///
    /// 拆分职责的原因：
    /// · <see cref="CpplV3FrameStrategy"/> 是通用的 CPPI V3 封装（帧头、CRC8、数据 CRC16），
    ///   载荷对它应当是不透明字节，不应知道上层是 Modbus 还是转接板私有指令；
    /// · Modbus RTU 的 CRC16 追加/剥离属于 Modbus 协议职责，由本组合策略完成，
    ///   避免把 Modbus 细节写死在 CPPI V3 帧策略里。
    ///
    /// 帧内数据布局：CPPI V3 数据区 = Modbus 数据（不含 CRC）+ Modbus CRC16（低字节在前）。
    /// </summary>
    public class ModbusOverCpplV3FrameStrategy : IFrameStrategy
    {
        private readonly CpplV3FrameStrategy _cpplV3;

        /// <summary>
        /// 创建组合帧策略
        /// </summary>
        /// <param name="cpplV3">内层 CPPI V3 帧策略；null 时使用默认地址与功能码</param>
        public ModbusOverCpplV3FrameStrategy(CpplV3FrameStrategy? cpplV3 = null)
        {
            _cpplV3 = cpplV3 ?? new CpplV3FrameStrategy();
        }

        /// <summary>内层 CPPI V3 帧策略（可用于发送/解析不含 Modbus 封装的转接板原始指令）。</summary>
        public CpplV3FrameStrategy CpplV3 => _cpplV3;

        /// <inheritdoc/>
        public string Name => "ModbusOverCpplV3";

        /// <inheritdoc/>
        public byte[] BuildFrame(byte[] data)
        {
            if (data == null)
                throw new ArgumentNullException(nameof(data));

            if (data.Length < 2)
                throw new ArgumentException("Modbus 数据至少需要包含设备地址和功能码", nameof(data));

            return _cpplV3.BuildFrame(ModbusCrc16.Append(data));
        }

        /// <inheritdoc/>
        public bool TryParseFrame(byte[] accumulated, out int frameLength, out byte[] frameData)
        {
            frameLength = 0;
            frameData = Array.Empty<byte>();

            if (!_cpplV3.TryParseFrame(accumulated, out int length, out byte[] dataWithCrc))
                return false;

            frameLength = length;

            if (dataWithCrc.Length > ModbusCrc16.Size)
            {
                // 转接板响应数据区末尾 2 字节为 Modbus CRC；
                // 保留既有约定：只负责剥离 CRC，响应首字节可能是转接板附加的 0x00，由设备解析层统一归一化。
                frameData = new byte[dataWithCrc.Length - ModbusCrc16.Size];
                Array.Copy(dataWithCrc, 0, frameData, 0, frameData.Length);
            }
            else
            {
                // 短应答（空应答或仅转接板错误码，如 1 字节错误码）没有 Modbus CRC，必须原样交给上层识别；
                // 若在这里丢弃，上层收不到错误码只能等到超时，现场表现为“无应答”。
                frameData = dataWithCrc;
            }

            return true;
        }
    }
}
