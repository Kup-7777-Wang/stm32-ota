using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Ports;

namespace Stm32Ota.Core;

public sealed record F103DetectedDevice(BoardType Board, ushort NodeId, string Uid, bool InBootloader,
    F103BootInfo? BootInfo = null, Version? AppVersion = null)
{
    public bool UsesAddressedFrames { get; init; }
}

public static class F103SerialProbe
{
    public const int DefaultBaudRate = 115200;
    public const int PumpRs485BaudRate = 9600;
    public const int EgRs485BaudRate = 9600;

    private const int ReadTimeoutMs = 2000;
    private const int WriteTimeoutMs = 1000;
    private const int FlashOperationTimeoutMs = 20000;
    private const int BootloaderWaitMs = 30000;
    private const int BootloaderPollMs = 300;
    private const int AppConfirmationTimeoutMs = 5000;
    private const uint ImageStart = 0x08010800;
    private const uint ImageCapacity = 0x2F800;
    private static readonly Version FirstWritableBootloader = new(0, 6, 0);
    private static readonly Version FirstRunnableBootloader = new(0, 7, 0);
    private static readonly Version FirstMainExtendedTransferBootloader = new(0, 9, 4);
    private static readonly Version FirstPumpExtendedTransferBootloader = new(0, 9, 2);
    private static readonly Version FirstEgExtendedTransferBootloader = new(0, 9, 1);
    private static readonly Version FirstAs160ExtendedTransferBootloader = new(0, 9, 4);
    private static readonly Version FirstTiggerExtendedTransferBootloader = new(0, 9, 2);
    private static readonly RouteAddress MainAddress = new(BoardType.Ic1000Host, BootInfoFrame.MainNode);
    private static readonly RouteAddress PumpAddress = new(BoardType.Ic1000HighPressurePump, BootInfoFrame.PumpRelayNode);
    private static readonly RouteAddress EgAddress = new(BoardType.Ic1000Generator, BootInfoFrame.EgNode);
    private static readonly RouteAddress As160Address = new(BoardType.Ic1000As160Sampler, BootInfoFrame.As160Node);
    private static readonly RouteAddress TiggerAddress = new(BoardType.Ic1000As160Sampler, BootInfoFrame.TiggerNode);

    public static string Check(string portName) => Exchange(portName, DefaultBaudRate, port =>
    {
        port.Write("?");
        string reply = port.ReadLine();
        if (!string.Equals(reply, "F103_BOOT OK", StringComparison.Ordinal))
            throw new InvalidDataException("收到串口数据，但应答与 F103 测试固件不匹配。");
        return reply;
    });

    public static F103BootInfo ReadInfo(string portName, int baudRate = DefaultBaudRate,
        OtaChip chip = OtaChip.STM32F103) => Exchange(portName, baudRate, port =>
    {
        byte sequence = (byte)Random.Shared.Next(256);
        byte[] reply = ExchangeFrame(port, BootInfoFrame.CreateRequest(sequence), BootInfoFrame.ReplySize);
        return BootInfoFrame.ParseReply(reply, sequence, chip);
    });

    public static F103DeviceIdentity Identify(string portName, int baudRate = DefaultBaudRate,
        OtaChip chip = OtaChip.STM32F103) =>
        Exchange(portName, baudRate, port => ReadIdentity(port, chip));

    public static F103BootInfo WaitForBootloader(string portName, CancellationToken cancellationToken,
        int baudRate = DefaultBaudRate, OtaChip chip = OtaChip.STM32F103) =>
        Exchange(portName, baudRate, port => WaitForBootloader(port, cancellationToken, chip));

    public static F103DetectedDevice DiscoverDevice(string portName, CancellationToken cancellationToken,
        int baudRate = DefaultBaudRate, OtaChip chip = OtaChip.STM32F103) =>
        Exchange(portName, baudRate, port => DiscoverDevice(port, chip, cancellationToken));

    public static F103DetectedDevice DiscoverPumpViaHost(string portName, CancellationToken cancellationToken,
        int baudRate = DefaultBaudRate) =>
        DiscoverTarget(portName, baudRate, OtaChip.STM32F103, PumpAddress, cancellationToken,
            "请确认主控板和泵板均已运行支持转发寻址的固件。", route: PumpAddress);

    public static F103DetectedDevice DiscoverEgDirect(string portName, int baudRate, CancellationToken cancellationToken) =>
        DiscoverTarget(portName, baudRate, OtaChip.STM32F107, EgAddress, cancellationToken,
            "请核对所选波特率和 EG 的串口接线。", route: null, detectEgFraming: true);

    public static F103DetectedDevice DiscoverEgRs485(string portName, CancellationToken cancellationToken) =>
        DiscoverTarget(portName, EgRs485BaudRate, OtaChip.STM32F107, EgAddress, cancellationToken,
            "请检查 EG 的 RS485 接线。", route: EgAddress);

