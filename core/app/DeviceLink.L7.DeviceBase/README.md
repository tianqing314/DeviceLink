# DeviceLink.DeviceBase

## 概述

`DeviceLink.DeviceBase` 是 DeviceLink 框架的**设备基类库**，为应用层设备提供统一的基类。封装了命令发送、响应接收、错误检查、通信链路组装等通用逻辑，设备开发者只需继承基类并实现业务方法。

## 主要职责

1. **设备抽象** - 定义设备基类 `DeviceBase`，封装通用设备操作
2. **通信链路组装** - 通过 `CommunicationPipelineBuilder` 组装完整 OSI 通信栈（串口 / TCP / 蓝牙 / MQTT / 自定义）
3. **命令发送** - 提供 `SendAsync`、`SendForResultAsync`、`SendNonQueryAsync` 方法
4. **错误检查** - 自动通过 `IProtocolCodec.IsErrorResponse` 检测设备错误
5. **通信日志** - 通过可注入的 `ICommunicationLogger` 实例属性记录通信链路日志（默认适配既有 HTML 文件日志）
6. **通信配置** - 提供 `DeviceCommSettings` 系列配置类（串口 / TCP / MQTT / 蓝牙）
7. **异常处理** - 定义 `DeviceException` 设备异常类型
8. **功能校验探针** - `VerifyConnectionAsync` / `SendProbeAsync` 供调度器 Verifying 状态与心跳复用；`OnReconnectedAsync` 用于重连后上下文恢复
9. **连接状态观测** - 面向 `IConnectionStateSource` 订阅，统一暴露 `ConnectionState` / `ConnectionStateChanged`（调度器与 MQTT 通道一致）

## 关键接口/类

### `DeviceBase`（抽象类）

设备基类，所有设备类的父类：

| 成员 | 描述 |
|------|------|
| `Name` | 设备名称（默认为类名） |
| `IsOpen` | 设备是否已连接 |
| `ConnectionState` | 当前连接状态（来自请求通道的 `IConnectionStateSource`；未实现时为 `Disconnected`） |
| `ConnectionStateChanged` | 连接状态迁移事件（转发自请求通道） |
| `CommunicationLogger` | 通信日志记录器实例（`ICommunicationLogger`，默认适配既有 HTML 文件日志，可替换注入） |
| `VerifyConnectionAsync(ct)`（protected virtual） | 设备功能校验探针；默认 `true`（不校验），由调度器在 Verifying 与心跳中调用 |
| `SendProbeAsync(command, isValid, timeoutMs, ct)`（protected） | 探针通用助手：单次尝试、独立超时、不叠加 `RetryOptions` |
| `OnReconnectedAsync(ct)`（protected virtual） | 曾连接成功后自动重连成功时回调，用于重下发掉电丢失配置 |
| `Pipeline`（protected） | 通信管道实例（`CommunicationPipeline`，封装完整 OSI 链路） |
| `RetryOptions`（public） | 应用层读事务重试配置（默认 3 次尝试、500ms 间隔；仅幂等读生效） |
| `RequestChannel`（protected） | 请求通道（`IRequestChannel`，从 Pipeline 提取；框架调度器或协议会话） |
| `Codec`（protected） | 协议编解码器实例（`IProtocolCodec`） |
| `OpenAsync(ct)` | 打开设备连接（调度器通道由 `RequestScheduler` 做 Verifying；非调度器通道由 `DeviceBase` 做一次校验） |
| `CloseAsync()` | 关闭设备连接（重置重连恢复标记） |
| `SendAsync(command, ct)`（protected virtual） | 发送命令并返回原始响应字节 |
| `SendForResultAsync<T>(command, decoder, ct)`（protected） | 发送命令并返回解析后的业务数据 |
| `SendNonQueryAsync(command, ct)`（protected virtual） | 单向发送命令（不等待响应） |
| `ConstructDefaultInfo()`（protected virtual） | 配置构造函数默认信息（子类可重写） |
| `Dispose()` / `DisposeAsync()` | 释放资源（异步版本会先关闭连接） |

