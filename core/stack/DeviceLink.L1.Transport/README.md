# DeviceLink.Transport

## 概述

`DeviceLink.Transport` 是 DeviceLink 框架的**物理传输层**实现，对应 OSI 模型的**物理层**。负责底层字节传输，提供统一的传输接口，屏蔽不同物理介质（串口、TCP、蓝牙、回环）的差异。

## OSI 层级

**物理层 (Physical Layer)** - 负责在物理介质上传输原始字节流。

## 主要职责

1. **统一传输接口** - 定义 `IPhysicalTransport` 接口，提供标准化的连接、读取、写入操作
2. **多介质支持** - 支持串口、TCP、蓝牙、回环等多种物理传输方式
3. **连接管理** - 管理物理连接的建立、维护和关闭，维护真实的 `IsOpen` 断链状态
4. **缓冲区管理** - 处理数据缓冲区的读写和清空
5. **异常处理** - 提供传输层特定的异常类型；底层 IO 断链统一抛 `ConnectionException`
6. **通信日志** - 保留静态 `CommunicationLogger`（HTML 文件日志）以兼容旧代码；新代码应使用 `DeviceBase.CommunicationLogger` 的 `ICommunicationLogger` 可注入实例

> **传输层断链契约（所有实现必须遵守）**
> 1. 底层 IO 断链（串口句柄失效 / TCP 对端关闭 EOF / 蓝牙 stream 断开）必须立即将 `IsOpen` 置为 `false`、释放旧资源并抛 `ConnectionException`（不得继续报告假连接）；
> 2. 未连接时调用 `WriteAsync` 必须抛 `ConnectionException`，不得静默成功；
> 3. 重建连接前必须 `Close + Dispose` 旧连接资源，避免句柄泄漏与端口占用；
> 4. 本层只描述"发生了什么"（连接失效/写入失败），不做重连/重发决策（由 `RequestScheduler` / `DeviceBase` 负责）。

## 关键接口/类

### 核心接口

#### `IPhysicalTransport`

物理传输层的核心接口，定义了所有传输实现必须提供的方法：

```csharp
public interface IPhysicalTransport : IDisposable
{
    string Name { get; }           // 传输名称（用于日志），如 "COM3@9600"、"192.168.1.100:10001"
    bool IsOpen { get; }           // 是否已连接
    Task ConnectAsync(CancellationToken ct = default);  // 建立连接
    Task CloseAsync();             // 关闭连接
    Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct = default);  // 读取数据（无数据时返回 0，不阻塞）
    Task WriteAsync(byte[] data, int offset, int count, CancellationToken ct = default);  // 写入数据
    Task ClearReceiveBufferAsync(CancellationToken ct = default);  // 清空接收缓冲区
}
```

### 传输实现

#### `SerialPortTransport`

串口传输实现，封装 `System.IO.Ports.SerialPort`：

- **构造方式**: `SerialPortTransport(SerialPortOptions, ILogger?)` 或便捷重载 `SerialPortTransport(portName, baudRate = 9600, dataBits = 8, stopBits = StopBits.One, parity = Parity.None, dtrEnable = false, rtsEnable = false, ILogger?)`
- **特点**: 支持异步读写，DTR/RTS 信号控制，自动处理缓冲区管理
- **使用场景**: 串口设备通信（如 RS232、RS485）
- **异常**: 连接失败抛 `ConnectionException`；链路断链（IO/句柄失效）立即置 `IsOpen=false`、释放句柄并抛 `ConnectionException`；其他传输错误抛 `TransportException`

#### `TcpTransport`

TCP 传输实现，封装 `System.Net.Sockets.TcpClient`：

- **构造方式**: `TcpTransport(TcpOptions, ILogger?)` 或便捷重载 `TcpTransport(host, port, connectTimeoutMs = 5000, ILogger?)`
- **特点**: 支持连接超时控制，禁用 Nagle 算法（`NoDelay = true`），异步操作
- **使用场景**: 网络设备通信（如 TCP 服务器、仪器控制）
- **异常**: 连接超时抛 `TransportTimeoutException`，连接失败抛 `ConnectionException`；读端 EOF/IO 断链置 `IsOpen=false` 并抛 `ConnectionException`

#### `LoopbackTransport`

回环传输实现，用于测试：

