using DeviceLink.DataLink;
using DeviceLink.DeviceBase;
using DeviceLink.Protocol;
using DeviceLink.Requests;
using DeviceLink.Transport;
using System.IO.Ports;
using System.Net;
using System.Text;

namespace DeviceLink.Device.PS02;

/// <summary>
/// PS02 压力变送器设备类。
///
/// 支持 CPPI V3 协议（通过转换板）+ Modbus RTU 协议。
/// 通信链路：PC → CPPI V3 → 转换板 → Modbus RTU → PS02 传感器。
///
/// 支持的功能码：
///   F03 (0x03): 标准读保持寄存器
///   F40 (0x28): 自定义读寄存器
///   F41 (0x29): 自定义写寄存器
///
/// 使用示例：
///   var ps02 = new PS02("COM3");
///   await ps02.OpenAsync();
///   var pressure = await ps02.GetPressureAsync();
///   var serialNumber = await ps02.GetSerialNumberAsync();
/// </summary>
public class PS02Base : DeviceBase.DeviceBase
{
    private readonly byte _slaveAddress;
    private readonly PS02FrameMode _frameMode;

    private ModbusRtuCodec ModbusCodec => (ModbusRtuCodec)Codec;

    /// <summary>
    /// CPPI V3 原始帧策略（目标地址 0x000123，源地址 0x112236），
    /// 用于转接板指令与 Modbus 转发（0x0400）等非管道原始帧收发；所有原始帧共用同一实例，流水号单调递增。
    /// </summary>
    private readonly CpplV3FrameStrategy _cppiV3FrameStrategy;

    /// <summary>
    /// Modbus over CPPI V3 组合帧策略，仅用于发送日志。
    /// 独立实例：流水号与管道内策略从相同初值同步递增，使日志帧与真实发送帧一致。
    /// </summary>
    private readonly ModbusOverCpplV3FrameStrategy _logFrameStrategy;

    /// <summary>
    /// OWI 模式切换指令的响应超时（毫秒）。
    /// 该指令经转接板转发 F41 写寄存器 0x8000，转接板需要等下游模块应答后再回帧，
    /// 实测耗时明显长于普通转接板指令（普通指令约 200 ms）。原先取 1 秒会导致误判超时，
    /// 这里放宽到 5 秒；超时仍按失败处理（不能把「未收到应答」当作成功）。
    /// </summary>
    private const int OwiSwitchTimeoutMs = 5000;

    /// <summary>
    /// 「转接板 Modbus 转发(0x0400)」默认响应超时（毫秒）。
    /// 现场实测：下游模块在 485 通道上时转发应答 ≤ 150 ms；模块不在 485（扫描结果=NotConnected）时
    /// 转接板**根本不会回帧**，此时等 15 s 毫无意义，只会把自检拖死。这里收敛到 3 s，靠重试 + 通道自检恢复。
    /// </summary>
    private const int ForwardResponseTimeoutMs = 3000;

    /// <summary>
    /// 转发重试间隔（毫秒）。原 200 ms 对 32 寄存器长报文（64 字节 + 转接板封装）过短，
    /// 上一拍的迟到应答还没落地就重发，只会继续错位。
    /// </summary>
    private const int ForwardRetryDelayMs = 500;

    /// <summary>
    /// 转发通道自检/恢复窗口（毫秒）：窗口内周期性重发扫描并轮询「扫描结果」，
    /// 等模块回到 Rs485 再继续（等价老平台程序的「持续扫描直到扫到」）。
    /// 现场实测：模块掉线后重新扫回 Rs485 需要 3.5~6 s，3 s 窗口根本不够，故放宽到 8 s。
    /// </summary>
    private const int ForwardChannelWaitMs = 8000;

    /// <summary>
    /// 接收空闲判帧超时（毫秒）。PS02 响应帧可能被拆成多段到达，
    /// 100ms 空隙会把帧误判为结束导致截断，这里放宽到 1s。
    /// 帧解析成功仍会立即返回，不影响正常响应速度。
    /// </summary>
    private const int Ps02ReceiveIdleTimeoutMs = 1000;

    private const int ConverterSerialNumberMaxBytes = 16;
    private const int StandardBoardSerialNumberMaxBytes = 16;
    private const int StandardBoardFirmwareVersionMaxBytes = 32;

    /// <summary>
    /// 转接板响应首次字节超时（毫秒）。
    /// 转接板内部要转发一趟 Modbus，比直连从站慢，故比普通请求宽松。
    /// </summary>
    private const int ConverterResponseTimeoutMs = 15000;

    /// <summary>
    /// 转接板响应接收空闲超时（毫秒）—— 连续无新数据视为一帧收完。
    /// </summary>
    private const int ConverterIdleTimeoutMs = Ps02ReceiveIdleTimeoutMs;


    #region 构造函数

    /// <summary>
    /// 构造函数（串口通讯，默认 CPPI V3 帧策略）
    /// </summary>
    /// <param name="serialPortName">
    /// 串口号（如 COM3）
    /// </param>
    /// <param name="baudRate">
    /// 波特率（默认9600）
    /// </param>
    /// <param name="dataBits">
    /// 数据位（默认8）
    /// </param>
    /// <param name="stopBits">
    /// 停止位（默认1）
    /// </param>
    /// <param name="parity">
    /// 校验位（默认None）
    /// </param>
    /// <param name="slaveAddress">
    /// Modbus从站地址（默认1）
    /// </param>
    /// <param name="frameMode">
    /// 通信承载模式（默认经转接板 CPPI V3；可选纯 Modbus RTU 直连）
    /// </param>
    public PS02Base(string serialPortName, int baudRate = 9600, int dataBits = 8,
        StopBits stopBits = StopBits.One, Parity parity = Parity.None, byte slaveAddress = 1,
        PS02FrameMode frameMode = PS02FrameMode.CpplV3)
        : base(serialPortName, baudRate, dataBits, stopBits, parity,
            new ModbusRtuCodec(slaveAddress),
            CreateFrameStrategy(slaveAddress, frameMode))
    {
        _slaveAddress = slaveAddress;
        _frameMode = frameMode;
        _cppiV3FrameStrategy = CreateCppiV3Strategy(initialSequenceNumber: 0x01);
        _logFrameStrategy = CreateModbusOverCpplV3Strategy();

        // 日志中的设备名带上端口号：多工位/多串口并行时，否则日志里全是 "PS02"，无法区分是哪一路
        Name = $"PS02@{serialPortName}";
    }

    /// <summary>
    /// 构造函数（串口通讯，使用默认配置 9600,8,N,1）
    /// </summary>
    /// <param name="serialPortName">
    /// 串口号（如 COM3）
    /// </param>
    /// <param name="slaveAddress">
    /// Modbus从站地址（默认1）
    /// </param>
    public PS02Base(string serialPortName, byte slaveAddress = 1)
        : base(serialPortName, new ModbusRtuCodec(slaveAddress),
            CreateFrameStrategy(slaveAddress, PS02FrameMode.CpplV3))
    {
        _slaveAddress = slaveAddress;
        _frameMode = PS02FrameMode.CpplV3;
        _cppiV3FrameStrategy = CreateCppiV3Strategy(initialSequenceNumber: 0x01);
        _logFrameStrategy = CreateModbusOverCpplV3Strategy();

        Name = $"PS02@{serialPortName}";
    }

    /// <summary>
    /// 构造函数（串口通讯，显式指定通信承载模式）
    /// </summary>
    /// <param name="serialPortName">
    /// 串口号（如 COM3）
    /// </param>
    /// <param name="frameMode">
    /// 通信承载模式（CpplV3=经转接板；ModbusRtu=纯 Modbus RTU 直连）
    /// </param>
    /// <param name="slaveAddress">
    /// Modbus从站地址（默认1）
    /// </param>
    public PS02Base(string serialPortName, PS02FrameMode frameMode, byte slaveAddress = 1)
        : base(serialPortName, new ModbusRtuCodec(slaveAddress), CreateFrameStrategy(slaveAddress, frameMode))
    {
        _slaveAddress = slaveAddress;
        _frameMode = frameMode;
        _cppiV3FrameStrategy = CreateCppiV3Strategy(initialSequenceNumber: 0x01);
        _logFrameStrategy = CreateModbusOverCpplV3Strategy();

        Name = $"PS02@{serialPortName}";
    }

    /// <summary>
    /// 构造函数（TCP通讯）
    /// </summary>
    /// <param name="ipAddress">
    /// IP地址
    /// </param>
    /// <param name="port">
    /// 端口号
    /// </param>
    /// <param name="slaveAddress">
    /// Modbus从站地址（默认1）
    /// </param>
    /// <param name="frameMode">
    /// 通信承载模式（默认经转接板 CPPI V3；可选纯 Modbus RTU 透传）
    /// </param>
    public PS02Base(IPAddress ipAddress, int port, byte slaveAddress = 1,
        PS02FrameMode frameMode = PS02FrameMode.CpplV3)
        : base(ipAddress, port, new ModbusRtuCodec(slaveAddress), CreateFrameStrategy(slaveAddress, frameMode))
    {
        _slaveAddress = slaveAddress;
        _frameMode = frameMode;
        _cppiV3FrameStrategy = CreateCppiV3Strategy(initialSequenceNumber: 0x01);
        _logFrameStrategy = CreateModbusOverCpplV3Strategy();

        Name = $"PS02@{ipAddress}:{port}";
    }

    /// <summary>
    /// 构造函数（通信设置实例）
    /// </summary>
    /// <param name="settings">
    /// 通信配置
    /// </param>
    /// <param name="slaveAddress">
    /// Modbus从站地址（默认1）
    /// </param>
    /// <param name="frameMode">
    /// 通信承载模式（默认经转接板 CPPI V3；可选纯 Modbus RTU 直连）
    /// </param>
    public PS02Base(DeviceCommSettings settings, byte slaveAddress = 1,
        PS02FrameMode frameMode = PS02FrameMode.CpplV3)
        : base(settings, new ModbusRtuCodec(slaveAddress), CreateFrameStrategy(slaveAddress, frameMode))
    {
        _slaveAddress = slaveAddress;
        _frameMode = frameMode;
        _cppiV3FrameStrategy = CreateCppiV3Strategy(initialSequenceNumber: 0x01);
        _logFrameStrategy = CreateModbusOverCpplV3Strategy();

        Name = settings switch
        {
            SerialPortSettings sp => $"PS02@{sp.PortName}",
            TcpSettings tcp => $"PS02@{tcp.IpAddress}:{tcp.Port}",
            _ => "PS02"
        };
    }

    /// <summary>
    /// 配置构造函数默认信息
    /// </summary>
    protected override void ConstructDefaultInfo()
    {
        base.ConstructDefaultInfo();
        Name = "PS02";
    }

    /// <summary>
    /// 创建 CPPI V3 原始帧策略（目标地址 0x000123，源地址 0x112236）。
    /// </summary>
    private static CpplV3FrameStrategy CreateCppiV3Strategy(byte initialSequenceNumber = 0x10)
    {
        return new CpplV3FrameStrategy(
            targetAddress: new byte[] { 0x23, 0x01, 0x00 },
            sourceAddress: new byte[] { 0x36, 0x22, 0x11 },
            initialSequenceNumber: initialSequenceNumber);
    }

    /// <summary>
    /// 创建 Modbus over CPPI V3 组合帧策略（自动追加/剥离 Modbus CRC16）。
    /// </summary>
    private static ModbusOverCpplV3FrameStrategy CreateModbusOverCpplV3Strategy(byte initialSequenceNumber = 0x10)
    {
        return new ModbusOverCpplV3FrameStrategy(CreateCppiV3Strategy(initialSequenceNumber));
    }

    /// <summary>
    /// 按通信承载模式选择数据链路帧策略：
    /// CPPI V3 → Modbus over CPPI V3 组合策略；纯 Modbus RTU → 标准 ModbusRtuFrameStrategy。
    /// </summary>
    private static IFrameStrategy CreateFrameStrategy(byte slaveAddress, PS02FrameMode frameMode)
    {
        return frameMode == PS02FrameMode.ModbusRtu
            ? new ModbusRtuFrameStrategy(slaveAddress)
            : CreateModbusOverCpplV3Strategy();
    }

    /// <summary>
    /// 校验当前是否为 CPPI V3 转接板模式；转接板专属功能在纯 Modbus RTU 模式下不可用。
    /// </summary>
    private void EnsureCpplV3(string operation)
    {
        if (_frameMode != PS02FrameMode.CpplV3)
            throw new NotSupportedException(
                $"{operation} 仅支持 CPPI V3 转接板链路，当前设备运行在纯 Modbus RTU 模式");
    }

    #endregion 构造函数

    // ═══════════════════════════════════════════════════════════
    // 发送扩展钩子 - 添加 CPPI V3 帧日志（不重写发送主流程）
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 发送前额外记录 CPPI V3 封装后的完整帧，便于与转换板日志对比。
    /// 发送/接收/错误检测/重试仍由 DeviceBase 统一处理。
    /// </summary>
    protected override void OnBeforeSend(Command command, byte[] request)
    {
        base.OnBeforeSend(command, request);

        try
        {
            if (_frameMode == PS02FrameMode.CpplV3)
            {
                var cppiV3Frame = _logFrameStrategy.BuildFrame(request);
                CommunicationLogger.LogRaw(Name, ">>> CPPI V3 发送帧", cppiV3Frame);
            }
            else
            {
                var rtuFrame = new ModbusRtuFrameStrategy(_slaveAddress).BuildFrame(request);
                CommunicationLogger.LogRaw(Name, ">>> Modbus RTU 发送帧", rtuFrame);
            }
        }
        catch (Exception ex)
        {
            CommunicationLogger.LogError(Name, "构建发送帧日志失败", ex);
        }
    }

    /// <summary>
    /// 发送命令并接收响应。
    /// 在基类收发流程之外补充两件事：
    /// 1. 写命令（F41）发送前清一次接收缓冲，吃掉上一条指令在途的迟到/重复应答；
    /// 2. 识别转接板对「Modbus 转发失败」只回 1 字节错误码（100~113）的情况并按可重试错误上抛。
    /// </summary>
    protected override async Task<byte[]> SendAsync(Command command, CancellationToken ct = default)
    {
        // 写命令（F41）的确认帧最容易被"上一条指令在途的迟到/重复应答"顶掉，
        // 因此发送前先清一次缓冲、静默片刻再清一次，把在途字节吃掉。
        if (command.Kind == CommandKind.Write)
        {
            await DrainReceiveBufferAsync(ct);
            await Task.Delay(30, ct);
            await DrainReceiveBufferAsync(ct);
        }

        var response = await base.SendAsync(command, ct).ConfigureAwait(false);

        // 转接板对「Modbus 转发失败」只回 1 字节错误码（100~113），没有 Modbus 响应体。
        // 这类应答必须在这里按「转接板返回错误」上抛：否则下游解码器只会报
        // 「响应长度不足」「序列号响应无效：长度=1」，重试日志看起来像随机失败
        // （现场：写模块 SN 时 0x6E=110，读 AD 码时 0x70=112）。
        // 合法的 Modbus 响应最短也有 3 字节（从站+功能+异常码，CRC 已被链路层剥离），故长度=1 必为错误码。
        if (response.Length == 1 && response[0] != 0)
        {
            var code = response[0];
            var codeName = Enum.IsDefined(typeof(ConverterErrorCode), code)
                ? ((ConverterErrorCode)code).ToString()
                : $"未知错误({code})";
            CommunicationLogger.LogError(Name,
                $"转接板 Modbus 转发失败: {codeName}({code})，命令 {command.Id}");
            throw new DeviceDecodeException(
                $"转接板 Modbus 转发失败: {codeName}({code})（命令 {command.Id}）；" +
                "通常为下游模块无应答或应答异常（模块未上电/接线不良/OWI 未启用），可重试");
        }

        return response;
    }

    // ═══════════════════════════════════════════════════════════
    // 通用读写方法
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 通过 F03 读取单个保持寄存器值
    /// </summary>
    /// <param name="registerAddress">
    /// 寄存器地址
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 寄存器值
    /// </returns>
    public async Task<ushort> ReadRegisterAsync(ushort registerAddress, CancellationToken ct = default)
    {
        return await SendForResultAsync(
            Command.Read(0x03, registerAddress, 1),
            raw =>
            {
                var registers = ModbusCodec.ExtractRegisters(raw);
                return registers.Length > 0 ? registers[0] : (ushort)0;
            },
            ct);
    }

