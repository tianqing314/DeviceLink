# DeviceLink.Pipeline

## 概述

`DeviceLink.Pipeline` 是 DeviceLink 框架的**通信管道构建器**，通过 Builder 模式将传输层、数据链路层、协议层（以及可选的协议会话）组合成完整的通信管道，并为无会话协议自动挂载应用层请求调度器 `RequestScheduler`。提供预定义配置，简化常见通信场景的初始化代码。

## 主要职责

1. **管道构建** - 通过 Builder 模式构建通信管道
2. **层组合** - 灵活组合各层组件，支持跳过中间层
3. **预定义配置** - 提供常用通信场景的开箱即用配置（串口 / TCP / Modbus RTU / SCPI / MQTT）
4. **自动组装** - 自动创建缺失的中间层（如自动推导数据链路层帧策略、自动挂载应用层 `RequestScheduler`）
5. **资源管理** - 管理管道生命周期和资源释放
6. **请求调度与连接健康** - `RequestScheduler` 负责请求串行化、连接生命周期、状态机、安全重连与可选心跳

## 关键接口/类

### `CommunicationPipelineBuilder`

通信管道构建器，使用链式 API：

| 方法 | 描述 |
|------|------|
| `UseTransport(IPhysicalTransport)` | 设置物理传输层 |
| `UseDataLink(IFrameStrategy, DataLinkOptions? options = null)` | 设置数据链路层（通过帧策略自动创建，需先设置传输层） |
| `UseDataLinkOptions(DataLinkOptions)` | 只配置数据链路层参数，帧策略留给框架按协议推导 |
| `UseDataLink(IDataLink)` | 直接注入数据链路层 |
| `UseRequestChannel(IRequestChannel)` | 设置请求通道（协议会话如 `MqttSession`） |
| `UseRequestSchedulerOptions(RequestSchedulerOptions)` | 配置自动创建的 `RequestScheduler` 的调度参数（不能与 `UseRequestChannel` 同用） |
| `UseProtocol(IProtocolCodec)` | 设置协议层 |
| `UseLoggerFactory(ILoggerFactory)` | 设置日志工厂 |
| `Build()` | 构建通信管道 |

**`Build()` 自动组装逻辑**:

1. 若未设置请求通道：
   - 已设置数据链路层 → 自动创建应用层调度器 `RequestScheduler(dataLink)`
   - 已设置传输层 → 按协议推导帧策略并创建 `DirectDataLink` + `RequestScheduler`
   - 两者均未设置 → 抛 `InvalidOperationException("必须设置物理传输层或会话层")`
   - `RequestScheduler` 是框架基础设施，不计入协议堆栈；协议会话（如 MQTT）仍需显式提供
2. 若未设置协议层 → 抛 `InvalidOperationException("必须设置协议层")`

### `CommunicationPipeline`

通信管道，封装完整的通信栈：

| 属性/方法 | 描述 |
|-----------|------|
| `Transport` | 物理传输层（可能为 null，如 MQTT 管道） |
| `DataLink` | 数据链路层（可能为 null，如 MQTT 管道） |
| `RequestChannel` | 请求通道（框架 `RequestScheduler` 或协议会话如 `MqttSession`）；打开/关闭与收发一律通过它执行 |
| `Protocol` | 协议层 |
| `LoggerFactory` | 日志工厂（可能为 null） |
| `Dispose()` / `DisposeAsync()` | 释放资源。所有权链：请求通道 → DataLink → Transport；仅当没有 DataLink 时 Pipeline 才直接释放 Transport |

> **协议编码不在这里做。** 管道只处理字节；"逻辑命令 → 字节"与"错误码判定"属于设备层
> （`DeviceBase.SendAsync` 会调用 `IProtocolCodec` 并抛 `DeviceException`）。
> 历史上这里还有 `OpenAsync` / `CloseAsync` / `SendAndReceiveAsync` / `SendCommandAsync`，
> 与 `RequestChannel` / `DeviceBase.SendAsync` 重复实现且全仓库无人调用 —— 已删除；
> 打开、关闭与收发统一走 `pipeline.RequestChannel`。

> **注意**: `CommunicationPipeline` 的构造函数是 `internal`，只能通过 `CommunicationPipelineBuilder.Build()` 创建，不能直接 `new`。

### `RequestScheduler` 与连接状态 / 健康监测

`RequestScheduler`（实现 `IRequestChannel` + `IConnectionStateSource`）是应用层基础设施，不是协议 L5。内部按职责拆分为协作组件：

| 组件 | 职责 |
|------|------|
| `RequestScheduler` | 请求串行化（`_gate`）、连接建立/关闭、超时映射、安全重连重发、探针执行（带超时）、宿主适配 |
| `ConnectionStateMachine`（internal） | 线程安全状态持有与 `ConnectionStateChanged` 事件分发，不参与任何调度/重连策略 |
| `ConnectionHealthMonitor`（internal） | 心跳周期循环（`EnableHealthMonitor`）与失效后的指数退避自动重连；通过 `IConnectionHealthHost` 回调宿主完成打开/关闭/探针/状态迁移 |

