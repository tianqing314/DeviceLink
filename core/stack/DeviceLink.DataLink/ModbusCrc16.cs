using System;

namespace DeviceLink.DataLink
{
    /// <summary>
    /// Modbus RTU CRC16 工具（多项式 0xA001，初值 0xFFFF，低字节在前）。
    ///
    /// Modbus 校验属于 Modbus 协议职责，集中在此提供，避免各帧策略/设备类各写一份。
    /// </summary>
    public static class ModbusCrc16
    {
        /// <summary>CRC 占用的字节数。</summary>
        public const int Size = 2;

        /// <summary>计算指定区间内数据的 Modbus CRC16。</summary>
        /// <param name="data">数据缓冲区</param>
        /// <param name="offset">起始偏移</param>
        /// <param name="length">参与计算的字节数</param>
        /// <returns>CRC16 值</returns>
        public static ushort Compute(byte[] data, int offset, int length)
        {
            if (data == null)
                throw new ArgumentNullException(nameof(data));
            if (offset < 0 || length < 0 || offset + length > data.Length)
                throw new ArgumentOutOfRangeException(nameof(length), "偏移或长度超出缓冲区范围");

            ushort crc = 0xFFFF;
            for (int i = offset; i < offset + length; i++)
            {
                crc ^= data[i];
                for (int j = 0; j < 8; j++)
                {
                    if ((crc & 0x0001) != 0)
                    {
                        crc >>= 1;
                        crc ^= 0xA001;
                    }
                    else
                    {
                        crc >>= 1;
                    }
                }
            }

            return crc;
        }

        /// <summary>
        /// 返回追加 Modbus CRC16（低字节在前、高字节在后）后的新数组。
        /// </summary>
        /// <param name="payload">不含 CRC 的数据</param>
        /// <returns>含 CRC 的新数组</returns>
        public static byte[] Append(byte[] payload)
        {
            if (payload == null)
                throw new ArgumentNullException(nameof(payload));

            var frame = new byte[payload.Length + Size];
            Array.Copy(payload, 0, frame, 0, payload.Length);

            ushort crc = Compute(payload, 0, payload.Length);
            frame[payload.Length] = (byte)(crc & 0xFF);
            frame[payload.Length + 1] = (byte)((crc >> 8) & 0xFF);
            return frame;
        }

        /// <summary>
        /// 校验末尾 2 字节 CRC16，成功时输出不含 CRC 的数据。
        /// </summary>
        /// <param name="frameWithCrc">末尾带 CRC 的完整数据</param>
        /// <param name="payload">不含 CRC 的数据</param>
        /// <returns>CRC 是否正确</returns>
        public static bool TryVerifyAndStrip(byte[] frameWithCrc, out byte[] payload)
        {
            payload = Array.Empty<byte>();
            if (frameWithCrc == null || frameWithCrc.Length < Size + 2)
                return false;

            int payloadLength = frameWithCrc.Length - Size;
            ushort received = (ushort)(frameWithCrc[payloadLength] | (frameWithCrc[payloadLength + 1] << 8));
            if (received != Compute(frameWithCrc, 0, payloadLength))
                return false;

            payload = new byte[payloadLength];
            Array.Copy(frameWithCrc, 0, payload, 0, payloadLength);
            return true;
        }
    }
}
