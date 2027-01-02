using System.Buffers.Binary;

namespace Stm32Ota.Core;

public enum InstrumentType : ushort
{
    F429Network = 0x0001,
    DualF107 = 0x0002,
    Ic1000Host = 0x0003,
    F103Bench = 0x7FFF
}

public enum ModuleRole : ushort
{
    F429Gateway = 0x0001,
    F407Controller = 0x0002,
    F103Leaf = 0x0003,
    F107Gateway = 0x0004,
    F107Leaf = 0x0005
}

public enum OtaChip : ushort
{
    STM32F103 = 0x0103,
    STM32F107 = 0x0107,
    STM32F407 = 0x0407,
    STM32F429 = 0x0429
}

public sealed record F103BootInfo(Version BootloaderVersion, ushort FlashKiB)
{
    public OtaChip Chip { get; init; } = OtaChip.STM32F103;

    public override string ToString() =>
        $"{Chip} · Bootloader {BootloaderVersion} · Flash {FlashKiB} KiB";
}

public sealed record F103AppIdentity(BoardType Board, ushort NodeId, string Uid, Version AppVersion);

public sealed record F103DeviceIdentity(
    F103BootInfo BootInfo, InstrumentType Instrument, ModuleRole Role, ushort NodeId, string Uid)
{
    public BoardType? Board { get; init; }

    public override string ToString()
    {
        string instrumentName = Instrument switch
        {
            InstrumentType.F429Network => "F429 网口多模块",
            InstrumentType.DualF107 => "双 F107 串口",
            InstrumentType.Ic1000Host => "IC1000-主控板",
            InstrumentType.F103Bench => "F103 联调仪器",
            _ => Instrument.ToString()
        };
        string roleName = Role == ModuleRole.F103Leaf ? "F103 末端" : Role.ToString();
        string boardName = Board is BoardType board
            ? $"底板 {(ushort)board} · {board.GetDisplayName()}"
            : "底板类型未上报";
        return $"{boardName}\n{instrumentName} (0x{(ushort)Instrument:X4}) · {roleName} (0x{(ushort)Role:X4}) · 模块 {NodeId}\n" +
            $"UID {Uid} · Bootloader {BootInfo.BootloaderVersion} · {BootInfo.FlashKiB} KiB";
    }
}

public enum ImageTransferCommand : byte
{
    Begin = 0x11,
    Data = 0x12,
    End = 0x13,
    Abort = 0x14
}

public static class BootInfoFrame
{
    private const byte Start1 = 0xA5;
    private const byte Start2 = 0x5A;
    private const byte ProtocolVersion = 1;
    private const byte InfoRequest = 0x01;
    private const byte IdentifyRequest = 0x02;
    private const byte IdentifyBoardRequest = 0x03;
    private const byte CheckImageRequest = 0x10;
    private const byte RunAppRequest = 0x15;
    private const byte AppIdentifyRequest = 0x16;
    private const byte EnterBootloaderRequest = 0x17;
    private const byte AddressedRequest = 0x18;
    internal const int AddressedReplyLimit = 88;
    internal const int AddressedHeaderSize = 7;
    internal const ushort PumpRelayNode = 103;
    internal const ushort EgNode = 108;
    internal const ushort MainNode = 107;
    internal const ushort As160Node = 109;
    internal const ushort TiggerNode = 110;
    private const byte ReplyFlag = 0x80;
    private const int HeaderSize = 7;
    private const int FrameOverhead = HeaderSize + 2;
    private const int InfoPayloadSize = 8;
    private const int IdentityPayloadSize = 26;
    private const int BoardIdentityPayloadSize = 28;
    private const int ImageCheckPayloadSize = 24;
    private const int ImageCheckReplyPayloadSize = 13;
    private const int RunAppReplyPayloadSize = 9;
    public const int ReplySize = FrameOverhead + InfoPayloadSize;
    public const int IdentityReplySize = FrameOverhead + IdentityPayloadSize;
    public const int BoardIdentityReplySize = FrameOverhead + BoardIdentityPayloadSize;
    public const int ImageCheckReplySize = FrameOverhead + ImageCheckReplyPayloadSize;
    public const int TransferReplySize = FrameOverhead + 9;
    public const int RunAppReplySize = FrameOverhead + RunAppReplyPayloadSize;
    public const int AppIdentityReplySize = BoardIdentityReplySize;
    public const int EnterBootloaderReplySize = FrameOverhead + 1;
    public const int TransferBlockSize = 128;
    internal const int ExtendedTransferBlockSize = 512;

