using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DeviceLink.DataLink;
using DeviceLink.Device.DPSEX;
using DeviceLink.DeviceBase;
using DeviceLink.Pipeline;
using DeviceLink.Protocol;
using DeviceLink.Requests;
using DeviceLink.Session;
using DeviceLink.Tests.Helpers;
using DeviceLink.Transport;
using Xunit;

namespace DeviceLink.Tests
{
    /// <summary>
    /// 连接健康相关测试 —— 锁定：
    /// · 调度器状态机（Connecting/Verifying/Connected/Faulted）与指数退避；
    /// · 读阶段断链不被误判为"未送达"而重发；
    /// · 心跳失败后自动重连，并在重连后触发 DeviceBase.OnReconnectedAsync；
    /// · 设备层功能校验探针与 OpenAsync 校验；
    /// · 传输层真实断链语义（TCP 对端关闭 / 串口写未连接）。
    /// </summary>
    public class ConnectionHealthTests
    {
        // ─────────────────── 退避计算 ───────────────────

        [Fact]
        public void ReconnectDelay_UsesExponentialBackoffWithCap()
        {
            var options = new RequestSchedulerOptions
            {
                ReconnectDelayMs = 100,
                ReconnectBackoffMultiplier = 2.0,
                MaxReconnectDelayMs = 5000
            };

            Assert.Equal(100, options.GetReconnectDelayMs(1));
            Assert.Equal(200, options.GetReconnectDelayMs(2));
            Assert.Equal(400, options.GetReconnectDelayMs(3));

            options.MaxReconnectDelayMs = 250;
            Assert.Equal(250, options.GetReconnectDelayMs(3));

            options.MaxReconnectDelayMs = 0; // 不限制
            Assert.Equal(800, options.GetReconnectDelayMs(4));

            options.ReconnectBackoffMultiplier = 1.0; // 固定间隔
            Assert.Equal(100, options.GetReconnectDelayMs(5));
        }

        // ─────────────────── 状态机 ───────────────────

        [Fact]
        public async Task Scheduler_OpenAsync_RunsProbeAndTransitionsToConnected()
        {
            using var transport = new LoopbackTransport();
            var dataLink = new DirectDataLink(transport, new DelimiterFrameStrategy(new byte[] { 0 }));
            var options = new RequestSchedulerOptions { VerifyTimeoutMs = 100 };
            using var scheduler = new RequestScheduler(dataLink, options);

            int probes = 0;
            scheduler.ProbeAsync = _ =>
            {
                probes++;
                return Task.FromResult(true);
            };

            var states = new List<ConnectionState>();
            scheduler.ConnectionStateChanged += (_, e) =>
            {
                lock (states) states.Add(e.Current);
            };

            await scheduler.OpenAsync();

            Assert.Equal(ConnectionState.Connected, scheduler.State);
            Assert.True(scheduler.IsOpen);
            Assert.Equal(1, probes);
            Assert.Equal(new[]
            {
                ConnectionState.Connecting,
                ConnectionState.Verifying,
                ConnectionState.Connected
            }, states);
        }

        [Fact]
        public async Task Scheduler_OpenAsync_ProbeFailure_ClosesAndFaults()
        {
            using var transport = new LoopbackTransport();
            var dataLink = new DirectDataLink(transport, new DelimiterFrameStrategy(new byte[] { 0 }));
            var options = new RequestSchedulerOptions { VerifyTimeoutMs = 100 };
            using var scheduler = new RequestScheduler(dataLink, options);
            scheduler.ProbeAsync = _ => Task.FromResult(false);

            await Assert.ThrowsAsync<RequestConnectionException>(() => scheduler.OpenAsync());

            Assert.Equal(ConnectionState.Faulted, scheduler.State);
            Assert.False(scheduler.IsOpen);
        }

