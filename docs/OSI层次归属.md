# DeviceLink OSI 层次归属

> 本文是 DeviceLink 层次归属的权威说明。代码对应：
> `core/pipeline/DeviceLink.Pipeline/Layering/`（协议画像与装配校验）、
> `core/pipeline/DeviceLink.Pipeline/ProtocolRegistry.cs`（协议定义：帧策略 + 画像 + 编解码器 L7 归属）、
> `core/pipeline/DeviceLink.Pipeline/OsiComponentRegistrations.cs`（传输/链路/协议会话组件登记）。

## 1. 原则

1. **协议决定层，组件服从层。** 每个协议的层集合由 `OsiProfiles` 声明；组件归属必须落在画像允许集合内。
2. **层归属必须显式声明。** 未登记的组件不允许进入通信栈，不存在“默认按物理层”。
3. **空缺层不等于缺失。** RS-232 没有会话层是协议事实；只有“画像要求实现却无人提供”才是错误。
4. **装配即校验。** `CommunicationPipelineBuilder.Build()` 调用校验，报告挂在 `CommunicationPipeline.OsiReport`；`.StrictOsi()` 可将错误升级为异常。
5. **框架基础设施不等于协议层。**
   - `RequestScheduler` 是应用层请求调度（串行化/连接生命周期/安全重连），不计入协议堆栈；
   - 只有协议规范自身定义会话语义的实现（如 `MqttSession`）才按 L5/L7 参与校验。
6. **工业协议不单列 L6 表示层。** 字节序、文本编码、寄存器类型解释属于协议应用层语义，编解码器统一登记为 L7。

## 2. 协议 × 层次归属矩阵

图例：`●` 框架实现　`○` 委托外部（OS/硬件/模块）　`·` 协议天然空缺

| 协议栈 | L1 | L2 | L3 | L4 | L5 | L6 | L7 | 空缺层 |
|---|---|---|---|---|---|---|---|---|
| RS-232 串口直连 | ● | ● | · | · | · | · | ● | L3-L6 |
| RS-485 多点总线 | ● | ● | · | · | · | · | ● | L3-L6 |
| Modbus RTU | ● | ● | · | · | · | · | ● | L3-L6 |
| SCPI over RS-232 | ● | ● | · | · | · | · | ● | L3-L6 |
| SCPI over TCP | ● | ● | ● | ● | · | · | ● | L5-L6 |
| Modbus TCP | ● | ● | ● | ● | · | · | ● | L5-L6 |
| MQTT over TCP | ● | ● | ● | ● | ● | · | ● | L6 |
| Modbus RTU over TCP | ● | ● | ● | ● | · | · | ● | L5-L6 |
| Zigbee 透传（ZM32） | ● | ○ | ○ | · | · | · | ● | L4-L6 |
| USB HID | ● | ● | · | · | · | · | ● | L3-L6 |
| Bluetooth SPP | ● | ● | ● | ● | · | · | ● | L5-L6 |

关键结论：

- **Modbus RTU 是三层协议：L1 + L2 + L7。** 典型协议栈只包含物理层、数据链路层（RTU 定界、CRC16、从站地址过滤）与应用层（功能码 PDU）。
- **Modbus TCP 没有会话层。** MBAP 事务标识只做单次请求-响应配对，不建立/保持/恢复会话；当前由 `ModbusTcpCodec` 实现 `IProtocolResponseValidator` 在解码前校验事务标识/单元标识。
- **只有 MQTT 的协议规范自带 L5 会话语义。** `MqttSession` 实现 `IRequestChannel`，使用 `MqttSessionOptions`。
- **`RequestScheduler` 不是协议层。** 管道自动挂载它完成串行化、超时与安全重连，报告不把它算进协议堆栈；其配置为 `RequestSchedulerOptions`。
- **串口类协议（L1+L2+L7）是层数最少的栈**，最容易把上层职责写进下层。

## 3. 每层职责与红线

| 层 | 必须做 | 绝对不做 |
|---|---|---|
| **L1 物理层** | 字节读写、连接建立、电气参数（波特率/DTR/RTS） | 帧定界、校验、重试、命令语义、AT 配置 |
| **L2 数据链路层** | 帧定界（分隔符/定长/长度前缀/CRC）、地址过滤、校验、收发循环 | 重试、请求-响应配对、功能码语义 |
| **L3 网络层** | 逻辑寻址、路由 | 端到端可靠性、业务语义 |
| **L4 传输层** | 端到端可靠、重传、流控、分片重组 | 帧定界（已由下层完成）、业务语义 |
| **L5 会话层** | 协议规范定义的会话状态与生命周期（如 MQTT） | 为无会话协议强行补位、混入通用调度 |
| **L6 表示层** | （工业协议通常不单列，归入协议应用语义） | 虚构独立组件充数 |
| **L7 应用层** | 协议命令/响应语义、错误码、响应校验 | 帧定界、连接管理 |

重试归属：