- **构造方式**: `LoopbackTransport(ILogger?)`
- **特点**: 数据发送后立即返回，无需实际硬件
- **公共事件**: `event Action<byte[]>? OnSend` - 发送数据时触发
- **额外方法**: `void EnqueueReceive(byte[] data)` - 将数据推入接收队列，模拟设备主动发送
- **使用场景**: 单元测试、调试

#### `BluetoothTransport`

蓝牙传输实现，封装 `InTheHand.Net.Bluetooth` 库，支持经典蓝牙 RFCOMM/SPP 协议：

- **构造方式**: `BluetoothTransport(BluetoothOptions, ILogger?)`
- **特点**: 支持 MAC 地址和设备名称两种连接方式，设备发现、自动配对、TLS 认证配置
- **使用场景**: 蓝牙串口设备（如蓝牙转串口模块、蓝牙仪器）
- **依赖**: NuGet 包 `InTheHand.Net.Bluetooth`

### 通信日志

#### `CommunicationLogger`（静态类）

记录完整的通信链路日志到 HTML 文件，供调试与问题排查：

| 静态属性 | 类型 | 默认值 | 描述 |
|---------|------|--------|------|
| `LogDirectory` | string | `AppContext.BaseDirectory/logs` | 日志目录 |
| `LogFileName` | string | `"communication.html"` | 日志文件名 |
| `LogFilePath` | string（只读） | — | 日志文件完整路径 |
| `Enabled` | bool | `true` | 是否启用日志 |

| 静态方法 | 签名 | 描述 |
|---------|------|------|
| `LogSend` | `void LogSend(string deviceName, string commandId, string commandKind, string commandString, byte[] bytes)` | 记录发送命令 |
| `LogReceive` | `void LogReceive(string deviceName, long elapsedMs, byte[] responseBytes, string responseText)` | 记录接收响应 |
| `LogError` | `void LogError(string deviceName, string message, Exception? exception = null)` | 记录错误 |
| `LogInfo` | `void LogInfo(string deviceName, string message)` | 记录信息 |
| `LogRaw` | `void LogRaw(string deviceName, string direction, byte[] data)` | 记录原始数据 |
| `ClearLog` | `void ClearLog()` | 清空日志文件 |
| `GetLogFileSize` | `long GetLogFileSize()` | 获取日志文件大小（字节） |

### 配置选项

#### `SerialPortOptions`

| 属性 | 类型 | 默认值 | 描述 |
|------|------|--------|------|
| PortName | string | "COM1" | 串口名称 |
| BaudRate | int | 9600 | 波特率 |
| DataBits | int | 8 | 数据位 |
| StopBits | StopBits | StopBits.One | 停止位 |
| Parity | Parity | Parity.None | 校验位 |
| ReadBufferSize | int | 4096 | 读取缓冲区大小 |
| WriteBufferSize | int | 2048 | 写入缓冲区大小 |
| ReadTimeoutMs | int | 500 | 读取超时时间（毫秒） |
| DtrEnable | bool | false | 启用 DTR 信号 |
| RtsEnable | bool | false | 启用 RTS 信号 |

#### `TcpOptions`

| 属性 | 类型 | 默认值 | 描述 |
|------|------|--------|------|
| Host | string | "127.0.0.1" | 主机地址 |
| Port | int | 10001 | 端口号 |
| ConnectTimeoutMs | int | 5000 | 连接超时时间（毫秒） |
| ReadBufferSize | int | 8192 | 读取缓冲区大小 |
| WriteBufferSize | int | 4096 | 写入缓冲区大小 |

#### `BluetoothOptions`

| 属性 | 类型 | 默认值 | 描述 |
|------|------|--------|------|
| DeviceAddress | string | "" | 蓝牙设备地址（MAC 地址或蓝牙名称） |
| ServiceUuid | Guid | `00001101-...-00805F9B34FB` | 蓝牙服务 UUID（SPP 默认） |
| ConnectTimeoutMs | int | 10000 | 连接超时时间（毫秒） |
| ReadBufferSize | int | 4096 | 读取缓冲区大小 |
| WriteBufferSize | int | 2048 | 写入缓冲区大小 |
| AutoPair | bool | true | 是否在连接前自动配对 |
| PinCode | string? | null | 配对 PIN 码（部分设备需要） |
| UseClassicBluetooth | bool | true | 是否使用蓝牙经典模式（RFCOMM/SPP） |
| DiscoveryTimeoutMs | int | 5000 | 设备发现超时时间（毫秒） |
| AutoDiscover | bool | false | 是否在连接前自动发现设备 |
| DeviceClassFilter | string? | null | 蓝牙设备类过滤（可选） |
| EnableAuthentication | bool | true | 是否启用蓝牙安全认证 |
| EnableEncryption | bool | false | 是否启用蓝牙加密 |

