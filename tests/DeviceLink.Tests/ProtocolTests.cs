using System;
using System.Text;
using DeviceLink.Protocol;
using Xunit;

namespace DeviceLink.Tests
{
    /// <summary>
    /// 协议层测试
    /// </summary>
    public class ProtocolTests
    {
        [Fact]
        public void ConSTCodec_Encode_ReadCommand_ShouldEncodeCorrectly()
        {
            // Arrange
            var codec = new ConSTCodec(255);
            var command = Command.Read("MRMD");

            // Act
            var encoded = codec.Encode(command);

            // Assert
            var text = Encoding.ASCII.GetString(encoded);
            Assert.Equal("255:R:MRMD:\0", text);
        }

        [Fact]
        public void ConSTCodec_Encode_WriteCommand_ShouldEncodeCorrectly()
        {
            // Arrange
            var codec = new ConSTCodec(255);
            var command = Command.Write("OAV", "64");

            // Act
            var encoded = codec.Encode(command);

            // Assert
            var text = Encoding.ASCII.GetString(encoded);
            Assert.Equal("255:W:OAV:64:\0", text);
        }

        [Fact]
        public void ConSTCodec_DecodeText_ShouldDecodeCorrectly()
        {
            // Arrange
            var codec = new ConSTCodec(255);
            var data = Encoding.ASCII.GetBytes("255:F:MRMD:1.23456\0");

            // Act
            var text = codec.DecodeText(data);

            // Assert
            Assert.Equal("255:F:MRMD:1.23456", text);
        }

        [Fact]
        public void ConSTCodec_IsErrorResponse_ShouldDetectError()
        {
            // Arrange
            var codec = new ConSTCodec(255);
            var data = Encoding.ASCII.GetBytes("255:E:ERR_OVER\0");

            // Act
            bool isError = codec.IsErrorResponse(data, out var errorMessage);

            // Assert
            Assert.True(isError);
            Assert.Equal("ERR_OVER", errorMessage);
        }

        [Fact]
        public void ConSTCodec_IsErrorResponse_ShouldNotDetectSuccessAsError()
        {
            // Arrange
            var codec = new ConSTCodec(255);
            var data = Encoding.ASCII.GetBytes("255:F:MRMD:1.23456\0");

            // Act
            bool isError = codec.IsErrorResponse(data, out var errorMessage);

            // Assert
            Assert.False(isError);
            Assert.Empty(errorMessage);
        }

        [Fact]
        public void ConSTCodec_ExtractField_ShouldExtractCorrectly()
        {
            // Arrange
            var codec = new ConSTCodec(255);
            var data = Encoding.ASCII.GetBytes("255:F:MRMD:1.23456\0");

            // Act
            var field = codec.ExtractField(data, 3);

            // Assert
            Assert.Equal("1.23456", field);
        }

        [Fact]
        public void ConSTCodec_ExtractFields_ShouldExtractCorrectly()
        {
            // Arrange
            var codec = new ConSTCodec(255);
            var data = Encoding.ASCII.GetBytes("255:F:ORAN:0:100:G:0.05\0");

            // Act
            var fields = codec.ExtractFields(data, 3);

            // Assert
            Assert.Equal(4, fields.Length);
            Assert.Equal("0", fields[0]);
            Assert.Equal("100", fields[1]);
            Assert.Equal("G", fields[2]);
            Assert.Equal("0.05", fields[3]);
        }

        [Fact]
        public void ScpiCodec_Encode_ReadCommand_ShouldEncodeCorrectly()
        {
            // Arrange
            var codec = new ScpiCodec();
            var command = Command.Read("*IDN");

            // Act
            var encoded = codec.Encode(command);

            // Assert
            var text = Encoding.ASCII.GetString(encoded);
            Assert.Equal("*IDN?\n", text);
        }

        [Fact]
        public void ScpiCodec_Encode_WriteCommand_ShouldEncodeCorrectly()
        {
            // Arrange
            var codec = new ScpiCodec();
            var command = Command.Write("MEAS:VOLT", "DC");

            // Act
            var encoded = codec.Encode(command);

            // Assert
            var text = Encoding.ASCII.GetString(encoded);
            Assert.Equal("MEAS:VOLT DC\n", text);
        }

        [Fact]
        public void ScpiCodec_IsErrorResponse_ShouldDetectError()
        {
            // Arrange
            var codec = new ScpiCodec();
            var data = Encoding.ASCII.GetBytes("-100,\"Command error\"\n");

            // Act
            bool isError = codec.IsErrorResponse(data, out var errorMessage);

            // Assert
            Assert.True(isError);
            Assert.Equal("Command error", errorMessage);
        }

        [Fact]
        public void ScpiCodec_CRLF_Encode_ShouldAppendCRLF()
        {
            // Arrange
            var codec = new ScpiCodec("\r\n");
            var command = Command.Read("*IDN");

            // Act
            var encoded = codec.Encode(command);

            // Assert
            var text = Encoding.ASCII.GetString(encoded);
            Assert.Equal("*IDN?\r\n", text);
        }

        [Fact]
        public void ScpiCodec_CRLF_DecodeText_ShouldStripCRLF()
        {
            // Arrange
            var codec = new ScpiCodec("\r\n");
            var data = Encoding.ASCII.GetBytes("Manufacturer,Model,SN,FW\r\n");

            // Act
            var text = codec.DecodeText(data);

            // Assert
            Assert.Equal("Manufacturer,Model,SN,FW", text);
        }

