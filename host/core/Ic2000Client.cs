using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Stm32Ota.Core;

/// <summary>一次 IC2000 操作独占一个客户端。锁定中位机后，柱箱透传期间必须保持原 TCP 连接。</summary>
public sealed class Ic2000Client(string host, int port) : IDisposable
{
    private const BoardType Gateway = BoardType.Ic2000MidController;
    private const BoardType Pillar = BoardType.Ic2000ColumnOven;
    private const uint AppBase = 0x08040000;
    private const uint Capacity = 0xC0000;
    private const byte BootIdentify = 0x03, Check = 0x10, Begin = 0x11, Data = 0x12, End = 0x13;
    private const byte Run = 0x15, AppIdentify = 0x16, Enter = 0x17, Status = 0x19;

    private TcpClient? connection;
    private F103DetectedDevice? gateway;
    private F103DetectedDevice? pillar;
    private bool held;
    private bool disposed;
    private byte sequence;

    public F103DetectedDevice ProbeGateway(CancellationToken token)
    {
        // 先抢占 Boot 的自动启动窗口。APP 不处理 0x03，重新连接只读查询 0x16。
        try { return gateway = ConnectAndIdentify(false, null, token); }
        catch (Exception ex) when (IsLinkError(ex))
        {
            return gateway = ConnectAndIdentify(true, null, token);
        }
    }

    private F103DetectedDevice CurrentGateway(string gatewayUid, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var device = gateway ?? ProbeGateway(token);
        CheckUid(device.Uid, gatewayUid);
        return device;
    }

    public F103DetectedDevice HoldGateway(string gatewayUid, CancellationToken token)
    {
        var device = CurrentGateway(gatewayUid, token);
        if (!device.InBootloader)
        {
            Request(false, Enter, Address(device), 1, token);
            device = Reconnect(device.Uid, false, token);
        }
        held = true;
        return device;
    }

    public F103DetectedDevice ProbePillar(CancellationToken token)
    {
        RequireGateway(viaCan: true);
        pillar = null;
        try { return pillar = Identify(true, false, null, token); }
        catch (NoCanReply) { return pillar = Identify(true, true, null, token); }
    }

    public byte ReadAppStatus(F103DetectedDevice target, CancellationToken token, out Version? version)
    {
        bool viaCan = ResolveTarget(target);
        var device = viaCan ? pillar : gateway;
        if (device is not { InBootloader: true })
            throw new InvalidOperationException("请在当前连接先识别目标 Bootloader。");
        CheckUid(device.Uid, target.Uid);
        var record = ReadRecord(viaCan, token);
        version = record.Version;
        return record.State;
    }

