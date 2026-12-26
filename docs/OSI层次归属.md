# DeviceLink OSI 层次设计约定

> 本文是 DeviceLink 层次约定的权威说明。**OSI 七层模型在本框架中是设计方法论**：
> 它决定类库命名、接口切分与职责边界，但层次约定只在本档承载——
> 代码不再包含层级定义（原 `core/pipeline/DeviceLink.Pipeline/Layering/` 组件族
> `OsiLayer / OsiLayerSet / OsiStackProfile / OsiProfiles / OsiLayerRegistry /
> OsiComponentDescriptor / OsiComponentRegistrations / OsiAssembler / OsiViolation /
> OsiStackReport / OsiStackViolationException` 已于 2026-12-25 的"Core 链路清理"中删除）。
> 层次由类库与接口名隐式表达：`Transport` 即 L1，`DataLink` 即 L2，`Protocol` / `Session` /
> `Pipeline` / `Device` 即应用层及以上。装配期不做层级校验，`ProtocolRegistry` 只负责帧策略登记。

## 1. 定位与原则

1. **OSI 是方法论，不是运行期组件。** 七层模型用于分析协议真实层级、划分类库职责与命名；
   不存在"协议画像""装配校验""OsiReport"等运行期机制。
2. **层次表达在命名里。** 项目名带层号前缀：`DeviceLink.L1.Transport`（L1）、
   `DeviceLink.L2.DataLink`（L2）、`DeviceLink.L5.Session`（L5 会话）、`DeviceLink.L7.Protocol` /
   `DeviceLink.L7.Pipeline` / `DeviceLink.L7.DeviceBase`（应用层）——目录树中即可辨识层次；
   命名空间不含层号，代码引用不受影响。
3. **协议决定层，组件服从层。** 新增传输/帧策略/编解码时，按本文档的映射表与红线放置职责，
   不把上层职责写进下层。
4. **空缺层不等于缺失。** RS-232 没有会话层是协议事实，不为无会话协议强行补位。
5. **框架基础设施不等于协议层。** `RequestScheduler` 是应用层请求调度（串行化/连接生命周期/
   安全重连），不计入协议堆栈；只有协议规范自身定义会话语义的实现（如 `MqttSession`）才算协议层。
6. **工业协议不单列 L6 表示层。** 字节序、文本编码、寄存器类型解释属于协议应用层语义。

## 2. 框架类库 ↔ OSI 层映射

类库**项目名**带层号前缀（目录树中一眼可辨层次），**命名空间保持不变**（`DeviceLink.Transport` 等），代码中的 `using` 不受影响：

| 项目名（csproj/目录） | 命名空间 | OSI 层次 | 说明 |
|---|---|---|---|
| `DeviceLink.L1.Transport` | `DeviceLink.Transport` | L1 物理层（TCP/蓝牙实现覆盖 L1-L4，由系统协议栈承担） | 字节传输、连接建立、断链状态、电气参数 |
| `DeviceLink.L2.DataLink` | `DeviceLink.DataLink` | L2 数据链路层 | 帧定界、CRC/校验、收发循环；不含重试 |
| `DeviceLink.L5.Session` | `DeviceLink.Session` | 请求通道契约 + 协议会话 | `IRequestChannel`、连接状态契约；`MqttSession` 是协议自身 L5 会话 |
| `DeviceLink.L7.Protocol` | `DeviceLink.Protocol` | L7 应用层 | 命令编码、响应解码、错误码判定、可选响应校验 |
| `DeviceLink.L7.Pipeline` | `DeviceLink.Pipeline` | 应用层基础设施（不占协议层） | 管道装配、`RequestScheduler` 调度、`ProtocolRegistry` 帧策略登记 |
| `DeviceLink.L7.DeviceBase` | `DeviceLink.DeviceBase` | 应用层（L7 之上/业务） | 设备业务基类、重试、探针/重连恢复、日志注入 |

## 3. 每层职责与红线