| 场景 | 是否允许重发 | 归属 |
|---|---|---|
| 连接建立失败 / 写前已断开（确定未送达） | ✅ | `RequestScheduler`（`RequestSchedulerOptions.MaxConnectRetries`） |
| 读命令响应超时 / 坏帧 / 响应解析失败 / 响应校验失败 | ✅（默认 3 次/500ms，可配置） | `DeviceBase.SendForResultAsync`（`RetryOptions`） |
| 写命令结果未知（超时/坏帧） | ❌ 自动重发 | 抛给设备类/业务决策；幂等写可显式 `Command.Retryable = true` |
| 设备明确错误响应（`DeviceProtocolException`） | ❌ | 业务错误（子类可对“设备忙”等定制重试） |
| 取消 | ❌ | 原样抛出 |

异常分类：`RequestException`（请求通道）；`DeviceException` → `DeviceProtocolException`（协议错误响应）/ `DeviceDecodeException`（响应解析/校验失败）。

## 4. 组件归属清单

### L1 物理层

| 组件 | 层 | 依据 |
|---|---|---|
| `SerialPortTransport` | L1 | 只搬运字节与控制电气参数 |
| `LoopbackTransport` | L1 | 内存回环，仅测试 |
| `UsbTransport` | L1 | USB 报文分帧由驱动完成 |
| `TcpTransport` | L1-L4 | 封装 TCP/IP，由系统协议栈覆盖 L1-L4 |
| `UdpTransport` | L1-L4 | 封装 UDP |
| `BluetoothTransport` | L1-L4 | SPP/RFCOMM 已提供到传输层 |
| `ZigbeeTransport` | L1 | 串口字节通道；AT 配置已拆到 `IZigbeeConfigurator`（`ZM32Module`），传输层不再组帧 |

### L2 数据链路层

| 组件 | 层 | 依据 |
|---|---|---|
| `DelimiterFrameStrategy` | L2 | 结束符定界 |
| `FixedLengthFrameStrategy` | L2 | 定长定界 |
| `ModbusRtuFrameStrategy` | L2 | 按功能码定长 + CRC16 + 从站地址过滤 |
| `LengthPrefixedFrameStrategy` | L2 | 长度字段定界，先校验上限再分配 |
| `ZqwlFrameStrategy` | L2 | ZQWL 私有帧定界/校验和 |
| `CpplV3FrameStrategy` | L2 | CPPI V3 定界 + CRC8/CRC16 |
| `ModbusOverCpplV3FrameStrategy` | L2 | Modbus RTU over CPPI V3 组合封装（Modbus CRC16 + CPPI V3） |
| `DirectDataLink` | L2 | 组帧发送与接收循环；不再持有重试；另实现 `IRawFrameChannel` |

### L5 协议会话

| 组件 | 层 | 依据 |
|---|---|---|
| `MqttSession` | L1-L5,L7 | MQTT 自带 TCP 与 session/keepalive/QoS，实现 `IRequestChannel` |

> `RequestScheduler` 是应用层基础设施，不登记为协议层组件。

### L7 协议编解码

由 `ProtocolRegistry` 统一登记（帧策略工厂 + 协议画像 + 编解码器 L7 归属一次完成）：

| 组件 | 层 | 依据 |
|---|---|---|
| `ConSTCodec` / `ScpiCodec` | L7 | 文本命令语法/错误码/编码语义 |
| `ModbusRtuCodec` | L7 | 功能码 PDU + 寄存器解释（ADU 从站地址前缀） |
| `ModbusTcpCodec` | L7 | MBAP + PDU，实现事务标识响应校验 |
| `ZqwlCodec` | L7 | 私有协议命令语义与载荷类型转换 |

## 5. 使用方式

```csharp
using DeviceLink.Pipeline;
using DeviceLink.Pipeline.Layering;

using var pipeline = new OsiStackBuilder(OsiProfiles.ModbusRtu)
    .UseTransport(new SerialPortTransport("COM3", 9600))   // L1
    .UseDataLink(new ModbusRtuFrameStrategy(slaveAddress: 1)) // L2
    .UseProtocol(new ModbusRtuCodec(1))                    // L7（L7 归属由 ProtocolRegistry 登记）
    .Build();
```

只看层次规则：

```csharp
var report = new OsiStackBuilder(OsiProfiles.ModbusRtu)
    .UseTransport(new SerialPortTransport("COM3", 9600))
    .UseDataLink(new ModbusRtuFrameStrategy(slaveAddress: 1))
    .UseProtocol(new ModbusRtuCodec(1))
    .Inspect();

Console.WriteLine(report.ToTextTable());
```

输出示例：

```
OSI 协议栈校验: Modbus RTU over RS-485
  实现层 : L1,L2,L7
  委托层 : 无
  空缺层 : L3-L6
  结果   : 通过 (4 个组件, 0 个错误, 0 个警告)
--------------------------------------------------------------
  L7 应用层        ModbusRtuCodec
  L6 表示层        (空缺 - 协议本身不提供该层)
  L5 会话层        (空缺 - 协议本身不提供该层)
  L4 传输层        (空缺 - 协议本身不提供该层)
  L3 网络层        (空缺 - 协议本身不提供该层)
  L2 数据链路层    ModbusRtuFrameStrategy + DirectDataLink
  L1 物理层        SerialPortTransport
```