    public F103DetectedDevice Upgrade(F103DetectedDevice target, byte[] image, Version? version,
        Action<int> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(progress);
        bool viaCan = ResolveTarget(target);
        Ic2000Image.Validate(image, viaCan ? OtaChip.STM32F407 : OtaChip.STM32F429);
        if (version != null && (version.Major > 255 || version.Minor > 255 ||
                                version.Build is < 0 or > 255 || version.Revision != -1))
            throw new InvalidDataException("APP 版本需由三段 0 至 255 的数字组成。");
        byte[] versionBytes = version == null ? [] : [(byte)version.Major, (byte)version.Minor, (byte)version.Build];
        var file = F103ImageInfo.Calculate(image);
        var middle = RequireGateway(viaCan);
        var device = viaCan ? pillar ?? ProbePillar(token) : middle;
        CheckUid(device.Uid, target.Uid);
        if (viaCan && !device.InBootloader)
        {
            Request(true, Enter, Address(device), 1, token);
            device = AfterPillarReset(device.Uid, false, token);
        }

        var existing = ReadRecord(viaCan, token);
        if (existing.State == 7)
            throw new InvalidOperationException(viaCan
                ? "柱箱已有写入会话。若上次升级意外中断，请在确认没有其他升级任务后复位柱箱并重新识别。"
                : "中位机正在写入，请稍后重新识别。");
        if (existing.State == 19)
            throw new InvalidOperationException("设备报告 Flash 异常，已停止写入。");
        byte[] info = [.. Address(device), .. Le(file.Size), .. Le(file.Crc32)];
        byte[] check = Request(viaCan, Check, info, 13, token);
        Require(U32(check, 1) == Capacity && check.AsSpan(5).SequenceEqual(info.AsSpan(16)),
            "CHECK_IMAGE 预检返回的容量、镜像长度或 CRC32 不匹配。");

        uint session = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        void Transfer(byte command, byte[] payload, int next)
        {
            // F407 的会话跨 TCP 连接存在。CAN 写入仅在整帧边界取消，保留应答对齐以便 ABORT。
            token.ThrowIfCancellationRequested();
            var ack = Request(viaCan, command, [.. Le(session), .. payload], 9,
                viaCan ? CancellationToken.None : token);
            Require(U32(ack, 1) == session && U32(ack, 5) == next,
                $"命令 0x{command:X2} 的会话号或下一偏移不匹配，期望偏移 {next}。");
        }

        progress(0);
        Transfer(Begin, [.. info, .. image.AsSpan(0, 8), .. Le(AppBase), .. versionBytes], 0);
        try
        {
            for (int pos = 0; pos < image.Length; pos += BootInfoFrame.ExtendedTransferBlockSize)
            {
                int next = Math.Min(pos + BootInfoFrame.ExtendedTransferBlockSize, image.Length);
                Transfer(Data, [.. Le((uint)pos), .. image.AsSpan(pos, next - pos)], next);
                progress(next);
            }
            Transfer(End, [], image.Length);
        }
        catch
        {
            if (viaCan && connection != null)
                TryAbortPillar(session);
            throw;
        }
        var committed = ReadRecord(viaCan, token);
        Require(committed.State == 0 && committed.Size == file.Size && committed.Crc == file.Crc32 &&
                committed.Version == version, "END 后的 APP_STATUS 与镜像长度、CRC32 或目标版本不一致。");
        return Launch(device, committed, token);
    }

    public F103DetectedDevice RunGateway(string gatewayUid, CancellationToken token)
    {
        var device = CurrentGateway(gatewayUid, token);
        if (!device.InBootloader)
            return device;
        var record = ReadRecord(false, token);
        if (record.State != 0)
            throw new InvalidOperationException($"中位机 APP 未通过校验，保持 Bootloader，APP_STATUS {record.State}。");
        return Launch(device, record, token);
    }

    private void TryAbortPillar(uint session)
    {
        // 仅清理当前连接中已确认 BEGIN 的会话。不得重连后补发，也不得覆盖原始异常。
        try
        {
            var ack = Request(true, (byte)ImageTransferCommand.Abort, Le(session), 9, CancellationToken.None);
            if (U32(ack, 1) != session || U32(ack, 5) != 0)
                Disconnect();
        }
        catch (Exception error) when (IsLinkError(error) || error is InvalidDataException or InvalidOperationException)
        {
            Disconnect();
        }
    }

    private F103DetectedDevice Launch(F103DetectedDevice device, AppRecord record, CancellationToken token)
    {
        bool viaCan = device.Board == Pillar;
        var ack = Request(viaCan, Run, [], 9, token);
        Require(U32(ack, 1) == record.Size && U32(ack, 5) == record.Crc, "RUN_APP 返回的镜像信息与 APP_STATUS 不符。");
        var app = viaCan ? AfterPillarReset(device.Uid, true, token) : Reconnect(device.Uid, true, token);
        Require(record.Version == null || app.AppVersion == record.Version,
            $"APP 运行版本不匹配，预期 {record.Version}，实际 {app.AppVersion}。");
        return app with { BootInfo = device.BootInfo };
    }

    private readonly record struct AppRecord(byte State, uint Size, uint Crc, Version? Version);