> **日志说明**: `DeviceBase` 提供可注入实例属性 `CommunicationLogger`（类型 `ICommunicationLogger`），默认值 `HtmlFileCommunicationLogger.Instance` 适配原有静态 HTML 文件日志；可在构造后替换 `device.CommunicationLogger = myLogger` 实现结构化日志/测试捕获。设备类内的 `CommunicationLogger.LogXxx(Name, ...)` 调用会解析到该实例属性。旧的静态类 `DeviceLink.Transport.CommunicationLogger` 仍保留以兼容旧代码。

#### 构造函数

`DeviceBase` 提供了 11 个 protected 构造函数，覆盖常见通信场景（子类通过 `: base(...)` 调用）：

| # | 构造函数 | 说明 |
|---|---------|------|
| 1 | `DeviceBase(IRequestChannel requestChannel, IProtocolCodec codec)` | 直接注入请求通道（适用于测试、MQTT 等不需要完整物理/链路层的场景） |
| 2 | `DeviceBase(string portName, int baudRate, int dataBits, StopBits stopBits, Parity parity, IProtocolCodec codec)` | 串口通信（完整参数） |
| 3 | `DeviceBase(string portName, int baudRate, int dataBits, StopBits stopBits, Parity parity, IProtocolCodec codec, IFrameStrategy frameStrategy, DataLinkOptions? dataLinkOptions = null)` | 串口通信 + 自定义帧策略 |
| 4 | `DeviceBase(string portName, int baudRate, int dataBits, StopBits stopBits, Parity parity, IProtocolCodec codec, byte[]? delimiter, DataLinkOptions? dataLinkOptions = null)` | 串口通信 + 自定义帧分隔符 |
| 5 | `DeviceBase(string portName, IProtocolCodec codec)` | 串口通信（默认配置 9600,8,1,None） |
| 6 | `DeviceBase(string portName, IProtocolCodec codec, IFrameStrategy frameStrategy)` | 串口通信（默认串口参数 + 自定义帧策略） |
| 7 | `DeviceBase(IPAddress ipAddress, int port, IProtocolCodec codec)` | TCP 通信 |
| 8 | `DeviceBase(IPAddress ipAddress, int port, IProtocolCodec codec, IFrameStrategy frameStrategy)` | TCP 通信 + 自定义帧策略 |
| 9 | `DeviceBase(BluetoothOptions bluetoothOptions, IProtocolCodec codec)` | 蓝牙通信 |
| 10 | `DeviceBase(DeviceCommSettings settings, IProtocolCodec codec)` | 通信配置实例（未指定帧策略时按协议自动选择） |
| 11 | `DeviceBase(DeviceCommSettings settings, IProtocolCodec codec, IFrameStrategy frameStrategy)` | 通信配置实例 + 自定义帧策略 |

> 串口/TCP/蓝牙的直连构造内部会转成对应的 `DeviceCommSettings` 再装配，装配路径与配置类构造函数完全一致；
> 需要配置调度/重试/日志时，优先使用 `DeviceCommSettings` 构造。
>
> 串口/TCP 构造中，当未显式指定帧策略时，框架通过 `ProtocolRegistry` 按协议类型自动选择：
> `ModbusRtuCodec` → `ModbusRtuFrameStrategy`、
> `ZqwlCodec` → `ZqwlFrameStrategy`、`ScpiCodec`/`ConSTCodec` → 按编解码器自身的帧终止符。
>
> **未登记的协议不再静默退回 `DelimiterFrameStrategy(\0)`**，而是抛出 `InvalidOperationException` ——
> 用错帧策略的代价是协议层悄悄收到错帧，比启动失败严重得多。
> （历史教训：SCPI 与 Modbus TCP 都因为"漏映射就走默认分隔符"而长期工作在错误的帧策略上。）

### 通信配置类

#### `DeviceCommSettings`（抽象类）

设备通信配置基类，内部通过 `CommunicationPipelineBuilder` 组装完整的 OSI 通信栈。