        [Fact]
        public async Task Scheduler_ReadFailureConnectionException_IsNotResent()
        {
            var transport = new FailingReadTransport();
            var dataLink = new DirectDataLink(transport, new DelimiterFrameStrategy(new byte[] { 0 }));
            using var scheduler = new RequestScheduler(dataLink, new RequestSchedulerOptions
            {
                MaxConnectRetries = 3,
                ReconnectDelayMs = 1,
                ReconnectOnFailure = false
            });

            await Assert.ThrowsAsync<RequestConnectionException>(
                () => scheduler.SendAndReceiveAsync(Encoding.ASCII.GetBytes("WRITE\0")));

            // 请求已写出，读阶段断链说明可能已送达：绝不重发（避免写命令执行两次）
            Assert.Equal(1, transport.WriteCount);
            Assert.Equal(ConnectionState.Faulted, scheduler.State);
            Assert.False(scheduler.IsOpen);
        }

        [Fact]
        public async Task Scheduler_MidWriteFailure_IsNotResent_AndFaults()
        {
            // 传输层在写调用中失败并把 IsOpen 置 false（模拟写出过程中断链/部分写出）
            var transport = new MidWriteFailureTransport();
            var dataLink = new DirectDataLink(transport, new DelimiterFrameStrategy(new byte[] { 0 }));
            using var scheduler = new RequestScheduler(dataLink, new RequestSchedulerOptions
            {
                MaxConnectRetries = 3,
                ReconnectDelayMs = 1,
                ReconnectOnFailure = false
            });

            await Assert.ThrowsAsync<RequestConnectionException>(
                () => scheduler.SendAndReceiveAsync(Encoding.ASCII.GetBytes("WRITE\0")));

            // 写入过程中失败属于"结果未知"：即使 IsOpen 已变 false 也不能重发
            Assert.Equal(1, transport.WriteCount);
            Assert.Equal(ConnectionState.Faulted, scheduler.State);
            Assert.False(scheduler.IsOpen);
        }

        // ─────────────────── 健康监测（心跳 + 自动重连） ───────────────────

        [Fact]
        public async Task Scheduler_HealthMonitor_DetectsFailureAndAutoReconnects()
        {
            using var transport = new LoopbackTransport();
            var dataLink = new DirectDataLink(transport, new DelimiterFrameStrategy(new byte[] { 0 }));
            var options = new RequestSchedulerOptions
            {
                EnableHealthMonitor = true,
                HealthCheckIntervalMs = 30,
                HealthCheckTimeoutMs = 100,
                HealthCheckFailureThreshold = 1,
                HealthCheckIdleOnly = false,
                ReconnectDelayMs = 10,
                MaxReconnectDelayMs = 20,
                ReconnectBackoffMultiplier = 1.0,
                VerifyTimeoutMs = 100,
                MaxConnectRetries = 0
            };
            using var scheduler = new RequestScheduler(dataLink, options);

            bool probeOk = true;
            scheduler.ProbeAsync = _ => Task.FromResult(probeOk);

            var faultedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var recoveredTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int faultedCount = 0;

            scheduler.ConnectionStateChanged += (_, e) =>
            {
                if (e.Current == ConnectionState.Faulted)
                {
                    Interlocked.Increment(ref faultedCount);
                    faultedTcs.TrySetResult(true);
                }
                else if (e.Current == ConnectionState.Connected && Volatile.Read(ref faultedCount) > 0)
                {
                    recoveredTcs.TrySetResult(true);
                }
            };

            await scheduler.OpenAsync();
            Assert.Equal(ConnectionState.Connected, scheduler.State);

            probeOk = false;
            Assert.Same(faultedTcs.Task, await Task.WhenAny(faultedTcs.Task, Task.Delay(3000)));

            probeOk = true;
            Assert.Same(recoveredTcs.Task, await Task.WhenAny(recoveredTcs.Task, Task.Delay(3000)));
            Assert.Equal(ConnectionState.Connected, scheduler.State);
        }