    private AppRecord ReadRecord(bool viaCan, CancellationToken token)
    {
        var s = Request(viaCan, Status, [], 13, token);
        uint size = U32(s, 1), crc = U32(s, 5);
        Require(s[0] is 0 or 7 or (>= 14 and <= 20) &&
                (s[9] == 1 && s[0] == 0 || s[9] == 0 && s[10..].All(v => v == 0)) &&
                (s[0] != 0 || size is >= 10 and <= Capacity) &&
                (s[0] is not (7 or 14 or 15 or 20) || size == 0 && crc == 0), "APP_STATUS 字段无效。");
        return new(s[0], size, crc, s[9] == 1 ? new Version(s[10], s[11], s[12]) : null);
    }

    private static bool ResolveTarget(F103DetectedDevice target) => (target.Board, target.NodeId) switch
    {
        (Gateway, Ic2000Image.GatewayNode) => false,
        (Pillar, Ic2000Image.PillarNode) => true,
        _ => throw new InvalidDataException("IC2000 目标底板或节点不匹配。")
    };

    private F103DetectedDevice RequireGateway(bool viaCan)
    {
        if (!held || connection == null || gateway is not { InBootloader: true, BootInfo: not null })
            throw new InvalidOperationException("请先锁定中位机 Bootloader。");
        if (viaCan && gateway.BootInfo.BootloaderVersion < new Version(0, 9, 7))
            throw new InvalidOperationException("柱箱 CAN 透传需要中位机 Bootloader 0.9.7 或更高版本。");
        return gateway;
    }

    private F103DetectedDevice Identify(bool viaCan, bool app, string? uid, CancellationToken token)
    {
        var id = Request(viaCan, app ? AppIdentify : BootIdentify, [], 28, token);
        var board = viaCan ? Pillar : Gateway;
        var chip = viaCan ? OtaChip.STM32F407 : OtaChip.STM32F429;
        var role = viaCan ? ModuleRole.F407Controller : ModuleRole.F429Gateway;
        ushort node = viaCan ? Ic2000Image.PillarNode : Ic2000Image.GatewayNode;
        Require(U16(id, 0) == (ushort)chip && id[2] == (app ? 2 : 1) && U16(id, 6) == 1024 &&
                U16(id, 8) == (ushort)InstrumentType.F429Network && U16(id, 10) == (ushort)role &&
                U16(id, 12) == node && U16(id, 26) == (ushort)board,
            $"{board.GetDisplayName()} 的芯片、模式、容量、仪器、角色、节点或底板不匹配。");
        string actual = Convert.ToHexString(id.AsSpan(14, 12));
        Require(actual is not ("000000000000000000000000" or "FFFFFFFFFFFFFFFFFFFFFFFF"), "设备 UID 无效。");
        if (uid != null)
            CheckUid(actual, uid);
        Require(!viaCan || actual != gateway?.Uid, "柱箱 UID 与中位机相同，请检查 CAN 路由。");
        var version = new Version(id[3], id[4], id[5]);
        return new F103DetectedDevice(board, node, actual, !app,
            app ? null : new F103BootInfo(version, 1024) { Chip = chip }, app ? version : null)
            { UsesAddressedFrames = viaCan };
    }

