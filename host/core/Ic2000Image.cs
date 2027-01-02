using System.Buffers.Binary;

namespace Stm32Ota.Core;

public sealed record Ic2000ImageData(byte[] Bytes, F103ImageInfo Info, Version? ExpectedVersion);

public static class Ic2000Image
{
    public const ushort GatewayNode = 429;
    public const ushort PillarNode = 205;
    private const uint AppBase = 0x08040000;
    private const int Capacity = 0xC0000;

    public static Ic2000ImageData Load(string path, InstrumentModule module)
    {
        var target = InstrumentUpgradeProfile.FindModule(module.Board, module.Address);
        if (target is null || target.Module != module ||
            module.Board is not (BoardType.Ic2000MidController or BoardType.Ic2000ColumnOven))
            throw new InvalidDataException($"不支持的 IC2000 目标，底板 {(ushort)module.Board}、节点 {module.Address}。");

        // The two APPs have the same link address and overlapping MSP ranges.
        if (!module.AcceptsFileName(Path.GetFileName(path)))
            throw new InvalidDataException($"{target.Step.Node.Name} 的固件文件名应为 {module.FirmwareName}。");

        byte[] bytes = F103ImageInfo.ReadImage(path);
        Validate(bytes, Enum.Parse<OtaChip>(target.Step.Node.Chip));
        var info = F103ImageInfo.Calculate(bytes);
        return new(bytes, info, F103FirmwareManifest.ReadExpectedVersion(path, module.Board, info));
    }

    public static void Validate(byte[] image, OtaChip chip)
    {
        uint sramEnd = chip switch
        {
            OtaChip.STM32F407 => 0x20020000,
            OtaChip.STM32F429 => 0x20030000,
            _ => throw new InvalidDataException($"IC2000 不支持芯片 {chip}。")
        };
        if (image.Length is < 10 or > Capacity)
            throw new InvalidDataException($"{chip} 的 APP 镜像长度必须介于 10 字节和 768 KiB 之间。");

        uint msp = BinaryPrimitives.ReadUInt32LittleEndian(image);
        if (msp <= 0x20000000 || msp > sramEnd || (msp & 7) != 0)
            throw new InvalidDataException($"{chip} 的初始 MSP 无效，读到 0x{msp:X8}。");

        uint reset = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(4));
        uint entry = reset & ~1u;
        if ((reset & 1) == 0 || entry < AppBase + 8 || entry > AppBase + image.Length - 2)
            throw new InvalidDataException($"复位向量 0x{reset:X8} 无效，请选择按 0x{AppBase:X8} 链接的 {chip} APP 镜像。");
    }
}