        [Fact]
        public async Task DeviceBase_OnReconnected_FiresAfterHealthMonitorReconnect()
        {
            var settings = new LoopbackSettings();
            settings.RequestSchedulerOptions.EnableHealthMonitor = true;
            settings.RequestSchedulerOptions.HealthCheckIntervalMs = 30;
            settings.RequestSchedulerOptions.HealthCheckTimeoutMs = 100;
            settings.RequestSchedulerOptions.HealthCheckFailureThreshold = 1;
            settings.RequestSchedulerOptions.HealthCheckIdleOnly = false;
            settings.RequestSchedulerOptions.ReconnectDelayMs = 10;
            settings.RequestSchedulerOptions.MaxReconnectDelayMs = 20;
            settings.RequestSchedulerOptions.ReconnectBackoffMultiplier = 1.0;
            settings.RequestSchedulerOptions.VerifyTimeoutMs = 100;

            using var device = new FlagProbeDevice(settings)
            {
                ProbeResult = true,
                ReconnectedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
            };

            await device.OpenAsync();
            Assert.Equal(ConnectionState.Connected, device.ConnectionState);

            var faultedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            device.ConnectionStateChanged += (_, e) =>
            {
                if (e.Current == ConnectionState.Faulted)
                    faultedTcs.TrySetResult(true);
            };

            device.ProbeResult = false;
            Assert.Same(faultedTcs.Task, await Task.WhenAny(faultedTcs.Task, Task.Delay(3000)));

            device.ProbeResult = true;
            Assert.Same(device.ReconnectedTcs.Task,
                await Task.WhenAny(device.ReconnectedTcs.Task, Task.Delay(3000)));

            Assert.Equal(1, device.ReconnectCount);
        }

        // ─────────────────── DeviceBase 功能校验 ───────────────────

        [Fact]
        public async Task DeviceBase_OpenAsync_SendsProbeCommand_AndPassesVerifyingState()
        {
            var settings = new LoopbackSettings
            {
                RequestSchedulerOptions = new RequestSchedulerOptions { VerifyTimeoutMs = 500 }
            };
            settings.DataLinkOptions.ReceiveTimeoutMs = 1000;
            settings.DataLinkOptions.ReceiveIdleTimeoutMs = 100;
            settings.Transport.OnSend += data =>
            {
                if (Encoding.ASCII.GetString(data).Contains("PING"))
                    settings.Transport.EnqueueReceive(Encoding.ASCII.GetBytes("OK\0"));
            };

            using var device = new ProbeCommandDevice(settings);
            var states = new List<ConnectionState>();
            device.ConnectionStateChanged += (_, e) =>
            {
                lock (states) states.Add(e.Current);
            };

            await device.OpenAsync();

            Assert.True(device.IsOpen);
            Assert.Equal(ConnectionState.Connected, device.ConnectionState);
            Assert.Equal(1, device.ProbeCalls);
            lock (states)
            {
                Assert.Contains(ConnectionState.Verifying, states);
                Assert.Equal(ConnectionState.Connected, states[states.Count - 1]);
            }
        }

        [Fact]
        public async Task DeviceBase_OpenAsync_ProbeTimeout_ClosesConnectionAndThrows()
        {
            var settings = new LoopbackSettings
            {
                RequestSchedulerOptions = new RequestSchedulerOptions { VerifyTimeoutMs = 120 }
            };
            settings.DataLinkOptions.ReceiveTimeoutMs = 5000;
            settings.DataLinkOptions.ReceiveIdleTimeoutMs = 100;
            // 不注入任何响应：探针超时

            using var device = new ProbeCommandDevice(settings);

            await Assert.ThrowsAsync<RequestConnectionException>(() => device.OpenAsync());

            Assert.False(device.IsOpen);
            Assert.Equal(ConnectionState.Faulted, device.ConnectionState);
        }

        [Fact]
        public async Task DeviceBase_NonSchedulerChannel_VerifiesOnOpen()
        {
            var session = new CountingSession(verifyOk: false);
            using var device = new ProbeCommandDevice2(session, verifyOk: false);

            await Assert.ThrowsAsync<RequestConnectionException>(() => device.OpenAsync());
            Assert.Equal(1, session.CloseCalls);
        }

        // ─────────────────── DPSEX 完整流程（探针 + 心跳 + 重连） ───────────────────