        [Fact]
        public void ScpiCodec_CRLF_IsErrorResponse_ShouldDetectError()
        {
            // Arrange
            var codec = new ScpiCodec("\r\n");
            var data = Encoding.ASCII.GetBytes("-100,\"Command error\"\r\n");

            // Act
            bool isError = codec.IsErrorResponse(data, out var errorMessage);

            // Assert
            Assert.True(isError);
            Assert.Equal("Command error", errorMessage);
        }

        [Fact]
        public void ScpiCodec_CRLF_ExtractNumeric_ShouldWork()
        {
            // Arrange
            var codec = new ScpiCodec("\r\n");
            var data = Encoding.ASCII.GetBytes("1.2345\r\n");

            // Act
            var value = codec.ExtractNumeric(data);

            // Assert
            Assert.Equal(1.2345, value);
        }

        [Fact]
        public void ModbusRtuCodec_Encode_ReadCommand_ShouldEncodeCorrectly()
        {
            // Arrange
            var codec = new ModbusRtuCodec(1);
            var command = Command.Read("3.0.10");

            // Act
            var encoded = codec.Encode(command);

            // Assert
            // 编解码器只负责净载荷，CRC 由数据链路层 ModbusRtuFrameStrategy 追加
            Assert.Equal(6, encoded.Length); // 从站地址(1) + 功能码(1) + 地址(2) + 数量(2)
            Assert.Equal(1, encoded[0]); // 从站地址
            Assert.Equal(3, encoded[1]); // 功能码
        }

        [Fact]
        public void ModbusRtuCodec_Encode_HexCommandId_ShouldMatchDecimal()
        {
            // 0x28=40, 0x51A0=20896, 0x6=6，两种写法应编码出完全相同的帧
            var codec = new ModbusRtuCodec(1);

            var decimalFrame = codec.Encode(Command.Read("40.20896.6"));
            var hexFrame = codec.Encode(Command.Read("0x28.0x51A0.0x6"));

            Assert.Equal(decimalFrame, hexFrame);
        }

        [Fact]
        public void ModbusRtuCodec_Encode_StructuredReadCommand_ShouldMatchString()
        {
            var codec = new ModbusRtuCodec(1);

            var fromString = codec.Encode(Command.Read("40.20896.6"));
            var fromArgs = codec.Encode(Command.Read(0x28, 0x51A0, 6));

            Assert.Equal(fromString, fromArgs);
            Assert.Equal(0x28, fromArgs[1]);
            Assert.Equal(0x51, fromArgs[2]);
            Assert.Equal(0xA0, fromArgs[3]);
            Assert.Equal(0x00, fromArgs[4]);
            Assert.Equal(0x06, fromArgs[5]);
        }

        [Fact]
        public void ModbusRtuCodec_Encode_WriteCommand_WithHexIdAndPayload_ShouldEncodeCorrectly()
        {
            var codec = new ModbusRtuCodec(1);
            // F41: "功能码.地址.数量"，Parameters 为原始写入字节（此处均用 0x 前缀）
            var encoded = codec.Encode(Command.Write("0x29.0x51A0.0x2", "0x41", "0x42"));

            // frame: [slave][func][addr hi][addr lo][count hi][count lo][byteCount][payload...]
            Assert.Equal(0x29, encoded[1]);
            Assert.Equal(0x51, encoded[2]);
            Assert.Equal(0xA0, encoded[3]);
            Assert.Equal(0x02, encoded[5]);
            Assert.Equal(0x02, encoded[6]);
            Assert.Equal(0x41, encoded[7]);
            Assert.Equal(0x42, encoded[8]);
        }

        [Fact]
        public void ModbusRtuCodec_Encode_StructuredWriteCommand_ShouldMatchString()
        {
            var codec = new ModbusRtuCodec(1);

            var fromString = codec.Encode(Command.Write("41.20896", "2"));
            var fromArgs = codec.Encode(Command.Write(0x29, 0x51A0, "2"));

            Assert.Equal(fromString, fromArgs);
        }

        [Fact]
        public void ModbusRtuCodec_Encode_InvalidHexField_ShouldThrowProtocolException()
        {
            var codec = new ModbusRtuCodec(1);

            Assert.Throws<ProtocolException>(() => codec.Encode(Command.Read("0xZZ.0.1")));
        }

        [Fact]
        public void ModbusRtuCodec_IsErrorResponse_ShouldDetectResponseWithoutCrc()
        {
            // 经过数据链路层剥离 CRC 后，异常响应只剩 [地址][功能码|0x80][错误码] 3 字节
            var codec = new ModbusRtuCodec(1);
            var data = new byte[] { 1, 0x83, 0x02 };

            Assert.True(codec.IsErrorResponse(data, out var errorMessage));
            Assert.Equal("非法数据地址", errorMessage);
        }

        [Fact]
        public void ModbusRtuCodec_IsErrorResponse_ShouldDetectError()
        {
            // Arrange
            var codec = new ModbusRtuCodec(1);
            var data = new byte[] { 1, 0x83, 0x02, 0xC0, 0xF1 }; // 错误响应

            // Act
            bool isError = codec.IsErrorResponse(data, out var errorMessage);

            // Assert
            Assert.True(isError);
            Assert.Equal("非法数据地址", errorMessage);
        }
    }
}
