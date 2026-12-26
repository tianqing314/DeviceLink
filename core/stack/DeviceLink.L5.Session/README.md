# DeviceLink.Session

## 概述

`DeviceLink.Session` 提供通用的请求/响应通道契约，并承载**协议规范自身定义会话语义**的实现。

- **请求通道契约**：`DeviceLink.Requests.IRequestChannel` 与 `RequestException` / `RequestTimeoutException` / `RequestConnectionException`；
- **连接状态契约**：`DeviceLink.Requests.ConnectionState`、`ConnectionStateChangedEventArgs`、`IConnectionStateSource`（统一 `RequestScheduler` 与 `MqttSession` 的连接状态可观测性）；
- **协议会话实现**：`MqttSession`（MQTT 的 Clean Session / Keepalive / QoS 属于协议自身语义），使用 `MqttSessionOptions`；
- **应用层请求调度**：`RequestScheduler` 位于 `DeviceLink.Pipeline`，实现 `IRequestChannel` + `IConnectionStateSource`，为 Modbus RTU / SCPI / ConST 等无会话层协议提供串行化、连接生命周期与安全重连；它**不是协议 L5**，配置为 `RequestSchedulerOptions`。

## `IRequestChannel`

```csharp
public interface IRequestChannel : IDisposable, IAsyncDisposable
{
    string Name { get; }
    bool IsOpen { get; }
    Task OpenAsync(CancellationToken ct = default);
    Task CloseAsync();
    Task<byte[]> SendAndReceiveAsync(byte[] request, CancellationToken ct = default);
    Task SendOnlyAsync(byte[] request, CancellationToken ct = default);
    Task<byte[]> ReceiveOnlyAsync(CancellationToken ct = default);
}
```

异常契约：超时抛 `RequestTimeoutException`，连接不可用抛 `RequestConnectionException`，其余失败抛 `RequestException`。

## `IConnectionStateSource`

```csharp
public enum ConnectionState { Disconnected, Connecting, Verifying, Connected, Faulted }

public interface IConnectionStateSource
{
    ConnectionState State { get; }
    event EventHandler<ConnectionStateChangedEventArgs>? ConnectionStateChanged;
}
```

- `RequestScheduler` 与 `MqttSession` 均实现该接口，`DeviceBase` 面向接口订阅 `ConnectionState` / `ConnectionStateChanged` 并据此触发 `OnReconnectedAsync`，上层无需区分底层是调度器还是 MQTT 会话；
- 未实现该接口的其他请求通道，上层按 `Disconnected` 处理；
- 连接状态类型属于请求层契约（Session 程序集、`DeviceLink.Requests` 命名空间），不是 Pipeline 私有类型。

## `MqttSession`

- 构造：`MqttSession(MqttSessionOptions options, ILogger<MqttSession>? logger = null)`
  或 `MqttSession(brokerHost, brokerPort, requestTopic, responseTopic, logger?)`
- 功能：发布到 `RequestTopic` 并等待 `ResponseTopic` 响应；支持 TLS、用户名/密码认证、心跳保活；
- 不经过数据链路层（无帧策略），协议编码结果直接作为 MQTT 消息载荷；
- 实现 `IConnectionStateSource`：`OpenAsync` 发布 `Connecting → Connected`（失败/取消清理客户端后进入 `Faulted`/`Disconnected`），对端或网络断开时进入 `Faulted`，显式 `CloseAsync` 清理客户端并进入 `Disconnected`；不套用 `RequestScheduler` 的重连/心跳策略（MQTT 自身 KeepAlive 由协议客户端负责）。

## 配置

- `MqttSessionOptions`：MQTT 连接与会话配置；
- `RequestSchedulerOptions`（`DeviceLink.Pipeline`）：请求调度配置（重连、请求超时），不是协议会话配置。

## 使用示例

### MQTT 协议会话

```csharp
var options = new MqttSessionOptions
{
    BrokerHost = "192.168.1.50",
    BrokerPort = 1883,
    RequestTopic = "devicelink/request",
    ResponseTopic = "devicelink/response",
    RequestTimeoutMs = 5000
};

using var channel = new MqttSession(options);
await channel.OpenAsync();
var response = await channel.SendAndReceiveAsync(requestData);
```

### 串口直连（应用层请求调度）

```csharp
using DeviceLink.Pipeline;

var transport = new SerialPortTransport("COM3", 9600);
var frameStrategy = new DelimiterFrameStrategy(new byte[] { 0 });
using var dataLink = new DirectDataLink(transport, frameStrategy);

using var scheduler = new RequestScheduler(dataLink, new RequestSchedulerOptions
{
    RequestTimeoutMs = 1000
});
await scheduler.OpenAsync();
var response = await scheduler.SendAndReceiveAsync(request);
```

通常不需要手工创建 `RequestScheduler`：`CommunicationPipelineBuilder` 会自动为无会话协议挂载它，也可通过 `DeviceCommSettings` 构造函数注入配置。
