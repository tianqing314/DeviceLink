using DeviceLink.DataLink;
using System;
using Xunit;

namespace DeviceLink.Tests.PS02
{
    /// <summary>
    /// ModbusOverCpplV3FrameStrategy 单元测试
    /// </summary>
    public class ModbusOverCpplV3FrameStrategyTests
    {
        private readonly ModbusOverCpplV3FrameStrategy _strategy = new ModbusOverCpplV3FrameStrategy();

        [Fact]
        public void BuildFrame_ShouldAppendModbusCrcInsideCppiData()
        {
            var payload = new byte[] { 0x01, 0x03, 0x00, 0x02, 0x00, 0x02 };
            var frame = _strategy.BuildFrame(payload);

            // CPPI V3 数据长度 = Modbus 数据(6) + Modbus CRC(2)
            ushort dataLen = (ushort)(frame[11] | (frame[12] << 8));
            Assert.Equal(payload.Length + ModbusCrc16.Size, dataLen);

            // 数据区末尾 2 字节应为 Modbus CRC（低字节在前）
            int dataStart = 14;
            ushort expectedCrc = ModbusCrc16.Compute(payload, 0, payload.Length);
            Assert.Equal((byte)(expectedCrc & 0xFF), frame[dataStart + payload.Length]);
            Assert.Equal((byte)((expectedCrc >> 8) & 0xFF), frame[dataStart + payload.Length + 1]);
        }

        [Fact]
        public void BuildParse_RoundTrip_ShouldRestorePayloadWithoutCrc()
        {
            var payload = new byte[] { 0x01, 0x28, 0x04, 0x3D, 0x4C, 0xCC, 0xCC };
            var frame = _strategy.BuildFrame(payload);

            bool parsed = _strategy.TryParseFrame(frame, out int frameLength, out byte[] parsedData);

            Assert.True(parsed);
            Assert.Equal(frame.Length, frameLength);
            Assert.Equal(payload, parsedData);
        }

        [Fact]
        public void BuildFrame_WithPayloadShorterThanTwoBytes_ShouldThrow()
        {
            Assert.Throws<ArgumentException>(() => _strategy.BuildFrame(new byte[] { 0x01 }));
        }

        [Fact]
        public void BuildFrame_NullData_ShouldThrowArgumentNullException()
        {
            Assert.Throws<ArgumentNullException>(() => _strategy.BuildFrame(null!));
        }

        [Fact]
        public void TryParseFrame_ShortConverterErrorResponse_ShouldPassThrough()
        {
            // 转接板只回 1 字节错误码时没有 Modbus CRC，组合策略必须原样交给上层识别错误码
            var inner = new CpplV3FrameStrategy();
            var rawFrame = inner.BuildRawFrame(0x0400, new byte[] { 0x6E });

            bool parsed = _strategy.TryParseFrame(rawFrame, out _, out byte[] data);

            Assert.True(parsed);
            Assert.Equal(new byte[] { 0x6E }, data);
        }

        [Fact]
        public void ModbusCrc16_TryVerifyAndStrip_ShouldRejectCorruptedData()
        {
            var payload = new byte[] { 0x01, 0x03, 0x04, 0x00, 0x64, 0x00, 0xC8 };
            var withCrc = ModbusCrc16.Append(payload);

            Assert.True(ModbusCrc16.TryVerifyAndStrip(withCrc, out byte[] stripped));
            Assert.Equal(payload, stripped);

            withCrc[1] ^= 0xFF;
            Assert.False(ModbusCrc16.TryVerifyAndStrip(withCrc, out _));
        }
    }
}
