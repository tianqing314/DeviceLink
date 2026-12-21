using System;
using System.Globalization;
using System.Text;

namespace DeviceLink.Protocol
{
    /// <summary>
    /// Modbus RTU 协议编解码器。
    ///
    /// Modbus RTU 是一种二进制协议，常用于工业设备通信。
    /// 帧格式：[设备地址][功能码][数据...][CRC低字节][CRC高字节]
    ///
    /// 常用功能码：
    ///   0x03: 读保持寄存器
    ///   0x06: 写单个寄存器
    ///   0x10: 写多个寄存器
    ///   0x28: 读寄存器（PS02自定义 F40）
    ///   0x29: 写寄存器（PS02自定义 F41）
    /// </summary>
    public class ModbusRtuCodec : IProtocolCodec
    {
        private readonly byte _slaveAddress;

        /// <summary>
        /// 创建 Modbus RTU 协议编解码器
        /// </summary>
        /// <param name="slaveAddress">从站地址（1~247，默认1）</param>
        public ModbusRtuCodec(byte slaveAddress = 1)
        {
            _slaveAddress = slaveAddress;
        }

        /// <summary>当前配置的从站地址（供数据链路层做从站地址过滤）。</summary>
        public byte SlaveAddress => _slaveAddress;

        /// <inheritdoc/>
        public string ProtocolName => "ModbusRTU";

        /// <inheritdoc/>
        public bool PayloadIncludesTerminator => false;

        /// <inheritdoc/>
        public byte[] Encode(Command command)
        {
            // 解析命令ID，格式：功能码.寄存器地址.寄存器数量
            // 每个字段均支持十进制或 0x 前缀十六进制，
            // 例如："3.0.10"（十进制）等价于 "0x03.0x0000.0x0A"（十六进制）
            var parts = command.Id.Split('.');
            if (parts.Length < 2)
                throw new ProtocolException($"Modbus命令ID格式错误: {command.Id}，应为'功能码.寄存器地址[.寄存器数量]'");

            byte functionCode = ParseByte(parts[0]);
            ushort registerAddress = ParseUInt16(parts[1]);
            ushort registerCount;
            if (parts.Length >= 3)
            {
                registerCount = ParseUInt16(parts[2]);
            }
            else if (command.Parameters.Length > 0)
            {
                registerCount = ParseUInt16(command.Parameters[0]);
            }
            else
            {
                registerCount = 1;
            }

            var data = new byte[5]; // 功能码 + 地址(2字节) + 数量(2字节)
            data[0] = functionCode;
            data[1] = (byte)(registerAddress >> 8);   // 地址高字节
            data[2] = (byte)(registerAddress & 0xFF); // 地址低字节
            data[3] = (byte)(registerCount >> 8);     // 数量高字节
            data[4] = (byte)(registerCount & 0xFF);   // 数量低字节

            // 对于写入命令，添加写入数据
            if (functionCode == 0x06) // 写单个寄存器
            {
                if (command.Parameters.Length < 2)
                    throw new ProtocolException("写单个寄存器需要提供写入值");

                ushort value = ParseUInt16(command.Parameters[1]);
                data = new byte[6];
                data[0] = functionCode;
                data[1] = (byte)(registerAddress >> 8);
                data[2] = (byte)(registerAddress & 0xFF);
                data[3] = (byte)(value >> 8);
                data[4] = (byte)(value & 0xFF);
            }
            else if (functionCode == 0x10) // 写多个寄存器
            {
                if (command.Parameters.Length < 2)
                    throw new ProtocolException("写多个寄存器需要提供写入值");

                var values = new ushort[command.Parameters.Length - 1];
                for (int i = 1; i < command.Parameters.Length; i++)
                {
                    values[i - 1] = ParseUInt16(command.Parameters[i]);
                }

                int dataLength = 7 + values.Length * 2;
                data = new byte[dataLength];
                data[0] = functionCode;
                data[1] = (byte)(registerAddress >> 8);
                data[2] = (byte)(registerAddress & 0xFF);
                data[3] = (byte)(registerCount >> 8);
                data[4] = (byte)(registerCount & 0xFF);
                data[5] = (byte)(values.Length * 2); // 字节数

                for (int i = 0; i < values.Length; i++)
                {
                    data[6 + i * 2] = (byte)(values[i] >> 8);
                    data[7 + i * 2] = (byte)(values[i] & 0xFF);
                }
            }
            else if (functionCode == 0x29) // F41: 写寄存器（PS02自定义，支持原始数据写入）
            {
                // 命令格式：Command.Write("41.地址", "数据长度", "数据字节1", "数据字节2", ...)
                // 数值均支持十进制或 0x 前缀十六进制，或通过 Command.Data 传入原始字节数组
                byte[] payload;
                if (command.Data != null && command.Data.Length > 0)
                {
                    payload = command.Data;
                }
                else if (command.Parameters.Length >= 1)
                {
                    payload = new byte[command.Parameters.Length];
                    for (int i = 0; i < command.Parameters.Length; i++)
                    {
                        payload[i] = ParseByte(command.Parameters[i]);
                    }
                }
                else
                {
                    throw new ProtocolException("F41写寄存器需要提供数据");
                }

                data = new byte[6 + payload.Length];
                data[0] = functionCode;
                data[1] = (byte)(registerAddress >> 8);
                data[2] = (byte)(registerAddress & 0xFF);
                data[3] = (byte)(registerCount >> 8);
                data[4] = (byte)(registerCount & 0xFF);
                data[5] = (byte)payload.Length; // 数据字节数
                Array.Copy(payload, 0, data, 6, payload.Length);
            }

            // 组装原始数据：从站地址 + 功能码 + 数据（不含CRC）
            // CRC校验由数据链路层的 ModbusRtuFrameStrategy 负责
            var frame = new byte[1 + data.Length];
            frame[0] = _slaveAddress;
            Array.Copy(data, 0, frame, 1, data.Length);

            return frame;
        }

