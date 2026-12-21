using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using DeviceLink.DataLink;
using DeviceLink.DeviceBase;
using DeviceLink.Device.ZQWL;
using DeviceLink.Device.DPSEX;
using DeviceLink.Pipeline;
using DeviceLink.Protocol;
using DeviceLink.Session;
using DeviceLink.Transport;
using Xunit;
using DeviceLink.Requests;

namespace DeviceLink.Tests
{
    /// <summary>
    /// 应用层事务重试测试 —— 锁定 DeviceBase 的统一重试边界：
    /// · 幂等读命令对通信异常/响应解析失败自动重试；
    /// · 写命令、不可重试错误、取消操作不重试。
    /// </summary>
    public class DeviceRetryTests
    {
        [Fact]
        public async Task Read_RetriesOnSessionTimeout_ThenSucceeds()
        {
            var session = new ScriptedSession(attempt =>
                attempt == 1
                    ? Task.FromException<byte[]>(new RequestTimeoutException("模拟超时"))
                    : Task.FromResult(new byte[] { 0x42 }));

            using var device = new TestDevice(session, new TestCodec())
            {
                RetryOptions = new DeviceLink.DeviceBase.RetryOptions { MaxAttempts = 3, DelayMs = 0 }
            };

            var result = await device.ReadAsync(Command.Read("READ"), raw => raw[0]);

            Assert.Equal(0x42, result);
            Assert.Equal(2, session.ReceiveCalls);
        }

        [Fact]
        public async Task Read_RetriesOnDecoderFailure_ThenSucceeds()
        {
            var session = new ScriptedSession(attempt =>
                Task.FromResult(new byte[] { (byte)attempt }));

            using var device = new TestDevice(session, new TestCodec())
            {
                RetryOptions = new DeviceLink.DeviceBase.RetryOptions { MaxAttempts = 3, DelayMs = 0 }
            };

            int decodeCalls = 0;
            var result = await device.ReadAsync(Command.Read("READ"), raw =>
            {
                decodeCalls++;
                if (raw[0] == 1)
                    throw new InvalidOperationException("响应内容无效");
                return raw[0];
            });

            Assert.Equal(2, result);
            Assert.Equal(2, decodeCalls);
            Assert.Equal(2, session.ReceiveCalls);
        }

        [Fact]
        public async Task Read_RespectsMaxAttempts_AndRethrowsLastCommunicationException()
        {
            var session = new ScriptedSession(_ =>
                Task.FromException<byte[]>(new RequestTimeoutException("模拟超时")));

            using var device = new TestDevice(session, new TestCodec())
            {
                RetryOptions = new DeviceLink.DeviceBase.RetryOptions { MaxAttempts = 3, DelayMs = 0 }
            };

            await Assert.ThrowsAsync<RequestTimeoutException>(() =>
                device.ReadAsync(Command.Read("READ"), raw => raw[0]));

            Assert.Equal(3, session.ReceiveCalls);
        }

        [Fact]
        public async Task Write_IsNeverRetried()
        {
            var session = new ScriptedSession(_ =>
                Task.FromException<byte[]>(new RequestTimeoutException("模拟超时")));

            using var device = new TestDevice(session, new TestCodec())
            {
                RetryOptions = new DeviceLink.DeviceBase.RetryOptions { MaxAttempts = 3, DelayMs = 0 }
            };

            await Assert.ThrowsAsync<RequestTimeoutException>(() =>
                device.WriteAsync(Command.Write("WRITE")));

            Assert.Equal(1, session.ReceiveCalls);
        }

        [Fact]
        public async Task Read_DoesNotRetryProtocolErrorResponse()
        {
            var session = new ScriptedSession(_ => Task.FromResult(new byte[] { 0x01 }));
            var codec = new TestCodec { ErrorResponse = true };

            using var device = new TestDevice(session, codec)
            {
                RetryOptions = new DeviceLink.DeviceBase.RetryOptions { MaxAttempts = 3, DelayMs = 0 }
            };

            await Assert.ThrowsAsync<DeviceProtocolException>(() =>
                device.ReadAsync(Command.Read("READ"), raw => raw[0]));

            // 设备明确返回错误响应：不是瞬时错误，重试无意义
            Assert.Equal(1, session.ReceiveCalls);
        }

        [Fact]
        public async Task Read_DoesNotRetryRequestConnectionException()
        {
            // 连接失败的重连归 RequestSchedulerOptions.MaxConnectRetries 负责，DeviceBase 不叠加重试
            var session = new ScriptedSession(_ =>
                Task.FromException<byte[]>(new RequestConnectionException("模拟连接失败")));

            using var device = new TestDevice(session, new TestCodec())
            {
                RetryOptions = new RetryOptions { MaxAttempts = 3, DelayMs = 0 }
            };

            await Assert.ThrowsAsync<RequestConnectionException>(() =>
                device.ReadAsync(Command.Read("READ"), raw => raw[0]));

            Assert.Equal(1, session.ReceiveCalls);
        }