    /// <summary>
    /// 通过 F03 读取多个连续寄存器值
    /// </summary>
    /// <param name="startAddress">
    /// 起始寄存器地址
    /// </param>
    /// <param name="count">
    /// 寄存器数量
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 寄存器值数组
    /// </returns>
    public async Task<ushort[]> ReadRegistersAsync(ushort startAddress, ushort count, CancellationToken ct = default)
    {
        return await SendForResultAsync(
            Command.Read(0x03, startAddress, count),
            raw => ModbusCodec.ExtractRegisters(raw),
            ct);
    }

    /// <summary>
    /// 通过 F40 读取寄存器（PS02自定义功能码）
    /// </summary>
    /// <param name="registerAddress">
    /// 寄存器地址
    /// </param>
    /// <param name="count">
    /// 寄存器数量
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 原始响应数据（不含CRC）
    /// </returns>
    public async Task<byte[]> ReadRegistersF40Async(ushort registerAddress, ushort count, CancellationToken ct = default)
    {
        return await SendForResultAsync(
            Command.Read(0x28, registerAddress, count),
            raw => raw,
            ct);
    }

    /// <summary>
    /// 通过 F41 写入寄存器（PS02自定义功能码）
    /// </summary>
    /// <param name="registerAddress">
    /// 起始寄存器地址
    /// </param>
    /// <param name="data">
    /// 写入的原始数据字节
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task WriteRegistersF41Async(ushort registerAddress, byte[] data, CancellationToken ct = default)
    {
        ushort count = (ushort)(data.Length / 2);
        if (data.Length % 2 != 0)
        {
            count++;
        }

        var command = Command.Write(0x29, registerAddress, count.ToString());
        command.Data = data;

        // 写确认偶发丢失/错位：转接板返回的可能是上一条指令的迟到应答（响应头错误），
        // 也可能是被截断的脏帧（长度=1）。这类失败重发即可恢复，不能直接判为设备故障，
        // 否则任务流程会在写 SN 这一步随机失败、手工重试又能通过。
        const int maxAttempts = 3;
        Exception lastError = null;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                await SendForResultAsync(
                    command,
                    raw =>
                    {
                        var normalized = NormalizeModbusResponse(raw);
                        if (normalized == null || normalized.Length < 6)
                        {
                            throw new DeviceException(
                                $"F41 写入确认响应无效: 长度={normalized?.Length ?? 0}，期望至少 6 字节，原始数据={BitConverter.ToString(raw ?? Array.Empty<byte>())}");
                        }

                        if (normalized[0] != _slaveAddress || normalized[1] != 0x29)
                        {
                            throw new DeviceException(
                                $"F41 写入确认响应头错误: {BitConverter.ToString(normalized)}");
                        }

                        ushort responseAddress = (ushort)((normalized[2] << 8) | normalized[3]);
                        ushort responseCount = (ushort)((normalized[4] << 8) | normalized[5]);
                        if (responseAddress != registerAddress || responseCount != count)
                        {
                            throw new DeviceException(
                                $"F41 写入确认不匹配: 地址=0x{responseAddress:X4}、数量={responseCount}，" +
                                $"期望地址=0x{registerAddress:X4}、数量={count}");
                        }

                        return true;
                    },
                    ct);

                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is DeviceException || ex is RequestException)
            {
                lastError = ex;
                if (attempt >= maxAttempts || ct.IsCancellationRequested)
                    break;

                CommunicationLogger.LogInfo(Name,
                    $"F41 写入寄存器 0x{registerAddress:X4} 第 {attempt}/{maxAttempts} 次确认失败，清理残留响应后重试: {ex.Message}");
                await DrainReceiveBufferAsync(ct);
                await Task.Delay(200, ct);
            }
        }

        throw lastError ?? new DeviceException($"F41 写入寄存器 0x{registerAddress:X4} 失败");
    }

    // ═══════════════════════════════════════════════════════════
    // 压力测量（只读）
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 读取实时压力值（F03, 寄存器 0x0002-0x0003）
    /// 返回 float32 大端浮点数，单位 kPa
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 实时压力值（kPa），无效时返回 NaN。
    /// </returns>
    public async Task<double> GetPressureAsync(CancellationToken ct = default)
    {
        return await SendForResultAsync(
            Command.Read(0x03, PS02Registers.Pressure, 2),
            raw => ParseFloat32BigEndian(NormalizeModbusResponse(raw), 3),
            ct);
    }

    /// <summary>
    /// 通过 F40 读取清零后的实时压力值。
    /// PS02 不支持使用 F40 读取 0x0002-0x0003，因此改读调试寄存器 0x700C-0x700D。
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 清零后的压力值（kPa）。
    /// </returns>
    public Task<double> GetPressureF40Async(CancellationToken ct = default)
    {
        return GetZeroedPressureAsync(ct);
    }

    /// <summary>
    /// 读取清零后压力值（F40，寄存器 0x700C-0x700D）。
    /// 寄存器值为 int32 小端定点数，Q 值从 0x503C-0x503D 读取，返回值单位为 kPa。
    /// </summary>
    /// <param name="ct">
    /// 取消令牌。
    /// </param>
    /// <returns>
    /// 清零后的压力值（kPa）。
    /// </returns>
    public async Task<double> GetZeroedPressureAsync(CancellationToken ct = default)
    {
        int qValue = await SendForResultAsync(
            Command.Read(0x28, PS02Registers.TemperatureCompensationAQ, 2),
            raw => ParseF40Int32LittleEndian(raw, "压力定点 Q 值"),
            ct);

        if (qValue < 0 || qValue > 30)
        {
            throw new DeviceException($"压力定点 Q 值无效: {qValue}，期望范围 0~30");
        }

        int pressureFixedPoint = await SendForResultAsync(
            Command.Read(0x28, PS02Registers.ZeroedPressure, 2),
            raw => ParseF40Int32LittleEndian(raw, "清零后压力"),
            ct);

        return pressureFixedPoint / Math.Pow(2.0, qValue);
    }

    // ═══════════════════════════════════════════════════════════
    // 设备信息（只读）
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 读取序列号（F40, 寄存器 0x51A0, 6个寄存器=12字节）
    /// 序列号为 ASCII 字符串，如 "C1025D010001"
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 序列号字符串
    /// </returns>
    public async Task<string> GetSerialNumberAsync(CancellationToken ct = default)
    {
        return await SendForResultAsync(
            Command.Read(0x28, PS02Registers.SerialNumber, 6),
            raw =>
            {
                // 校验响应头，避免把"上一条指令的迟到应答"当成 SN 解析出一串乱码。
                // 去掉转接板可能添加的 0x00 前缀后，正常响应为：
                // [从站地址][0x28][字节数=0x0C][12 字节 SN]（末尾可能带 Modbus CRC）
                var data = NormalizeModbusResponse(raw);
                if (data == null || data.Length < 4 ||
                    data[0] != _slaveAddress || data[1] != 0x28 || data[2] != 12)
                {
                    throw new DeviceException(
                        $"序列号响应无效: 长度={data?.Length ?? 0}，原始数据={BitConverter.ToString(raw ?? Array.Empty<byte>())}");
                }

                int available = data.Length - 3;
                return ExtractAsciiString(data, 3, Math.Min(12, available));
            },
            ct);
    }

    /// <summary>
    /// 读取精度（F40, 寄存器 0x5136）
    /// 返回值 ×100 为百分比，如 10 表示 0.1%
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 精度值（百分比，如 0.1% 返回 0.1）
    /// </returns>
    public async Task<double> GetPrecisionAsync(CancellationToken ct = default)
    {
        ushort raw = await SendForResultAsync(
            Command.Read(0x28, PS02Registers.Precision, 1),
            raw =>
            {
                var normalized = NormalizeModbusResponse(raw);
                var registers = ModbusCodec.ExtractRegisters(normalized);
                return registers.Length > 0 ? registers[0] : (ushort)0;
            },
            ct);
        return raw / 100.0;
    }

    /// <summary>
    /// 设置精度（F41, 寄存器 0x5136）
    /// </summary>
    /// <param name="precision">
    /// 精度值（百分比，如 0.1% 传 0.1）
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SetPrecision(double precision, CancellationToken ct = default)
    {
        if (double.IsNaN(precision) || precision <= 0 || precision > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(precision), precision, "精度必须在 (0,100]% 范围内");
        }

        // 寄存器 0x5136：精度 ×100 存储（0.04% → 4、0.1% → 10、0.2% → 20）。
        // 必须先四舍五入再取整：0.29×100 = 28.999999999999996，直接强转会静默写成 0.28%。
        var raw = (ushort)Math.Round(precision * 100.0, MidpointRounding.AwayFromZero);
        if (raw == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(precision), precision, "精度过小：×100 后为 0（最小可表示 0.01%）");
        }

        var data = new byte[2];
        data[0] = (byte)(raw >> 8);    // 高字节
        data[1] = (byte)(raw & 0xFF);  // 低字节
        await WriteRegistersF41Async(PS02Registers.Precision, data, ct);
    }

    /// <summary>
    /// 读取压力类型（F40, 寄存器 0x5137）
    /// 0=表压, 2=绝压, 3=差压
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 压力类型
    /// </returns>
    public async Task<PressureType> GetPressureTypeAsync(CancellationToken ct = default)
    {
        ushort raw = await SendForResultAsync(
            Command.Read(0x28, PS02Registers.PressureType, 1),
            raw =>
            {
                var normalized = NormalizeModbusResponse(raw);
                var registers = ModbusCodec.ExtractRegisters(normalized);
                return registers.Length > 0 ? registers[0] : (ushort)0;
            },
            ct);
        return (PressureType)raw;
    }

    /// <summary>
    /// 设置压力类型（F41, 寄存器 0x5137）
    /// 0=表压(Gauge), 2=绝压(Absolute), 3=差压(Differential)
    /// </summary>
    /// <param name="pressureType">
    /// 压力类型
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SetPressureTypeAsync(PressureType pressureType, CancellationToken ct = default)
    {
        // 寄存器 0x5137，2字节大端模式
        var data = new byte[2];
        data[0] = (byte)((ushort)pressureType >> 8);    // 高字节
        data[1] = (byte)((ushort)pressureType & 0xFF);  // 低字节
        await WriteRegistersF41Async(PS02Registers.PressureType, data, ct);
    }

    /// <summary>
    /// 读取迁移量程（F40, 寄存器 0x513E-0x5141）
    /// 返回下限和上限，均为 float32 小端浮点数，单位 kPa
    /// 返回值格式：[CPPI错误码0x00][从站地址][功能码0x28][字节数0x08][下限4字节][上限4字节]
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 量程信息
    /// </returns>
    public Task<PressureRange> GetMigrationRangeAsync(CancellationToken ct = default)
    {
        // 幂等读操作：由 DeviceBase.SendForResultAsync 统一处理响应无效/超时重试
        return SendForResultAsync(
            Command.Read(0x28, PS02Registers.MigrationRangeLower, 4),
            ParseMigrationRangeResponse,
            ct);
    }

    /// <summary>
    /// 解析 F40 迁移量程响应：地址(0) + 功能码(1) + 字节数(2) + 下限(3..6) + 上限(7..10)。
    /// </summary>
    /// <param name="raw">原始响应</param>
    /// <returns>量程信息</returns>
    private PressureRange ParseMigrationRangeResponse(byte[] raw)
    {
        // 移除转接板添加的 0x00 前缀（CPPI 错误码）
        var normalized = NormalizeModbusResponse(raw);

        // 最小长度：地址(1) + 功能码(1) + 字节数(1) + 数据(8) = 11 字节
        if (normalized == null || normalized.Length < 11)
        {
            var actualLen = normalized?.Length ?? 0;
            CommunicationLogger.LogInfo(Name,
                $"GetMigrationRangeAsync 响应无效: 长度={actualLen}（期望≥11），原始数据={BitConverter.ToString(raw)}");
            throw new DeviceException($"F40响应无效: 长度={actualLen}，期望≥11");
        }

        // 验证功能码：F40 响应功能码应为 0x28
        if (normalized[1] != 0x28)
        {
            CommunicationLogger.LogInfo(Name,
                $"GetMigrationRangeAsync 功能码错误: 0x{normalized[1]:X2}（期望0x28），原始数据={BitConverter.ToString(raw)}");
            throw new DeviceException($"F40功能码错误: 0x{normalized[1]:X2}，期望0x28");
        }

        return new PressureRange
        {
            Lower = ParseFloat32LittleEndian(normalized, 3),
            Upper = ParseFloat32LittleEndian(normalized, 7)
        };
    }

    /// <summary>
    /// 读取输出电压上下限（F40, 寄存器 0x51B0-0x51B3）。
    /// 下限和上限均为 float32 小端浮点数，单位 V。
    /// </summary>
    /// <param name="ct">
    /// 取消令牌。
    /// </param>
    /// <returns>
    /// 输出电压范围。
    /// </returns>
    public async Task<OutputVoltageRange> GetOutputVoltageRangeAsync(CancellationToken ct = default)
    {
        return await SendForResultAsync(
            Command.Read(0x28, PS02Registers.OutputVoltageLower, 4),
            raw =>
            {
                var normalized = NormalizeModbusResponse(raw);
                if (normalized == null || normalized.Length < 11)
                {
                    throw new DeviceException(
                        $"输出电压范围 F40 响应无效: 长度={normalized?.Length ?? 0}，期望至少 11 字节");
                }

                if (normalized[0] != _slaveAddress)
                {
                    throw new DeviceException(
                        $"输出电压范围响应从站地址错误: 0x{normalized[0]:X2}，期望 0x{_slaveAddress:X2}");
                }

                if (normalized[1] != 0x28)
                {
                    throw new DeviceException(
                        $"输出电压范围响应功能码错误: 0x{normalized[1]:X2}，期望 0x28");
                }

                if (normalized[2] < 8)
                {
                    throw new DeviceException(
                        $"输出电压范围响应数据长度不足: {normalized[2]} 字节，期望至少 8 字节");
                }

                return new OutputVoltageRange
                {
                    Lower = (float)ParseFloat32LittleEndian(normalized, 3),
                    Upper = (float)ParseFloat32LittleEndian(normalized, 7)
                };
            },
            ct);
    }

    /// <summary>
    /// 读取固件版本（F40, 寄存器 0x8010, 多个寄存器）
    /// 返回 ASCII 字符串，如 "A20A V00.00.00.01"
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 固件版本字符串
    /// </returns>
    public async Task<string> GetFirmwareVersionAsync(CancellationToken ct = default)
    {
        return await SendForResultAsync(
            Command.Read(0x28, PS02Registers.FirmwareVersion, 9),
            raw => ExtractAsciiString(raw, 4, 18),
            ct);
    }

    /// <summary>
    /// 读取硬件版本（F40, 寄存器 0x801A, 多个寄存器）
    /// 返回 ASCII 字符串，如 "A20A V0.1"
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 硬件版本字符串
    /// </returns>
    public async Task<string> GetHardwareVersionAsync(CancellationToken ct = default)
    {
        return await SendForResultAsync(
            Command.Read(0x28, PS02Registers.HardwareVersion, 5),
            raw => ExtractAsciiString(raw, 4, 10),
            ct);
    }

    /// <summary>
    /// 读取模块类型（F40, 寄存器 0x8020）
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 模块类型值
    /// </returns>
    public async Task<ushort> GetModuleTypeAsync(CancellationToken ct = default)
    {
        return await SendForResultAsync(
            Command.Read(0x28, PS02Registers.ModuleType, 1),
            raw =>
            {
                var normalized = NormalizeModbusResponse(raw);
                var registers = ModbusCodec.ExtractRegisters(normalized);
                return registers.Length > 0 ? registers[0] : (ushort)0;
            },
            ct);
    }

    /// <summary>
    /// 读取设备标识信息（序列号 + 固件版本 + 硬件版本）
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 设备标识
    /// </returns>
    public async Task<DeviceIdentification> GetIdentificationAsync(CancellationToken ct = default)
    {
        var sn = await GetSerialNumberAsync(ct);
        var fw = await GetFirmwareVersionAsync(ct);
        var hw = await GetHardwareVersionAsync(ct);
        return new DeviceIdentification
        {
            SerialNumber = sn,
            FirmwareVersion = fw,
            HardwareVersion = hw
        };
    }

    // ═══════════════════════════════════════════════════════════
    // 量程迁移（读写）
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 写入迁移量程（F41, 寄存器 0x513E-0x5142）
    /// 量程下限和上限均为 float32 小端浮点数，单位 kPa
    /// 寄存器布局：下限(2) + 上限(2) + 使能标志(1) = 5个寄存器
    /// </summary>
    /// <param name="lower">
    /// 量程下限（kPa）
    /// </param>
    /// <param name="upper">
    /// 量程上限（kPa）
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SetMigrationRangeAsync(float lower, float upper, CancellationToken ct = default)
    {
        // 5个寄存器 = 10字节：下限(4) + 上限(4) + 使能标志(2)
        var data = new byte[10];
        WriteFloat32LittleEndian(data, 0, lower);   // 下限，小端模式
        WriteFloat32LittleEndian(data, 4, upper);   // 上限，小端模式
        data[8] = 0x00;                           // 使能标志高字节
        data[9] = 0x01;                           // 使能标志低字节（0x0001 = 启用迁移）

        await WriteRegistersF41Async(PS02Registers.MigrationRangeLower, data, ct);
    }

    /// <summary>
    /// 读取清零值（F40, 寄存器 0x512E，float32 小端，单位 kPa）。
    /// 清零值用于绝压迁移密封表压时的去皮偏移：输出 = 原始值 − 清零值。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>清零值（kPa）；未写入时为 NaN。</returns>
    public async Task<double> GetZeroValueAsync(CancellationToken ct = default)
    {
        return await SendForResultAsync(
            Command.Read(0x28, PS02Registers.ZeroValue, 2),
            raw =>
            {
                var normalized = NormalizeModbusResponse(raw);
                if (normalized == null || normalized.Length < 7)
                {
                    throw new DeviceException(
                        $"清零值 F40 响应无效: 长度={normalized?.Length ?? 0}，期望至少 7 字节");
                }

                if (normalized[0] != _slaveAddress || normalized[1] != 0x28 || normalized[2] < 4)
                {
                    throw new DeviceException($"清零值响应帧头异常: {BitConverter.ToString(normalized)}");
                }

                return ParseFloat32LittleEndian(normalized, 3);
            },
            ct);
    }

    /// <summary>
    /// 读取标定量程（F40, 寄存器 0x513A，float32 小端 ×2，单位 kPa）。
    /// 标定量程是芯片规格量程，与下发订单的「迁移量程」不同，出厂检验只做核验不做比对基准。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>标定量程下限/上限（kPa）。</returns>
    public async Task<PressureRange> GetCalibrationRangeAsync(CancellationToken ct = default)
    {
        return await SendForResultAsync(
            Command.Read(0x28, PS02Registers.CalibrationRangeLower, 4),
            raw =>
            {
                var normalized = NormalizeModbusResponse(raw);
                if (normalized == null || normalized.Length < 11)
                {
                    throw new DeviceException(
                        $"标定量程 F40 响应无效: 长度={normalized?.Length ?? 0}，期望至少 11 字节");
                }

                if (normalized[0] != _slaveAddress || normalized[1] != 0x28 || normalized[2] < 8)
                {
                    throw new DeviceException($"标定量程响应帧头异常: {BitConverter.ToString(normalized)}");
                }

                return new PressureRange
                {
                    Lower = ParseFloat32LittleEndian(normalized, 3),
                    Upper = ParseFloat32LittleEndian(normalized, 7)
                };
            },
            ct);
    }

    /// <summary>
    /// 写入清零值（F41, 寄存器 0x512E，float32 小端，单位 kPa）。
    /// </summary>
    /// <param name="value">清零值（kPa）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>写入任务。</returns>
    public async Task SetZeroValueAsync(double value, CancellationToken ct = default)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), "清零值必须是有限数值");
        }

        var data = new byte[4];
        WriteFloat32LittleEndian(data, 0, (float)value);
        await WriteRegistersF41Async(PS02Registers.ZeroValue, data, ct);
    }

    /// <summary>
    /// 写入输出电压上下限（F41, 寄存器 0x51B0-0x51B3）。
    /// 下限和上限均为 float32 小端浮点数，单位 V。
    /// 0x51B4 和 0x51B5 的 DAC 上下限由设备自动生成。
    /// </summary>
    /// <param name="lower">
    /// 输出电压下限，单位 V。
    /// </param>
    /// <param name="upper">
    /// 输出电压上限，单位 V。
    /// </param>
    /// <param name="ct">
    /// 取消令牌。
    /// </param>
    public async Task SetOutputVoltageRangeAsync(float lower, float upper, CancellationToken ct = default)
    {
        if (float.IsNaN(lower) || float.IsInfinity(lower))
            throw new ArgumentOutOfRangeException(nameof(lower), "输出电压下限必须是有限数值");

        if (float.IsNaN(upper) || float.IsInfinity(upper))
            throw new ArgumentOutOfRangeException(nameof(upper), "输出电压上限必须是有限数值");

        if (lower >= upper)
            throw new ArgumentException("输出电压下限必须小于上限", nameof(lower));

        var data = new byte[8];
        WriteFloat32LittleEndian(data, 0, lower);
        WriteFloat32LittleEndian(data, 4, upper);

        await WriteRegistersF41Async(PS02Registers.OutputVoltageLower, data, ct);
    }

    // ═══════════════════════════════════════════════════════════
    // 序列号写入
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 写入序列号（F41, 寄存器 0x51A0, 6个寄存器=12字节）
    /// 序列号为 ASCII 字符串，如 "C1025D010001"
    /// </summary>
    /// <param name="serialNumber">
    /// 序列号字符串（12个字符）
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SetSerialNumberAsync(string serialNumber, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(serialNumber))
        {
            throw new ArgumentException("序列号不能为空", nameof(serialNumber));
        }

        byte[] data = Encoding.ASCII.GetBytes(serialNumber);
        await WriteRegistersF41Async(PS02Registers.SerialNumber, data, ct);
    }

    // ═══════════════════════════════════════════════════════════
    // MODEL 型号 / 工厂 SN（ASCII 定长字符串）
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// MODEL 型号占用的寄存器数量（32 个 = 64 字节）。
    /// 定义已归入 <see cref="PS02Registers.ModelRegisterCount"/>，此处仅保留兼容别名。
    /// </summary>
    public const int ModelRegisterCount = PS02Registers.ModelRegisterCount;

    /// <summary>
    /// 工厂 SN 占用的寄存器数量（7 个 = 14 字节）。
    /// 定义已归入 <see cref="PS02Registers.FactorySerialNumberRegisterCount"/>，此处仅保留兼容别名。
    /// </summary>
    public const int FactorySerialNumberRegisterCount = PS02Registers.FactorySerialNumberRegisterCount;

    /// <summary>
    /// 读取 MODEL 型号（F40, 寄存器 0x5094, 32 个寄存器 = 64 字节 ASCII）。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>型号字符串（遇 0x00 截止）。</returns>
    public Task<string> GetModelStringAsync(CancellationToken ct = default)
    {
        return ReadFixedAsciiAsync(PS02Registers.ModelString, PS02Registers.ModelRegisterCount, "MODEL型号", ct);
    }

    /// <summary>
    /// 写入 MODEL 型号（F41, 寄存器 0x5094，ASCII 后补 0x00 至 64 字节）。
    /// </summary>
    /// <param name="model">型号字符串（最长 64 个字符）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>写入任务。</returns>
    public Task SetModelStringAsync(string model, CancellationToken ct = default)
    {
        return WriteFixedAsciiAsync(PS02Registers.ModelString, PS02Registers.ModelRegisterCount, model, "MODEL型号", ct);
    }

    /// <summary>
    /// 读取工厂 SN（F40, 寄存器 0x51A8, 7 个寄存器 = 14 字节 ASCII）。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>工厂 SN 字符串（遇 0x00 截止）。</returns>
    public Task<string> GetFactorySerialNumberAsync(CancellationToken ct = default)
    {
        return ReadFixedAsciiAsync(PS02Registers.FactorySerialNumber, PS02Registers.FactorySerialNumberRegisterCount, "工厂SN号", ct);
    }

    /// <summary>
    /// 写入工厂 SN（F41, 寄存器 0x51A8，ASCII 后补 0x00 至 14 字节）。
    /// </summary>
    /// <param name="factorySerialNumber">工厂 SN 字符串（最长 14 个字符）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>写入任务。</returns>
    public Task SetFactorySerialNumberAsync(string factorySerialNumber, CancellationToken ct = default)
    {
        return WriteFixedAsciiAsync(
            PS02Registers.FactorySerialNumber, PS02Registers.FactorySerialNumberRegisterCount, factorySerialNumber, "工厂SN号", ct);
    }

    /// <summary>
    /// 读取定长 ASCII 寄存器块（F40）。
    /// </summary>
    /// <param name="address">起始寄存器地址。</param>
    /// <param name="registerCount">寄存器数量。</param>
    /// <param name="fieldName">字段名（用于异常信息）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>ASCII 字符串。</returns>
    private async Task<string> ReadFixedAsciiAsync(
        ushort address, int registerCount, string fieldName, CancellationToken ct)
    {
        int byteCount = registerCount * 2;
        return await SendForResultAsync(
            Command.Read(0x28, address, (ushort)registerCount),
            raw =>
            {
                // 校验响应头，避免把上一条指令的迟到应答当成本字段解析
                var data = NormalizeModbusResponse(raw);
                if (data == null || data.Length < 4 ||
                    data[0] != _slaveAddress || data[1] != 0x28 || data[2] != byteCount)
                {
                    throw new DeviceException(
                        $"{fieldName}响应无效: 长度={data?.Length ?? 0}，原始数据={BitConverter.ToString(raw ?? Array.Empty<byte>())}");
                }

                int available = Math.Min(byteCount, data.Length - 3);
                return ExtractAsciiString(data, 3, available);
            },
            ct);
    }

    /// <summary>
    /// 写入定长 ASCII 寄存器块（F41），不足部分补 0x00。
    /// </summary>
    /// <param name="address">起始寄存器地址。</param>
    /// <param name="registerCount">寄存器数量。</param>
    /// <param name="value">待写入字符串。</param>
    /// <param name="fieldName">字段名（用于异常信息）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>写入任务。</returns>
    private async Task WriteFixedAsciiAsync(
        ushort address, int registerCount, string value, string fieldName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{fieldName}不能为空", nameof(value));
        }

        int byteCount = registerCount * 2;
        byte[] ascii = Encoding.ASCII.GetBytes(value.Trim());
        if (ascii.Length > byteCount)
        {
            throw new ArgumentException(
                $"{fieldName}超长：{ascii.Length} 字节，上限 {byteCount} 字节", nameof(value));
        }

        // new byte[] 本身已全 0，无需 Array.Fill（netstandard2.0 无此 API）
        var data = new byte[byteCount];
        Array.Copy(ascii, data, ascii.Length);
        await WriteRegistersF41Async(address, data, ct);
    }

    // ═══════════════════════════════════════════════════════════
    // 调试/配置指令
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 配置 OWI 通信使能（F41, 寄存器 0x8000）
    /// </summary>
    /// <param name="enable">
    /// true=进入OWI通信模式, false=回到DAC工作模式
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SetOwiEnableAsync(bool enable, CancellationToken ct = default)
    {
        var data = new byte[2];
        data[0] = 0x00;
        data[1] = enable ? (byte)0x01 : (byte)0x00;
        await WriteRegistersF41Async(PS02Registers.OwiEnable, data, ct);
    }

    /// <summary>
    /// 配置调试模式（F41, 寄存器 0x8002）
    /// </summary>
    /// <param name="enable">
    /// true=进入调试模式, false=回到变送输出模式
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SetDebugModeAsync(bool enable, CancellationToken ct = default)
    {
        var data = new byte[2];
        data[0] = 0x00;
        data[1] = enable ? (byte)0x01 : (byte)0x00;
        await WriteRegistersF41Async(PS02Registers.DebugMode, data, ct);
    }

    /// <summary>
    /// 设置调试模式 DAC 输出值（F41, 寄存器 0x8003）
    /// </summary>
    /// <param name="value">
    /// DAC 输出值
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SetDebugDacValueAsync(ushort value, CancellationToken ct = default)
    {
        var data = new byte[2];
        data[0] = (byte)(value >> 8);
        data[1] = (byte)(value & 0xFF);
        await WriteRegistersF41Async(PS02Registers.DebugDacValue, data, ct);
    }

    /// <summary>
    /// 配置恒流源0（F41, 寄存器 0x8006）
    /// </summary>
    /// <param name="config">
    /// 配置值（0x0000-0x000F）
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SetCurrentSource0Async(ushort config, CancellationToken ct = default)
    {
        var data = new byte[2];
        data[0] = (byte)(config >> 8);
        data[1] = (byte)(config & 0xFF);
        await WriteRegistersF41Async(PS02Registers.CurrentSource0, data, ct);
    }

    /// <summary>
    /// 配置恒流源1（F41, 寄存器 0x8007）
    /// </summary>
    /// <param name="config">
    /// 配置值（0x0000-0x000F）
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SetCurrentSource1Async(ushort config, CancellationToken ct = default)
    {
        var data = new byte[2];
        data[0] = (byte)(config >> 8);
        data[1] = (byte)(config & 0xFF);
        await WriteRegistersF41Async(PS02Registers.CurrentSource1, data, ct);
    }

    /// <summary>
    /// 配置 ADC 采样率（F41, 寄存器 0x800A）
    /// </summary>
    /// <param name="config">
    /// 配置值（0x0000-0x0010）
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SetAdcSampleRateAsync(ushort config, CancellationToken ct = default)
    {
        var data = new byte[2];
        data[0] = (byte)(config >> 8);
        data[1] = (byte)(config & 0xFF);
        await WriteRegistersF41Async(PS02Registers.AdcSampleRate, data, ct);
    }

    #region 转接板指令

    // ═══════════════════════════════════════════════════════════
    // 转接板 CPPI V3 指令
    // ═══════════════════════════════════════════════════════════
    //
    // 通信参数：
    //   PC（主机）源地址：0x112236 (36 22 11)
    //   转接板（从机）目标地址：0x000123 (23 01 00)
    //
    // 功能码定义：
    //   0x0106 - 读取设备固件版本（返回 ASCII 字符串）
    //   0x0108 - 读取设备硬件版本（返回 ASCII 字符串）
    //   0x0210 - 设定输出项目（参数：项目代号 + 输出值类型）
    //   0x0300 - 扫描从设备（启动扫描，参数：控制字节 0x01=开始）
    //   0x0301 - 获取扫描结果（返回接口类型：0=未连接, 1=OWI电流, 2=OWI电压, 3=485）
    //
    // 错误码定义：
    //   0x00 - 无错误
    //   100 - CRC 校验错误
    //   101 - 无此指令
    //   102 - 当前状态不支持此操作
    //   103 - 密码错误
    //   104 - 参数格式错误
    //   105 - 参数超范围
    //   106 - 执行错误
    //   107 - 参数错误

    /// <summary>
    /// 扫描从设备（功能码 0x0300）
    /// 返回下游设备的接口类型
    /// </summary>
    /// <param name="scanType">
    /// 扫描类型：0x00=标准扫描, 0x01=详细扫描
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 设备接口类型
    /// </returns>
    public async Task<DeviceInterfaceType> ScanDeviceAsync(byte scanType = 0x00, CancellationToken ct = default)
    {
        // 构建 CPPI V3 帧：功能码 0x0300，数据 [scanType]
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0300, new byte[] { scanType });
        CommunicationLogger.LogRaw(Name, $">>> 转接板指令: 扫描从设备 (类型:{scanType})", frame);

        var response = await SendRawFrameAsync(frame, ct);

        // 使用帧策略解析 CPPI V3 帧
        if (!_cppiV3FrameStrategy.TryParseRawFrame(response, out _, out byte[] frameData))
        {
            throw new DeviceException($"转接板响应帧解析失败，数据: {BitConverter.ToString(response)}");
        }

        // 至少需要 1 字节错误码
        if (frameData.Length < 1)
        {
            throw new DeviceException("转接板响应数据为空");
        }

        // 检查错误码
        byte errorCode = frameData[0];
        if (errorCode != 0)
        {
            var errorName = Enum.IsDefined(typeof(ConverterErrorCode), errorCode)
                ? ((ConverterErrorCode)errorCode).ToString()
                : $"未知错误({errorCode})";
            throw new DeviceProtocolException($"转接板返回错误: {errorName}");
        }

        // 根据文档，0x0300扫描从设备的返回参数是"无"
        // 如果有接口类型数据（frameData > 1 字节），返回接口类型（兼容旧固件）
        if (frameData.Length > 1)
        {
            return (DeviceInterfaceType)frameData[1];
        }

        // 如果只有错误码（frameData == 1 字节），返回 NotConnected
        // 这是正常行为，因为0x0300不返回扫描结果
        CommunicationLogger.LogInfo(Name, "扫描指令已发送，需通过0x0301获取扫描结果");
        return DeviceInterfaceType.NotConnected;
    }

    /// <summary>
    /// 读取转接板固件版本（功能码 0x0106）
    /// 返回 ASCII 字符串，如 "A20-98 V00.00.00.07"
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 固件版本字符串
    /// </returns>
    public async Task<string> GetConverterFirmwareVersionAsync(CancellationToken ct = default)
    {
        // 构建 CPPI V3 帧：功能码 0x0106，无数据
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0106);
        CommunicationLogger.LogRaw(Name, ">>> 转接板指令: 读取固件版本", frame);

        var response = await SendRawFrameAsync(frame, ct);
        var data = ParseConverterResponse(response, 0);

        // 解析 ASCII 字符串（跳过错误码）
        return Encoding.ASCII.GetString(data).TrimEnd('\0');
    }

    /// <summary>
    /// 读取转接板硬件版本（功能码 0x0108）
    /// 返回 ASCII 字符串，如 "A20-98 V00.01"
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 硬件版本字符串
    /// </returns>
    public async Task<string> GetConverterHardwareVersionAsync(CancellationToken ct = default)
    {
        // 构建 CPPI V3 帧：功能码 0x0108，无数据
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0108);
        CommunicationLogger.LogRaw(Name, ">>> 转接板指令: 读取硬件版本", frame);

        var response = await SendRawFrameAsync(frame, ct);
        var data = ParseConverterResponse(response, 0);

        // 解析 ASCII 字符串（跳过错误码）
        return Encoding.ASCII.GetString(data).TrimEnd('\0');
    }

    /// <summary>
    /// 设定输出项目（功能码 0x0210）
    /// 控制转接板的电流/电压输出
    /// </summary>
    /// <param name="project">
    /// 输出项目代号
    /// </param>
    /// <param name="deviceCategory">
    /// 测量设备类别：0=测量OWI模块输出，1=测量标准板输出
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SetOutputProjectAsync(OutputProject project, MeasurementDeviceCategory deviceCategory, CancellationToken ct = default)
    {
        // 构建 CPPI V3 帧：功能码 0x0210，数据 [项目代号, 测量设备类别]
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0210, new byte[] { (byte)project, (byte)deviceCategory });
        CommunicationLogger.LogRaw(Name, $">>> 转接板指令: 设定输出项目 ({project}, {deviceCategory})", frame);

        var response = await SendRawFrameAsync(frame, ct);
        ParseConverterResponse(response, 0); // 验证无错误
    }

    /// <summary>
    /// 关闭所有输出（功能码 0x0210 的便捷方法）
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task DisableAllOutputAsync(CancellationToken ct = default)
    {
        await SetOutputProjectAsync(OutputProject.Off, MeasurementDeviceCategory.OwiModule, ct);
    }

    /// <summary>
    /// 读取转接板内部参数（功能码 0x0301）
    /// 返回参数值（1 字节）
    /// </summary>
    /// <param name="parameterIndex">
    /// 参数索引（0-4，对应流水号 0x07-0x0B）
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 参数值
    /// </returns>
    public async Task<byte> ReadConverterParameterAsync(byte parameterIndex, CancellationToken ct = default)
    {
        // 构建 CPPI V3 帧：功能码 0x0301，无数据
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0301);
        CommunicationLogger.LogRaw(Name, $">>> 转接板指令: 读取参数 #{parameterIndex}", frame);

        var response = await SendRawFrameAsync(frame, ct);
        var data = ParseConverterResponse(response, 1);

        // 返回值在错误码之后的第一个字节
        return data[0];
    }

    /// <summary>
    /// 获取扫描结果（功能码 0x0301）
    /// 查询从设备扫描结果，返回连接的设备接口类型
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 设备接口类型（NotConnected, OwiCurrent, OwiVoltage, Rs485）
    /// </returns>
    public async Task<DeviceInterfaceType> GetScanResultAsync(CancellationToken ct = default)
    {
        // 构建 CPPI V3 帧：功能码 0x0301，无数据
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0301);
        CommunicationLogger.LogRaw(Name, ">>> 转接板指令: 获取扫描结果", frame);

        var response = await SendRawFrameAsync(frame, ct);

        // 使用帧策略解析 CPPI V3 帧
        if (!_cppiV3FrameStrategy.TryParseRawFrame(response, out _, out byte[] frameData))
        {
            throw new DeviceException($"转接板响应帧解析失败，数据: {BitConverter.ToString(response)}");
        }

        // 至少需要 1 字节错误码 + 1 字节扫描结果
        if (frameData.Length < 2)
        {
            throw new DeviceException($"转接板响应数据长度不足: 期望至少 2 字节，实际 {frameData.Length} 字节");
        }

        // 检查错误码
        byte errorCode = frameData[0];
        if (errorCode != 0)
        {
            var errorName = Enum.IsDefined(typeof(ConverterErrorCode), errorCode)
                ? ((ConverterErrorCode)errorCode).ToString()
                : $"未知错误({errorCode})";
            throw new DeviceProtocolException($"转接板返回错误: {errorName}");
        }

        // 解析扫描结果（错误码之后的第1个字节）
        byte scanResult = frameData[1];
        CommunicationLogger.LogInfo(Name, $"扫描结果: {scanResult} ({(DeviceInterfaceType)scanResult})");

        return (DeviceInterfaceType)scanResult;
    }

    /// <summary>
    /// 通过转接板发送 Modbus RTU 指令（功能码 0x0400）
    /// 转接板将 Modbus RTU 报文透传给下游变送器
    /// </summary>
    /// <param name="modbusFrame">
    /// 完整的 Modbus RTU 报文（含 CRC16）
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <param name="responseTimeoutMs">
    /// 响应超时（毫秒）
    /// </param>
    /// <param name="acceptModbusResponse">
    /// 可选的 Modbus 应答过滤器：返回 false 表示该帧是「上一拍的迟到应答」，接收层丢弃后继续等待。
    /// </param>
    /// <returns>
    /// Modbus RTU 响应（不含 CPPI 错误码）
    /// </returns>
    private async Task<byte[]> SendModbusForwardAsync(byte[] modbusFrame, CancellationToken ct,
        int responseTimeoutMs = ForwardResponseTimeoutMs, Func<byte[], bool> acceptModbusResponse = null)
    {
        EnsureCpplV3("转接板 Modbus 转发");

        // 使用 _cppiV3FrameStrategy（端口38，功能码0x0400）构建 CPPI V3 帧
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0400, modbusFrame);
        CommunicationLogger.LogRaw(Name, ">>> 转接板 Modbus 转发", frame);

        // 帧级过滤：转接板的转发应答常「迟到一拍」，不属于本次请求的完整帧直接丢弃后继续等，
        // 只有「转接板明确错误码」/「空应答（仅错误码，无 Modbus 数据）」或「Modbus 响应符合期望」的帧
        // 才算本次应答，其余丢弃继续等。
        Func<byte[], bool> acceptFrame = null;
        if (acceptModbusResponse is not null)
        {
            acceptFrame = raw =>
            {
                if (!_cppiV3FrameStrategy.TryParseRawFrame(raw, out _, out byte[] data)) return false;
                if (data.Length < 1) return false;
                if (data[0] != 0) return true;  // 转接板明确错误码：交给上层抛出，不能静默丢弃
                if (data.Length == 1) return true; // 空应答（仅 0x00）：转接板没拿到模块数据，立刻重试最快
                return acceptModbusResponse(data.AsSpan(1).ToArray());
            };
        }

        var response = await SendRawFrameAsync(frame, ct, responseTimeoutMs, acceptFrame);

        // 使用帧策略解析 CPPI V3 响应
        if (!_cppiV3FrameStrategy.TryParseRawFrame(response, out _, out byte[] frameData))
        {
            throw new DeviceException($"转接板响应帧解析失败，数据: {BitConverter.ToString(response)}");
        }

        // 至少需要 1 字节错误码 + Modbus 响应
        if (frameData.Length < 1)
        {
            throw new DeviceException("转接板响应数据为空");
        }

        // 检查 CPPI 错误码
        byte errorCode = frameData[0];
        if (errorCode != 0)
        {
            var errorName = Enum.IsDefined(typeof(ConverterErrorCode), errorCode)
                ? ((ConverterErrorCode)errorCode).ToString()
                : $"未知错误({errorCode})";

            // 未定义错误码（>107）多为「模块无应答时转接板把残留/错位的旧报文回传」，
            // 首字节被误当作错误码（例如 AD 请求里的寄存器地址高字节 0x70 = 112）。
            // 把原始响应打出来，便于区分「真实固件错误码」与「残帧错位」。
            if (!Enum.IsDefined(typeof(ConverterErrorCode), errorCode))
            {
                var raw = BitConverter.ToString(response);
                CommunicationLogger.LogError(Name, $"Modbus 转发返回未定义错误码 {errorCode}，原始响应={raw}");
                throw new DeviceException(
                    $"转接板返回错误: {errorName}；原始响应={raw}（未定义错误码通常是模块无应答/应答错位导致的残帧，可重试）");
            }

            throw new DeviceException($"转接板返回错误: {errorName}");
        }

        // 提取 Modbus 响应（跳过 CPPI 错误码）
        if (frameData.Length > 1)
        {
            var modbusResponse = new byte[frameData.Length - 1];
            Array.Copy(frameData, 1, modbusResponse, 0, modbusResponse.Length);
            CommunicationLogger.LogRaw(Name, "<<< Modbus 响应", modbusResponse);
            return modbusResponse;
        }

        // 只有错误码、没有 Modbus 数据：现场很常见于「首次转发抓不到模块应答」
        // （调试工具实测：第一次发 01 28 70 00 00 20 7A D4 只回 00，重发一次即回完整 70 字节数据）。
        // 调用方明确要数据时，直接抛「可重试」的异常，让上层立即重发，不必白等满超时。
        if (acceptModbusResponse is not null)
        {
            throw new DeviceException("转接板返回空应答（仅错误码 0x00，无 Modbus 数据），模块首次未应答，可立即重试");
        }

        return Array.Empty<byte>();
    }

    /// <summary>
    /// 带重试地通过转接板转发 Modbus RTU 指令。
    ///
    /// 现场特性（新旧平台日志均可见）：
    /// 1）转接板的转发应答经常「迟到一拍」，即本次读到的是上一条指令的应答 → 用 <paramref name="acceptResponse"/> 做帧级过滤；
    /// 2）下游模块不在 485 通道（扫描结果=NotConnected）时转接板**根本不回帧** → 超时后先做通道自检/恢复，
    ///    而不是盲目重发；重试之间**不再清空接收缓冲**（清空会把属于自己的迟到应答一起丢掉，越重试越落后）。
    /// </summary>
    /// <param name="modbusFrame">完整的 Modbus RTU 报文（含 CRC16）。</param>
    /// <param name="operation">操作名（日志用）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="responseTimeoutMs">响应超时（毫秒）。</param>
    /// <param name="maxAttempts">最大尝试次数。</param>
    /// <param name="acceptResponse">
    /// 可选的 Modbus 响应过滤器（参数为去掉转接板错误码后的 Modbus 应答）：
    /// 返回 false 表示这是「上一拍的迟到应答」，接收层会丢弃该帧并继续等待真正属于自己的应答。
    /// </param>
    /// <param name="validateResponse">
    /// 可选的最终校验器：拿到被接受的应答后再校验一次，不符则抛出 <see cref="DeviceException"/>（会触发重试）。
    /// </param>
    /// <param name="ensureRs485Channel">
    /// true=发送前先确认下游模块挂在 485 通道上（不在通道上时先做扫描恢复窗口）。
    /// 仅用于「必须有 Modbus 应答」的读写指令；OWI 开关这类单向指令不要开启，否则会在模块处于
    /// OWI 模式时白等一轮扫描窗口。
    /// </param>
    /// <returns>Modbus 响应（不含 CPPI 错误码）。</returns>
    private async Task<byte[]> SendModbusForwardWithRetryAsync(
        byte[] modbusFrame,
        string operation,
        CancellationToken ct,
        int responseTimeoutMs = ForwardResponseTimeoutMs,
        int maxAttempts = 3,
        Func<byte[], bool> acceptResponse = null,
        Action<byte[]> validateResponse = null,
        bool ensureRs485Channel = false)
    {
        EnsureCpplV3(operation);

        // 转发前先确认通道：现场日志显示「扫描结果=NotConnected」时 0x0400 转发一个字节都收不到，
        // 此时盲目发送只能白等到超时；先跑一轮扫描恢复窗口，能恢复就直接发。
        if (ensureRs485Channel && !await EnsureForwardChannelReadyAsync(ct))
        {
            var state = await TryGetScanStateSafeAsync(ct);
            throw new DeviceException(
                $"{operation} 失败：转接板未扫描到下游模块（扫描结果={state?.ToString() ?? "未知"}，" +
                $"{(state is null ? "-" : ((byte)state).ToString())}），0x0400 转发不会被应答。" +
                "请检查模块供电/接线，先断电上电重扫；扫描到设备后再读 AD。");
        }

        DeviceException lastError = null;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var response = await SendModbusForwardAsync(modbusFrame, ct, responseTimeoutMs, acceptResponse);
                validateResponse?.Invoke(response);
                return response;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (DeviceException ex) when (attempt < maxAttempts)
            {
                lastError = ex;
                CommunicationLogger.LogInfo(Name,
                    $"{operation} 第 {attempt}/{maxAttempts} 次失败，重试: {ex.Message}");

                if (IsResponseTimeout(ex))
                {
                    // 一个字节都没回：先确认下游模块是否还在转接板的扫描结果里（NotConnected 时转发不会被应答）
                    await TryRecoverForwardChannelAsync(ct);
                }

                await Task.Delay(ForwardRetryDelayMs, ct);
            }
            catch (DeviceException ex)
            {
                lastError = ex;
            }
        }

        // 超时收尾：把「转接板无应答」与「下游模块没被扫描到」区分开，避免只报一句误导性的超时
        if (lastError is not null && IsResponseTimeout(lastError))
        {
            var state = await TryGetScanStateSafeAsync(ct);
            if (state is null || state == DeviceInterfaceType.NotConnected)
            {
                // 保留「响应超时」字样：上层（如 OWI 开关指令）依赖该关键字区分「未确认」与「明确错误」
                throw new DeviceException(
                    $"{operation} 失败：转接板响应超时，且扫描结果为 {state?.ToString() ?? "未知"}（未扫描到下游模块），" +
                    "此时 0x0400 转发不会被应答。请检查模块供电/接线，或断电上电后重扫。");
            }
        }

        throw lastError ?? new DeviceException($"{operation} 失败");
    }

    /// <summary>
    /// 读取扫描结果（失败不抛异常，仅用于诊断/恢复）。
    /// </summary>
    private async Task<DeviceInterfaceType?> TryGetScanStateSafeAsync(CancellationToken ct)
    {
        try
        {
            return await GetScanResultAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            CommunicationLogger.LogInfo(Name, $"读取扫描结果失败（诊断用，忽略）：{ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 转发前确认下游模块已被转接板扫描到：先快速查一次扫描结果，未扫到才进入扫描恢复窗口。
    ///
    /// 判定口径是「扫描结果 ≠ NotConnected」而不是「= Rs485」：
    /// 扫描结果表示下游接口类型（1=OWI电流型 / 2=OWI电压型 / 3=Rs485 / 0=未连接），
    /// 电流型、电压型模块同样是 1/2，用「= Rs485」会把它们误判成不可用。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <param name="maxWaitMs">恢复窗口（毫秒）。</param>
    /// <returns>true=已扫描到下游设备。</returns>
    private async Task<bool> EnsureForwardChannelReadyAsync(CancellationToken ct, int maxWaitMs = ForwardChannelWaitMs)
    {
        var state = await TryGetScanStateSafeAsync(ct);
        if (IsForwardChannelReady(state))
        {
            return true;
        }

        CommunicationLogger.LogInfo(Name,
            $"转发前通道检查：扫描结果={state?.ToString() ?? "未知"}，进入 {maxWaitMs} ms 扫描恢复窗口");
        if (!await TryRecoverForwardChannelAsync(ct, maxWaitMs))
        {
            return false;
        }

        // 刚扫回设备时模块可能还在切换接口，静默片刻再发转发，避免第一条又被吞掉
        await Task.Delay(300, ct);
        return true;
    }

    /// <summary>
    /// 扫描结果是否表示「下游设备可用」（任何接口类型都算，只有 NotConnected/未知 不可用）。
    /// </summary>
    private static bool IsForwardChannelReady(DeviceInterfaceType? state)
    {
        return state is not null && state != DeviceInterfaceType.NotConnected;
    }

    /// <summary>
    /// 0x0400 转发拿不到应答时的通道自检/恢复。
    ///
    /// 现场实测：转发超时几乎都发生在「扫描结果 = NotConnected」时——下游模块没挂到转接板上，
    /// 转接板没有数据可回，因此一个字节都不会回。老平台程序的做法是持续轮询扫描，
    /// 等扫回设备后再继续；这里等价实现：窗口内重发扫描并轮询结果。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <param name="maxWaitMs">等待窗口（毫秒）。</param>
    /// <returns>true=已扫描到下游设备。</returns>
    private async Task<bool> TryRecoverForwardChannelAsync(CancellationToken ct, int maxWaitMs = ForwardChannelWaitMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(maxWaitMs);
        try
        {
            var lastScanSentMs = -1000L;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (DateTime.UtcNow < deadline)
            {
                // 每 1 s 重新下发一次扫描（实测：只查结果不会自己恢复，必须反复重发 0x0300）
                if (sw.ElapsedMilliseconds - lastScanSentMs >= 1000)
                {
                    await ScanDeviceAsync(0x00, ct);
                    lastScanSentMs = sw.ElapsedMilliseconds;
                }

                await Task.Delay(200, ct);

                var state = await GetScanResultAsync(ct);
                CommunicationLogger.LogInfo(Name, $"转发通道自检：扫描结果={state}（{(byte)state}）");
                if (IsForwardChannelReady(state))
                {
                    CommunicationLogger.LogInfo(Name, $"转发通道已恢复：扫描结果={state}");
                    return true;
                }
            }

            CommunicationLogger.LogInfo(Name, $"{maxWaitMs} ms 内仍未扫描到下游设备");
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            CommunicationLogger.LogInfo(Name, $"转发通道自检失败（忽略，继续重试）：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 通过转接板启用 OWI 通信模式
    /// 向下游变送器写入寄存器 0x8000 = 0x0001
    /// </summary>
    /// <param name="slaveAddress">
    /// Modbus 从机地址（默认1）
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// true: 指令已下发（含"已下发但未收到确认"），false: 转接板明确返回错误
    /// </returns>
    public async Task<bool> EnableOwiViaConverterAsync(byte slaveAddress = 1, CancellationToken ct = default)
    {
        // 构建 Modbus RTU 帧：F41 写寄存器 0x8000 = 0x0001
        var modbusFrame = BuildModbusRtuFrame(slaveAddress, 0x29, 0x8000, 0x0001, new byte[] { 0x00, 0x01 });
        CommunicationLogger.LogRaw(Name, ">>> Modbus RTU: 启用 OWI 通信模式", modbusFrame);

        try
        {
            // OWI 切换属"开关"性质指令：只发一次，不做多次重试（否则超时会成倍放大等待）
            await SendModbusForwardWithRetryAsync(modbusFrame, "启用 OWI 通信模式", ct, OwiSwitchTimeoutMs, maxAttempts: 1);
            CommunicationLogger.LogInfo(Name, "OWI 通信模式已启用（已收到转接板确认）");
            // 等待设备完成模式切换
            await Task.Delay(200, ct);

            // 清掉本条 F41 写指令可能迟到的应答（01-29-80-00-00-01-84-0C），
            // 否则会被紧接着的第一条 F40 读指令当成响应，导致「响应长度不足 / 帧头不符」。
            await DrainReceiveBufferAsync(ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DeviceException ex) when (IsResponseTimeout(ex))
        {
            // 关键修复：模块切到 OWI 的瞬间转接板经常不回帧（现场日志中模块一旦离开 485 通道，
            // 所有 0x0400 转发都拿不到回帧）。这是"开关指令已下发但无确认"，不能据此判失败并中止自检——
            // 是否真的切换成功，由随后的 F40 读 AD 来验证。
            CommunicationLogger.LogInfo(
                Name,
                $"OWI 使能指令已下发，{OwiSwitchTimeoutMs} ms 内未收到转接板确认（{ex.Message}），按已下发处理，由后续读 AD 验证");
            await Task.Delay(200, ct);
            await DrainReceiveBufferAsync(ct);
            return true;
        }
        catch (DeviceException ex)
        {
            CommunicationLogger.LogError(
                Name,
                $"启用 OWI 通信模式失败：转接板返回明确错误（{ex.Message}）");
            return false;
        }
    }

    /// <summary>
    /// 通过转接板禁用 OWI 通信模式
    /// 向下游变送器写入寄存器 0x8000 = 0x0000
    /// </summary>
    /// <param name="slaveAddress">
    /// Modbus 从机地址（默认1）
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// true: 指令执行成功，false: 指令执行失败
    /// </returns>
    public async Task<bool> DisableOwiViaConverterAsync(byte slaveAddress = 1, CancellationToken ct = default)
    {
        // 构建 Modbus RTU 帧：F41 写寄存器 0x8000 = 0x0000
        var modbusFrame = BuildModbusRtuFrame(slaveAddress, 0x29, 0x8000, 0x0001, new byte[] { 0x00, 0x00 });
        CommunicationLogger.LogRaw(Name, ">>> Modbus RTU: 禁用 OWI 通信模式", modbusFrame);

        try
        {
            await SendModbusForwardWithRetryAsync(modbusFrame, "禁用 OWI 通信模式", ct, OwiSwitchTimeoutMs, maxAttempts: 1);
            CommunicationLogger.LogInfo(Name, "OWI 通信模式已禁用");
            // 等待设备完成模式切换
            await Task.Delay(200, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DeviceException ex) when (IsResponseTimeout(ex))
        {
            // 同启用：开关指令"已下发但未确认"不判失败（否则会把自检流程直接打断）
            CommunicationLogger.LogInfo(
                Name,
                $"OWI 禁用指令已下发，{OwiSwitchTimeoutMs} ms 内未收到转接板确认（{ex.Message}），按已下发处理");
            await Task.Delay(200, ct);
            return true;
        }
        catch (DeviceException ex)
        {
            CommunicationLogger.LogError(
                Name,
                $"禁用 OWI 通信模式失败：转接板返回明确错误（{ex.Message}）");
            return false;
        }
    }

    /// <summary>
    /// 判断是否属于「等不到转接板应答」的超时（区别于设备返回明确错误码）。
    /// </summary>
    /// <param name="ex">异常。</param>
    /// <returns>true=应答超时。</returns>
    private static bool IsResponseTimeout(DeviceException ex)
    {
        return ex.Message.IndexOf("响应超时", StringComparison.Ordinal) >= 0
            || ex.Message.IndexOf("未收到转接板响应", StringComparison.Ordinal) >= 0;
    }

    /// <summary>
    /// 发送原始 CPPI V3 帧并接收响应
    /// </summary>
    private async Task<byte[]> SendRawFrameAsync(byte[] frame, CancellationToken ct,
        int responseTimeoutMs = ConverterResponseTimeoutMs,
        Func<byte[], bool> acceptFrame = null)
    {
        EnsureCpplV3("转接板原始指令");

        // 通过链路层的原始帧通道收发：本设备只负责"帧长什么样"，
        // 读循环、超时、累积、串行化都归 L2 —— 不再越级碰 IPhysicalTransport。
        var channel = RawChannel;

        var options = new RawFrameOptions
        {
            FirstByteTimeoutMs = responseTimeoutMs,
            IdleTimeoutMs = ConverterIdleTimeoutMs,
            PollIntervalMs = 5,
            TryParse = accumulated =>
                _cppiV3FrameStrategy.TryParseRawFrame(accumulated, out int frameLen, out _)
                    ? frameLen
                    : -1,
            AcceptFrame = acceptFrame
        };

        byte[] response;
        try
        {
            response = await channel.ExchangeRawAsync(frame, options, ct).ConfigureAwait(false);
        }
        catch (FrameTimeoutException ex)
        {
            // 统一成 DeviceException，便于上层用「响应超时」关键字区分超时与明确错误码
            throw new DeviceException("转接板响应超时", ex);
        }

        // 记录接收日志
        CommunicationLogger.LogRaw(Name, "<<< 转接板响应", response);

        return response;
    }

    /// <summary>
    /// 丢弃接收缓冲区中的残留字节（含上一条指令的迟到应答）。
    /// 用于命令失败后重试前，避免脏数据被下一条命令当成响应。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    public async Task DrainReceiveBufferAsync(CancellationToken ct = default)
    {
        var channel = RawFrameChannel;
        if (channel is not null)
        {
            await channel.ClearReceiveBufferAsync(ct).ConfigureAwait(false);
            return;
        }

        var transport = Pipeline.Transport;
        if (transport != null && transport.IsOpen)
        {
            await transport.ClearReceiveBufferAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 链路层的原始帧通道（已拼好的帧直发、按调用方规则定界）。
    /// </summary>
    private IRawFrameChannel RawChannel => RawFrameChannel
        ?? throw new DeviceException("当前链路不支持原始帧通道（需要 DirectDataLink）");

    /// <summary>
    /// 解析转接板响应帧
    /// </summary>
    /// <param name="response">
    /// 完整的 CPPI V3 响应帧
    /// </param>
    /// <param name="expectedDataLength">
    /// 期望的数据长度（不含错误码），0 表示不检查
    /// </param>
    /// <returns>
    /// 数据内容（不含错误码）
    /// </returns>
    private byte[] ParseConverterResponse(byte[] response, int expectedDataLength)
    {
        // 使用帧策略解析 CPPI V3 帧（原始模式，不剥离 Modbus CRC）
        if (!_cppiV3FrameStrategy.TryParseRawFrame(response, out int frameLen, out byte[] frameData))
        {
            throw new DeviceException($"转接板响应帧解析失败，数据: {BitConverter.ToString(response)}");
        }

        // 至少需要 1 字节错误码
        if (frameData.Length < 1)
        {
            throw new DeviceException("转接板响应数据为空");
        }

        // 检查错误码
        byte errorCode = frameData[0];
        if (errorCode != 0)
        {
            var errorName = Enum.IsDefined(typeof(ConverterErrorCode), errorCode)
                ? ((ConverterErrorCode)errorCode).ToString()
                : $"未知错误({errorCode})";
            throw new DeviceProtocolException($"转接板返回错误: {errorName}");
        }

        // 提取数据部分（跳过错误码）
        if (frameData.Length > 1)
        {
            var data = new byte[frameData.Length - 1];
            Array.Copy(frameData, 1, data, 0, data.Length);

            // 验证数据长度
            if (expectedDataLength > 0 && data.Length < expectedDataLength)
            {
                throw new DeviceException($"转接板响应数据长度不足: 期望 {expectedDataLength}，实际 {data.Length}");
            }

            return data;
        }

        // 只有错误码，没有额外数据
        if (expectedDataLength > 0)
        {
            throw new DeviceException($"转接板响应数据长度不足: 期望 {expectedDataLength}，实际 0");
        }

        return Array.Empty<byte>();
    }

    // ═══════════════════════════════════════════════════════════
    // 通用指令 (0x01xx)
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 读取转接板设备型号（功能码 0x0102）
    /// 返回 ASCII 字符串，最大 16 字节
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 设备型号字符串
    /// </returns>
    public async Task<string> GetConverterModelAsync(CancellationToken ct = default)
    {
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0102);
        CommunicationLogger.LogRaw(Name, ">>> 转接板指令: 读取设备型号", frame);

        var response = await SendRawFrameAsync(frame, ct);
        var data = ParseConverterResponse(response, 0);

        return Encoding.ASCII.GetString(data).TrimEnd('\0');
    }

    /// <summary>
    /// 读取转接板序列号（功能码 0x0104）
    /// 返回以 NUL 结尾的 ASCII 字符串，最大 16 字节
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 转接板序列号
    /// </returns>
    public async Task<string> GetConverterSerialNumberAsync(CancellationToken ct = default)
    {
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0104);
        CommunicationLogger.LogRaw(Name, ">>> 转接板指令: 读取序列号", frame);

        var response = await SendRawFrameAsync(frame, ct);
        var data = ParseConverterResponse(response, 0);

        if (data.Length > ConverterSerialNumberMaxBytes)
        {
            throw new DeviceException(
                $"转接板序列号响应长度超出范围: 最大 {ConverterSerialNumberMaxBytes} 字节，实际 {data.Length} 字节");
        }

        int terminatorIndex = Array.IndexOf(data, (byte)0);
        int serialNumberLength = terminatorIndex >= 0 ? terminatorIndex : data.Length;
        return Encoding.ASCII.GetString(data, 0, serialNumberLength);
    }

    /// <summary>
    /// 写入转接板序列号（功能码 0x0105）
    /// 写入以 NUL 结尾的 ASCII 字符串，总长度最大 16 字节
    /// </summary>
    /// <param name="serialNumber">
    /// 转接板序列号（最多 15 个 ASCII 字符，结尾 NUL 占 1 字节）
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SetConverterSerialNumberAsync(string serialNumber, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(serialNumber))
            throw new ArgumentException("转接板序列号不能为空", nameof(serialNumber));

        foreach (char character in serialNumber)
        {
            if (character == '\0' || character > 0x7F)
            {
                throw new ArgumentException("转接板序列号只能包含 ASCII 字符且不能包含 NUL", nameof(serialNumber));
            }
        }

        var serialNumberBytes = Encoding.ASCII.GetBytes(serialNumber);
        if (serialNumberBytes.Length >= ConverterSerialNumberMaxBytes)
        {
            throw new ArgumentException(
                $"转接板序列号不能超过 {ConverterSerialNumberMaxBytes - 1} 个 ASCII 字符",
                nameof(serialNumber));
        }

        var payload = new byte[serialNumberBytes.Length + 1];
        Array.Copy(serialNumberBytes, payload, serialNumberBytes.Length);

        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0105, payload);
        CommunicationLogger.LogRaw(Name, $">>> 转接板指令: 写入序列号 ({serialNumber})", frame);

        var response = await SendRawFrameAsync(frame, ct);
        ParseConverterResponse(response, 0); // 验证无错误
    }

    /// <summary>
    /// 读取转接板设备编号（功能码 0x0104）。
    /// </summary>
    /// <remarks>
    /// 兼容旧 API；设备编号即转接板序列号。
    /// </remarks>
    public Task<string> GetConverterDeviceNumberAsync(CancellationToken ct = default)
    {
        return GetConverterSerialNumberAsync(ct);
    }

    /// <summary>
    /// 设置转接板设备编号（功能码 0x0105）。
    /// </summary>
    /// <remarks>
    /// 兼容旧 API；设备编号即转接板序列号。
    /// </remarks>
    public Task SetConverterDeviceNumberAsync(string deviceNumber, CancellationToken ct = default)
    {
        return SetConverterSerialNumberAsync(deviceNumber, ct);
    }

    // ═══════════════════════════════════════════════════════════
    // 核心指令 (0x02xx)
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 读取当前测量项目（功能码 0x0211）
    /// 返回当前正在进行测量和输出的项目代号、原始值和最终值
    /// 响应格式：1字节项目代号 + 4字节原始值(float32小端) + 4字节最终值(float32小端)
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 测量结果
    /// </returns>
    public async Task<ConverterMeasurementResult> GetMeasurementProjectAsync(CancellationToken ct = default)
    {
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0211);
        CommunicationLogger.LogRaw(Name, ">>> 转接板指令: 读取当前测量项目", frame);

        var response = await SendRawFrameAsync(frame, ct);
        var data = ParseConverterResponse(response, 9); // 1 + 4 + 4 = 9 字节

        return new ConverterMeasurementResult
        {
            Project = (MeasurementProject)data[0],
            RawValue = BitConverter.ToSingle(data, 1),    // float32 小端，偏移 1
            FinalValue = BitConverter.ToSingle(data, 5)   // float32 小端，偏移 5
        };
    }

    /// <summary>
    /// 关闭当前输出项目（功能码 0x0212）
    /// 关闭指定的输出项目
    /// </summary>
    /// <param name="project">
    /// 要关闭的项目代号
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task CloseMeasurementProjectAsync(OutputProject project, CancellationToken ct = default)
    {
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0212, new byte[] { (byte)project });
        CommunicationLogger.LogRaw(Name, $">>> 转接板指令: 关闭输出项目 ({project})", frame);

        var response = await SendRawFrameAsync(frame, ct);
        ParseConverterResponse(response, 0); // 验证无错误
    }

    // ═══════════════════════════════════════════════════════════
    // 校准相关 (0x0280-0x0282)
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 读取校准数据份数（功能码 0x0282）
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 校准数据份数
    /// </returns>
    public async Task<ushort> GetCalibrationCountAsync(CancellationToken ct = default)
    {
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0282);
        CommunicationLogger.LogRaw(Name, ">>> 转接板指令: 读取校准份数", frame);

        var response = await SendRawFrameAsync(frame, ct);
        var data = ParseConverterResponse(response, 2); // 2 字节

        // 大端模式：高字节在前
        return (ushort)((data[0] << 8) | data[1]);
    }

    /// <summary>
    /// 读取校准数据（功能码 0x0281）
    /// 读取指定索引的校准数据
    /// </summary>
    /// <param name="index">
    /// 校准数据索引（1=最新，依次累加）
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 校准数据
    /// </returns>
    public async Task<CalibrationData> ReadCalibrationDataAsync(ushort index, CancellationToken ct = default)
    {
        // 参数：索引（2字节大端）
        var paramData = new byte[] { (byte)(index >> 8), (byte)(index & 0xFF) };
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0281, paramData);
        CommunicationLogger.LogRaw(Name, $">>> 转接板指令: 读取校准数据 (索引:{index})", frame);

        var response = await SendRawFrameAsync(frame, ct);

        // 解析响应帧
        if (!_cppiV3FrameStrategy.TryParseRawFrame(response, out _, out byte[] frameData))
            throw new DeviceException($"转接板响应帧解析失败，数据: {BitConverter.ToString(response)}");

        if (frameData.Length < 1)
            throw new DeviceException("转接板响应数据为空");

        byte errorCode = frameData[0];
        if (errorCode != 0)
        {
            var errorName = Enum.IsDefined(typeof(ConverterErrorCode), errorCode)
                ? ((ConverterErrorCode)errorCode).ToString()
                : $"未知错误({errorCode})";
            throw new DeviceProtocolException($"转接板返回错误: {errorName}");
        }

        // 校准数据在错误码之后（可能包含末尾 CRC8 字节）
        var rawData = new byte[frameData.Length - 1];
        Array.Copy(frameData, 1, rawData, 0, rawData.Length);

        // 如果数据长度 > 72，去掉末尾的 CRC8 字节
        int payloadSize = 16 + 4 + 16 + 4 + 16 + 8 + 8; // 72 字节
        var data = rawData.Length > payloadSize
            ? rawData.AsSpan(0, payloadSize).ToArray()
            : rawData;

        return ParseCalibrationData(data);
    }

    /// <summary>
    /// 写入校准数据（功能码 0x0280）
    /// </summary>
    /// <param name="calibrationData">
    /// 校准数据
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task WriteCalibrationDataAsync(CalibrationData calibrationData, CancellationToken ct = default)
    {
        if (calibrationData == null)
            throw new ArgumentNullException(nameof(calibrationData));

        var data = SerializeCalibrationData(calibrationData);
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0280, data);
        CommunicationLogger.LogRaw(Name, ">>> 转接板指令: 写入校准数据", frame);

        var response = await SendRawFrameAsync(frame, ct);
        ParseConverterResponse(response, 0); // 验证无错误
    }

    // ═══════════════════════════════════════════════════════════
    // 其他指令 (0x03xx-0x05xx)
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 模块电源控制（功能码 0x0410）
    /// 控制压力模块的供电
    /// 注：扫描模式时不能关闭压力模块供电
    /// </summary>
    /// <param name="state">
    /// 电源状态
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SetModulePowerAsync(ModulePowerState state, CancellationToken ct = default)
    {
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0410, new byte[] { (byte)state });
        CommunicationLogger.LogRaw(Name, $">>> 转接板指令: 模块电源控制 ({state})", frame);

        var response = await SendRawFrameAsync(frame, ct);
        ParseConverterResponse(response, 0); // 验证无错误
    }

    /// <summary>
    /// 发送心跳帧（功能码 0x0500）
    /// 用于保持与转接板的通信连接
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SendHeartbeatAsync(CancellationToken ct = default)
    {
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0500);
        CommunicationLogger.LogRaw(Name, ">>> 转接板指令: 心跳", frame);

        var response = await SendRawFrameAsync(frame, ct);
        ParseConverterResponse(response, 0); // 验证无错误
    }

    // ═══════════════════════════════════════════════════════════
    // 调试输出相关指令（整机自检：读AD码 / 调试模式 / 电流输出 / 电压输出）
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 读取 AD 码原始值（F40 读寄存器 0x7000，32 个寄存器 = 64 字节）
    /// 通过转接板 Modbus 转发发送，响应解析规则参考《PS02整机自检测试项.xlsx》。
    /// 指令示例：发 01 28 70 00 00 20 7A D4
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// AD 码解析结果（含判定指标）
    /// </returns>
    public async Task<AdCodeResult> ReadAdCodeAsync(CancellationToken ct = default)
    {
        // 构建 Modbus RTU 读帧：F40 读寄存器 0x7000，共 32 个寄存器（64 字节）
        var modbusFrame = BuildModbusReadFrame(_slaveAddress, 0x28, PS02Registers.AdcRawData, 0x0020);
        CommunicationLogger.LogRaw(Name, ">>> Modbus RTU: 读取 AD 码 (F40 0x7000, 32寄存器)", modbusFrame);

        // 先清掉本次请求之前残留的字节（上一条指令的迟到应答）。
        // 注意：只在「发送前」清一次；重试之间不再清（清空会把属于自己的迟到应答一起丢掉，见重试方法说明）。
        await DrainReceiveBufferAsync(ct);

        // 32 寄存器属长报文，模块偶发不响应时转接板会回传残帧/未定义错误码。
        // 关键：用帧级过滤器把「上一拍的迟到应答」（如 OWI 使能的 01-29-80-00-00-01-B4-0C）
        // 丢弃后继续等真正属于自己的 F40 应答，而不是收到脏帧就判超时。
        var modbusResponse = await SendModbusForwardWithRetryAsync(
            modbusFrame,
            "读取 AD 码",
            ct,
            maxAttempts: 3,
            acceptResponse: IsAdCodeModbusResponse,
            validateResponse: ValidateAdCodeFrame,
            ensureRs485Channel: true);

        return ParseAdCodeResponse(modbusResponse);
    }

    /// <summary>
    /// 判断 Modbus 应答是否为本次 F40(0x28) 读 AD 码的应答：从站地址 / 功能码 0x28 / 字节数 ≥ 64。
    /// 用于接收层的帧过滤：不符合的完整帧视为「上一拍的迟到应答」，丢弃后继续等待。
    /// </summary>
    /// <param name="response">去掉转接板错误码后的 Modbus 应答。</param>
    /// <returns>true=属于本条指令的应答。</returns>
    private bool IsAdCodeModbusResponse(byte[] response)
    {
        return response is { Length: >= 3 }
            && response[0] == _slaveAddress
            && response[1] == 0x28
            && response[2] >= 64;
    }

    /// <summary>
    /// 校验 AD 码响应帧头：从站地址 / 功能码 0x28 / 字节数 64。
    /// 帧头不符基本都是「上一条指令的迟到应答」被误收（例如 OWI 使能的 F41 应答
    /// 01-29-80-00-00-01-84-0C，功能码 0x29 且长度为 8 字节）。
    /// </summary>
    /// <param name="response">转接板返回的 Modbus 响应。</param>
    private void ValidateAdCodeFrame(byte[] response)
    {
        if (response is null || response.Length < 3)
        {
            throw new DeviceException(
                $"AD码响应过短：{response?.Length ?? 0} 字节，数据={BitConverter.ToString(response ?? Array.Empty<byte>())}");
        }

        if (response[0] != _slaveAddress || response[1] != 0x28 || response[2] != 64)
        {
            throw new DeviceException(
                $"AD码响应帧头不符（多为上一条指令的迟到应答）：{BitConverter.ToString(response)}，" +
                $"期望 从站=0x{_slaveAddress:X2}/功能码=0x28/字节数=0x40");
        }
    }

    /// <summary>
    /// 通过转接板设置调试模式（F41 写寄存器 0x8002）
    /// 进入 OWI 后，需要进入调试模式才能输出电流/电压。
    /// 指令示例（进入调试模式）：01 29 80 02 00 01 02 00 01 24 C4
    /// </summary>
    /// <param name="enable">
    /// true=进入调试模式（0x0001），false=回到变送输出模式（0x0000）
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SetDebugModeViaConverterAsync(bool enable, CancellationToken ct = default)
    {
        var data = new byte[] { 0x00, enable ? (byte)0x01 : (byte)0x00 };
        var modbusFrame = BuildModbusRtuFrame(_slaveAddress, 0x29, PS02Registers.DebugMode, 0x0001, data);
        CommunicationLogger.LogRaw(Name, $">>> Modbus RTU: 调试模式 ({(enable ? "进入" : "退出")})", modbusFrame);

        // 该指令无返回（文档"回："为空），单向发送
        await SendModbusForwardOnlyAsync(modbusFrame, ct);
    }

    /// <summary>
    /// 通过转接板设置调试模式电流输出（F41 写寄存器 0x8003）
    /// 指令示例：4mA → 01 29 80 03 00 01 02 29 00 FB 45；20mA → 01 29 80 03 00 01 02 CF 49 70 D3
    /// </summary>
    /// <param name="output">
    /// 电流输出档位（4mA / 20mA）
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SetCurrentOutputViaConverterAsync(DebugCurrentOutput output, CancellationToken ct = default)
    {
        await SetDebugDacOutputViaConverterAsync((ushort)output, $"{output}", ct);
    }

    /// <summary>
    /// 通过转接板设置调试模式电压输出（F41 写寄存器 0x8003）
    /// 2V5REF（2.5V 基准）× GAIN=5 → 满量程 12.5V，DAC = V / 12.5 * 65535。
    /// 指令示例：0.5V → 01 29 80 03 00 01 02 0A 3D 23 A4；10V → 01 29 80 03 00 01 02 CC CC B1 80
    /// </summary>
    /// <param name="output">
    /// 电压输出档位（0.5V / 10V）
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SetVoltageOutputViaConverterAsync(DebugVoltageOutput output, CancellationToken ct = default)
    {
        await SetDebugDacOutputViaConverterAsync((ushort)output, $"{output}", ct);
    }

    /// <summary>
    /// 通过转接板设置调试模式 DAC 输出值（F41 写寄存器 0x8003）
    /// 该指令无返回（文档"回："为空），单向发送。
    /// </summary>
    /// <param name="dacValue">
    /// DAC 输出值（大端）
    /// </param>
    /// <param name="description">
    /// 日志描述文本
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    private async Task SetDebugDacOutputViaConverterAsync(ushort dacValue, string description, CancellationToken ct)
    {
        var data = new byte[] { (byte)(dacValue >> 8), (byte)(dacValue & 0xFF) };
        var modbusFrame = BuildModbusRtuFrame(_slaveAddress, 0x29, PS02Registers.DebugDacValue, 0x0001, data);
        CommunicationLogger.LogRaw(Name, $">>> Modbus RTU: 调试输出 ({description}, DAC=0x{dacValue:X4})", modbusFrame);

        // 该指令无返回（文档"回："为空），单向发送
        await SendModbusForwardOnlyAsync(modbusFrame, ct);
    }

    /// <summary>
    /// 解析 AD 码 Modbus 响应（01 28 40 + 64字节数据 + CRC16）
    /// </summary>
    /// <param name="response">
    /// Modbus RTU 响应（含 CRC16）
    /// </param>
    /// <returns>
    /// AD 码解析结果
    /// </returns>
    private AdCodeResult ParseAdCodeResponse(byte[] response)
    {
        // 最小长度：地址(1) + 功能码(1) + 字节数(1) + 数据(64) + CRC(2) = 69
        if (response == null || response.Length < 3 + 64 + 2)
        {
            throw new DeviceException($"AD码响应长度不足: 期望至少69字节，实际 {response?.Length ?? 0} 字节，数据={BitConverter.ToString(response ?? Array.Empty<byte>())}");
        }

        if (response[0] != _slaveAddress)
        {
            throw new DeviceException($"AD码响应从站地址错误: 0x{response[0]:X2}（期望0x{_slaveAddress:X2}）");
        }

        // Modbus 异常应答：功能码最高位置 1（如 0xA8），第 3 字节为异常码
        if ((response[1] & 0x80) != 0)
        {
            var exceptionCode = response.Length > 2 ? response[2] : (byte)0;
            throw new DeviceException(
                $"AD码读取被模块拒绝（Modbus 异常应答）：功能码 0x{response[1]:X2}，异常码 0x{exceptionCode:X2}，" +
                $"数据={BitConverter.ToString(response)}");
        }

        if (response[1] != 0x28)
        {
            throw new DeviceException($"AD码响应功能码错误: 0x{response[1]:X2}（期望0x28），数据={BitConverter.ToString(response)}");
        }

        int byteCount = response[2];
        if (byteCount < 64)
        {
            throw new DeviceException($"AD码响应数据长度不足: 字节数={byteCount}（期望≥64），数据={BitConverter.ToString(response)}");
        }

        int off = 3;
        var result = new AdCodeResult
        {
            PressureAdc = BitConverter.ToInt32(response, off)
        };
        off += 4;
        result.TemperatureAdc = BitConverter.ToInt32(response, off);
        off += 4;
        result.TemperatureCompensatedPressure = BitConverter.ToInt32(response, off);
        off += 4;
        result.CorrectedPressure = BitConverter.ToInt32(response, off);
        off += 4;
        result.CalibratedPressure = BitConverter.ToInt32(response, off);
        off += 4;
        result.FilteredPressure = BitConverter.ToInt32(response, off);
        off += 4;
        result.ComputedPressure = BitConverter.ToInt32(response, off);
        off += 4;
        // TMP1075 温度值为 int16 大端（高字节在前）
        result.Tm1075Raw = (short)((response[off] << 8) | response[off + 1]);

        CommunicationLogger.LogInfo(Name, $"读AD码结果: {result}");
        return result;
    }

    /// <summary>
    /// 通过转接板单向发送 Modbus RTU 转发指令（功能码 0x0400）
    /// 仅发送，不等待响应（用于文档中"回："为空的调试输出指令）。
    /// </summary>
    /// <param name="modbusFrame">
    /// 完整的 Modbus RTU 报文（含 CRC16）
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    private async Task SendModbusForwardOnlyAsync(byte[] modbusFrame, CancellationToken ct)
    {
        EnsureCpplV3("转接板 Modbus 单向转发");

        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0400, modbusFrame);
        CommunicationLogger.LogRaw(Name, ">>> 转接板 Modbus 转发(单向, 无返回)", frame);

        // 单向发送：清空接收缓冲区后写出，不等待响应
        await RawChannel.SendRawAsync(frame, ct);

        // 单向指令转接板仍会回一帧应答（通常只有错误码），这里发完后稍等再清一次缓冲区，
        // 避免这条"迟到应答"被下一条命令当成自己的响应（表现为响应头/长度不匹配）。
        await Task.Delay(80, ct);
        await RawChannel.ClearReceiveBufferAsync(ct);
    }

    // ═══════════════════════════════════════════════════════════
    // 校准数据序列化/反序列化
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 解析校准数据字节数组为 CalibrationData 对象
    /// </summary>
    /// <param name="data">
    /// 校准数据字节数组（不含错误码）
    /// </param>
    /// <returns>
    /// 校准数据对象
    /// </returns>
    private static CalibrationData ParseCalibrationData(byte[] data)
    {
        // 校准数据格式（文档定义）：
        // 基准板 SN 号: 16 bytes
        // 基准板校准日期 (年): 2 bytes (大端)
        // 基准板校准日期 (月): 1 byte
        // 基准板校准日期 (日): 1 byte
        // 基准板校准值列表: 4*4-byte (前8字节电压值，后8字节电流值) = 16 bytes
        // 校准日期 (年): 2 bytes (大端)
        // 校准日期 (月): 1 byte
        // 校准日期 (日): 1 byte
        // 实际值列表: 4*4-byte (前8字节电压值，后8字节电流值) = 16 bytes
        // 电压校准系数 (K, B): 8 bytes
        // 电流校准系数 (K, B): 8 bytes
        // CRC8: 1 byte（仅写入时包含，读取时不包含）
        int expectedSize = 16 + 4 + 16 + 4 + 16 + 8 + 8; // 72 字节 payload
        if (data.Length < expectedSize)
            throw new DeviceException($"校准数据长度不足: 期望 {expectedSize}，实际 {data.Length}");

        int offset = 0;
        var result = new CalibrationData();

        // 基准板 SN 号 (16 bytes)
        result.StandardBoardSn = Encoding.ASCII.GetString(data, offset, 16).TrimEnd('\0');
        offset += 16;

        // 基准板校准日期 (年 2 bytes 大端 + 月 1 byte + 日 1 byte)
        int stdYear = (data[offset] << 8) | data[offset + 1];
        int stdMonth = data[offset + 2];
        int stdDay = data[offset + 3];
        if (stdYear >= 2000 && stdYear <= 2099 && stdMonth >= 1 && stdMonth <= 12 && stdDay >= 1 && stdDay <= 31)
            result.StandardBoardCalibrationDate = new DateTime(stdYear, stdMonth, stdDay);
        else
            result.StandardBoardCalibrationDate = DateTime.MinValue;
        offset += 4;

        // 基准板校准值 - 电压 (2*4 bytes 小端 float32，共8字节)
        for (int i = 0; i < 2; i++)
        {
            result.StandardVoltageValues[i] = BitConverter.ToSingle(data, offset);
            offset += 4;
        }

        // 基准板校准值 - 电流 (2*4 bytes 小端 float32，共8字节)
        for (int i = 0; i < 2; i++)
        {
            result.StandardCurrentValues[i] = BitConverter.ToSingle(data, offset);
            offset += 4;
        }

        // 校准日期 (年 2 bytes 大端 + 月 1 byte + 日 1 byte)
        int calYear = (data[offset] << 8) | data[offset + 1];
        int calMonth = data[offset + 2];
        int calDay = data[offset + 3];
        if (calYear >= 2000 && calYear <= 2099 && calMonth >= 1 && calMonth <= 12 && calDay >= 1 && calDay <= 31)
            result.CalibrationDate = new DateTime(calYear, calMonth, calDay);
        else
            result.CalibrationDate = DateTime.MinValue;
        offset += 4;

        // 实际值 - 电压 (2*4 bytes 小端 float32，共8字节)
        for (int i = 0; i < 2; i++)
        {
            result.ActualVoltageValues[i] = BitConverter.ToSingle(data, offset);
            offset += 4;
        }

        // 实际值 - 电流 (2*4 bytes 小端 float32，共8字节)
        for (int i = 0; i < 2; i++)
        {
            result.ActualCurrentValues[i] = BitConverter.ToSingle(data, offset);
            offset += 4;
        }

        // 电压校准系数 K, B (2*4 bytes 小端 float32)
        result.VoltageK = BitConverter.ToSingle(data, offset);
        offset += 4;
        result.VoltageB = BitConverter.ToSingle(data, offset);
        offset += 4;

        // 电流校准系数 K, B (2*4 bytes 小端 float32)
        result.CurrentK = BitConverter.ToSingle(data, offset);
        offset += 4;
        result.CurrentB = BitConverter.ToSingle(data, offset);
        offset += 4;

        // 最后 1 字节 CRC8（跳过）

        return result;
    }

    /// <summary>
    /// 将 CalibrationData 对象序列化为字节数组
    /// </summary>
    /// <param name="calibrationData">
    /// 校准数据对象
    /// </param>
    /// <returns>
    /// 字节数组
    /// </returns>
    private static byte[] SerializeCalibrationData(CalibrationData calibrationData)
    {
        // 校准数据格式（文档定义）：
        // 基准板 SN 号: 16 bytes
        // 基准板校准日期 (年): 2 bytes (大端)
        // 基准板校准日期 (月): 1 byte
        // 基准板校准日期 (日): 1 byte
        // 基准板校准值列表: 4*4-byte (前8字节电压值，后8字节电流值) = 16 bytes
        // 校准日期 (年): 2 bytes (大端)
        // 校准日期 (月): 1 byte
        // 校准日期 (日): 1 byte
        // 实际值列表: 4*4-byte (前8字节电压值，后8字节电流值) = 16 bytes
        // 电压校准系数 (K, B): 8 bytes
        // 电流校准系数 (K, B): 8 bytes
        // CRC8: 1 byte (由转接板自动计算？文档中写 CRC8 上述所有数据同 CPPI V3 头)
        int totalSize = 16 + 4 + 16 + 4 + 16 + 8 + 8 + 1;
        var data = new byte[totalSize];
        int offset = 0;

        // 基准板 SN 号 (16 bytes)
        var snBytes = Encoding.ASCII.GetBytes(calibrationData.StandardBoardSn ?? string.Empty);
        Array.Copy(snBytes, 0, data, offset, Math.Min(snBytes.Length, 16));
        offset += 16;

        // 基准板校准日期 (年 2 bytes 大端 + 月 1 byte + 日 1 byte)
        data[offset] = (byte)(calibrationData.StandardBoardCalibrationDate.Year >> 8);
        data[offset + 1] = (byte)(calibrationData.StandardBoardCalibrationDate.Year & 0xFF);
        data[offset + 2] = (byte)calibrationData.StandardBoardCalibrationDate.Month;
        data[offset + 3] = (byte)calibrationData.StandardBoardCalibrationDate.Day;
        offset += 4;

        // 基准板校准值 - 电压 (2*4 bytes 小端 float32，共8字节)
        for (int i = 0; i < 2; i++)
        {
            var bytes = BitConverter.GetBytes(calibrationData.StandardVoltageValues[i]);
            Array.Copy(bytes, 0, data, offset, 4);
            offset += 4;
        }

        // 基准板校准值 - 电流 (2*4 bytes 小端 float32，共8字节)
        for (int i = 0; i < 2; i++)
        {
            var bytes = BitConverter.GetBytes(calibrationData.StandardCurrentValues[i]);
            Array.Copy(bytes, 0, data, offset, 4);
            offset += 4;
        }

        // 校准日期 (年 2 bytes 大端 + 月 1 byte + 日 1 byte)
        data[offset] = (byte)(calibrationData.CalibrationDate.Year >> 8);
        data[offset + 1] = (byte)(calibrationData.CalibrationDate.Year & 0xFF);
        data[offset + 2] = (byte)calibrationData.CalibrationDate.Month;
        data[offset + 3] = (byte)calibrationData.CalibrationDate.Day;
        offset += 4;

        // 实际值 - 电压 (2*4 bytes 小端 float32，共8字节)
        for (int i = 0; i < 2; i++)
        {
            var bytes = BitConverter.GetBytes(calibrationData.ActualVoltageValues[i]);
            Array.Copy(bytes, 0, data, offset, 4);
            offset += 4;
        }

        // 实际值 - 电流 (2*4 bytes 小端 float32，共8字节)
        for (int i = 0; i < 2; i++)
        {
            var bytes = BitConverter.GetBytes(calibrationData.ActualCurrentValues[i]);
            Array.Copy(bytes, 0, data, offset, 4);
            offset += 4;
        }

        // 电压校准系数 K, B (2*4 bytes 小端 float32)
        var vk = BitConverter.GetBytes(calibrationData.VoltageK);
        Array.Copy(vk, 0, data, offset, 4);
        offset += 4;
        var vb = BitConverter.GetBytes(calibrationData.VoltageB);
        Array.Copy(vb, 0, data, offset, 4);
        offset += 4;

        // 电流校准系数 K, B (2*4 bytes 小端 float32)
        var ck = BitConverter.GetBytes(calibrationData.CurrentK);
        Array.Copy(ck, 0, data, offset, 4);
        offset += 4;
        var cb = BitConverter.GetBytes(calibrationData.CurrentB);
        Array.Copy(cb, 0, data, offset, 4);
        offset += 4;

        // 计算数据 CRC8（多项式 0x07，初始值 0x00，计算前72字节）
        byte crc8 = 0x00;
        int payloadSize = totalSize - 1; // 72 字节（不含CRC8）
        for (int i = 0; i < payloadSize; i++)
        {
            crc8 ^= data[i];
            for (int j = 0; j < 8; j++)
            {
                if ((crc8 & 0x80) != 0)
                    crc8 = (byte)((crc8 << 1) ^ 0x07);
                else
                    crc8 = (byte)(crc8 << 1);
            }
        }
        data[payloadSize] = crc8;

        return data;
    }

    #endregion 转接板指令

    // ═══════════════════════════════════════════════════════════
    // 私有解析方法
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 移除 F40/F41 响应中转换板添加的额外 0x00 前缀字节。
    /// 转换板在 CPPI V3 数据字段中会添加一个多余的 0x00 字节，
    /// 使标准 Modbus 响应偏移 1 字节。
    /// </summary>
    private static byte[] NormalizeModbusResponse(byte[] raw)
    {
        if (raw == null || raw.Length < 2)
            return raw;

        // 如果第一个字节是 0x00 且第二个字节是有效的 Modbus 从站地址（0x01），
        // 则认为是转换板添加的额外前缀
        if (raw[0] == 0x00 && raw.Length >= 4)
        {
            var result = new byte[raw.Length - 1];
            Array.Copy(raw, 1, result, 0, result.Length);
            return result;
        }
        return raw;
    }

    /// <summary>
    /// 解析 F40 响应中的 int32 小端数据。
    /// </summary>
    private int ParseF40Int32LittleEndian(byte[] raw, string fieldName)
    {
        var normalized = NormalizeModbusResponse(raw);
        if (normalized == null || normalized.Length < 7)
        {
            throw new DeviceException(
                $"{fieldName} F40 响应无效: 长度={normalized?.Length ?? 0}，期望至少 7 字节");
        }

        if (normalized[0] != _slaveAddress)
        {
            throw new DeviceException(
                $"{fieldName}响应从站地址错误: 0x{normalized[0]:X2}，期望 0x{_slaveAddress:X2}");
        }

        if (normalized[1] != 0x28)
        {
            throw new DeviceException(
                $"{fieldName}响应功能码错误: 0x{normalized[1]:X2}，期望 0x28");
        }

        if (normalized[2] < 4)
        {
            throw new DeviceException(
                $"{fieldName}响应数据长度不足: {normalized[2]} 字节，期望至少 4 字节");
        }

        uint encoded = (uint)(normalized[3]
            | (normalized[4] << 8)
            | (normalized[5] << 16)
            | (normalized[6] << 24));
        return unchecked((int)encoded);
    }

    /// <summary>
    /// 从 Modbus 响应中解析 float32 大端浮点数
    /// </summary>
    /// <param name="raw">
    /// 原始响应数据
    /// </param>
    /// <param name="dataOffset">
    /// 数据起始偏移（跳过地址+功能码+字节数）
    /// </param>
    /// <returns>
    /// 浮点数值，解析失败返回 NaN
    /// </returns>
    private static double ParseFloat32BigEndian(byte[] raw, int dataOffset)
    {
        if (raw == null || raw.Length < dataOffset + 4)
            return double.NaN;

        // 大端模式：高字节在前
        byte[] bytes = new byte[4];
        bytes[0] = raw[dataOffset + 3]; // 低字节
        bytes[1] = raw[dataOffset + 2];
        bytes[2] = raw[dataOffset + 1];
        bytes[3] = raw[dataOffset];     // 高字节

        try
        {
            return (double)BitConverter.ToSingle(bytes, 0);
        }
        catch
        {
            return double.NaN;
        }
    }

    /// <summary>
    /// 从 Modbus 响应中解析 float32 小端浮点数
    /// </summary>
    /// <param name="raw">
    /// 原始响应数据
    /// </param>
    /// <param name="dataOffset">
    /// 数据起始偏移
    /// </param>
    /// <returns>
    /// 浮点数值，解析失败返回 NaN
    /// </returns>
    private static double ParseFloat32LittleEndian(byte[] raw, int dataOffset)
    {
        if (raw == null || raw.Length < dataOffset + 4)
            return double.NaN;

        // 小端模式：低字节在前（直接复制即可）
        byte[] bytes = new byte[4];
        Array.Copy(raw, dataOffset, bytes, 0, 4);

        try
        {
            return (double)BitConverter.ToSingle(bytes, 0);
        }
        catch
        {
            return double.NaN;
        }
    }

    /// <summary>
    /// 将 float32 大端浮点数写入字节数组
    /// </summary>
    private static void WriteFloat32BigEndian(byte[] buffer, int offset, float value)
    {
        byte[] bytes = BitConverter.GetBytes(value);
        // 大端模式：高字节在前
        buffer[offset] = bytes[3];
        buffer[offset + 1] = bytes[2];
        buffer[offset + 2] = bytes[1];
        buffer[offset + 3] = bytes[0];
    }

    /// <summary>
    /// 将 float32 小端浮点数写入字节数组
    /// </summary>
    private static void WriteFloat32LittleEndian(byte[] buffer, int offset, float value)
    {
        byte[] bytes = BitConverter.GetBytes(value);
        // 小端模式：低字节在前（BitConverter 默认就是小端）
        Array.Copy(bytes, 0, buffer, offset, 4);
    }

    /// <summary>
    /// 构建完整的 Modbus RTU 读帧（含从机地址、功能码、寄存器地址、数量、CRC16）
    /// 用于 F03/F40 读寄存器指令（无字节数段）
    /// </summary>
    private static byte[] BuildModbusReadFrame(byte slaveAddress, byte functionCode, ushort registerAddress, ushort registerCount)
    {
        // Modbus RTU 读帧：地址(1) + 功能码(1) + 起始地址(2) + 寄存器数量(2) + CRC(2) = 8 字节
        var frame = new byte[8];
        frame[0] = slaveAddress;
        frame[1] = functionCode;
        frame[2] = (byte)(registerAddress >> 8);   // 寄存器地址高字节
        frame[3] = (byte)(registerAddress & 0xFF); // 寄存器地址低字节
        frame[4] = (byte)(registerCount >> 8);     // 寄存器数量高字节
        frame[5] = (byte)(registerCount & 0xFF);   // 寄存器数量低字节

        // 计算 CRC16（不含 CRC 本身）
        ushort crc = ModbusCrc16.Compute(frame, 0, 6);
        frame[6] = (byte)(crc & 0xFF);
        frame[7] = (byte)((crc >> 8) & 0xFF);

        return frame;
    }

    /// <summary>
    /// 构建完整的 Modbus RTU 帧（含从机地址、功能码、数据、CRC16）
    /// </summary>
    private static byte[] BuildModbusRtuFrame(byte slaveAddress, byte functionCode, ushort registerAddress, ushort registerCount, byte[] data)
    {
        // Modbus RTU 帧：地址(1) + 功能码(1) + 起始地址(2) + 寄存器数量(2) + 字节数(1) + 数据(N) + CRC(2)
        int dataLen = data?.Length ?? 0;
        int frameLen = 7 + dataLen + 2; // +2 for CRC
        var frame = new byte[frameLen];

        frame[0] = slaveAddress;
        frame[1] = functionCode;
        frame[2] = (byte)(registerAddress >> 8);   // 寄存器地址高字节
        frame[3] = (byte)(registerAddress & 0xFF); // 寄存器地址低字节
        frame[4] = (byte)(registerCount >> 8);     // 寄存器数量高字节
        frame[5] = (byte)(registerCount & 0xFF);   // 寄存器数量低字节
        frame[6] = (byte)dataLen;                  // 数据字节数

        if (data != null && dataLen > 0)
        {
            Array.Copy(data, 0, frame, 7, dataLen);
        }

        // 计算 CRC16（不含 CRC 本身）
        ushort crc = ModbusCrc16.Compute(frame, 0, frameLen - 2);
        frame[frameLen - 2] = (byte)(crc & 0xFF);
        frame[frameLen - 1] = (byte)((crc >> 8) & 0xFF);

        return frame;
    }

    /// <summary>
    /// 从 Modbus 响应中提取 ASCII 字符串
    /// </summary>
    /// <param name="raw">
    /// 原始响应数据
    /// </param>
    /// <param name="dataOffset">
    /// 数据起始偏移
    /// </param>
    /// <param name="expectedLength">
    /// 期望的字符串长度
    /// </param>
    /// <returns>
    /// 解码后的字符串
    /// </returns>
    private static string ExtractAsciiString(byte[] raw, int dataOffset, int expectedLength)
    {
        if (raw == null || raw.Length < dataOffset + expectedLength)
            return string.Empty;

        var sb = new StringBuilder();
        for (int i = 0; i < expectedLength; i++)
        {
            byte b = raw[dataOffset + i];
            if (b == 0) break; // 遇到 null 终止符
            if (b >= 0x20 && b <= 0x7E) // 可打印 ASCII
                sb.Append((char)b);
        }
        return sb.ToString().Trim();
    }

    #region 标准板卡

    // ═══════════════════════════════════════════════════════════
    // 标准板卡指令（用于685校准）
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 读取标准板卡序列号（功能码 0x0104）。
    /// 返回以 NUL 结尾的 ASCII 字符串，最大 16 字节。
    /// </summary>
    /// <param name="ct">
    /// 取消令牌。
    /// </param>
    /// <returns>
    /// 标准板卡序列号。
    /// </returns>
    public async Task<string> GetStandardBoardSerialNumberAsync(CancellationToken ct = default)
    {
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0104);
        CommunicationLogger.LogRaw(Name, ">>> 标准板卡指令: 读取序列号", frame);

        var response = await SendRawFrameAsync(frame, ct);
        var data = ParseConverterResponse(response, 0);

        if (data.Length > StandardBoardSerialNumberMaxBytes)
        {
            throw new DeviceException(
                $"标准板卡序列号响应长度超出范围: 最大 {StandardBoardSerialNumberMaxBytes} 字节，实际 {data.Length} 字节");
        }

        int terminatorIndex = Array.IndexOf(data, (byte)0);
        int serialNumberLength = terminatorIndex >= 0 ? terminatorIndex : data.Length;
        return Encoding.ASCII.GetString(data, 0, serialNumberLength);
    }

    /// <summary>
    /// 读取标准板卡固件版本（功能码 0x0106）。
    /// 返回以 NUL 结尾的 ASCII 字符串，最大 32 字节。
    /// </summary>
    /// <param name="ct">
    /// 取消令牌。
    /// </param>
    /// <returns>
    /// 标准板卡固件版本。
    /// </returns>
    public async Task<string> GetStandardBoardFirmwareVersionAsync(CancellationToken ct = default)
    {
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0106);
        CommunicationLogger.LogRaw(Name, ">>> 标准板卡指令: 读取固件版本", frame);

        var response = await SendRawFrameAsync(frame, ct);
        var data = ParseConverterResponse(response, 0);

        if (data.Length > StandardBoardFirmwareVersionMaxBytes)
        {
            throw new DeviceException(
                $"标准板卡固件版本响应长度超出范围: 最大 {StandardBoardFirmwareVersionMaxBytes} 字节，实际 {data.Length} 字节");
        }

        int terminatorIndex = Array.IndexOf(data, (byte)0);
        int versionLength = terminatorIndex >= 0 ? terminatorIndex : data.Length;
        return Encoding.ASCII.GetString(data, 0, versionLength);
    }

    /// <summary>
    /// 写入标准板卡序列号（功能码 0x0105）。
    /// 写入以 NUL 结尾的 ASCII 字符串，总长度最大 16 字节。
    /// </summary>
    /// <param name="serialNumber">
    /// 标准板卡序列号（最多 15 个 ASCII 字符，结尾 NUL 占 1 字节）。
    /// </param>
    /// <param name="ct">
    /// 取消令牌。
    /// </param>
    public async Task SetStandardBoardSerialNumberAsync(string serialNumber, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(serialNumber))
            throw new ArgumentException("标准板卡序列号不能为空", nameof(serialNumber));

        foreach (char character in serialNumber)
        {
            if (character == '\0' || character > 0x7F)
            {
                throw new ArgumentException("标准板卡序列号只能包含 ASCII 字符且不能包含 NUL", nameof(serialNumber));
            }
        }

        var serialNumberBytes = Encoding.ASCII.GetBytes(serialNumber);
        if (serialNumberBytes.Length >= StandardBoardSerialNumberMaxBytes)
        {
            throw new ArgumentException(
                $"标准板卡序列号不能超过 {StandardBoardSerialNumberMaxBytes - 1} 个 ASCII 字符",
                nameof(serialNumber));
        }

        var payload = new byte[serialNumberBytes.Length + 1];
        Array.Copy(serialNumberBytes, payload, serialNumberBytes.Length);

        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0105, payload);
        CommunicationLogger.LogRaw(Name, $">>> 标准板卡指令: 写入序列号 ({serialNumber})", frame);

        var response = await SendRawFrameAsync(frame, ct);
        ParseConverterResponse(response, 0);
    }

    /// <summary>
    /// 设定输出项目（标准板卡功能码 0x0210）
    /// </summary>
    /// <param name="project">
    /// 输出项目代号：0=关闭所有档位，1=MaOut（电流输出），2=VOut（电压输出）
    /// </param>
    /// <param name="valueType">
    /// 输出值类型：0=输出零点，1=输出满量程
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task SetStandardBoardOutputProjectAsync(OutputProject project, OutputValueType valueType, CancellationToken ct = default)
    {
        var paramData = new byte[] { (byte)project, (byte)valueType };
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0210, paramData);
        CommunicationLogger.LogRaw(Name, $">>> 标准板卡指令: 设定输出项目 (项目:{project}, 值类型:{valueType})", frame);

        var response = await SendRawFrameAsync(frame, ct);
        ParseConverterResponse(response, 0); // 验证无错误
    }

    /// <summary>
    /// 读取当前输出项目（标准板卡功能码 0x0211）
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 测量结果：项目代号 + 输出值类型
    /// </returns>
    public async Task<MeasurementResult> GetStandardBoardOutputProjectAsync(CancellationToken ct = default)
    {
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0211);
        var response = await SendRawFrameAsync(frame, ct);
        var data = ParseConverterResponse(response, 2); // 1 + 1 = 2 bytes

        return new MeasurementResult
        {
            Project = (MeasurementProject)data[0],
            ValueType = (OutputValueType)data[1]
        };
    }

    /// <summary>
    /// 关闭当前输出项目（标准板卡功能码 0x0212）
    /// </summary>
    /// <param name="project">
    /// 输出项目代号：0=关闭所有档位，1=MaOut，2=VOut
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task CloseStandardBoardOutputProjectAsync(OutputProject project, CancellationToken ct = default)
    {
        var paramData = new byte[] { (byte)project };
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0212, paramData);
        CommunicationLogger.LogRaw(Name, $">>> 标准板卡指令: 关闭输出项目 (项目:{project})", frame);

        var response = await SendRawFrameAsync(frame, ct);
        ParseConverterResponse(response, 0); // 验证无错误
    }

    /// <summary>
    /// 扫描从设备（标准板卡功能码 0x300）
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 扫描结果：0=未连接设备，1=OWI电流接口，2=OWI电压接口，3=485接口
    /// </returns>
    public async Task<DeviceInterfaceType> ScanStandardBoardDeviceAsync(CancellationToken ct = default)
    {
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x300);
        CommunicationLogger.LogRaw(Name, ">>> 标准板卡指令: 扫描从设备", frame);

        var response = await SendRawFrameAsync(frame, ct);
        var data = ParseConverterResponse(response, 1); // 1 byte

        return (DeviceInterfaceType)data[0];
    }

    /// <summary>
    /// 读取校准数据份数（标准板卡功能码 0x0282）
    /// </summary>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 校准数据份数
    /// </returns>
    public async Task<ushort> GetStandardBoardCalibrationCountAsync(CancellationToken ct = default)
    {
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0282);
        CommunicationLogger.LogRaw(Name, ">>> 标准板卡指令: 读取校准份数", frame);

        var response = await SendRawFrameAsync(frame, ct);
        var data = ParseConverterResponse(response, 2); // 2 字节

        // 大端模式：高字节在前
        return (ushort)((data[0] << 8) | data[1]);
    }

    /// <summary>
    /// 读取校准数据（标准板卡功能码 0x0281）
    /// 读取指定索引的校准数据
    /// </summary>
    /// <param name="index">
    /// 校准数据索引（1=最新，依次累加）
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    /// <returns>
    /// 标准板卡校准数据
    /// </returns>
    public Task<StandardBoardCalibrationData> ReadStandardBoardCalibrationDataAsync(
        ushort index, CancellationToken ct = default)
    {
        // 幂等读操作：原始帧通道不走 SendForResultAsync，使用基类通用重试入口
        return ExecuteWithRetryAsync(
            nameof(ReadStandardBoardCalibrationDataAsync),
            token => ReadStandardBoardCalibrationDataOnceAsync(index, token),
            ct);
    }

    /// <summary>
    /// 读取标准板卡校准数据（单次尝试，不含重试）。
    /// </summary>
    /// <param name="index">校准数据索引（1=最新）</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>标准板卡校准数据</returns>
    private async Task<StandardBoardCalibrationData> ReadStandardBoardCalibrationDataOnceAsync(
        ushort index, CancellationToken ct)
    {
        // 参数：索引（2 字节大端）
        var paramData = new byte[] { (byte)(index >> 8), (byte)(index & 0xFF) };
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0281, paramData);
        CommunicationLogger.LogRaw(Name, $">>> 标准板卡指令: 读取校准数据 (索引:{index})", frame);

        var response = await SendRawFrameAsync(frame, ct);

        if (!_cppiV3FrameStrategy.TryParseRawFrame(response, out _, out byte[] frameData))
            throw new DeviceException($"标准板卡响应帧解析失败，数据: {BitConverter.ToString(response)}");

        if (frameData.Length < 1)
            throw new DeviceException("标准板卡响应数据为空");

        CommunicationLogger.LogRaw(Name, $"<<< 标准板卡响应帧数据 ({frameData.Length}字节)", frameData);

        byte errorCode = frameData[0];
        if (errorCode != 0)
        {
            var errorName = Enum.IsDefined(typeof(ConverterErrorCode), errorCode)
                ? ((ConverterErrorCode)errorCode).ToString()
                : $"未知错误(0x{errorCode:X2})";

            CommunicationLogger.LogError(Name,
                $"标准板卡返回错误码: {errorCode} ({errorName}), 响应数据: {BitConverter.ToString(frameData)}");

            // 使用 DeviceException 而非 DeviceProtocolException：转接板的执行错误等属于瞬时故障，
            // 需要由 ExecuteWithRetryAsync 在应用层重试（与现场老平台行为一致）。
            throw new DeviceException(
                $"标准板卡返回错误: {errorName} (0x{errorCode:X2})，响应: {BitConverter.ToString(frameData)}");
        }

        // 校准数据在错误码之后
        var data = new byte[frameData.Length - 1];
        Array.Copy(frameData, 1, data, 0, data.Length);

        return ParseStandardBoardCalibrationData(data);
    }

    /// <summary>
    /// 写入校准数据（标准板卡功能码 0x0280）
    /// </summary>
    /// <param name="calibrationData">
    /// 标准板卡校准数据
    /// </param>
    /// <param name="ct">
    /// 取消令牌
    /// </param>
    public async Task WriteStandardBoardCalibrationDataAsync(StandardBoardCalibrationData calibrationData, CancellationToken ct = default)
    {
        if (calibrationData == null)
            throw new ArgumentNullException(nameof(calibrationData));

        var data = SerializeStandardBoardCalibrationData(calibrationData);
        var frame = _cppiV3FrameStrategy.BuildRawFrame(0x0280, data);
        CommunicationLogger.LogRaw(Name, ">>> 标准板卡指令: 写入校准数据", frame);

        var response = await SendRawFrameAsync(frame, ct);
        ParseConverterResponse(response, 0); // 验证无错误
    }

    #endregion

    #region 标准板卡校准数据解析

    /// <summary>
    /// 计算 CRC8（多项式 0x07）
    /// </summary>
    private static byte CalculateCrc8(byte[] data, int length, int offset = 0)
    {
        byte crc = 0x00;
        for (int i = 0; i < length; i++)
        {
            crc ^= data[offset + i];
            for (int j = 0; j < 8; j++)
            {
                if ((crc & 0x80) != 0)
                {
                    crc = (byte)((crc << 1) ^ 0x07);
                }
                else
                {
                    crc = (byte)(crc << 1);
                }
            }
        }
        return crc;
    }

    /// <summary>
    /// 解析标准板卡校准数据
    /// 格式：685的SN号(16字节) + 685校准日期(年2字节+月1字节+日1字节) + 实际值列表(2*4字节电压值 + 2*4字节电流值，共16字节) + 校准日期(年2字节+月1字节+日1字节) + CRC8
    /// </summary>
    private StandardBoardCalibrationData ParseStandardBoardCalibrationData(byte[] data)
    {
        // 最小长度：16 + 4 + 16 + 4 + 1 = 41 bytes
        if (data.Length < 41)
            throw new DeviceException($"标准板卡校准数据长度不足，期望至少41字节，实际{data.Length}字节");

        int offset = 0;

        // 685 SN 号（16字节 ASCII）
        string conST685Sn = ExtractAsciiString(data, offset, 16);
        offset += 16;

        // 685 校准日期（年2字节+月1字节+日1字节）
        ushort year = (ushort)((data[offset] << 8) | data[offset + 1]);
        byte month = data[offset + 2];
        byte day = data[offset + 3];
        DateTime conST685CalibrationDate = new DateTime(year, month, day);
        offset += 4;

        // 实际值列表 - 电压（2个 float32，小端，共8字节）
        // 索引0: 零位电压，索引1: 满度电压
        float[] actualVoltageValues = new float[2];
        for (int i = 0; i < 2; i++)
        {
            actualVoltageValues[i] = BitConverter.ToSingle(data, offset);
            offset += 4;
        }

        // 实际值列表 - 电流（2个 float32，小端，共8字节）
        // 索引0: 零位电流，索引1: 满度电流
        float[] actualCurrentValues = new float[2];
        for (int i = 0; i < 2; i++)
        {
            actualCurrentValues[i] = BitConverter.ToSingle(data, offset);
            offset += 4;
        }

        // 校准日期（年2字节+月1字节+日1字节）
        year = (ushort)((data[offset] << 8) | data[offset + 1]);
        month = data[offset + 2];
        day = data[offset + 3];
        DateTime calibrationDate = new DateTime(year, month, day);
        offset += 4;

        // CRC8 验证
        byte receivedCrc8 = data[offset];
        byte calculatedCrc8 = CalculateCrc8(data, data.Length - 1); // 计算除CRC8外的所有字节
        if (receivedCrc8 != calculatedCrc8)
            throw new DeviceException($"标准板卡校准数据 CRC8 校验失败: 期望 0x{calculatedCrc8:X2}，实际 0x{receivedCrc8:X2}");

        return new StandardBoardCalibrationData
        {
            ConST685Sn = conST685Sn,
            ConST685CalibrationDate = conST685CalibrationDate,
            ActualVoltageValues = actualVoltageValues,
            ActualCurrentValues = actualCurrentValues,
            CalibrationDate = calibrationDate
        };
    }

    /// <summary>
    /// 序列化标准板卡校准数据
    /// 格式：685的SN号(16字节) + 685校准日期(年2字节+月1字节+日1字节) + 实际值列表(2*4字节电压值 + 2*4字节电流值，共16字节) + 校准日期(年2字节+月1字节+日1字节) + CRC8
    /// </summary>
    private byte[] SerializeStandardBoardCalibrationData(StandardBoardCalibrationData data)
    {
        // 16 + 4 + 16 + 4 + 1 = 41 bytes
        var result = new byte[41];
        int offset = 0;

        // 685 SN 号（16字节 ASCII）
        byte[] snBytes = Encoding.ASCII.GetBytes(data.ConST685Sn.PadRight(16, '\0'));
        Array.Copy(snBytes, 0, result, offset, 16);
        offset += 16;

        // 685 校准日期（年2字节+月1字节+日1字节）
        result[offset] = (byte)(data.ConST685CalibrationDate.Year >> 8);
        result[offset + 1] = (byte)(data.ConST685CalibrationDate.Year & 0xFF);
        result[offset + 2] = (byte)data.ConST685CalibrationDate.Month;
        result[offset + 3] = (byte)data.ConST685CalibrationDate.Day;
        offset += 4;

        // 实际值列表 - 电压（2个 float32，小端，共8字节）
        // 索引0: 零位电压，索引1: 满度电压
        for (int i = 0; i < 2; i++)
        {
            WriteFloat32LittleEndian(result, offset, data.ActualVoltageValues[i]);
            offset += 4;
        }

        // 实际值列表 - 电流（2个 float32，小端，共8字节）
        // 索引0: 零位电流，索引1: 满度电流
        for (int i = 0; i < 2; i++)
        {
            WriteFloat32LittleEndian(result, offset, data.ActualCurrentValues[i]);
            offset += 4;
        }

        // 校准日期（年2字节+月1字节+日1字节）
        result[offset] = (byte)(data.CalibrationDate.Year >> 8);
        result[offset + 1] = (byte)(data.CalibrationDate.Year & 0xFF);
        result[offset + 2] = (byte)data.CalibrationDate.Month;
        result[offset + 3] = (byte)data.CalibrationDate.Day;
        offset += 4;

        // CRC8
        result[offset] = CalculateCrc8(result, offset);

        return result;
    }

    #endregion
}