    public static byte[] CreateRequest(byte sequence) => CreateRequest(InfoRequest, sequence);

    public static byte[] CreateIdentityRequest(byte sequence) => CreateRequest(IdentifyRequest, sequence);

    public static byte[] CreateBoardIdentityRequest(byte sequence) => CreateRequest(IdentifyBoardRequest, sequence);
    public static byte[] CreateRunAppRequest(byte sequence) => CreateRequest(RunAppRequest, sequence);
    public static byte[] CreateAppIdentityRequest(byte sequence) => CreateRequest(AppIdentifyRequest, sequence);

    internal static byte[] CreateAddressedRequest(byte[] request, BoardType board, ushort node)
    {
        var payload = new byte[4 + 2 * request.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(payload, (ushort)board);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2), node);
        System.Text.Encoding.ASCII.GetBytes(Convert.ToHexString(request), payload.AsSpan(4));
        return CreateRequest(AddressedRequest, request[4], payload);
    }

    internal static int ReadAddressedReplySize(ReadOnlySpan<byte> header)
    {
        int size = FrameOverhead + BinaryPrimitives.ReadUInt16LittleEndian(header[5..]);
        if (header[0] != Start1 || header[1] != Start2 || header[2] != ProtocolVersion ||
            header[3] != (AddressedRequest | ReplyFlag) ||
            size is < FrameOverhead + 5 or > AddressedReplyLimit)
        {
            throw new InvalidDataException("OTA 寻址应答的帧头或长度无效。");
        }
        return size;
    }

    internal static byte[] ParseAddressedReply(ReadOnlySpan<byte> frame, byte sequence, int expectedReplySize,
        BoardType board, ushort node)
    {
        ReadOnlySpan<byte> payload = ValidateReply(frame, sequence, AddressedRequest, frame.Length - FrameOverhead);
        if (BinaryPrimitives.ReadUInt16LittleEndian(payload) != (ushort)board ||
            BinaryPrimitives.ReadUInt16LittleEndian(payload[2..]) != node)
            throw new InvalidDataException($"应答地址与底板 {(ushort)board}、节点 {node} 不匹配。");
        if (payload[4] == 1 && payload.Length == 5)
            return [];
        if (payload[4] != 0)
            throw new InvalidDataException($"OTA 寻址失败 · 状态 {payload[4]}。");
        if (payload.Length != 5 + 2 * expectedReplySize)
            throw new InvalidDataException("OTA 寻址应答的长度与预期不一致。");
        try
        {
            return Convert.FromHexString(System.Text.Encoding.ASCII.GetString(payload[5..]));
        }
        catch (FormatException error)
        {
            throw new InvalidDataException("OTA 寻址应答的编码无效。", error);
        }
    }

    public static F103AppIdentity ParseAppIdentityReply(ReadOnlySpan<byte> frame, byte sequence,
        OtaChip chip = OtaChip.STM32F103)
    {
        ReadOnlySpan<byte> payload = ValidateReply(frame, sequence, AppIdentifyRequest, BoardIdentityPayloadSize);
        if (BinaryPrimitives.ReadUInt16LittleEndian(payload) != (ushort)chip || payload[2] != 2)
            throw new InvalidDataException($"APP_IDENTIFY 未报告 {chip} APP 运行模式。");

        var identity = ReadIdentityFields(payload, chip);
        return new F103AppIdentity(ReadBoard(payload), identity.NodeId, identity.Uid,
            new Version(payload[3], payload[4], payload[5]));
    }

    public static byte[] CreateEnterBootloaderRequest(byte sequence, F103AppIdentity target)
    {
        Span<byte> payload = stackalloc byte[16];
        WriteTargetMetadata(payload, target.Board, target.NodeId, target.Uid);
        return CreateRequest(EnterBootloaderRequest, sequence, payload);
    }

    public static void ParseEnterBootloaderReply(ReadOnlySpan<byte> frame, byte sequence)
    {
        ReadOnlySpan<byte> payload = ValidateReply(frame, sequence, EnterBootloaderRequest, 1);
        string? error = payload[0] switch
        {
            0 => null,
            1 => "底板、节点或芯片 UID 不匹配。",
            2 => "APP 正在处理业务，暂不能进入升级。",
            _ => $"未知状态 {payload[0]}。"
        };
        if (error is not null)
            throw new InvalidDataException($"ENTER_BOOTLOADER 失败 · {error}");
    }

    public static F103ImageInfo ParseRunAppReply(ReadOnlySpan<byte> frame, byte sequence)
    {
        ReadOnlySpan<byte> payload = ValidateReply(frame, sequence, RunAppRequest, RunAppReplyPayloadSize);
        string? error = payload[0] switch
        {
            0 => null,
            14 => "没有已提交的镜像，请先写入镜像。",
            15 => "镜像记录损坏，请重新写入镜像。",
            16 => "已提交镜像的长度超出 APP 范围。",
            17 => "Flash 中的镜像 CRC32 与记录不匹配。",
            18 => "APP 的初始栈指针或复位向量无效。",
            19 => "读取 Flash 失败。",
            _ => $"未知状态 {payload[0]}。"
        };
        if (error is not null)
            throw new InvalidDataException($"RUN_APP 失败 · {error}");

        uint size = BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]);
        if (size < 8)
            throw new InvalidDataException("RUN_APP 回包中的镜像长度无效。");
        return new F103ImageInfo(size, BinaryPrimitives.ReadUInt32LittleEndian(payload[5..]));
    }

    public static F103BootInfo ParseReply(ReadOnlySpan<byte> frame, byte sequence,
        OtaChip chip = OtaChip.STM32F103) =>
        ReadBootInfo(ValidateReply(frame, sequence, InfoRequest, InfoPayloadSize), chip);

    public static F103DeviceIdentity ParseIdentityReply(ReadOnlySpan<byte> frame, byte sequence,
        OtaChip chip = OtaChip.STM32F103) =>
        ReadIdentity(ValidateReply(frame, sequence, IdentifyRequest, IdentityPayloadSize), chip);

    public static F103DeviceIdentity ParseBoardIdentityReply(ReadOnlySpan<byte> frame, byte sequence,
        OtaChip chip = OtaChip.STM32F103)
    {
        ReadOnlySpan<byte> payload = ValidateReply(frame, sequence, IdentifyBoardRequest, BoardIdentityPayloadSize);
        return ReadIdentity(payload, chip) with { Board = ReadBoard(payload) };
    }

    private static BoardType ReadBoard(ReadOnlySpan<byte> payload)
    {
        var board = (BoardType)BinaryPrimitives.ReadUInt16LittleEndian(payload[IdentityPayloadSize..]);
        if (board == BoardType.Invalid || !Enum.IsDefined(board))
            throw new InvalidDataException($"握手回包的底板类型无效（{(ushort)board}）。");
        return board;
    }

    public static byte[] CreateImageCheckRequest(
        byte sequence, F103DeviceIdentity target, BoardType expectedBoard, F103ImageInfo image)
    {
        Span<byte> payload = stackalloc byte[ImageCheckPayloadSize];
        WriteImageMetadata(payload, target, expectedBoard, image);
        return CreateRequest(CheckImageRequest, sequence, payload);
    }

    public static byte[] CreateImageBeginRequest(byte sequence, uint token, F103DeviceIdentity target,
        BoardType expectedBoard, F103ImageInfo image, ReadOnlySpan<byte> vectors, uint imageStart)
    {
        Span<byte> payload = stackalloc byte[40];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, token);
        WriteImageMetadata(payload[4..], target, expectedBoard, image);
        vectors[..8].CopyTo(payload[28..]);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[36..], imageStart);
        return CreateRequest((byte)ImageTransferCommand.Begin, sequence, payload);
    }

    public static byte[] CreateImageDataRequest(byte sequence, uint token, uint offset, ReadOnlySpan<byte> data)
    {
        if (data.Length is < 1 or > ExtendedTransferBlockSize)
            throw new ArgumentException($"DATA 数据长度必须介于 1 和 {ExtendedTransferBlockSize} 字节之间。", nameof(data));

        Span<byte> payload = stackalloc byte[8 + data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, token);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[4..], offset);
        data.CopyTo(payload[8..]);
        return CreateRequest((byte)ImageTransferCommand.Data, sequence, payload);
    }

    public static byte[] CreateImageControlRequest(byte sequence, uint token, ImageTransferCommand command)
    {
        if (command is not (ImageTransferCommand.End or ImageTransferCommand.Abort))
            throw new ArgumentOutOfRangeException(nameof(command));

        Span<byte> payload = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, token);
        return CreateRequest((byte)command, sequence, payload);
    }

    public static uint ParseImageTransferReply(ReadOnlySpan<byte> frame, byte sequence,
        uint token, ImageTransferCommand command)
    {
        ReadOnlySpan<byte> payload = ValidateReply(frame, sequence, (byte)command, 9);
        if (BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]) != token)
            throw new InvalidDataException("升级回包的会话号不匹配。");

        string? error = payload[0] switch
        {
            0 => null,
            1 => "底板类型不匹配。",
            2 => "节点编号不匹配。",
            3 => "芯片 UID 不匹配。",
            4 => "镜像大小超过分区限制。",
            5 => "芯片容量与 Flash 分区不匹配。",
            6 => "升级会话无效或设备已复位。",
            7 => "设备已有另一笔写入会话。",
            8 => "分块偏移、长度或内容无效。",
            9 => "Flash 擦写或回读失败。",
            10 => "完整镜像回读 CRC32 不匹配。",
            11 => "镜像尚未收齐。",
            12 => "APP 向量表无效或与首块数据不一致。",
            13 => "APP 起址或 BEGIN 格式与目标分区不匹配。",
            _ => $"未知状态 {payload[0]}。"
        };
        if (error is not null)
            throw new InvalidDataException($"{command} 失败 · {error}");

        return BinaryPrimitives.ReadUInt32LittleEndian(payload[5..]);
    }

    private static void WriteImageMetadata(Span<byte> payload, F103DeviceIdentity target,
        BoardType expectedBoard, F103ImageInfo image)
    {
        WriteTargetMetadata(payload, expectedBoard, target.NodeId, target.Uid);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[16..], image.Size);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[20..], image.Crc32);
    }

    private static void WriteTargetMetadata(Span<byte> payload, BoardType board, ushort nodeId, string uidHex)
    {
        byte[] uid = Convert.FromHexString(uidHex);
        if (uid.Length != 12)
            throw new ArgumentException("设备标识需要 12 字节的芯片 UID。", nameof(uidHex));

        BinaryPrimitives.WriteUInt16LittleEndian(payload, (ushort)board);
        BinaryPrimitives.WriteUInt16LittleEndian(payload[2..], nodeId);
        uid.CopyTo(payload[4..16]);
    }

    public static uint ParseImageCheckReply(ReadOnlySpan<byte> frame, byte sequence, F103ImageInfo image)
    {
        ReadOnlySpan<byte> payload = ValidateReply(frame, sequence, CheckImageRequest, ImageCheckReplyPayloadSize);
        uint capacity = BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(payload[5..]);
        uint crc32 = BinaryPrimitives.ReadUInt32LittleEndian(payload[9..]);
        if (size != image.Size || crc32 != image.Crc32)
            throw new InvalidDataException("预检回包的镜像大小或 CRC32 与请求不一致。");

        string? error = payload[0] switch
        {
            0 => image.Size <= capacity ? null : "预检回包的镜像容量无效。",
            1 => "Bootloader 拒绝预检，底板类型不匹配。",
            2 => "Bootloader 拒绝预检，节点编号不匹配。",
            3 => "Bootloader 拒绝预检，芯片 UID 不匹配。",
            4 => $"Bootloader 拒绝预检，镜像大小 {size:N0} 字节，允许 8 至 {capacity:N0} 字节。",
            5 => "Bootloader 拒绝预检，芯片容量与当前 Flash 分区不匹配。",
            _ => $"Bootloader 返回未知预检状态 {payload[0]}。"
        };
        if (error is not null)
            throw new InvalidDataException(error);
        return capacity;
    }

    private static F103DeviceIdentity ReadIdentity(ReadOnlySpan<byte> payload, OtaChip chip)
    {
        F103BootInfo info = ReadBootInfo(payload, chip);
        var target = ReadIdentityFields(payload, chip);
        return new F103DeviceIdentity(info, target.Instrument, target.Role, target.NodeId, target.Uid);
    }

    private static (InstrumentType Instrument, ModuleRole Role, ushort NodeId, string Uid)
        ReadIdentityFields(ReadOnlySpan<byte> payload, OtaChip chip)
    {
        var instrument = (InstrumentType)BinaryPrimitives.ReadUInt16LittleEndian(payload[8..]);
        var role = (ModuleRole)BinaryPrimitives.ReadUInt16LittleEndian(payload[10..]);
        ushort nodeId = BinaryPrimitives.ReadUInt16LittleEndian(payload[12..]);
        ReadOnlySpan<byte> uid = payload[14..IdentityPayloadSize];

        if (!Enum.IsDefined(instrument))
            throw new InvalidDataException($"握手回包包含未知仪器类型 0x{(ushort)instrument:X4}。");
        bool egLeaf = role == ModuleRole.F107Leaf && nodeId == EgNode &&
            payload.Length == BoardIdentityPayloadSize &&
            BinaryPrimitives.ReadUInt16LittleEndian(payload[IdentityPayloadSize..]) == (ushort)BoardType.Ic1000Generator;
        bool as160Leaf = instrument == InstrumentType.Ic1000Host && nodeId is As160Node or TiggerNode &&
            payload.Length == BoardIdentityPayloadSize &&
            BinaryPrimitives.ReadUInt16LittleEndian(payload[IdentityPayloadSize..]) == (ushort)BoardType.Ic1000As160Sampler;
        bool supportedTarget = chip switch
        {
            OtaChip.STM32F103 => (instrument is InstrumentType.F429Network or InstrumentType.F103Bench || as160Leaf) &&
                role == ModuleRole.F103Leaf,
            OtaChip.STM32F107 => instrument == InstrumentType.Ic1000Host && (role == ModuleRole.F107Gateway || egLeaf),
            _ => false
        };
        if (!supportedTarget || nodeId == 0)
        {
            throw new InvalidDataException(
                $"{chip} 模块身份无效（仪器 0x{(ushort)instrument:X4}，角色 0x{(ushort)role:X4}，编号 {nodeId}）。");
        }
        if (uid.IndexOfAnyExcept((byte)0) < 0 || uid.IndexOfAnyExcept((byte)0xFF) < 0)
            throw new InvalidDataException("设备报告的芯片 UID 无效。");

        return (instrument, role, nodeId, Convert.ToHexString(uid));
    }

    internal static byte[] CreateRequest(byte command, byte sequence, ReadOnlySpan<byte> payload = default)
    {
        var frame = new byte[FrameOverhead + payload.Length];
        frame[0] = Start1;
        frame[1] = Start2;
        frame[2] = ProtocolVersion;
        frame[3] = command;
        frame[4] = sequence;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(5), (ushort)payload.Length);
        payload.CopyTo(frame.AsSpan(HeaderSize));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(frame.Length - 2),
            Crc16(frame.AsSpan(2, frame.Length - 4)));
        return frame;
    }

    internal static ReadOnlySpan<byte> ValidateReply(
        ReadOnlySpan<byte> frame, byte sequence, byte command, int payloadSize)
    {
        string name = command switch
        {
            CheckImageRequest => "CHECK_IMAGE",
            IdentifyBoardRequest => "IDENTIFY_BOARD",
            IdentifyRequest => "IDENTIFY",
            InfoRequest => "INFO",
            RunAppRequest => "RUN_APP",
            AppIdentifyRequest => "APP_IDENTIFY",
            EnterBootloaderRequest => "ENTER_BOOTLOADER",
            _ => ((ImageTransferCommand)command).ToString()
        };
        if (frame.Length != FrameOverhead + payloadSize || frame[0] != Start1 || frame[1] != Start2 ||
            frame[2] != ProtocolVersion || frame[3] != (command | ReplyFlag) || frame[4] != sequence ||
            BinaryPrimitives.ReadUInt16LittleEndian(frame[5..]) != payloadSize)
        {
            throw new InvalidDataException($"{name} 回包的帧头、类型、长度或序号不匹配。");
        }

        if (BinaryPrimitives.ReadUInt16LittleEndian(frame[^2..]) != Crc16(frame[2..^2]))
            throw new InvalidDataException($"{name} 回包 CRC 校验失败。");

        return frame.Slice(HeaderSize, payloadSize);
    }

    private static F103BootInfo ReadBootInfo(ReadOnlySpan<byte> payload, OtaChip chip)
    {
        if (BinaryPrimitives.ReadUInt16LittleEndian(payload) != (ushort)chip || payload[2] != 1)
            throw new InvalidDataException($"目标设备未报告为 {chip} Bootloader。");

        ushort flashKiB = BinaryPrimitives.ReadUInt16LittleEndian(payload[6..]);
        if (flashKiB is 0 or ushort.MaxValue)
            throw new InvalidDataException("目标设备报告的 Flash 容量无效。");

        return new F103BootInfo(new Version(payload[3], payload[4], payload[5]), flashKiB) { Chip = chip };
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