连接状态类型（`ConnectionState`、`ConnectionStateChangedEventArgs`、`IConnectionStateSource`）位于 `DeviceLink.Requests`（Session 程序集），由 `RequestScheduler` 与 `MqttSession` 共同实现，`DeviceBase` 面向接口订阅。

状态：`Disconnected → Connecting → Verifying → Connected`，失败/断链进入 `Faulted`。`Verifying` 仅在配置了 `ProbeAsync`（由 `DeviceBase` 注入 `VerifyConnectionAsync`）时执行一次探针；探针通过正常请求路径执行、不在调度器锁内，避免重入死锁。

`RequestSchedulerOptions` 默认值（完整说明见 `docs/架构概述.md`、`docs/DeviceLink连接方式总览.html`）：

- 请求/重连：`RequestTimeoutMs=0`、`MaxConnectRetries=0`、`ReconnectDelayMs=300`、`ReconnectBackoffMultiplier=2.0`、`MaxReconnectDelayMs=30000`、`ReconnectOnFailure=false`；
- 校验/心跳：`VerifyTimeoutMs=2000`、`EnableHealthMonitor=false`、`HealthCheckIntervalMs=5000`、`HealthCheckTimeoutMs=2000`、`HealthCheckFailureThreshold=2`、`HealthCheckIdleOnly=true`。

重发判据：只有 `RequestNotSentException`（连接建立失败/写前已知未发送）允许重连重发；读阶段 `ConnectionException` 与写入过程中抛出的异常均按“可能已送达/结果未知”处理，不重发。

## 依赖关系

- **项目依赖**（引用所有 Core 层项目）:
  - `DeviceLink.Transport` - 物理传输层
  - `DeviceLink.DataLink` - 数据链路层
  - `DeviceLink.Session` - 请求通道契约与协议会话实现（MQTT）
  - `DeviceLink.Protocol` - 协议层
- **NuGet 依赖**:
  - `Microsoft.Extensions.Logging.Abstractions` 6.0.0 - 日志抽象

## 使用示例

### 自定义管道构建

```csharp
// ConST 串口通信
var pipeline = new CommunicationPipelineBuilder()
    .UseTransport(new SerialPortTransport("COM3", 9600))
    .UseDataLink(new DelimiterFrameStrategy(new byte[] { 0 }))
    .UseProtocol(new ConSTCodec(255))
    .Build();

await pipeline.RequestChannel.OpenAsync();
var response = await pipeline.RequestChannel.SendAndReceiveAsync(Encoding.ASCII.GetBytes("PRES?"));
await pipeline.RequestChannel.CloseAsync();
```

### Modbus RTU 管道

```csharp
using var pipeline = new CommunicationPipelineBuilder()
    .UseTransport(new SerialPortTransport("COM3", 9600))
    .UseProtocol(new ModbusRtuCodec(1))   // 帧策略自动推导为 ModbusRtuFrameStrategy
    .Build();
await pipeline.RequestChannel.OpenAsync();
// Modbus RTU 读保持寄存器：从站 1 / 功能码 03 / 起始 0x000A / 数量 1 / CRC16
var response = await pipeline.RequestChannel.SendAndReceiveAsync(
    new byte[] { 0x01, 0x03, 0x00, 0x0A, 0x00, 0x01, 0x65, 0xC9 });
```

### MQTT 管道

```csharp
// MQTT 管道跳过传输层和数据链路层，直接使用 MQTT 会话
var session = new MqttSession(new MqttSessionOptions
{
    BrokerHost = "192.168.1.50",
    BrokerPort = 1883,
    RequestTopic = "devicelink/request",
    ResponseTopic = "devicelink/response"
});
using var pipeline = new CommunicationPipelineBuilder()
    .UseRequestChannel(session)
    .UseProtocol(new ConSTCodec(255))
    .Build();
await pipeline.RequestChannel.OpenAsync();
var response = await pipeline.RequestChannel.SendAndReceiveAsync(Encoding.ASCII.GetBytes("PRES?"));
```

## 设计原则

1. **Builder 模式** - 链式 API，清晰直观
2. **灵活组合** - 支持跳过中间层，适应不同通信场景
3. **开箱即用** - 预定义配置覆盖常见场景
4. **自动推导** - 自动创建缺失的中间层
5. **资源管理** - 实现 `IDisposable`，确保资源正确释放

## 注意事项

1. 必须设置协议层，否则 `Build()` 会抛出异常
2. 必须设置物理传输层或请求通道，否则 `Build()` 会抛出异常
3. 如果未设置请求通道，会根据已设置的传输层/数据链路层自动挂载 `RequestScheduler`
4. 如果未设置数据链路层（帧策略），会通过 `ProtocolRegistry` 按协议自动推导；未登记协议会抛 `InvalidOperationException`，**不做静默兜底**
5. `UseDataLink(IFrameStrategy)` 依赖先设置传输层，否则会抛异常
6. `Dispose()` 会释放请求通道和 Transport；MQTT 管道（无 Transport）仅释放通道
7. 使用完毕后应及时释放管道资源