| 属性 | 类型 | 默认值 | 描述 |
|------|------|--------|------|
| `DataLinkOptions` | DataLinkOptions | 新建 | 数据链路层配置（接收超时/空闲超时/轮询间隔/累积上限），各传输配置共用这一个实例 |
| `ReceiveTimeoutMs` | int | 5000（串口配置为 10000） | 转发到 `DataLinkOptions.ReceiveTimeoutMs` |
| `ReceiveIdleTimeoutMs` | int | 50（串口配置为 100） | 转发到 `DataLinkOptions.ReceiveIdleTimeoutMs` |
| `RequestSchedulerOptions` | RequestSchedulerOptions | 新建 | 应用层请求调度配置（重连、请求超时等） |
| `MaxConnectRetries` | int | 0 | 转发到 `RequestSchedulerOptions.MaxConnectRetries`，只在请求确定未送达时重连重发 |
| `ReconnectDelayMs` | int | 300 | 转发到 `RequestSchedulerOptions.ReconnectDelayMs` |
| `RetryOptions` | RetryOptions | 新建 | 应用层读事务重试配置（仅幂等读生效） |
| `LoggerFactory` | ILoggerFactory? | null | 日志工厂，设置后 L2/L5 收发日志才会真正输出 |

#### `SerialPortSettings : DeviceCommSettings`

串口通信配置：

| 属性 | 类型 | 默认值 | 描述 |
|------|------|--------|------|
| PortName | string | "COM1" | 串口名称 |
| BaudRate | int | 9600 | 波特率 |
| DataBits | int | 8 | 数据位 |
| StopBits | StopBits | StopBits.One | 停止位 |
| Parity | Parity | Parity.None | 校验位 |
| Delimiter | byte[] | `{0}` | 帧分隔符（FrameStrategy 为 null 时使用） |
| FrameStrategy | IFrameStrategy? | null | 自定义帧策略（null 时使用分隔符策略） |
| DtrEnable | bool | false | 启用 DTR 信号 |
| RtsEnable | bool | false | 启用 RTS 信号 |
| ReceiveTimeoutMs | int | 10000 | 接收超时时间（毫秒，转发到 `DataLinkOptions`） |
| ReceiveIdleTimeoutMs | int | 100 | 接收空闲超时（毫秒，转发到 `DataLinkOptions`） |
| MaxConnectRetries | int | 0 | 连接失败/断开时的重连重发次数（**只在请求确定未送达时重发**） |
| ReconnectDelayMs | int | 300 | 重连间隔（毫秒） |
| RequestSchedulerOptions | RequestSchedulerOptions | 新建 | 应用层请求调度配置（重连、请求超时等），`MaxConnectRetries` 即其代理属性；可通过 `DeviceBase.RequestSchedulerOptions` 在实例上调整 |
| LoggerFactory | ILoggerFactory? | null | 日志工厂，设置后 L2/L5 收发日志才会真正输出 |

> 其余配置（`DataLinkOptions`、`RetryOptions` 等）继承自 `DeviceCommSettings`，默认值见基类表格。

**静态方法**:
- `SerialPortSettings.CreateDefault(string portName)` - 创建默认串口配置（9600,8,1,None，DTR/RTS 关闭，链路 10000/100）。
- `SerialPortSettings.CreateLegacy(...)` - 旧版串口构造预设（保持历史行为）：**DTR/RTS 开启**、链路层默认超时 **5000/50**、默认空分隔符。`DeviceBase` 的旧串口构造函数统一委托此预设，不再重复赋值。

> **迁移注意**：设备若使用 8N2 等非默认串口参数或依赖 DTR/RTS 有效（如 DPSEX 现场 4800 8N2），改用 `SerialPortSettings` 构造时必须显式指定 `StopBits.Two`、`DtrEnable = true`、`RtsEnable = true` 等；`SerialPortSettings` 构造默认是 8N1、DTR/RTS 关闭。三种预设对照见 `docs/DeviceLink连接方式总览.html`。

#### `TcpSettings : DeviceCommSettings`

TCP 通信配置：

| 属性 | 类型 | 默认值 | 描述 |
|------|------|--------|------|
| IpAddress | IPAddress | IPAddress.Loopback | IP 地址 |
| Port | int | 10001 | 端口号 |
| ConnectTimeoutMs | int | 5000 | 连接超时（毫秒） |
| Delimiter | byte[] | `{0}` | 帧分隔符 |
| FrameStrategy | IFrameStrategy? | null | 自定义帧策略 |