### 异常类

传输层定义了以下异常类型（均定义在 `Exceptions/TransportException.cs`）：

1. **`TransportException`** - 传输通用异常，表示传输过程中发生的错误
2. **`ConnectionException`** - 连接异常，表示连接建立或维护失败
3. **`TransportTimeoutException`** - 传输超时异常，表示操作超时

## 依赖关系

- **无直接项目依赖** - 作为最底层库，不依赖其他 DeviceLink 项目
- **NuGet 依赖**:
  - `Microsoft.Extensions.Logging.Abstractions` 6.0.0 - 日志抽象
  - `System.IO.Ports` 6.0.0 - 串口支持
  - `InTheHand.Net.Bluetooth` 4.2.4 - 蓝牙支持

## 使用示例

### 串口传输

```csharp
// 方式一：使用配置对象
var options = new SerialPortOptions
{
    PortName = "COM3",
    BaudRate = 9600,
    DataBits = 8,
    StopBits = StopBits.One,
    Parity = Parity.None,
    DtrEnable = true,   // 某些设备需要 DTR 信号
    RtsEnable = true
};
using var transport = new SerialPortTransport(options);

// 方式二：便捷重载
using var transport2 = new SerialPortTransport("COM3", 9600);

await transport.ConnectAsync();

// 发送数据
var data = Encoding.ASCII.GetBytes("Hello");
await transport.WriteAsync(data, 0, data.Length);

// 接收数据
var buffer = new byte[1024];
int bytesRead = await transport.ReadAsync(buffer, 0, buffer.Length);
```

### TCP 传输

```csharp
// 创建 TCP 传输
var options = new TcpOptions
{
    Host = "192.168.1.100",
    Port = 502,
    ConnectTimeoutMs = 5000
};
using var transport = new TcpTransport(options);
await transport.ConnectAsync();

// 使用传输进行通信...
```

### 蓝牙传输

```csharp
var options = new BluetoothOptions
{
    DeviceAddress = "00:11:22:33:44:55",  // MAC 地址或设备名称
    ConnectTimeoutMs = 10000
};
using var transport = new BluetoothTransport(options);
await transport.ConnectAsync();
```

### 回环传输（测试）

```csharp
using var transport = new LoopbackTransport();
transport.OnSend += bytes => Console.WriteLine($"发送: {BitConverter.ToString(bytes)}");
await transport.ConnectAsync();

// 模拟设备主动推送数据
transport.EnqueueReceive(Encoding.ASCII.GetBytes("device data"));
var buffer = new byte[1024];
int n = await transport.ReadAsync(buffer, 0, buffer.Length);
```

## 设计原则

1. **单一职责** - 每个传输类只负责一种物理介质的传输
2. **接口抽象** - 通过 `IPhysicalTransport` 接口实现多态
3. **异步优先** - 所有操作都支持异步执行
4. **可扩展性** - 易于添加新的传输介质实现（实现 `IPhysicalTransport` 接口即可接入管道）
5. **日志支持** - 内置日志记录与 `CommunicationLogger` 通信链路日志，便于调试和监控

## 注意事项

1. 所有传输实现都实现了 `IDisposable`，使用后应及时释放资源
2. 读写操作支持 `CancellationToken`，可用于实现超时控制
3. 缓冲区管理由各传输实现自行处理，调用者无需关心底层细节
4. 连接状态通过 `IsOpen` 属性实时反映
5. `ReadAsync` 在无数据时返回 0 而非阻塞，调用方需要自行轮询或使用上层（数据链路层）的接收循环

> **关于 USB**：框架当前不包含 USB 传输实现。若日后需要支持 USB（HID/CDC）设备，应在本库中实现为 L1 字节/报告通道适配器——USB 的包、事务、端点与传输类型由操作系统驱动完成，不属于本框架需补的 OSI 层。