| 层 | 必须做 | 绝对不做 |
|---|---|---|
| **L1 物理层** | 字节读写、连接建立、断链状态维护、电气参数（波特率/DTR/RTS） | 帧定界、校验、重试、命令语义、AT 配置 |
| **L2 数据链路层** | 帧定界（分隔符/CRC 等）、地址过滤、校验、收发循环 | 重试、请求-响应配对、功能码语义 |
| **L3 网络层** | 逻辑寻址、路由 | 端到端可靠性、业务语义 |
| **L4 传输层** | 端到端可靠、重传、流控、分片重组 | 帧定界（已由下层完成）、业务语义 |
| **L5 会话层** | 协议规范定义的会话状态与生命周期（如 MQTT） | 为无会话协议强行补位、混入通用调度 |
| **L6 表示层** | （工业协议通常不单列，归入协议应用语义） | 虚构独立组件充数 |
| **L7 应用层** | 协议命令/响应语义、错误码、响应校验 | 帧定界、连接管理 |

重试归属：

| 场景 | 是否允许重发 | 归属 |
|---|---|---|
| 连接建立失败 / 写前已断开（确定未送达） | ✅ | `RequestScheduler`（`RequestSchedulerOptions.MaxConnectRetries`，指数退避） |
| 读命令响应超时 / 坏帧 / 响应解析失败 / 响应校验失败 | ✅（默认 3 次/500ms，可配置） | `DeviceBase.SendForResultAsync`（`RetryOptions`） |
| 写命令结果未知（超时/坏帧） | ❌ 自动重发 | 抛给设备类/业务决策；幂等写可显式 `Command.Retryable = true` |
| 设备明确错误响应（`DeviceProtocolException`） | ❌ | 业务错误（子类可对"设备忙"等定制重试） |
| 取消 | ❌ | 原样抛出 |

> 连接建立失败在调度器内被包装为 `RequestNotSentException`，只有它能触发安全重连重发；读阶段断链抛出的 `ConnectionException` 说明请求可能已送达，绝不重发。写入调用过程中失败（含传输层随后把 `IsOpen` 置 false）同样按"结果未知"处理，不得归类为未送达（`DirectDataLink.WriteFrameAsync` 仅在写前已知 `IsOpen=false` 时抛 `RequestNotSentException`）。

异常分类：`RequestException`（请求通道）；`DeviceException` → `DeviceProtocolException`（协议错误响应）/ `DeviceDecodeException`（响应解析/校验失败）。`ConnectionState` / `IConnectionStateSource` 属请求层契约（`DeviceLink.Requests`），不是协议层组件。

## 4. 协议 × 层次归属矩阵

图例：`●` 框架实现　`○` 委托外部（OS/硬件/模块）　`·` 协议天然空缺

| 协议栈 | L1 | L2 | L3 | L4 | L5 | L6 | L7 | 空缺层 |
|---|---|---|---|---|---|---|---|---|
| RS-232 串口直连 | ● | ● | · | · | · | · | ● | L3-L6 |
| RS-485 多点总线 | ● | ● | · | · | · | · | ● | L3-L6 |
| Modbus RTU | ● | ● | · | · | · | · | ● | L3-L6 |
| SCPI over RS-232 | ● | ● | · | · | · | · | ● | L3-L6 |
| SCPI over TCP | ● | ● | ● | ● | · | · | ● | L5-L6 |
| MQTT over TCP | ● | ● | ● | ● | ● | · | ● | L6 |
| Bluetooth SPP | ● | ● | ● | ● | · | · | ● | L5-L6 |

关键结论：

- **Modbus RTU 是三层协议：L1 + L2 + L7。** 典型协议栈只包含物理层、数据链路层（RTU 定界、CRC16、从站地址过滤）与应用层（功能码 PDU）。Modbus RTU 也可经串口/TCP 承载（见第 8 节）。
- **只有 MQTT 的协议规范自带 L5 会话语义。** `MqttSession` 实现 `IRequestChannel`，使用 `MqttSessionOptions`。
- **`RequestScheduler` 不是协议层。** 管道自动挂载它完成串行化、超时与安全重连；其配置为 `RequestSchedulerOptions`。
- **串口类协议（L1+L2+L7）是层数最少的栈**，最容易把上层职责写进下层。
- **USB 说明**见第 6 节。