        /// <inheritdoc/>
        public string DecodeText(byte[] raw)
        {
            if (raw == null || raw.Length == 0)
                return string.Empty;

            var sb = new StringBuilder();
            for (int i = 0; i < raw.Length; i++)
            {
                sb.Append(raw[i].ToString("X2"));
                if (i < raw.Length - 1)
                    sb.Append(" ");
            }
            return sb.ToString();
        }

        /// <inheritdoc/>
        public bool IsErrorResponse(byte[] raw, out string errorMessage)
        {
            errorMessage = string.Empty;

            // 帧策略交给编解码器前已剥离 CRC，因此最小有效错误帧为
            // [从站地址][功能码|0x80][错误码] 共 3 字节。
            if (raw == null || raw.Length < 3)
                return false;

            // Modbus 错误响应：从站地址 + (功能码 | 0x80) + 错误码
            if ((raw[1] & 0x80) != 0)
            {
                byte errorCode = raw[2];
                errorMessage = errorCode switch
                {
                    0x01 => "非法功能码",
                    0x02 => "非法数据地址",
                    0x03 => "非法数据值",
                    0x04 => "从站设备故障",
                    0x05 => "确认",
                    0x06 => "从站设备忙",
                    0x08 => "存储奇偶性差错",
                    0x0A => "不可用网关路径",
                    0x0B => "网关目标设备响应失败",
                    _ => $"未知错误码: 0x{errorCode:X2}"
                };
                return true;
            }

            return false;
        }

        /// <summary>
        /// 从 Modbus 响应中提取寄存器值
        /// </summary>
        /// <param name="raw">原始响应数据</param>
        /// <returns>寄存器值数组</returns>
        public ushort[] ExtractRegisters(byte[] raw)
        {
            if (raw == null || raw.Length < 5)
                return Array.Empty<ushort>();

            // 响应格式：从站地址 + 功能码 + 字节数 + 数据... + CRC
            byte funcCode = raw[1];
            if (funcCode == 0x03 || funcCode == 0x28) // F03 读保持寄存器 / F40 读寄存器
            {
                int byteCount = raw[2];

                // 防御：字节数字段来自链路，不可信。缓冲区不足时直接返回空，
                // 绝不能带着越界风险去读 raw[3 + i * 2]。
                if (raw.Length < 3 + byteCount) return Array.Empty<ushort>();

                int registerCount = byteCount / 2;
                var registers = new ushort[registerCount];

                for (int i = 0; i < registerCount; i++)
                {
                    registers[i] = (ushort)((raw[3 + i * 2] << 8) | raw[4 + i * 2]);
                }

                return registers;
            }

            return Array.Empty<ushort>();
        }

        /// <summary>
        /// 解析命令中的 16 位数值字段：支持十进制（如 "40"）和 0x 前缀十六进制（如 "0x28"）。
        /// </summary>
        /// <param name="text">待解析文本</param>
        /// <returns>解析后的数值</returns>
        private static ushort ParseUInt16(string text)
        {
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (!ushort.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort hexValue))
                    throw new ProtocolException($"Modbus命令数值字段格式错误: {text}（应为十进制或 0x 前缀十六进制）");
                return hexValue;
            }

            if (!ushort.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort value))
                throw new ProtocolException($"Modbus命令数值字段格式错误: {text}（应为十进制或 0x 前缀十六进制）");
            return value;
        }

        /// <summary>
        /// 解析命令中的 8 位数值字段：支持十进制和 0x 前缀十六进制，并校验字节范围。
        /// </summary>
        /// <param name="text">待解析文本</param>
        /// <returns>解析后的字节值</returns>
        private static byte ParseByte(string text)
        {
            ushort value = ParseUInt16(text);
            if (value > byte.MaxValue)
                throw new ProtocolException($"Modbus命令数值字段超出字节范围: {text}");
            return (byte)value;
        }

    }
}
