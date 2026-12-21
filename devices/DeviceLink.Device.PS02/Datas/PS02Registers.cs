namespace DeviceLink.Device.PS02;

/// <summary>
/// PS02 压力变送器 Modbus RTU 寄存器地址定义
/// 
/// 通信参数：
/// - 波特率：9600（默认）/ 115200（可配置）
/// - 数据位：8位
/// - 校验：NONE（默认）
/// - 停止位：1位（默认）
/// - 功能码：F03(0x03) 读保持寄存器 / F40(0x28) 读寄存器 / F41(0x29) 写寄存器
/// </summary>
public static class PS02Registers
{
    // ═══════════════════════════════════════════════════════════
    // 寄存器地址空间1（系统参数，掉电保存）
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 量程下限（float32，大端）
    /// </summary>
    public const ushort RangeLower = 0x0000;

    /// <summary>
    /// 量程上限（float32，大端）
    /// </summary>
    public const ushort RangeUpper = 0x0001;

    /// <summary>
    /// 实时压力值（float32，大端，只读）
    /// </summary>
    public const ushort Pressure = 0x0002;

    // ═══════════════════════════════════════════════════════════
    // 寄存器地址空间2（只读参数）
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 精度（uint16，×100，如0.1%=10）
    /// </summary>
    public const ushort Precision = 0x5136;

    /// <summary>
    /// 压力类型（uint16：0=表压, 2=绝压, 3=差压）
    /// </summary>
    public const ushort PressureType = 0x5137;

    /// <summary>
    /// 迁移量程下限（float32，大端）
    /// </summary>
    public const ushort MigrationRangeLower = 0x513E;

    /// <summary>
    /// 迁移量程上限（float32，大端）
    /// </summary>
    public const ushort MigrationRangeUpper = 0x5140;

    /// <summary>
    /// 标定量程下限（float32 小端，kPa）
    /// </summary>
    public const ushort CalibrationRangeLower = 0x513A;

    /// <summary>
    /// 标定量程上限（float32 小端，kPa）
    /// </summary>
    public const ushort CalibrationRangeUpper = 0x513C;

    /// <summary>
    /// 量程迁移生效标志（uint16：0x0001 生效）
    /// </summary>
    public const ushort MigrationRangeFlag = 0x5142;

    /// <summary>
    /// 清零值（float32 小端，占 2 个寄存器，用于绝压迁移密封表压时的去皮偏移）
    /// </summary>
    public const ushort ZeroValue = 0x512E;

    // ═══════════════════════════════════════════════════════════
    // 地址空间2（0x7000 起，只读实时数据）
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// AD 码原始数据区起始地址（32 个寄存器）：压力 ADC、温度 ADC、各级压力值、TMP1075 原码
    /// </summary>
    public const ushort AdcRawData = 0x7000;

    /// <summary>
    /// TMP1075 温度传感器原码（位于 AD 码数据区第 15 个寄存器，即 0x7000 起偏移 14）
    /// </summary>
    public const ushort Tm1075RawCode = 0x700E;

    /// <summary>
    /// 序列号起始地址（string，12字节 ASCII）
    /// </summary>
    public const ushort SerialNumber = 0x51A0;

    /// <summary>
    /// MODEL 型号起始地址（string，32 个寄存器 = 64 字节 ASCII）
    /// </summary>
    public const ushort ModelString = 0x5094;

    /// <summary>
    /// MODEL 型号占用的寄存器数量（32 个 = 64 字节）。
    /// </summary>
    public const int ModelRegisterCount = 32;

    /// <summary>
    /// U9 编码起始地址（string，6 个寄存器 = 12 字节 ASCII）
    /// </summary>
    public const ushort U9Code = 0x50B8;

    /// <summary>
    /// 生产日期起始地址（string，4 个寄存器 = 8 字节 ASCII，格式 yyyyMMdd）
    /// </summary>
    public const ushort ProductionDate = 0x519C;

    /// <summary>
    /// 工厂 SN 起始地址（string，7 个寄存器 = 14 字节 ASCII）
    /// </summary>
    public const ushort FactorySerialNumber = 0x51A8;

    /// <summary>
    /// 工厂 SN 占用的寄存器数量（7 个 = 14 字节）。
    /// </summary>
    public const int FactorySerialNumberRegisterCount = 7;

    /// <summary>
    /// 线性修正段 CRC16（覆盖 0x5094~0x50EF，含 MODEL/U9）
    /// </summary>
    public const ushort LinearCorrectionCrc = 0x50F0;

    /// <summary>
    /// 线性修正头（点数/生效标志/Q 值）
    /// </summary>
    public const ushort LinearCorrectionHead = 0x5090;

    /// <summary>
    /// 输出电压下限起始地址（float32，小端，单位 V，占 2 个寄存器）
    /// </summary>
    public const ushort OutputVoltageLower = 0x51B0;

    /// <summary>
    /// 输出电压上限起始地址（float32，小端，单位 V，占 2 个寄存器）
    /// </summary>
    public const ushort OutputVoltageUpper = 0x51B2;

    /// <summary>
    /// 软件更新年
    /// </summary>
    public const ushort SoftwareYear = 0x800C;

    /// <summary>
    /// 软件更新月
    /// </summary>
    public const ushort SoftwareMonth = 0x800E;

    /// <summary>
    /// 软件更新日
    /// </summary>
    public const ushort SoftwareDay = 0x800F;

    /// <summary>
    /// 固件版本起始地址（string，多字节）
    /// </summary>
    public const ushort FirmwareVersion = 0x8010;

    /// <summary>
    /// 硬件版本起始地址（string，多字节）
    /// </summary>
    public const ushort HardwareVersion = 0x801A;

    /// <summary>
    /// 模块类型（uint16 字符码：'A'=电流型, 'V'=电压型, 'D'=数字型/485）
    /// 注意：MODEL 型号里的输出码不同 —— 电流=A、电压=C、485=RS。
    /// </summary>
    public const ushort ModuleType = 0x8020;

    // ═══════════════════════════════════════════════════════════
    // 调试实时数据（只读，掉电丢失）
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// A 段温补压力定点 Q 值起始地址（int32 小端，占 2 个寄存器）
    /// </summary>
    public const ushort TemperatureCompensationAQ = 0x503C;

    /// <summary>
    /// 清零后压力值起始地址（int32 小端，占 2 个寄存器，只读）
    /// </summary>
    public const ushort ZeroedPressure = 0x700C;

    // ═══════════════════════════════════════════════════════════
    // 寄存器地址空间3（调试用，掉电丢失）
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// OWI通信使能（0x0000=DAC模式, 0x0001=OWI通信模式）
    /// </summary>
    public const ushort OwiEnable = 0x8000;

    /// <summary>
    /// 调试模式配置（0x0000=变送输出, 0x0001=调试模式）
    /// </summary>
    public const ushort DebugMode = 0x8002;

    /// <summary>
    /// 调试模式DAC值
    /// </summary>
    public const ushort DebugDacValue = 0x8003;

    /// <summary>
    /// 恒流源0配置
    /// </summary>
    public const ushort CurrentSource0 = 0x8006;

    /// <summary>
    /// 恒流源1配置
    /// </summary>
    public const ushort CurrentSource1 = 0x8007;

    /// <summary>
    /// ADC采样率配置
    /// </summary>
    public const ushort AdcSampleRate = 0x800A;
}