    private static void CheckUid(string actual, string expected) =>
        Require(string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase), $"设备 UID 不匹配，当前设备 {actual}。");

    private static byte[] Address(F103DetectedDevice device)
    {
        byte[] address = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(address, (ushort)device.Board);
        BinaryPrimitives.WriteUInt16LittleEndian(address.AsSpan(2), device.NodeId);
        Convert.FromHexString(device.Uid).CopyTo(address, 4);
        return address;
    }

    // 透传过程中不能替换 TCP 连接。仅在中位机明确返回“下游无应答”时重试只读识别。
    private F103DetectedDevice AfterPillarReset(string uid, bool app, CancellationToken token)
    {
        pillar = null;
        for (int attempt = 0; ; ++attempt)
        {
            Pause(token);
            try { return pillar = Identify(true, app, uid, token); }
            catch (NoCanReply) when (attempt < 3) { }
        }
    }

    private F103DetectedDevice Reconnect(string uid, bool app, CancellationToken token)
    {
        Disconnect();
        var elapsed = Stopwatch.StartNew();
        int limitMs = app ? 20000 : 10000;
        while (true)
        {
            Pause(token);
            try { return gateway = ConnectAndIdentify(app, uid, token); }
            catch (Exception ex) when (IsLinkError(ex))
            {
                if (elapsed.ElapsedMilliseconds >= limitMs)
                    throw new TimeoutException($"中位机复位后未确认同一设备的 {(app ? "APP" : "Bootloader")}，请重新识别。", ex);
            }
        }
    }

    private static void Pause(CancellationToken token)
    {
        if (token.WaitHandle.WaitOne(250))
            token.ThrowIfCancellationRequested();
    }

    private F103DetectedDevice ConnectAndIdentify(bool app, string? uid, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        token.ThrowIfCancellationRequested();
        try
        {
            if (connection == null)
            {
                connection = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(1500);
                connection.ConnectAsync(host, port, deadline.Token).AsTask().GetAwaiter().GetResult();
            }
            return Identify(false, app, uid, token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Disconnect();
            throw new TimeoutException($"连接中位机 {host}:{port} 超时。");
        }
        catch
        {
            Disconnect();
            throw;
        }
    }

    private sealed class NoCanReply() : IOException("中位机未收到柱箱应答，请检查 CAN 接线、节点和固件。");
    private static bool IsLinkError(Exception error) => error is IOException or SocketException or TimeoutException;

    private byte[] Request(bool viaCan, byte command, byte[] payload, int replySize, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stream = connection?.GetStream() ?? throw new InvalidOperationException("中位机连接已断开，请重新识别。");
        byte seq = unchecked(++sequence);
        byte[] request = BootInfoFrame.CreateRequest(command, seq, payload);
        if (viaCan)
            request = BootInfoFrame.CreateAddressedRequest(request, Pillar, Ic2000Image.PillarNode);
        // 网关内部对 BEGIN/END 等待 15 秒。超时后放弃该连接，禁止重复发送有副作用的命令。
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(command is Begin or End ? 20000 : !viaCan && command is BootIdentify or AppIdentify ? 1000 : 5000);
        try
        {
            stream.WriteAsync(request, deadline.Token).AsTask().GetAwaiter().GetResult();
            var frame = new byte[viaCan ? BootInfoFrame.AddressedReplyLimit : replySize + 9];
            stream.ReadExactlyAsync(frame.AsMemory(0, 7), deadline.Token).AsTask().GetAwaiter().GetResult();
            int size = viaCan ? BootInfoFrame.ReadAddressedReplySize(frame) : U16(frame, 5) + 9;
            Require(viaCan || size == frame.Length, $"命令 0x{command:X2} 应答长度无效。");
            stream.ReadExactlyAsync(frame.AsMemory(7, size - 7), deadline.Token).AsTask().GetAwaiter().GetResult();
            if (viaCan)
            {
                frame = BootInfoFrame.ParseAddressedReply(frame.AsSpan(0, size), seq, replySize + 9, Pillar, Ic2000Image.PillarNode);
                if (frame.Length == 0)
                    throw new NoCanReply();
            }
            var reply = BootInfoFrame.ValidateReply(frame, seq, command, replySize);
            if (command is not (BootIdentify or AppIdentify or Status) && reply[0] != 0)
                throw new InvalidDataException($"{(viaCan ? "柱箱" : "中位机")}拒绝命令 0x{command:X2}，状态 {reply[0]}。");
            return reply.ToArray();
        }
        catch (NoCanReply) { throw; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Disconnect();
            throw new TimeoutException($"{host}:{port} 命令 0x{command:X2} 应答超时，请重新识别设备。");
        }
        catch
        {
            Disconnect();
            throw;
        }
    }

    private static void Require(bool valid, string error)
    {
        if (!valid)
            throw new InvalidDataException(error);
    }

    private static ushort U16(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset));
    private static uint U32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));

    private static byte[] Le(uint value)
    {
        var buffer = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
        return buffer;
    }

    private void Disconnect()
    {
        connection?.Dispose();
        connection = null;
        gateway = pillar = null;
        held = false;
    }

    public void Dispose()
    {
        Disconnect();
        disposed = true;
    }
}
