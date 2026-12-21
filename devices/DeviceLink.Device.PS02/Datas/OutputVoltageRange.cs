using System;

namespace DeviceLink.Device.PS02;

/// <summary>
/// PS02 输出电压范围。
/// </summary>
public class OutputVoltageRange
{
    /// <summary>
    /// 输出电压下限，单位 V。
    /// </summary>
    public float Lower { get; set; } = float.NaN;

    /// <summary>
    /// 输出电压上限，单位 V。
    /// </summary>
    public float Upper { get; set; } = float.NaN;

    /// <summary>
    /// 上下限是否为有效有限数值。
    /// </summary>
    public bool IsValid =>
        !float.IsNaN(Lower) && !float.IsInfinity(Lower) &&
        !float.IsNaN(Upper) && !float.IsInfinity(Upper);

    /// <inheritdoc/>
    public override string ToString()
    {
        return $"{Lower} ~ {Upper} V";
    }
}