    public static F103DetectedDevice DiscoverEgViaHost(string portName, CancellationToken cancellationToken,
        int baudRate = DefaultBaudRate) =>
        DiscoverTarget(portName, baudRate, OtaChip.STM32F107, EgAddress, cancellationToken,
            "请确认主控板已更新到支持 EG 转发的 Bootloader，并检查 EG 的 RS485 接线。", route: EgAddress);

    public static F103DetectedDevice DiscoverAs160Direct(string portName, int baudRate, CancellationToken cancellationToken) =>
        DiscoverTarget(portName, baudRate, OtaChip.STM32F103, As160Address, cancellationToken,
            "请检查进样器的直连串口和波特率。", route: null);

    public static F103DetectedDevice DiscoverTiggerViaAs160(string portName, CancellationToken cancellationToken,
        int baudRate = DefaultBaudRate) =>
        DiscoverTarget(portName, baudRate, OtaChip.STM32F103, TiggerAddress, cancellationToken,
            "请确认进样器固件支持 Tigger CAN 转发，并检查 500 kbps CAN 链路。", route: TiggerAddress);

    public static F103AppIdentity ReadDownstreamApp(string portName, BoardType board,
        CancellationToken cancellationToken, int baudRate = DefaultBaudRate)
    {
        RouteAddress target = board switch
        {
            BoardType.Ic1000HighPressurePump => PumpAddress,
            BoardType.Ic1000Generator => EgAddress,
            BoardType.Ic1000As160Sampler => TiggerAddress,
            _ => throw new ArgumentOutOfRangeException(nameof(board), board, "未配置该底板的下游转发地址。")
        };
        cancellationToken.ThrowIfCancellationRequested();
        return Exchange(portName, baudRate, port =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte sequence = (byte)Random.Shared.Next(256);
            byte[] reply = ExchangeFrame(port, BootInfoFrame.CreateAppIdentityRequest(sequence),
                BootInfoFrame.AppIdentityReplySize, allowNoReply: true);
            cancellationToken.ThrowIfCancellationRequested();
            if (reply.Length == 0)
            {
                throw new IOException(board == BoardType.Ic1000As160Sampler
                    ? "未收到 Tigger APP 应答。请检查进样器的 OTA 转发、CAN 链路和 Tigger APP 协议。"
                    : "未收到下游 APP 应答。请检查主控板的 OTA 转发、RS485 链路和目标板的 APP 协议。");
            }

            F103AppIdentity app = BootInfoFrame.ParseAppIdentityReply(reply, sequence, ChipForBoard(board));
            ValidateUpgradeTarget(target.Board, target.Node, app.Board, app.NodeId);
            return app;
        }, route: target);
    }

    private static F103DetectedDevice DiscoverTarget(string portName, int baudRate, OtaChip chip,
        RouteAddress target, CancellationToken cancellationToken, string timeoutHint, RouteAddress? route,
        bool detectEgFraming = false)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(BootloaderWaitMs);
        try
        {
            return Exchange(portName, baudRate, port =>
            {
                F103DetectedDevice device = detectEgFraming
                    ? DiscoverEgFraming(port, wait.Token)
                    : DiscoverDevice(port, chip, wait.Token);
                ValidateUpgradeTarget(target.Board, target.Node, device.Board, device.NodeId);
                return device with { UsesAddressedFrames = port.Address.HasValue };
            }, route);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"30 秒内未收到底板 {(ushort)target.Board}、节点 {target.Node} 的应答。{timeoutHint}", error);
        }
    }

    private static F103DetectedDevice DiscoverDevice(SerialPort port, OtaChip chip, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (ProbeDevice(port, chip, cancellationToken) is F103DetectedDevice device)
                return device;
            cancellationToken.WaitHandle.WaitOne(100);
        }
    }

    private static F103DetectedDevice DiscoverEgFraming(OtaSerialPort port, CancellationToken cancellationToken)
    {
        // Start with the existing RS232 or RS485 framing, then probe the other
        // format at the same baud rate. Only identity queries are sent here.
        port.Address = port.BaudRate == DefaultBaudRate ? null : EgAddress;
        while (true)
        {
            F103DetectedDevice? device = ProbeDevice(port, OtaChip.STM32F107, cancellationToken);
            if (device is not null)
                return device;

            port.Address = port.Address.HasValue ? null : EgAddress;
            cancellationToken.WaitHandle.WaitOne(100);
        }
    }

    private static F103DetectedDevice? ProbeDevice(SerialPort port, OtaChip chip, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        F103DeviceIdentity? boot = ProbeBootIdentity(port, chip);
        if (boot?.Board is BoardType board)
            return new F103DetectedDevice(board, boot.NodeId, boot.Uid, InBootloader: true, BootInfo: boot.BootInfo);

        cancellationToken.ThrowIfCancellationRequested();
        F103AppIdentity? app = ProbeAppIdentity(port, chip);
        return app is null ? null : new F103DetectedDevice(app.Board, app.NodeId, app.Uid, InBootloader: false,
            AppVersion: app.AppVersion);
    }

    public static F103DeviceIdentity CaptureBootloader(string portName, BoardType expectedBoard, ushort expectedNode,
        CancellationToken cancellationToken, string? expectedUid = null, int baudRate = DefaultBaudRate)
    {
        ValidateBoard(expectedBoard);
        return Exchange(portName, baudRate, port =>
            CaptureBootloader(port, expectedBoard, expectedNode, ChipForBoard(expectedBoard), cancellationToken, null, expectedUid));
    }

    public static F103ImageInfo RunApp(string portName, BoardType expectedBoard, ushort? expectedNode = null,
        string? expectedUid = null, int baudRate = DefaultBaudRate)
    {
        ValidateBoard(expectedBoard);
        return Exchange(portName, baudRate, port =>
        {
            ReadRunnableTarget(port, expectedBoard, expectedNode, expectedUid);
            return RunAttachedApp(port);
        });
    }

    public static F103AppLaunchResult RunAppAndConfirm(string portName, BoardType expectedBoard, ushort expectedNode,
        string expectedUid, CancellationToken cancellationToken, Action? appAcknowledged = null, int baudRate = DefaultBaudRate)
    {
        ValidateBoard(expectedBoard);
        return Exchange(portName, baudRate, port =>
        {
            F103DeviceIdentity target = ReadRunnableTarget(port, expectedBoard, expectedNode, expectedUid);
            cancellationToken.ThrowIfCancellationRequested();
            F103ImageInfo image = RunAttachedApp(port);
            appAcknowledged?.Invoke();
            return ConfirmAttachedApp(port, target, image, null, cancellationToken);
        });
    }

    public static F103ImageCheckResult CheckImage(string portName, BoardType expectedBoard, string path,
        ushort? expectedNode = null, string? expectedUid = null, int baudRate = DefaultBaudRate)
    {
        ValidateBoard(expectedBoard);
        F103ImageInfo image = F103ImageInfo.Read(path);
        F103FirmwareManifest.ReadExpectedVersion(path, expectedBoard, image);
        return Exchange(portName, baudRate, port =>
        {
            F103DeviceIdentity target = ReadTarget(port, expectedBoard);
            if (expectedNode is ushort node)
                ValidateUpgradeTarget(expectedBoard, node, target.Board, target.NodeId);
            ValidateExpectedUid(expectedUid, target.Uid);
            return CheckAttachedImage(port, expectedBoard, image, target);
        });
    }

    public static F103ImageCheckResult WriteImage(string portName, BoardType expectedBoard, string path,
        Action<uint, uint> progress, CancellationToken cancellationToken, int baudRate = DefaultBaudRate,
        ushort? expectedNode = null) =>
        WriteImage(portName, expectedBoard, path, progress, cancellationToken,
            waitForBootloader: false, runAfterWrite: false, expectedNode: expectedNode, baudRate: baudRate);

    public static F103ImageCheckResult UpgradeImage(string portName, BoardType expectedBoard, string path,
        bool runAfterWrite, Action<uint, uint> progress, CancellationToken cancellationToken,
        ushort? expectedNode = null, string? expectedUid = null, Action? appAcknowledged = null,
        int baudRate = DefaultBaudRate) =>
        WriteImage(portName, expectedBoard, path, progress, cancellationToken,
            waitForBootloader: true, runAfterWrite: runAfterWrite, expectedNode: expectedNode, expectedUid: expectedUid,
            appAcknowledged: appAcknowledged, baudRate: baudRate);

    public static F103ImageCheckResult UpgradePumpViaHost(string portName, string path, Action<uint, uint> progress,
        CancellationToken cancellationToken, string? expectedUid = null, Action? appAcknowledged = null,
        int baudRate = DefaultBaudRate) =>
        WriteImage(portName, PumpAddress.Board, path, progress, cancellationToken,
            waitForBootloader: true, runAfterWrite: true, expectedNode: PumpAddress.Node,
            expectedUid: expectedUid, appAcknowledged: appAcknowledged, baudRate: baudRate,
            route: PumpAddress, gateway: MainAddress);

    public static F103ImageCheckResult UpgradeTiggerViaAs160(string portName, string path, Action<uint, uint> progress,
        CancellationToken cancellationToken, string? expectedUid = null, Action? appAcknowledged = null,
        int baudRate = DefaultBaudRate) =>
        WriteImage(portName, TiggerAddress.Board, path, progress, cancellationToken,
            waitForBootloader: true, runAfterWrite: true, expectedNode: TiggerAddress.Node,
            expectedUid: expectedUid, appAcknowledged: appAcknowledged, baudRate: baudRate,
            route: TiggerAddress, gateway: As160Address);

    public static F103ImageCheckResult UpgradeEgDirect(string portName, string path, int baudRate,
        Action<uint, uint> progress, CancellationToken cancellationToken,
        string? expectedUid = null, Action? appAcknowledged = null, bool? usesAddressedFrames = null)
    {
        if (usesAddressedFrames is null)
        {
            F103DetectedDevice device = DiscoverEgDirect(portName, baudRate, cancellationToken);
            ValidateExpectedUid(expectedUid, device.Uid);
            expectedUid = device.Uid;
            usesAddressedFrames = device.UsesAddressedFrames;
        }
        return UpgradeEg(portName, path, baudRate, usesAddressedFrames.Value ? EgAddress : null,
            progress, cancellationToken, expectedUid, appAcknowledged);
    }

    public static F103ImageCheckResult UpgradeEgRs485(string portName, string path, Action<uint, uint> progress,
        CancellationToken cancellationToken, string? expectedUid = null, Action? appAcknowledged = null) =>
        UpgradeEg(portName, path, EgRs485BaudRate, EgAddress, progress, cancellationToken, expectedUid, appAcknowledged);

    public static F103ImageCheckResult UpgradeEgViaHost(string portName, string path, Action<uint, uint> progress,
        CancellationToken cancellationToken, string? expectedUid = null, Action? appAcknowledged = null,
        int baudRate = DefaultBaudRate) =>
        UpgradeEg(portName, path, baudRate, EgAddress, progress, cancellationToken, expectedUid, appAcknowledged,
            gateway: MainAddress);

    private static F103ImageCheckResult UpgradeEg(string portName, string path, int baudRate, RouteAddress? route,
        Action<uint, uint> progress, CancellationToken cancellationToken, string? expectedUid, Action? appAcknowledged,
        RouteAddress? gateway = null) =>
        WriteImage(portName, EgAddress.Board, path, progress, cancellationToken,
            waitForBootloader: true, runAfterWrite: true, expectedNode: EgAddress.Node,
            expectedUid: expectedUid, appAcknowledged: appAcknowledged, baudRate: baudRate,
            route: route, chipOverride: OtaChip.STM32F107, gateway: gateway);

    private static F103ImageCheckResult WriteImage(string portName, BoardType expectedBoard, string path,
        Action<uint, uint> progress, CancellationToken cancellationToken, bool waitForBootloader, bool runAfterWrite,
        ushort? expectedNode = null, string? expectedUid = null, Action? appAcknowledged = null,
        int baudRate = DefaultBaudRate, RouteAddress? route = null, OtaChip? chipOverride = null,
        RouteAddress? gateway = null)
    {
        ValidateBoard(expectedBoard);
        OtaChip chip = chipOverride ?? ChipForBoard(expectedBoard);
        var (data, image, expectedVersion) = ReadUpgradeImage(path, expectedBoard, chip);
        cancellationToken.ThrowIfCancellationRequested();

        return Exchange(portName, baudRate, port =>
        {
            F103DeviceIdentity? attachedTarget = null;
            if (expectedNode is ushort node)
                attachedTarget = CaptureBootloader(port, expectedBoard, node, chip, cancellationToken, BootloaderWaitMs, expectedUid);
            else if (waitForBootloader)
                WaitForBootloader(port, cancellationToken, chip);

            F103ImageCheckResult verified = CheckAttachedImage(port, expectedBoard, image, attachedTarget);
            if (verified.Device.BootInfo.BootloaderVersion < FirstWritableBootloader ||
                verified.Capacity != ImageCapacity)
            {
                throw new InvalidDataException(
                    $"目标 Bootloader 分区不匹配。写入需要 0.6.0 或更新版本，APP 起址 0x{ImageStart:X8}，容量 {ImageCapacity:N0} 字节。");
            }
            if (runAfterWrite)
                ValidateRunSupport(verified.Device);

            int blockSize = SelectTransferBlockSize(port, verified.Device, gateway, cancellationToken);
            verified = verified with { DataBlockSize = blockSize };
            uint token = (uint)Random.Shared.NextInt64(1, (long)uint.MaxValue + 1);
            byte sequence = (byte)Random.Shared.Next(256);
            cancellationToken.ThrowIfCancellationRequested();

            bool completed = false;
            try
            {
                byte[] begin = BootInfoFrame.CreateImageBeginRequest(sequence, token, verified.Device,
                    expectedBoard, image, data, ImageStart);
                if (Transfer(port, begin, sequence++, token, ImageTransferCommand.Begin,
                    FlashOperationTimeoutMs, cancellationToken) != 0)
                {
                    throw new InvalidDataException("新的升级会话未从偏移 0 开始。");
                }

                progress(0, image.Size);
                for (int offset = 0; offset < data.Length;)
                {
                    int count = Math.Min(blockSize, data.Length - offset);
                    byte[] block = BootInfoFrame.CreateImageDataRequest(sequence, token, (uint)offset,
                        data.AsSpan(offset, count));

                    uint next = Transfer(port, block, sequence++, token, ImageTransferCommand.Data,
                        ReadTimeoutMs, cancellationToken);
                    offset += count;
                    if (next != (uint)offset)
                        throw new InvalidDataException($"目标回复的下一偏移 {next} 与预期 {offset} 不一致。");
                    progress(next, image.Size);
                }

                byte[] end = BootInfoFrame.CreateImageControlRequest(sequence, token, ImageTransferCommand.End);
                if (Transfer(port, end, sequence, token, ImageTransferCommand.End, FlashOperationTimeoutMs,
                    cancellationToken) != image.Size)
                {
                    throw new InvalidDataException("目标报告的已写入长度与镜像大小不一致。");
                }

                completed = true;
                if (runAfterWrite)
                {
                    if (cancellationToken.IsCancellationRequested)
                        throw new OperationCanceledException("Flash 回读校验已通过，已取消发送 APP 启动指令。",
                            cancellationToken);
                    try
                    {
                        F103ImageInfo launch = RunAttachedApp(port);
                        if (launch != image)
                            throw new InvalidDataException("启动应答中的镜像长度或 CRC32 与本次写入不一致。");
                    }
                    catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException
                        or InvalidOperationException)
                    {
                        string detail = error is TimeoutException ? "等待 RUN_APP 应答超时。" : error.Message;
                        throw new IOException($"Flash 回读校验已通过 · {detail} 请观察设备状态。", error);
                    }
                    appAcknowledged?.Invoke();
                    return verified with
                    {
                        AppLaunch = ConfirmAttachedApp(port, verified.Device, image, expectedVersion, cancellationToken)
                    };
                }
                return verified;
            }
            finally
            {
                if (!completed)
                    TryAbort(port, unchecked((byte)(sequence + 1)), token);
            }
        }, route);
    }

    private static int SelectTransferBlockSize(OtaSerialPort port, F103DeviceIdentity target,
        RouteAddress? gateway, CancellationToken cancellationToken)
    {
        if (!SupportsExtendedTransfer(target))
            return BootInfoFrame.TransferBlockSize;
        if (gateway is not RouteAddress entry)
            return BootInfoFrame.ExtendedTransferBlockSize;

        // The gateway must also accept a 512-byte DATA block inside the routing envelope.
        cancellationToken.ThrowIfCancellationRequested();
        RouteAddress? route = port.Address;
        port.Address = null;
        try
        {
            F103DeviceIdentity? gatewayBoot = ProbeBootIdentity(port, ChipForBoard(entry.Board));
            return gatewayBoot is not null && gatewayBoot.Board == entry.Board &&
                gatewayBoot.NodeId == entry.Node && SupportsExtendedTransfer(gatewayBoot)
                ? BootInfoFrame.ExtendedTransferBlockSize : BootInfoFrame.TransferBlockSize;
        }
        finally
        {
            port.Address = route;
        }
    }

    private static bool SupportsExtendedTransfer(F103DeviceIdentity device)
    {
        Version? minVersion = (device.Board, device.NodeId) switch
        {
            (BoardType.Ic1000Host, BootInfoFrame.MainNode) => FirstMainExtendedTransferBootloader,
            (BoardType.Ic1000HighPressurePump, BootInfoFrame.PumpRelayNode) => FirstPumpExtendedTransferBootloader,
            (BoardType.Ic1000Generator, BootInfoFrame.EgNode) => FirstEgExtendedTransferBootloader,
            (BoardType.Ic1000As160Sampler, BootInfoFrame.As160Node) => FirstAs160ExtendedTransferBootloader,
            (BoardType.Ic1000As160Sampler, BootInfoFrame.TiggerNode) => FirstTiggerExtendedTransferBootloader,
            _ => null
        };
        return minVersion is not null && device.BootInfo.BootloaderVersion >= minVersion;
    }

    private static uint Transfer(SerialPort port, byte[] request, byte sequence, uint token,
        ImageTransferCommand command, int timeoutMs, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] reply = ExchangeFrame(port, request, BootInfoFrame.TransferReplySize,
                allowNoReply: true, timeoutMs: timeoutMs);
            if (reply.Length > 0)
                return BootInfoFrame.ParseImageTransferReply(reply, sequence, token, command);
        }
        throw new IOException($"{command} 等待回包超时，已发送 3 次。");
    }

    private static void TryAbort(SerialPort port, byte sequence, uint token)
    {
        try
        {
            byte[] abort = BootInfoFrame.CreateImageControlRequest(sequence, token, ImageTransferCommand.Abort);
            port.DiscardInBuffer();
            ExchangeFrame(port, abort, BootInfoFrame.TransferReplySize, allowNoReply: true);
        }
        catch (Exception error) when (error is IOException or TimeoutException or InvalidOperationException)
        {
            // Preserve the failure that caused the transfer to stop.
        }
    }

    public static void ValidateUpgradeImage(string path, BoardType board)
    {
        ValidateBoard(board);
        ReadUpgradeImage(path, board, ChipForBoard(board));
    }

    private static (byte[] Data, F103ImageInfo Image, Version? ExpectedVersion) ReadUpgradeImage(
        string path, BoardType board, OtaChip chip)
    {
        byte[] data = F103ImageInfo.ReadImage(path);
        ValidateVectors(data, chip);
        F103ImageInfo image = F103ImageInfo.Calculate(data);
        Version? expectedVersion = F103FirmwareManifest.ReadExpectedVersion(path, board, image);
        return (data, image, expectedVersion);
    }

    private static OtaChip ChipForBoard(BoardType board) =>
        board is BoardType.Ic1000Host or BoardType.Ic1000Generator ? OtaChip.STM32F107 : OtaChip.STM32F103;

    internal static void ValidateVectors(ReadOnlySpan<byte> data, OtaChip chip)
    {
        if ((uint)data.Length > ImageCapacity)
            throw new InvalidDataException($"镜像超过 {chip} APP 分区容量 {ImageCapacity:N0} 字节。");

        uint stack = BinaryPrimitives.ReadUInt32LittleEndian(data);
        uint reset = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        uint entry = reset & ~1U;
        uint sramEnd = chip == OtaChip.STM32F107 ? 0x20010000U : 0x2000C000U;
        if (stack <= 0x20000000 || stack > sramEnd || (stack & 7) != 0 ||
            (reset & 1) == 0 || entry < ImageStart + 8 || entry > ImageStart + (uint)data.Length - 2)
        {
            throw new InvalidDataException($"镜像向量表无效。请选择按 0x{ImageStart:X8} 链接的 {chip} APP 镜像。");
        }
    }

    private static void ValidateBoard(BoardType expectedBoard)
    {
        if (expectedBoard == BoardType.Invalid || !Enum.IsDefined(expectedBoard))
            throw new ArgumentException($"无效的目标底板类型 {(ushort)expectedBoard}。", nameof(expectedBoard));
    }

    private static F103ImageCheckResult CheckAttachedImage(SerialPort port, BoardType expectedBoard,
        F103ImageInfo image, F103DeviceIdentity? attachedTarget = null)
    {
        F103DeviceIdentity target = attachedTarget ?? ReadTarget(port, expectedBoard);
        byte sequence = (byte)Random.Shared.Next(256);
        byte[] request = BootInfoFrame.CreateImageCheckRequest(sequence, target, expectedBoard, image);
        byte[] reply = ExchangeFrame(port, request, BootInfoFrame.ImageCheckReplySize);
        uint capacity = BootInfoFrame.ParseImageCheckReply(reply, sequence, image);
        return new F103ImageCheckResult(target, image, capacity);
    }

    private static F103DeviceIdentity ReadTarget(SerialPort port, BoardType expectedBoard)
    {
        F103DeviceIdentity target = ReadIdentity(port, ChipForBoard(expectedBoard));
        if (target.Board is not BoardType board)
            throw new InvalidDataException("目标固件未报告底板类型，请先更新 Bootloader。");
        if (board != expectedBoard)
            throw new InvalidDataException(
                $"目标底板是 {(ushort)board} · {board.GetDisplayName()}，预期为 {(ushort)expectedBoard} · {expectedBoard.GetDisplayName()}。");

        return target;
    }

    private static void ValidateRunSupport(F103DeviceIdentity target)
    {
        if (target.BootInfo.BootloaderVersion < FirstRunnableBootloader)
            throw new InvalidDataException("启动 APP 需要 Bootloader 0.7.0 或更新版本。");
    }

    private static F103DeviceIdentity ReadRunnableTarget(SerialPort port, BoardType board, ushort? node, string? uid)
    {
        F103DeviceIdentity target = ReadTarget(port, board);
        if (node is ushort address)
            ValidateUpgradeTarget(board, address, target.Board, target.NodeId);
        ValidateExpectedUid(uid, target.Uid);
        ValidateRunSupport(target);
        return target;
    }

    private static F103ImageInfo RunAttachedApp(SerialPort port)
    {
        byte sequence = (byte)Random.Shared.Next(256);
        byte[] reply = ExchangeFrame(port, BootInfoFrame.CreateRunAppRequest(sequence), BootInfoFrame.RunAppReplySize);
        return BootInfoFrame.ParseRunAppReply(reply, sequence);
    }

    private static F103AppLaunchResult ConfirmAttachedApp(SerialPort port, F103DeviceIdentity target, F103ImageInfo image,
        Version? expectedVersion, CancellationToken cancellationToken)
    {
        var deadline = Stopwatch.StartNew();
        try
        {
            while (!cancellationToken.IsCancellationRequested && deadline.ElapsedMilliseconds < AppConfirmationTimeoutMs)
            {
                // Query APP only. A Bootloader query could hold the board in upgrade mode.
                F103AppIdentity? app = ProbeAppIdentity(port, target.BootInfo.Chip);
                if (app is not null)
                    return F103AppLaunchResult.Check(image, target, app, expectedVersion);
                cancellationToken.WaitHandle.WaitOne(100);
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            return new F103AppLaunchResult(image, F103AppStatus.Unconfirmed, null, expectedVersion, error.Message);
        }
        return new F103AppLaunchResult(image, F103AppStatus.Unconfirmed, null, expectedVersion,
            cancellationToken.IsCancellationRequested ? "已取消确认" : null);
    }

    private static F103DeviceIdentity CaptureBootloader(SerialPort port, BoardType expectedBoard, ushort expectedNode,
        OtaChip chip, CancellationToken cancellationToken, int? timeoutMs, string? expectedUid)
    {
        var deadline = Stopwatch.StartNew();
        string? appUid = null;
        while (timeoutMs is null || deadline.ElapsedMilliseconds < timeoutMs.Value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            F103DeviceIdentity? boot = ProbeBootIdentity(port, chip);
            cancellationToken.ThrowIfCancellationRequested();
            if (boot is not null)
            {
                ValidateUpgradeTarget(expectedBoard, expectedNode, boot.Board, boot.NodeId);
                ValidateExpectedUid(expectedUid, boot.Uid);
                if (appUid is not null && !string.Equals(appUid, boot.Uid, StringComparison.Ordinal))
                    throw new InvalidDataException("复位后的 Bootloader UID 与 APP 握手的设备不一致。");
                return boot;
            }

            if (appUid is null)
            {
                F103AppIdentity? app = ProbeAppIdentity(port, chip);
                cancellationToken.ThrowIfCancellationRequested();
                if (app is not null)
                {
                    ValidateUpgradeTarget(expectedBoard, expectedNode, app.Board, app.NodeId);
                    ValidateExpectedUid(expectedUid, app.Uid);
                    RequestBootloader(port, app);
                    appUid = app.Uid;
                }
            }
            cancellationToken.WaitHandle.WaitOne(100);
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new IOException("未在 30 秒内锁定目标 Bootloader。已运行旧版 APP 时，可在等待期间按复位键。");
    }

    private static F103DeviceIdentity? ProbeBootIdentity(SerialPort port, OtaChip chip = OtaChip.STM32F103) =>
        ProbeIdentity(port, BootInfoFrame.CreateBoardIdentityRequest, BootInfoFrame.BoardIdentityReplySize,
            (frame, sequence) => BootInfoFrame.ParseBoardIdentityReply(frame, sequence, chip));

    private static F103AppIdentity? ProbeAppIdentity(SerialPort port, OtaChip chip = OtaChip.STM32F103) =>
        ProbeIdentity(port, BootInfoFrame.CreateAppIdentityRequest, BootInfoFrame.AppIdentityReplySize,
            (frame, sequence) => BootInfoFrame.ParseAppIdentityReply(frame, sequence, chip));

    private static void ValidateExpectedUid(string? expectedUid, string actualUid)
    {
        if (expectedUid is not null && !string.Equals(expectedUid, actualUid, StringComparison.Ordinal))
            throw new InvalidDataException("芯片 UID 与界面识别的设备不一致，请重新选择串口识别仪器。");
    }

    private static T? ProbeIdentity<T>(SerialPort port, Func<byte, byte[]> createRequest, int replySize,
        Func<byte[], byte, T> parseReply) where T : class
    {
        port.DiscardInBuffer();
        byte sequence = (byte)Random.Shared.Next(256);
        try
        {
            byte[] reply = ExchangeFrame(port, createRequest(sequence), replySize, timeoutMs: BootloaderPollMs);
            return parseReply(reply, sequence);
        }
        catch (Exception error) when (error is TimeoutException or InvalidDataException)
        {
            return null;
        }
    }

    private static void RequestBootloader(SerialPort port, F103AppIdentity target)
    {
        byte sequence = (byte)Random.Shared.Next(256);
        byte[] reply;
        try
        {
            reply = ExchangeFrame(port, BootInfoFrame.CreateEnterBootloaderRequest(sequence, target),
                BootInfoFrame.EnterBootloaderReplySize, timeoutMs: BootloaderPollMs);
        }
        catch (TimeoutException)
        {
            // The APP can already be resetting when the reply is lost. Proceed with Bootloader identification.
            return;
        }
        BootInfoFrame.ParseEnterBootloaderReply(reply, sequence);
    }

    private static void ValidateUpgradeTarget(BoardType expectedBoard, ushort expectedNode,
        BoardType? actualBoard, ushort actualNode)
    {
        if (actualBoard != expectedBoard || actualNode != expectedNode)
            throw new InvalidDataException($"设备身份不匹配 · 期望底板 {(ushort)expectedBoard}、模块 {expectedNode}，" +
                $"收到的底板为 {(ushort?)actualBoard}，模块 {actualNode}。");
    }

    private static F103BootInfo WaitForBootloader(SerialPort port, CancellationToken cancellationToken,
        OtaChip chip = OtaChip.STM32F103)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.ElapsedMilliseconds < BootloaderWaitMs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            port.DiscardInBuffer();
            byte sequence = (byte)Random.Shared.Next(256);
            try
            {
                byte[] reply = ExchangeFrame(port, BootInfoFrame.CreateRequest(sequence), BootInfoFrame.ReplySize,
                    timeoutMs: BootloaderPollMs);
                cancellationToken.ThrowIfCancellationRequested();
                return BootInfoFrame.ParseReply(reply, sequence, chip);
            }
            catch (Exception error) when (error is TimeoutException or InvalidDataException)
            {
                // An application may answer on the same COM port before the board is reset.
            }
            cancellationToken.WaitHandle.WaitOne(100);
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new IOException($"30 秒内未收到 {chip} Bootloader 应答。请检查串口连接并在等待期间按下复位键。");
    }

    private static F103DeviceIdentity ReadIdentity(SerialPort port, OtaChip chip)
    {
        byte sequence = (byte)Random.Shared.Next(256);
        byte[] reply = ExchangeFrame(port, BootInfoFrame.CreateBoardIdentityRequest(sequence),
            BootInfoFrame.BoardIdentityReplySize, allowNoReply: true);
        if (reply.Length > 0)
            return BootInfoFrame.ParseBoardIdentityReply(reply, sequence, chip);

        // Older firmware ignores IDENTIFY_BOARD. Retry using the original identity request.
        sequence = unchecked((byte)(sequence + 1));
        port.DiscardInBuffer();
        reply = ExchangeFrame(port, BootInfoFrame.CreateIdentityRequest(sequence), BootInfoFrame.IdentityReplySize);
        return BootInfoFrame.ParseIdentityReply(reply, sequence, chip);
    }

    private static byte[] ExchangeFrame(SerialPort port, byte[] request, int replySize,
        bool allowNoReply = false, int timeoutMs = ReadTimeoutMs)
    {
        RouteAddress? address = (port as OtaSerialPort)?.Address;
        byte[] outgoing = address is RouteAddress target
            ? BootInfoFrame.CreateAddressedRequest(request, target.Board, target.Node) : request;
        int incomingSize = address.HasValue ? BootInfoFrame.AddressedReplyLimit : replySize;
        if (port.BaudRate < DefaultBaudRate)
        {
            // Include the time to transmit both frames at the selected baud rate.
            double millisecondsPerByte = 10000.0 / port.BaudRate;
            int sendTimeMs = (int)Math.Ceiling(outgoing.Length * millisecondsPerByte);
            port.WriteTimeout = WriteTimeoutMs + sendTimeMs;
            timeoutMs += sendTimeMs + (int)Math.Ceiling(incomingSize * millisecondsPerByte);
        }
        port.Write(outgoing, 0, outgoing.Length);

        var deadline = Stopwatch.StartNew();
        var frame = new byte[incomingSize];
        int received = 0;
        try
        {
            ReadToSize(port, frame, address.HasValue ? BootInfoFrame.AddressedHeaderSize : replySize,
                deadline, timeoutMs, ref received);
            if (address is not RouteAddress route)
                return frame;

            int size = BootInfoFrame.ReadAddressedReplySize(frame);
            ReadToSize(port, frame, size, deadline, timeoutMs, ref received);
            byte[] inner = BootInfoFrame.ParseAddressedReply(frame.AsSpan(0, size), request[4], replySize,
                route.Board, route.Node);
            if (inner.Length == 0 && !allowNoReply)
                throw new TimeoutException(route == TiggerAddress ? "Tigger CAN 转发应答超时。" : "RS485 目标应答超时。");
            return inner;
        }
        catch (TimeoutException) when (allowNoReply && received == 0)
        {
            return [];
        }
    }

    private static void ReadToSize(SerialPort port, byte[] frame, int size, Stopwatch deadline, int timeoutMs, ref int received)
    {
        while (received < size)
        {
            int remaining = timeoutMs - (int)deadline.ElapsedMilliseconds;
            if (remaining <= 0)
                throw new TimeoutException();
            port.ReadTimeout = remaining;
            received += port.Read(frame, received, size - received);
        }
    }

    private readonly record struct RouteAddress(BoardType Board, ushort Node);

    private sealed class OtaSerialPort(string portName, int baudRate, RouteAddress? address) :
        SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
    {
        public RouteAddress? Address { get; set; } = address;
    }

    private static T Exchange<T>(string portName, int baudRate, Func<OtaSerialPort, T> request, RouteAddress? route = null)
    {
        using var port = new OtaSerialPort(portName, baudRate, route);
        port.Handshake = Handshake.None;
        port.ReadTimeout = ReadTimeoutMs;
        port.WriteTimeout = WriteTimeoutMs;
        port.NewLine = "\r\n";

        try
        {
            port.Open();
        }
        catch (UnauthorizedAccessException error)
        {
            throw new IOException($"无法打开 {portName}。请检查是否被串口助手或其他程序占用。", error);
        }

        port.DiscardInBuffer();
        try
        {
            return request(port);
        }
        catch (TimeoutException error)
        {
            throw new IOException($"{portName} · {baudRate} / 8N1 收发超时。请核对设备的串口参数和运行状态。", error);
        }
    }
}