## 6. 校验规则

| # | 规则 | 违规类型 | 严重度 |
|---|---|---|---|
| 1 | 组件提供的层必须在画像覆盖范围内（`Covered`） | `OutOfProfile` | 警告 |
| 2 | 画像要求实现的每一层必须有提供者 | `MissingLayer` | 错误 |
| 3 | 同一层多个提供者（未被 `allowShared` 放开） | `LayerConflict` | 警告 |
| 4 | 组件依赖的层必须被其他组件提供 | `UnmetDependency` | 错误 |
| 5 | 协议栈必须落到 L7 应用层 | `NoApplicationLayer` | 错误 |

## 7. 历史迁移项状态

| 编号 | 位置 | 状态 |
|---|---|---|
| M1 | `DirectDataLink` | ✅ 重试已全部上移到应用层（`RequestScheduler` / `DeviceBase`），链路层只抛 `RequestNotSentException` |
| M2 | `ZigbeeTransport` | ✅ AT 配置拆到 `IZigbeeConfigurator`/`ZM32Module`；传输层不再组帧；组件登记为 L1 |
| M3 | `ModbusRtuCodec` | ✅ CRC 仅由 `ModbusRtuFrameStrategy` 负责 |
| M4 | `ModbusTcpCodec` + 注册 | ✅ `ProtocolRegistry` 绑定 `LengthPrefixedFrameStrategy` 与 MBAP 偏移；未登记协议显式抛异常 |
| M5 | `ModbusRtuCodec` 地址字段 | ✅ 设计约定：按 Modbus ADU 约定由编解码器输出从站地址，L2 负责地址过滤 + CRC；不再作为缺陷迁移 |

## 8. 新增协议步骤

1. **声明画像**：在 `Layering/OsiProfiles.cs` 按真实层级新增 `OsiStackProfile`；
2. **实现编解码**：实现 `IProtocolCodec`（可选 `IProtocolResponseValidator`）；
3. **统一登记**：在 `ProtocolRegistry.Register` 登记帧策略工厂 + 画像工厂；编解码器 L7 层归属自动登记；
4. **登记新组件**：新帧策略/传输/协议会话在 `OsiComponentRegistrations` 登记层归属；
5. **补测试**：覆盖“完整栈通过校验”“缺层/越界被报告”及协议收发回归，参考 `tests/DeviceLink.Tests/OsiLayerModelTests.cs`。

## 9. Modbus TCP 装配（无会话层）

```csharp
using DeviceLink.Pipeline;
using DeviceLink.Pipeline.Layering;
using DeviceLink.Protocol;

var codec = new ModbusTcpCodec(unitId: 1);

using var pipeline = new OsiStackBuilder(OsiProfiles.ModbusTcp)
    .UseTransport(new TcpTransport(host, 502))                            // L1-L4
    .UseDataLink(new LengthPrefixedFrameStrategy(
        lengthFieldOffset: ModbusTcpCodec.LengthFieldOffset))              // L2：MBAP 长度字段
    .UseProtocol(codec)                                                    // L7
    .Build();
```

- `ModbusTcpCodec` 实现 `IProtocolResponseValidator`，收到响应后自动校验事务标识/协议标识/单元标识；
- 管道自动挂载的 `RequestScheduler` 不计入协议堆栈；
- 长度字段由 L2 帧策略在 offset=4 处插入。

## 10. 重试与重连开关

### 重连（`RequestSchedulerOptions`）

| 选项 | 默认 | 作用 |
|---|---|---|
| `MaxConnectRetries` | 0 | 连接失败/断开时的重连次数，0 表示不重连 |
| `ReconnectDelayMs` | 300 | 重连间隔 |
| `ReconnectOnFailure` | false | 请求失败后关闭连接，使下次调用重建 |
| `RequestTimeoutMs` | 0 | 请求级超时（0 交给链路层 ReceiveTimeoutMs） |

### 读事务重试（`RetryOptions`）

| 选项 | 默认 | 作用 |
|---|---|---|
| `MaxAttempts` | 3 | 总尝试次数（含首次） |
| `DelayMs` | 500 | 重试间隔 |

判据由下层异常类型表达：

```csharp
// DirectDataLink：连接没建立，或写之前连接已断开 → 字节确定没出去
throw new RequestNotSentException($"连接未建立，请求未发送: {ex.Message}", ex);

// RequestScheduler：只认该类型以及 Transport 层的 ConnectionException
private static bool IsRequestNotDelivered(Exception ex)
    => ex is RequestNotSentException || ex is ConnectionException;

// DeviceBase：仅对读/显式幂等命令，响应阶段瞬时错误才重试
protected static bool IsTransientRequestError(Exception ex)
    => ex is DeviceDecodeException
       || ex is RequestTimeoutException
       || (ex is RequestException && ex is not RequestConnectionException);
```

写类命令（Modbus `0x10` / `0x05`、SCPI SET 等）默认绝不自动重发；确实幂等时由设备类显式设置 `Command.Retryable = true` 并自担语义责任。
