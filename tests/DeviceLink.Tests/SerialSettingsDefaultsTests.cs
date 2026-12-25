using System.IO.Ports;
using DeviceLink.DataLink;
using DeviceLink.DeviceBase;
using DeviceLink.Transport;
using Xunit;

namespace DeviceLink.Tests
{
    /// <summary>
    /// 串口默认值锁定测试 —— 防止多套构造路径的隐含默认值再次漂移
    /// （例如从旧串口构造迁移到 SerialPortSettings 时丢失 StopBits/DTR/RTS）。
    /// </summary>
    public class SerialSettingsDefaultsTests
    {
        [Fact]
        public void SerialPortSettings_Default_IsStandardPreset()
        {
            var settings = new SerialPortSettings("COM3");

            Assert.Equal("COM3", settings.PortName);
            Assert.Equal(9600, settings.BaudRate);
            Assert.Equal(8, settings.DataBits);
            Assert.Equal(StopBits.One, settings.StopBits);
            Assert.Equal(Parity.None, settings.Parity);
            Assert.False(settings.DtrEnable);
            Assert.False(settings.RtsEnable);
            Assert.Equal(10000, settings.ReceiveTimeoutMs);
            Assert.Equal(100, settings.ReceiveIdleTimeoutMs);
            Assert.Equal(new byte[] { 0 }, settings.Delimiter);
        }

        [Fact]
        public void SerialPortSettings_CreateLegacy_PreservesLegacyHardwareDefaults()
        {
            var settings = SerialPortSettings.CreateLegacy(
                "COM7", 4800, 8, StopBits.Two, Parity.None);

            Assert.Equal("COM7", settings.PortName);
            Assert.Equal(4800, settings.BaudRate);
            Assert.Equal(8, settings.DataBits);
            Assert.Equal(StopBits.Two, settings.StopBits);
            Assert.Equal(Parity.None, settings.Parity);
            Assert.True(settings.DtrEnable);
            Assert.True(settings.RtsEnable);
            // 旧版链路层默认值：5000/50（不是 SerialPortSettings 构造默认的 10000/100）
            Assert.Equal(5000, settings.ReceiveTimeoutMs);
            Assert.Equal(50, settings.ReceiveIdleTimeoutMs);
            // 旧版未显式给分隔符时为空数组，交给协议推导
            Assert.Empty(settings.Delimiter);
        }

        [Fact]
        public void SerialPortSettings_CreateLegacy_RespectsExplicitOptions()
        {
            var frameStrategy = new DelimiterFrameStrategy(new byte[] { 0x0A });
            var linkOptions = new DataLinkOptions
            {
                ReceiveTimeoutMs = 1234,
                ReceiveIdleTimeoutMs = 56
            };

            var settings = SerialPortSettings.CreateLegacy(
                "COM1", 115200, 8, StopBits.One, Parity.Even,
                frameStrategy, new byte[] { 0x0D, 0x0A }, linkOptions);

            Assert.Same(frameStrategy, settings.FrameStrategy);
            Assert.Equal(new byte[] { 0x0D, 0x0A }, settings.Delimiter);
            Assert.Same(linkOptions, settings.DataLinkOptions);
            Assert.Equal(1234, settings.ReceiveTimeoutMs);
            Assert.Equal(56, settings.ReceiveIdleTimeoutMs);
        }

        [Fact]
        public void SerialPortSettings_CreateLegacy_DoesNotShareDataLinkOptionsBetweenInstances()
        {
            var a = SerialPortSettings.CreateLegacy("COM1", 9600, 8, StopBits.One, Parity.None);
            var b = SerialPortSettings.CreateLegacy("COM1", 9600, 8, StopBits.One, Parity.None);

            Assert.NotSame(a.DataLinkOptions, b.DataLinkOptions);

            a.ReceiveTimeoutMs = 999;
            Assert.Equal(999, a.ReceiveTimeoutMs);
            Assert.Equal(5000, b.ReceiveTimeoutMs);
        }
    }
}