        [Fact]
        public async Task Write_CanOptInToRetryWhenMarkedRetryable()
        {
            var session = new ScriptedSession(attempt =>
                attempt == 1
                    ? Task.FromException<byte[]>(new RequestTimeoutException("模拟超时"))
                    : Task.FromResult(new byte[] { 0x01 }));

            using var device = new TestDevice(session, new TestCodec())
            {
                RetryOptions = new RetryOptions { MaxAttempts = 2, DelayMs = 0 }
            };

            var command = Command.Write("WRITE");
            command.Retryable = true;
            var result = await device.WriteForResultAsync(command, raw => raw[0]);

            Assert.Equal(0x01, result);
            Assert.Equal(2, session.ReceiveCalls);
        }

        [Fact]
        public async Task Read_ExhaustedDecodeFailure_ThrowsDeviceDecodeException()
        {
            var session = new ScriptedSession(_ => Task.FromResult(new byte[] { 0x01 }));

            using var device = new TestDevice(session, new TestCodec())
            {
                RetryOptions = new RetryOptions { MaxAttempts = 2, DelayMs = 0 }
            };

            await Assert.ThrowsAsync<DeviceDecodeException>(() =>
                device.ReadAsync<int>(Command.Read("READ"), raw => { throw new FormatException("坏响应"); }));

            Assert.Equal(2, session.ReceiveCalls);
        }

        [Fact]
        public async Task Read_RetriesResponseValidationFailure_ThenSucceeds()
        {
            var session = new ScriptedSession(attempt =>
                Task.FromResult(new byte[] { (byte)attempt }));
            var codec = new TestCodec
            {
                Validate = raw => raw[0] == 2
            };

            using var device = new TestDevice(session, codec)
            {
                RetryOptions = new RetryOptions { MaxAttempts = 3, DelayMs = 0 }
            };

            var result = await device.ReadAsync(Command.Read("READ"), raw => raw[0]);

            Assert.Equal(2, result);
            Assert.Equal(2, session.ReceiveCalls);
        }

        [Fact]
        public async Task Read_Cancellation_IsNotRetried()
        {
            var session = new ScriptedSession(_ =>
                Task.FromException<byte[]>(new OperationCanceledException()));

            using var device = new TestDevice(session, new TestCodec())
            {
                RetryOptions = new DeviceLink.DeviceBase.RetryOptions { MaxAttempts = 3, DelayMs = 0 }
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                device.ReadAsync(Command.Read("READ"), raw => raw[0]));

            Assert.Equal(1, session.ReceiveCalls);
        }

        [Fact]
        public async Task ExecuteWithRetry_ForRawRead_RetriesDeviceException()
        {
            var session = new ScriptedSession(_ => Task.FromResult(Array.Empty<byte>()));
            using var device = new TestDevice(session, new TestCodec())
            {
                RetryOptions = new DeviceLink.DeviceBase.RetryOptions { MaxAttempts = 3, DelayMs = 0 }
            };

            int calls = 0;
            var result = await device.ExecuteRawReadAsync<int>(() =>
            {
                calls++;
                if (calls < 3)
                    throw new DeviceLink.DeviceBase.DeviceException("模拟响应帧无效");
                return 7;
            });

            Assert.Equal(7, result);
            Assert.Equal(3, calls);
        }

        [Fact]
        public void Device_ConstructorSettings_InjectsSchedulerAndRetryOptions()
        {
            var schedulerOptions = new RequestSchedulerOptions { MaxConnectRetries = 2, ReconnectDelayMs = 25 };
            var retryOptions = new RetryOptions { MaxAttempts = 4, DelayMs = 10 };
            var settings = new SerialPortSettings("COM_DEVICELINK_TEST")
            {
                RequestSchedulerOptions = schedulerOptions,
                RetryOptions = retryOptions
            };

            using var dpsex = new DPSEX(settings);
            Assert.Same(schedulerOptions, dpsex.RequestSchedulerOptions);
            Assert.Same(retryOptions, dpsex.RetryOptions);

            using var relay = new BNRC16(settings);
            Assert.Same(schedulerOptions, relay.RequestSchedulerOptions);
            Assert.Same(retryOptions, relay.RetryOptions);
        }

        [Fact]
        public void SerialPortSettings_Constructor_AcceptsRuntimeOptions()
        {
            var schedulerOptions = new RequestSchedulerOptions { MaxConnectRetries = 1 };
            var retryOptions = new RetryOptions { MaxAttempts = 2 };

            var settings = new SerialPortSettings(
                "COM3", 115200, 8, System.IO.Ports.StopBits.One, System.IO.Ports.Parity.None,
                schedulerOptions, retryOptions);

            Assert.Same(schedulerOptions, settings.RequestSchedulerOptions);
            Assert.Same(retryOptions, settings.RetryOptions);
        }