        [Fact]
        public async Task DPSEX_OpenAsync_UsesOverProbe_AndHeartbeatSendsPeriodically()
        {
            var settings = new LoopbackSettings();
            settings.DataLinkOptions.ReceiveTimeoutMs = 500;
            settings.DataLinkOptions.ReceiveIdleTimeoutMs = 50;
            settings.RequestSchedulerOptions.VerifyTimeoutMs = 500;
            settings.RequestSchedulerOptions.EnableHealthMonitor = true;
            settings.RequestSchedulerOptions.HealthCheckIntervalMs = 150;
            settings.RequestSchedulerOptions.HealthCheckTimeoutMs = 200;
            settings.RequestSchedulerOptions.HealthCheckFailureThreshold = 2;
            settings.RequestSchedulerOptions.HealthCheckIdleOnly = false;

            int overRequests = 0;
            settings.Transport.OnSend += data =>
            {
                if (Encoding.ASCII.GetString(data).Contains("OVER"))
                {
                    Interlocked.Increment(ref overRequests);
                    settings.Transport.EnqueueReceive(Encoding.ASCII.GetBytes("255:F:OVER:V1.0:\0"));
                }
            };

            using var dpsex = new DPSEX(settings);
            var states = new List<ConnectionState>();
            dpsex.ConnectionStateChanged += (_, e) =>
            {
                lock (states) states.Add(e.Current);
            };

            await dpsex.OpenAsync();

            Assert.Equal(ConnectionState.Connected, dpsex.ConnectionState);
            Assert.True(Volatile.Read(ref overRequests) >= 1);
            lock (states)
            {
                Assert.Contains(ConnectionState.Verifying, states);
                Assert.Equal(ConnectionState.Connected, states[states.Count - 1]);
            }

            // 无业务请求时心跳应自行再次发出 OVER 探针
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline && Volatile.Read(ref overRequests) < 2)
                await Task.Delay(20);

            Assert.True(Volatile.Read(ref overRequests) >= 2);
            Assert.Equal(ConnectionState.Connected, dpsex.ConnectionState);
        }

        [Fact]
        public async Task DPSEX_HeartbeatFailure_AutoReconnectsToConnected()
        {
            var settings = new LoopbackSettings();
            settings.DataLinkOptions.ReceiveTimeoutMs = 400;
            settings.DataLinkOptions.ReceiveIdleTimeoutMs = 50;
            settings.RequestSchedulerOptions.VerifyTimeoutMs = 150;
            settings.RequestSchedulerOptions.EnableHealthMonitor = true;
            settings.RequestSchedulerOptions.HealthCheckIntervalMs = 40;
            settings.RequestSchedulerOptions.HealthCheckTimeoutMs = 100;
            settings.RequestSchedulerOptions.HealthCheckFailureThreshold = 1;
            settings.RequestSchedulerOptions.HealthCheckIdleOnly = false;
            settings.RequestSchedulerOptions.ReconnectDelayMs = 10;
            settings.RequestSchedulerOptions.MaxReconnectDelayMs = 20;
            settings.RequestSchedulerOptions.ReconnectBackoffMultiplier = 1.0;

            bool respond = true;
            int overRequests = 0;
            settings.Transport.OnSend += data =>
            {
                if (Encoding.ASCII.GetString(data).Contains("OVER"))
                {
                    Interlocked.Increment(ref overRequests);
                    if (respond)
                        settings.Transport.EnqueueReceive(Encoding.ASCII.GetBytes("255:F:OVER:V1.0:\0"));
                }
            };

            using var dpsex = new DPSEX(settings);
            var faultedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var recoveredTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int faultedCount = 0;

            dpsex.ConnectionStateChanged += (_, e) =>
            {
                if (e.Current == ConnectionState.Faulted)
                {
                    Interlocked.Increment(ref faultedCount);
                    faultedTcs.TrySetResult(true);
                }
                else if (e.Current == ConnectionState.Connected && Volatile.Read(ref faultedCount) > 0)
                {
                    recoveredTcs.TrySetResult(true);
                }
            };

            await dpsex.OpenAsync();
            Assert.Equal(ConnectionState.Connected, dpsex.ConnectionState);

            respond = false; // 设备静默 / 断链
            Assert.Same(faultedTcs.Task, await Task.WhenAny(faultedTcs.Task, Task.Delay(4000)));

            respond = true; // 设备恢复
            Assert.Same(recoveredTcs.Task, await Task.WhenAny(recoveredTcs.Task, Task.Delay(4000)));
            Assert.Equal(ConnectionState.Connected, dpsex.ConnectionState);
            Assert.True(Volatile.Read(ref overRequests) >= 3);
        }

