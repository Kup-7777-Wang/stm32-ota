namespace Stm32Ota.Core;

public enum BoardType : ushort
{
    Invalid = 0,
    Ic2000MidController = 1,
    Ic2000DetectorModule = 2,
    Ic2000As160Sampler = 3,
    Ic2000Generator = 4,
    Ic2000ColumnOven = 5,
    Ic2000HighPressurePump = 6,
    Ic2000ConductivityDetector = 7,
    Ic2000AmperometricDetector = 8,
    Ic1000Host = 9,
    Ic1000As160Sampler = 10,
    Ic1000Generator = 11,
    Ic3000MidController = 12,
    Ic3000Host = 13,
    Ic3000OnlineSampler = 14,
    Ic3000As160Sampler = 15,
    Ic1000HighPressurePump = 16,
    Ic1000QuaternaryPump = 17
}

public static class BoardTypeNames
{
    public static string GetDisplayName(this BoardType board) => board switch
    {
        BoardType.Invalid => "无效",
        BoardType.Ic2000MidController => "IC2000-中位机",
        BoardType.Ic2000DetectorModule => "IC2000-检测器模块",
        BoardType.Ic2000As160Sampler => "IC2000-AS160进样器模块",
        BoardType.Ic2000Generator => "IC2000-发生器模块",
        BoardType.Ic2000ColumnOven => "IC2000-柱箱模块",
        BoardType.Ic2000HighPressurePump => "IC2000-高压泵模块",
        BoardType.Ic2000ConductivityDetector => "IC2000-电导检测器",
        BoardType.Ic2000AmperometricDetector => "IC2000-安培检测器",
        BoardType.Ic1000Host => "IC1000-主机模块",
        BoardType.Ic1000As160Sampler => "IC1000-AS160进样器模块",
        BoardType.Ic1000Generator => "IC1000-发生器模块",
        BoardType.Ic3000MidController => "IC3000-中位机模块",
        BoardType.Ic3000Host => "IC3000-主机模块",
        BoardType.Ic3000OnlineSampler => "IC3000-在线进样器模块",
        BoardType.Ic3000As160Sampler => "IC3000-AS160进样器模块",
        BoardType.Ic1000HighPressurePump => "IC1000-高压泵模块",
        BoardType.Ic1000QuaternaryPump => "IC1000-四元泵模块",
        _ => $"未知底板 ({(ushort)board})"
    };
}