#### `MqttSettings : DeviceCommSettings`

MQTT 通信配置：

| 属性 | 类型 | 默认值 | 描述 |
|------|------|--------|------|
| BrokerHost | string | "127.0.0.1" | MQTT Broker 地址 |
| BrokerPort | int | 1883 | Broker 端口 |
| ClientId | string | `DeviceLink_{Guid}` | 客户端 ID |
| RequestTopic | string | "devicelink/request" | 请求主题 |
| ResponseTopic | string | "devicelink/response" | 响应主题 |
| RequestTimeoutMs | int | 5000 | 请求超时（毫秒） |
| Username / Password | string? | null | 认证信息（可选） |
| UseTls | bool | false | 是否使用 TLS |
| CleanSession | bool | true | 是否清理会话 |
| KeepAliveSeconds | ushort | 60 | 心跳间隔（秒） |

#### `BluetoothSettings : DeviceCommSettings`

蓝牙通信配置：

| 属性 | 类型 | 默认值 | 描述 |
|------|------|--------|------|
| BluetoothOptions | BluetoothOptions | `new BluetoothOptions()` | 蓝牙配置选项 |
| Delimiter | byte[] | `{0}` | 帧分隔符 |
| FrameStrategy | IFrameStrategy? | null | 自定义帧策略 |

> 超时/重连/调度/重试配置继承自 `DeviceCommSettings`（默认 `ReceiveTimeoutMs=5000`、`ReceiveIdleTimeoutMs=50`，蓝牙链路建议将超时设为 10000 以上、`MaxConnectRetries` 设为 2-3）。

### `DeviceException`

设备异常类，表示设备操作过程中发生的错误。

## 依赖关系

- **直接项目引用**:
  - `DeviceLink.Protocol` - 协议编解码器接口
  - `DeviceLink.Pipeline` - 通信管道构建器
- **传递依赖**（通过 Pipeline / Protocol）:
  - `DeviceLink.Session` - 请求通道契约与协议会话实现（MQTT）
  - `DeviceLink.DataLink` - 数据链路层
  - `DeviceLink.Transport` - 物理传输层
- **NuGet 依赖**: 无直接包引用（日志抽象、MQTTnet 等经项目引用传递引入）

## 使用示例

### 继承 DeviceBase 实现设备类

```csharp
public class DPSEX : DeviceBase
{
    public DPSEX(string portName)
        : base(portName, new ConSTCodec(255))  // 串口 + ConST 协议，自动使用分隔符帧策略
    {
    }

    // 读取压力值
    public async Task<double> ReadPressureAsync(CancellationToken ct = default)
    {
        return await SendForResultAsync(
            Command.Read("PRES"),
            raw => double.Parse(Codec.ExtractField(raw)),
            ct);
    }

    // 设置压力单位
    public async Task SetUnitAsync(string unit, CancellationToken ct = default)
    {
        await SendAsync(Command.Write("PUNIT", unit), ct);
    }

    // 单向发送命令
    public async Task TareAsync(CancellationToken ct = default)
    {
        await SendNonQueryAsync(Command.NonQuery("TARE"), ct);
    }
}
```

### 使用设备类

```csharp
using var device = new DPSEX("COM3");
await device.OpenAsync();

// 使用设备
double pressure = await device.ReadPressureAsync();
await device.SetUnitAsync("bar");
```

### 通过通信配置创建设备

```csharp
// 串口配置
var settings = new SerialPortSettings("COM3", 9600, 8, StopBits.One, Parity.None)
{
    MaxConnectRetries = 3   // 只在"请求确定未送达"时重连重发
};
public class MyDevice : DeviceBase
{
    public MyDevice(DeviceCommSettings settings) : base(settings, new ModbusRtuCodec(1)) { }
}

// TCP 配置
var tcpSettings = new TcpSettings(IPAddress.Parse("192.168.1.100"), 502);

// MQTT 配置（设备通过 MQTT Broker 通信）
var mqttSettings = new MqttSettings("192.168.1.50", 1883, "devicelink/request", "devicelink/response");

// 蓝牙配置
var bluetoothSettings = new BluetoothSettings("00:11:22:33:44:55");
```