        // ─────────────────── 非调度器通道（MQTT 等）的连接状态可观测性 ───────────────────

        [Fact]
        public void MqttSession_ImplementsConnectionStateSource_WithDisconnectedInitialState()
        {
            using var session = new MqttSession(new MqttSessionOptions());
            var source = Assert.IsAssignableFrom<IConnectionStateSource>(session);

            Assert.Equal(ConnectionState.Disconnected, source.State);
            Assert.False(session.IsOpen);
        }

        [Fact]
        public async Task DeviceBase_NonSchedulerStateSource_IsObservable_AndTriggersOnReconnected()
        {
            var channel = new StatefulSession();
            using var device = new StateProbeDevice(channel)
            {
                ReconnectedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
            };

            var states = new List<ConnectionState>();
            device.ConnectionStateChanged += (_, e) =>
            {
                lock (states) states.Add(e.Current);
            };

            await device.OpenAsync();
            Assert.Equal(ConnectionState.Connected, device.ConnectionState);

            // 非主动断链：Faulted
            channel.SimulateFault();
            Assert.Equal(ConnectionState.Faulted, device.ConnectionState);

            // 重新 Open 成功后触发 OnReconnectedAsync
            await channel.ReconnectAsync();
            Assert.Equal(ConnectionState.Connected, device.ConnectionState);
            Assert.Same(device.ReconnectedTcs.Task,
                await Task.WhenAny(device.ReconnectedTcs.Task, Task.Delay(2000)));
            Assert.Equal(1, device.ReconnectCount);

            lock (states)
            {
                Assert.Contains(ConnectionState.Connecting, states);
                Assert.Contains(ConnectionState.Connected, states);
                Assert.Contains(ConnectionState.Faulted, states);
            }
        }

        [Fact]
        public async Task DeviceBase_CommunicationLogger_IsInjectable()
        {
            var logger = new CapturingCommunicationLogger();
            using var device = new ProbeCommandDevice2(new CountingSession(true), verifyOk: true)
            {
                CommunicationLogger = logger
            };

            await device.OpenAsync();

            Assert.Contains(logger.Infos, m => m.Contains("设备已打开"));
        }

        // ─────────────────── 传输层断链语义 ───────────────────

        [Fact]
        public async Task SerialTransport_WriteWhenClosed_ThrowsConnectionException()
        {
            using var transport = new SerialPortTransport("COM_DEVICELINK_NOT_EXIST");

            await Assert.ThrowsAsync<ConnectionException>(
                () => transport.WriteAsync(new byte[] { 1 }, 0, 1));
            Assert.False(transport.IsOpen);
        }

        [Fact]
        public async Task TcpTransport_WriteWhenNotConnected_ThrowsConnectionException()
        {
            using var transport = new TcpTransport("127.0.0.1", 1, connectTimeoutMs: 100);

            await Assert.ThrowsAsync<ConnectionException>(
                () => transport.WriteAsync(new byte[] { 1 }, 0, 1));
        }

        [Fact]
        public async Task TcpTransport_RemoteClose_MarksClosedAndThrowsConnectionException()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            using var transport = new TcpTransport("127.0.0.1", port, connectTimeoutMs: 2000);
            var acceptTask = listener.AcceptTcpClientAsync();
            await transport.ConnectAsync();
            using (var serverClient = await acceptTask)
            {
                Assert.True(transport.IsOpen);
            }

            // 服务端关闭连接：客户端必须识别 EOF，而不是把 0 字节当成"暂无数据"
            await Assert.ThrowsAsync<ConnectionException>(async () =>
            {
                var buffer = new byte[64];
                for (int i = 0; i < 20; i++)
                    await transport.ReadAsync(buffer, 0, buffer.Length);
            });