## 5. 组件归属参考

以下为按层次约定对现有组件的归属定位（叙述性说明，非代码登记）：

### L1 物理层

| 组件 | 层 | 依据 |
|---|---|---|
| `SerialPortTransport` | L1 | 只搬运字节与控制电气参数 |
| `LoopbackTransport` | L1 | 内存回环，仅测试 |
| `TcpTransport` | L1-L4 | 封装 TCP/IP，由系统协议栈覆盖 L1-L4 |
| `BluetoothTransport` | L1-L4 | SPP/RFCOMM 已提供到传输层 |

### L2 数据链路层

| 组件 | 层 | 依据 |
|---|---|---|
| `DelimiterFrameStrategy` | L2 | 结束符定界（单终止符去重行为） |
| `ModbusRtuFrameStrategy` | L2 | 按功能码定长 + CRC16 + 从站地址过滤 |
| `ZqwlFrameStrategy` | L2 | ZQWL 私有帧定界/校验和 |
| `CpplV3FrameStrategy` | L2 | CPPI V3 定界 + CRC8/CRC16 |
| `ModbusOverCpplV3FrameStrategy` | L2 | Modbus RTU over CPPI V3 组合封装（Modbus CRC16 + CPPI V3） |
| `DirectDataLink` | L2 | 组帧发送与接收循环；不含重试；另实现 `IRawFrameChannel` |

### L5 协议会话

| 组件 | 层 | 依据 |
|---|---|---|
| `MqttSession` | L1-L5,L7 | MQTT 自带 TCP 与 session/keepalive/QoS，实现 `IRequestChannel` |

> `RequestScheduler` 是应用层基础设施，不是协议层组件。

### L7 协议编解码

| 组件 | 层 | 依据 |
|---|---|---|
| `ConSTCodec` / `ScpiCodec` | L7 | 文本命令语法/错误码/编码语义 |
| `ModbusRtuCodec` | L7 | 功能码 PDU + 寄存器解释（ADU 从站地址前缀） |
| `ZqwlCodec` | L7 | 私有协议命令语义与载荷类型转换 |

## 6. USB（L1 适配器）结论

当前仓库不包含 USB 传输实现（原 `UsbTransport` TODO 占位已删除）。若日后需要支持 USB（HID/CDC 等），
应作为 `DeviceLink.Transport` 中的 **L1 字节/报告通道适配器**：USB 自身的物理、包、事务、端点与
传输类型由操作系统 USB 驱动完成，框架不实现 OSI L4——不要人为补 L4。

## 7. 新增协议 / 传输 / 帧策略步骤

1. **实现编解码**：在 `DeviceLink.Protocol` 实现 `IProtocolCodec`（可选 `IProtocolResponseValidator`）；
2. **如需新的帧格式**：在 `DeviceLink.DataLink` 实现 `IFrameStrategy`，并按本文档红线确认其只做 L2 职责；
3. **如需新的物理传输**：在 `DeviceLink.Transport` 实现 `IPhysicalTransport`，遵守 L1 断链契约；
4. **帧策略登记**：需要自动推导时在 `ProtocolRegistry` 登记帧策略工厂（`Register(type, createFrameStrategy)`）；
5. **层次归属**：按第 2/4 节映射表在本文档补充新组件的层归属说明；
6. **补测试**：覆盖协议收发回归。

## 8. Modbus RTU over TCP（无会话层）

Modbus TCP 承载本质是 **Modbus RTU（串口/TCP 承载）**：MBAP 事务标识只做单次请求-响应配对，
不建立/保持/恢复会话，因此**没有会话层**。当前框架保留 `ModbusRtuCodec`（Modbus RTU），
`ModbusTcpCodec` 已于 2026-12-25 清理删除（无任何设备驱动使用）。若需要 Modbus over TCP 承载：