### 直接注入请求通道（测试 / MQTT 场景）

```csharp
// 适用于测试或不需要完整 OSI 链路的场景：自定义设备类提供通道注入构造
public class MyTestDevice : DeviceLink.DeviceBase.DeviceBase
{
    public MyTestDevice(IRequestChannel channel, IProtocolCodec codec) : base(channel, codec) { }

    public Task<string> GetVersionAsync(CancellationToken ct = default)
        => SendForResultAsync(Command.Read("OVER"), raw => Codec.DecodeText(raw), ct);
}

var dataLink = new DirectDataLink(transport, frameStrategy);
using var scheduler = new RequestScheduler(dataLink);
using var device = new MyTestDevice(scheduler, new ConSTCodec(255));
```

> 具体设备类（如 `DPSEX`）没有 `(IRequestChannel, IProtocolCodec)` 构造函数，请使用其 `DeviceCommSettings` 构造或 MQTT 专用构造；上面的通道注入写法适用于自定义设备类与测试替身。
>
> MQTT 通道不走 `RequestScheduler`，但 `MqttSession` 实现了 `IConnectionStateSource`，因此 `DeviceBase.ConnectionState` / `ConnectionStateChanged` / `OnReconnectedAsync` 在 MQTT 设备上同样有效（MQTT 自身的 KeepAlive 仍由协议客户端负责，不套用调度器心跳）。

### 连接健康与探针（设备类示例）

```csharp
// 设备类内重写功能校验探针（如 DPSEX 使用只读 OVER 查询）
protected override Task<bool> VerifyConnectionAsync(CancellationToken ct)
    => SendProbeAsync(Command.Read("OVER"), isValid: null, timeoutMs: 2000, ct);

// 重连后恢复掉电丢失配置（可选）
protected override async Task OnReconnectedAsync(CancellationToken ct)
{
    // 例如重新下发工作模式/单位等配置
}

// 上层注入自定义日志实现（可选）
using var device = new DPSEX(settings);
device.CommunicationLogger = new MyCommunicationLogger();

// 开启健康监测（设备配置）
settings.RequestSchedulerOptions.EnableHealthMonitor = true;
device.ConnectionStateChanged += (_, e) => Console.WriteLine($"{e.Previous} → {e.Current}");
```

## 设计原则

1. **模板方法模式** - 基类提供通用流程，子类实现业务细节
2. **依赖倒置** - 依赖 `IRequestChannel`、`IProtocolCodec`、`IConnectionStateSource` 与 `ICommunicationLogger` 抽象
3. **错误自动检测** - 通过协议编解码器自动检测设备错误
4. **日志可注入** - 设备级 `ICommunicationLogger` 属性（默认兼容既有 HTML 文件日志）
5. **资源管理** - 实现 `IDisposable`，通过 Pipeline 统一释放资源

## 注意事项

1. `DeviceBase` 是抽象类，不能直接实例化
2. 子类应通过 `SendAsync` / `SendForResultAsync` 发送命令，不要直接操作 RequestChannel
3. 基类不提供业务接口（如压力、温度等），这些由子类定义
4. 基类统一提供**幂等读**的事务重试（`SendForResultAsync` 遇到通信异常或响应解析失败时按 `RetryOptions` 重试）；
   写命令/单向命令默认不重试，避免重复执行；安全重连由应用层调度器 `RequestScheduler` 处理；
   自定义原始帧读操作可调用 `ExecuteWithRetryAsync`
5. 命名空间 `DeviceLink.DeviceBase` 与类名 `DeviceBase` 相同时，子类需要使用完全限定名 `DeviceLink.DeviceBase.DeviceBase` 继承
6. 默认日志实现输出到 `AppContext.BaseDirectory/logs/communication.html`（可通过静态类 `CommunicationLogger` 属性配置）；需要更多日志出口时替换设备的 `CommunicationLogger` 实例属性即可
7. 探针不要使用 `IsExistAsync` 式内容匹配（那是设备身份校验），且建议使用 `SendProbeAsync` 而不是会叠加 `RetryOptions` 的业务读方法