        [Fact]
        public void DeviceCommSettings_ShareSingleDataLinkAndSchedulerOptions()
        {
            // 串口配置保留历史默认超时 10000/100
            var serial = new SerialPortSettings("COM_DEVICELINK_TEST");
            Assert.Equal(10000, serial.ReceiveTimeoutMs);
            Assert.Equal(100, serial.ReceiveIdleTimeoutMs);

            // 转发属性必须直接读写同一个 DataLinkOptions 实例
            serial.ReceiveTimeoutMs = 1234;
            serial.ReceiveIdleTimeoutMs = 56;
            Assert.Equal(1234, serial.DataLinkOptions.ReceiveTimeoutMs);
            Assert.Equal(56, serial.DataLinkOptions.ReceiveIdleTimeoutMs);

            var custom = new DataLinkOptions { ReceiveTimeoutMs = 777, ReceiveIdleTimeoutMs = 33 };
            serial.DataLinkOptions = custom;
            Assert.Equal(777, serial.ReceiveTimeoutMs);
            Assert.Equal(33, serial.ReceiveIdleTimeoutMs);

            // TCP / 蓝牙沿用基类 DataLinkOptions 默认值 5000/50
            var tcp = new TcpSettings();
            Assert.Equal(5000, tcp.ReceiveTimeoutMs);
            Assert.Equal(50, tcp.ReceiveIdleTimeoutMs);

            var bluetooth = new BluetoothSettings();
            Assert.Equal(5000, bluetooth.ReceiveTimeoutMs);
            Assert.Equal(50, bluetooth.ReceiveIdleTimeoutMs);

            // 重连配置转发到 RequestSchedulerOptions，且所有配置类都可用
            var scheduler = new RequestSchedulerOptions { MaxConnectRetries = 3, ReconnectDelayMs = 25 };
            tcp.RequestSchedulerOptions = scheduler;
            Assert.Equal(3, tcp.MaxConnectRetries);
            Assert.Equal(25, tcp.ReconnectDelayMs);

            bluetooth.MaxConnectRetries = 2;
            Assert.Equal(2, bluetooth.RequestSchedulerOptions.MaxConnectRetries);
        }

        [Fact]
        public void LegacyTransportConstructors_StillBuildUsablePipelines()
        {
            // 旧串口/TCP 构造已统一走 DeviceCommSettings 装配路径，仍应生成可用管道并挂上调度器
            using var serialDevice = new DPSEX("COM_DEVICELINK_TEST", (byte)255);
            Assert.NotNull(serialDevice.RequestSchedulerOptions);

            using var tcpDevice = new DPSEX(IPAddress.Loopback, 10001);
            Assert.NotNull(tcpDevice.RequestSchedulerOptions);
        }

        private sealed class TestDevice : DeviceLink.DeviceBase.DeviceBase
        {
            public TestDevice(IRequestChannel session, IProtocolCodec codec) : base(session, codec)
            {
            }

            public Task<T> ReadAsync<T>(Command command, Func<byte[], T> decoder, CancellationToken ct = default)
                => SendForResultAsync(command, decoder, ct);

            public Task<byte[]> WriteAsync(Command command, CancellationToken ct = default)
                => SendAsync(command, ct);

            public Task<T> WriteForResultAsync<T>(Command command, Func<byte[], T> decoder, CancellationToken ct = default)
                => SendForResultAsync(command, decoder, ct);

            public Task<T> ExecuteRawReadAsync<T>(Func<T> action, CancellationToken ct = default)
                => ExecuteWithRetryAsync("原始读操作", _ => Task.FromResult(action()), ct);
        }

        private sealed class TestCodec : IProtocolCodec, IProtocolResponseValidator
        {
            public bool ErrorResponse { get; set; }
            public Func<byte[], bool>? Validate { get; set; }

            public bool ValidateResponse(byte[] raw, out string reason)
            {
                reason = string.Empty;
                if (Validate == null) return true;
                if (Validate(raw)) return true;
                reason = "模拟响应不匹配";
                return false;
            }

            public string ProtocolName => "Test";
            public bool PayloadIncludesTerminator => false;

            public byte[] Encode(Command command) => new byte[] { 0x01, 0x03 };

            public string DecodeText(byte[] raw) => BitConverter.ToString(raw);

            public bool IsErrorResponse(byte[] raw, out string errorMessage)
            {
                errorMessage = ErrorResponse ? "模拟设备错误" : string.Empty;
                return ErrorResponse;
            }
        }

        private sealed class ScriptedSession : IRequestChannel
        {
            private readonly Func<int, Task<byte[]>> _handler;

            public ScriptedSession(Func<int, Task<byte[]>> handler)
            {
                _handler = handler;
            }

            public int ReceiveCalls { get; private set; }

            public string Name => "ScriptedSession";
            public bool IsOpen => true;

            public Task OpenAsync(CancellationToken ct = default) => Task.CompletedTask;
            public Task CloseAsync() => Task.CompletedTask;

            public Task<byte[]> SendAndReceiveAsync(byte[] request, CancellationToken ct = default)
            {
                ReceiveCalls++;
                return _handler(ReceiveCalls);
            }

            public Task SendOnlyAsync(byte[] request, CancellationToken ct = default) => Task.CompletedTask;

            public Task<byte[]> ReceiveOnlyAsync(CancellationToken ct = default)
                => Task.FromResult(Array.Empty<byte>());

            public void Dispose() { }
            public ValueTask DisposeAsync() => default;
        }
    }
}