- L1-L4 使用 `TcpTransport`（系统 TCP/IP 栈覆盖）；
- L2 帧定界需按 MBAP 长度字段实现新的 `IFrameStrategy`（长度字段在 offset=4 处）；
- L7 复用 Modbus 功能码 PDU 语义；
- 管道自动挂载的 `RequestScheduler` 不计入协议堆栈。

## 9. 经批准的层归属特例

以下与"L2 负责帧定界"的字面红线存在张力，属于有意设计并记录在案：

**设备掌控原始帧边界（`IRawFrameChannel.RawFrameOptions.TryParse/AcceptFrame`）**：
CPPI V3 等协议由设备侧完全决定"什么算一帧"时，L2 仍负责读循环、超时、累积上限与串行化，
但帧边界判定通过回调交由设备层给出。仅为该场景的显式例外，不适用于普通帧策略
（`IFrameStrategy` 仍归属 L2）。

## 10. 重试与重连开关

### 重连（`RequestSchedulerOptions`）

| 选项 | 默认 | 作用 |
|---|---|---|
| `MaxConnectRetries` | 0 | 连接失败/断开时的重连次数，0 表示不重连 |
| `ReconnectDelayMs` | 300 | 重连基础间隔 |
| `ReconnectBackoffMultiplier` | 2.0 | 指数退避倍率（第 n 次等待 `ReconnectDelayMs × 倍率^(n-1)`） |
| `MaxReconnectDelayMs` | 30000 | 退避上限（0 表示不限制） |
| `ReconnectOnFailure` | false | 请求失败后关闭连接，使下次调用重建 |
| `RequestTimeoutMs` | 0 | 请求级超时（0 交给链路层 ReceiveTimeoutMs） |
| `VerifyTimeoutMs` | 2000 | `OpenAsync` / 重连后的功能校验超时 |
| `EnableHealthMonitor` | false | 开启后台心跳与断线自动重连 |
| `HealthCheckIntervalMs` | 5000 | 心跳周期 |
| `HealthCheckTimeoutMs` | 2000 | 单次心跳超时 |
| `HealthCheckFailureThreshold` | 2 | 连续失败多少次判定 `Faulted` |
| `HealthCheckIdleOnly` | true | 周期内有成功业务收发则跳过本次心跳 |

功能校验探针由 `RequestScheduler.ProbeAsync` 提供（`DeviceBase` 构造时接入 `VerifyConnectionAsync`）；连接状态通过 `ConnectionState` / `ConnectionStateChanged` 观察（契约位于 `DeviceLink.Requests`；`RequestScheduler` 与 `MqttSession` 均实现 `IConnectionStateSource`，状态机/健康监测由 Pipeline 内部 `ConnectionStateMachine` / `ConnectionHealthMonitor` 协作实现）。

### 读事务重试（`RetryOptions`）

| 选项 | 默认 | 作用 |
|---|---|---|
| `MaxAttempts` | 3 | 总尝试次数（含首次） |
| `DelayMs` | 500 | 重试间隔 |

判据由下层异常类型表达：

```csharp
// DirectDataLink：只对写前已知连接不可用（确定没出去）抛 RequestNotSentException；
// 写入调用过程中失败 / 读阶段断链均按结果未知上抛，不标记为未送达
if (!_transport.IsOpen)
    throw new RequestNotSentException("连接已断开，请求未发送");

// RequestScheduler：连接建立失败在调度器内包装为 RequestNotSentException，
// 只认该类型为"确定未送达"；读阶段/写中 ConnectionException 不重发
private static bool IsRequestNotDelivered(Exception ex)
    => ex is RequestNotSentException;

// DeviceBase：仅对读/显式幂等命令，响应阶段瞬时错误才重试
protected static bool IsTransientRequestError(Exception ex)
    => ex is DeviceDecodeException
       || ex is RequestTimeoutException
       || (ex is RequestException && ex is not RequestConnectionException);
```

写类命令（Modbus `0x10` / `0x05`、SCPI SET 等）默认绝不自动重发；确实幂等时由设备类显式设置 `Command.Retryable = true` 并自担语义责任。
