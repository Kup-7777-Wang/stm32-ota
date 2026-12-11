using System.Buffers.Binary;

namespace Stm32Ota.Core;

public sealed record F103BootInfo(Version BootloaderVersion, ushort FlashKiB)
{
    public override string ToString() =>
        $"STM32F103 · Bootloader {BootloaderVersion} · Flash {FlashKiB} KiB";
}

public static class BootInfoFrame
{
    private const byte Start1 = 0xA5;
    private const byte Start2 = 0x5A;
    private const byte ProtocolVersion = 1;
    private const byte Request = 0x01;
    private const byte Reply = 0x81;
    private const int PayloadSize = 8;
    public const int ReplySize = 17;

    public static byte[] CreateRequest(byte sequence)
    {
        byte[] frame = [Start1, Start2, ProtocolVersion, Request, sequence, 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(7), Crc16(frame.AsSpan(2, 5)));
        return frame;
    }

    public static F103BootInfo ParseReply(ReadOnlySpan<byte> frame, byte sequence)
    {
        if (frame.Length != ReplySize || frame[0] != Start1 || frame[1] != Start2 ||
            frame[2] != ProtocolVersion || frame[3] != Reply || frame[4] != sequence ||
            BinaryPrimitives.ReadUInt16LittleEndian(frame[5..]) != PayloadSize)
        {
            throw new InvalidDataException("INFO 回包的帧头、类型、长度或序号不匹配。");
        }

        if (BinaryPrimitives.ReadUInt16LittleEndian(frame[15..]) != Crc16(frame[2..15]))
            throw new InvalidDataException("INFO 回包 CRC 校验失败。");

        if (BinaryPrimitives.ReadUInt16LittleEndian(frame[7..]) != 0x0103 || frame[9] != 1)
            throw new InvalidDataException("目标设备未报告为 F103 Bootloader。");

        ushort flashKiB = BinaryPrimitives.ReadUInt16LittleEndian(frame[13..]);
        if (flashKiB is 0 or ushort.MaxValue)
            throw new InvalidDataException("目标设备报告的 Flash 容量无效。");

        return new F103BootInfo(new Version(frame[10], frame[11], frame[12]), flashKiB);
    }

    private static ushort Crc16(ReadOnlySpan<byte> bytes)
    {
        ushort crc = 0xFFFF;
        foreach (byte value in bytes)
        {
            crc ^= (ushort)(value << 8);
            for (int bit = 0; bit < 8; bit++)
                crc = (ushort)((crc << 1) ^ ((crc & 0x8000) != 0 ? 0x1021 : 0));
        }
        return crc;
    }
}