            Assert.False(transport.IsOpen);
            listener.Stop();
        }

        // ─────────────────── 测试替身 ───────────────────

        private sealed class FlagProbeDevice : DeviceLink.DeviceBase.DeviceBase
        {
            private volatile bool _probeResult = true;

            public FlagProbeDevice(LoopbackSettings settings) : base(settings, new SimpleCodec()) { }

            public bool ProbeResult { get => _probeResult; set => _probeResult = value; }
            public TaskCompletionSource<bool>? ReconnectedTcs { get; set; }
            public int ReconnectCount;

            protected override Task<bool> VerifyConnectionAsync(CancellationToken ct)
                => Task.FromResult(_probeResult);

            protected override Task OnReconnectedAsync(CancellationToken ct)
            {
                Interlocked.Increment(ref ReconnectCount);
                ReconnectedTcs?.TrySetResult(true);
                return Task.CompletedTask;
            }
        }

        private sealed class ProbeCommandDevice : DeviceLink.DeviceBase.DeviceBase
        {
            public ProbeCommandDevice(LoopbackSettings settings) : base(settings, new SimpleCodec()) { }

            public int ProbeCalls;

            protected override Task<bool> VerifyConnectionAsync(CancellationToken ct)
            {
                Interlocked.Increment(ref ProbeCalls);
                return SendProbeAsync(Command.Read("PING"), null, 200, ct);
            }
        }

        private sealed class ProbeCommandDevice2 : DeviceLink.DeviceBase.DeviceBase
        {
            private readonly bool _verifyOk;

            public ProbeCommandDevice2(IRequestChannel channel, bool verifyOk)
                : base(channel, new SimpleCodec())
            {
                _verifyOk = verifyOk;
            }

            protected override Task<bool> VerifyConnectionAsync(CancellationToken ct)
                => Task.FromResult(_verifyOk);
        }

        /// <summary>非调度器通道示例：自带连接状态源（模拟 MQTT 等协议会话）。</summary>
        private sealed class StatefulSession : IRequestChannel, IConnectionStateSource
        {
            private ConnectionState _state = ConnectionState.Disconnected;

            public string Name => "Stateful";
            public bool IsOpen => State == ConnectionState.Connected;
            public ConnectionState State => _state;
            public event EventHandler<ConnectionStateChangedEventArgs>? ConnectionStateChanged;

            private void SetState(ConnectionState next, Exception? error = null)
            {
                if (_state == next) return;
                var previous = _state;
                _state = next;
                ConnectionStateChanged?.Invoke(this, new ConnectionStateChangedEventArgs(previous, next, error));
            }

            public Task OpenAsync(CancellationToken ct = default)
            {
                SetState(ConnectionState.Connecting);
                SetState(ConnectionState.Connected);
                return Task.CompletedTask;
            }

            public Task CloseAsync()
            {
                SetState(ConnectionState.Disconnected);
                return Task.CompletedTask;
            }

            public void SimulateFault()
                => SetState(ConnectionState.Faulted, new RequestConnectionException("模拟断链"));

            public Task ReconnectAsync()
            {
                SetState(ConnectionState.Connecting);
                SetState(ConnectionState.Connected);
                return Task.CompletedTask;
            }

            public Task<byte[]> SendAndReceiveAsync(byte[] request, CancellationToken ct = default)
                => Task.FromResult(Array.Empty<byte>());

            public Task SendOnlyAsync(byte[] request, CancellationToken ct = default) => Task.CompletedTask;
            public Task<byte[]> ReceiveOnlyAsync(CancellationToken ct = default)
                => Task.FromResult(Array.Empty<byte>());

            public void Dispose() { }
            public ValueTask DisposeAsync() => default;
        }

        private sealed class StateProbeDevice : DeviceLink.DeviceBase.DeviceBase
        {
            public StateProbeDevice(IRequestChannel channel) : base(channel, new SimpleCodec()) { }

            public TaskCompletionSource<bool>? ReconnectedTcs { get; set; }
            public int ReconnectCount;

            protected override Task<bool> VerifyConnectionAsync(CancellationToken ct)
                => Task.FromResult(true);

            protected override Task OnReconnectedAsync(CancellationToken ct)
            {
                Interlocked.Increment(ref ReconnectCount);
                ReconnectedTcs?.TrySetResult(true);
                return Task.CompletedTask;
            }
        }

        /// <summary>捕获设备层日志的测试替身（验证日志注入化）。</summary>
        private sealed class CapturingCommunicationLogger : ICommunicationLogger
        {
            public List<string> Infos { get; } = new();

            public void LogSend(string deviceName, string commandId, string commandKind, string commandString, byte[] bytes) { }
            public void LogReceive(string deviceName, long elapsedMs, byte[] responseBytes, string responseText) { }
            public void LogError(string deviceName, string message, System.Exception? exception = null) { }
            public void LogInfo(string deviceName, string message) { lock (Infos) Infos.Add(message); }
            public void LogRaw(string deviceName, string direction, byte[] data) { }
        }

        private sealed class SimpleCodec : IProtocolCodec
        {
            public string ProtocolName => "Simple";
            public bool PayloadIncludesTerminator => false;

            public byte[] Encode(Command command) => Encoding.ASCII.GetBytes(command.Id);
            public string DecodeText(byte[] raw) => Encoding.ASCII.GetString(raw);
            public bool IsErrorResponse(byte[] raw, out string errorMessage)
            {
                errorMessage = string.Empty;
                return false;
            }
        }

        private sealed class CountingSession : IRequestChannel
        {
            public CountingSession(bool verifyOk) { }

            public string Name => "Counting";
            public bool IsOpen { get; private set; }
            public int CloseCalls { get; private set; }

            public Task OpenAsync(CancellationToken ct = default)
            {
                IsOpen = true;
                return Task.CompletedTask;
            }

            public Task CloseAsync()
            {
                IsOpen = false;
                CloseCalls++;
                return Task.CompletedTask;
            }

            public Task<byte[]> SendAndReceiveAsync(byte[] request, CancellationToken ct = default)
                => Task.FromResult(Array.Empty<byte>());

            public Task SendOnlyAsync(byte[] request, CancellationToken ct = default) => Task.CompletedTask;
            public Task<byte[]> ReceiveOnlyAsync(CancellationToken ct = default)
                => Task.FromResult(Array.Empty<byte>());

            public void Dispose() { }
            public ValueTask DisposeAsync() => default;
        }

        private sealed class FailingReadTransport : IPhysicalTransport
        {
            private bool _isOpen;

            public string Name => "FailingRead";
            public bool IsOpen => _isOpen;
            public int WriteCount { get; private set; }

            public Task ConnectAsync(CancellationToken ct = default)
            {
                _isOpen = true;
                return Task.CompletedTask;
            }

            public Task CloseAsync()
            {
                _isOpen = false;
                return Task.CompletedTask;
            }

            public Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct = default)
                => Task.FromException<int>(new ConnectionException("模拟读阶段断链"));

            public Task WriteAsync(byte[] data, int offset, int count, CancellationToken ct = default)
            {
                WriteCount++;
                return Task.CompletedTask;
            }

            public Task ClearReceiveBufferAsync(CancellationToken ct = default) => Task.CompletedTask;
            public void Dispose() { _isOpen = false; }
        }

        /// <summary>连接成功但写入调用中失败并把 IsOpen 置 false（模拟部分写出/中断链）。</summary>
        private sealed class MidWriteFailureTransport : IPhysicalTransport
        {
            private bool _isOpen;

            public string Name => "MidWriteFailure";
            public bool IsOpen => _isOpen;
            public int WriteCount { get; private set; }

            public Task ConnectAsync(CancellationToken ct = default)
            {
                _isOpen = true;
                return Task.CompletedTask;
            }

            public Task CloseAsync()
            {
                _isOpen = false;
                return Task.CompletedTask;
            }

            public Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct = default)
                => Task.FromResult(0);

            public Task WriteAsync(byte[] data, int offset, int count, CancellationToken ct = default)
            {
                WriteCount++;
                _isOpen = false;
                return Task.FromException(new ConnectionException("模拟写入过程中断链"));
            }

            public Task ClearReceiveBufferAsync(CancellationToken ct = default) => Task.CompletedTask;
            public void Dispose() { _isOpen = false; }
        }
    }
}
