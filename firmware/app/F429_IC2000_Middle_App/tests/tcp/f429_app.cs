#:property PublishAot=false
#:property NuGetAudit=false
// .NET 10+ single-file client. No Flash operations. Run self-test offline.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

static class F429App
{
    const byte App = 0x16, Enter = 0x17, Boot = 0x03;
    static readonly IPEndPoint Board = new(IPAddress.Parse("192.168.110.200"), 5000);
    const string Usage = """
        dotnet run --file f429_app.cs -- probe [--uid HEX24]
        dotnet run --file f429_app.cs -- enter-boot --uid HEX24
        dotnet run --file f429_app.cs -- self-test
        仅 enter-boot 会让设备复位。HEX24 为 probe 输出的 24 位十六进制 UID。
        """;

    static async Task<int> Main(string[] args)
    {
        try
        {
            if (args is ["self-test"]) { await SelfTest(); return 0; }
            if (args is ["--help"] or ["-h"]) { Console.WriteLine(Usage); return 0; }
            var (enter, uid) = Parse(args);
            Console.WriteLine($"等待 IC2000 中位机 APP 应答  {Board}");
            await Execute(enter, uid, Connect, Console.WriteLine);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException
                                   or ArgumentException or TimeoutException or OperationCanceledException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    static (bool Enter, string? Uid) Parse(string[] args)
    {
        if (args is [] or ["probe"]) return (false, null);
        Require(args is ["probe" or "enter-boot", "--uid", _], Usage);
        Require(args[2].Length == 24 && args[2].All(Uri.IsHexDigit),
                "请使用 probe 返回的 24 位十六进制 UID。");
        return (args[0] == "enter-boot", args[2].ToUpperInvariant());
    }

    static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    static async Task<Stream> Connect(CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.NoDelay = true;
            await socket.ConnectAsync(Board, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    static ushort Read16(byte[] b, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(offset));

    static ushort Crc16(ReadOnlySpan<byte> input)
    {
        ushort crc = 0xFFFF;
        foreach (byte b in input)
        {
            crc ^= (ushort)(b << 8);
            for (int bit = 0; bit < 8; ++bit)
                crc = (ushort)((crc << 1) ^ ((crc & 0x8000) == 0 ? 0 : 0x1021));
        }
        return crc;
    }

    static byte[] Frame(byte cmd, byte seq, byte[] payload)
    {
        byte[] frame = [0xA5, 0x5A, 1, cmd, seq, (byte)payload.Length, 0, .. payload, 0, 0];
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(frame.Length - 2),
                                                 Crc16(frame.AsSpan(2, frame.Length - 4)));
        return frame;
    }

    static async Task<byte[]> Exchange(Stream stream, byte cmd, byte seq, byte[] payload, CancellationToken ct)
    {
        await stream.WriteAsync(Frame(cmd, seq, payload), ct);
        int length = cmd == Enter ? 1 : 28;
        byte[] reply = new byte[length + 9];
        await stream.ReadExactlyAsync(reply.AsMemory(0, 7), ct);
        Require(reply[0] == 0xA5 && reply[1] == 0x5A && reply[2] == 1 &&
                reply[3] == (cmd | 0x80) && reply[4] == seq && Read16(reply, 5) == length,
                $"0x{cmd:X2} 应答帧头、命令、序号或长度错误。");
        await stream.ReadExactlyAsync(reply.AsMemory(7), ct);
        Require(Read16(reply, 7 + length) == Crc16(reply.AsSpan(2, 5 + length)),
                $"0x{cmd:X2} 应答 CRC16 错误。");
        return reply[7..^2];
    }

    static async Task<(Stream Connection, byte[] Identity)> Identify(
        byte cmd, string? expected, Func<CancellationToken, Task<Stream>> connect)
    {
        // APP may still be starting. Boot ignores 0x16, so this read won't hold it.
        string mode = cmd == App ? "APP" : "Boot";
        int limitMs = cmd == App ? 20000 : 10000;
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < limitMs)
        {
            using var timeout = new CancellationTokenSource(
                Math.Clamp(limitMs - (int)watch.ElapsedMilliseconds, 1, 1100));
            Stream? s = null;
            try
            {
                s = await connect(timeout.Token);
                byte[] id = await Exchange(s, cmd, 1, [], timeout.Token);
                Require(Read16(id, 0) == 0x0429 && id[2] == (cmd == App ? 2 : 1) &&
                        Read16(id, 6) == 1024 && Read16(id, 8) == 1 && Read16(id, 10) == 1 &&
                        Read16(id, 12) == 429 && Read16(id, 26) == 1,
                        $"{mode} 身份与 IC2000 中位机不符，已停止。");
                var uid = id[14..26];
                var hex = Convert.ToHexString(uid);
                Require(!uid.All(b => b == 0) && !uid.All(b => b == 255), $"{mode} UID 无效。");
                Require(expected == null || expected == hex, $"{mode} UID 不符，实际为 {hex}。");
                return (s, id);
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or IOException)
            {
                s?.Dispose();
                await Task.Delay(200);
            }
            catch { s?.Dispose(); throw; }
        }
        throw new TimeoutException(cmd == App
            ? "20 秒内无 APP 应答。检查网卡 192.168.110.80/24、网线、APP 是否已提交并启动。"
            : "APP 已接受复位，10 秒内未确认同一设备进入 Boot。请用 Boot 工具 probe 复核。");
    }

    static string Describe(byte[] id) =>
        $"IC2000-中位机  STM32F429  底板 1  节点 429  Flash 1024 KiB  " +
        $"{(id[2] == 2 ? "APP" : "Boot")} {id[3]}.{id[4]}.{id[5]}  UID {Convert.ToHexString(id[14..26])}";

    static async Task Execute(bool enter, string? expected, Func<CancellationToken, Task<Stream>> connect,
                              Action<string> log)
    {
        Require(!enter || expected != null, "请指定 UID。");
        var (app, id) = await Identify(App, expected, connect);
        using (app)
        {
            log(Describe(id));
            if (!enter) return;
            // Never replay a reset command when its acknowledgement is missing.
            using var timeout = new CancellationTokenSource(2500);
            try
            {
                byte[] reply = await Exchange(app, Enter, 2, [.. id[26..28], .. id[12..14], .. id[14..26]], timeout.Token);
                Require(reply[0] == 0, reply[0] switch {
                    1 => "APP 拒绝复位，目标身份不匹配。",
                    2 => "APP 正忙，暂不允许升级。",
                    _ => $"APP 拒绝复位，状态码 {reply[0]}。"
                });
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or SocketException)
            {
                throw new IOException("未收到完整复位应答。请用 Boot 工具 probe 复核，未重发复位命令。", e);
            }
        }
        log("APP 已接受复位，正在重新连接并核对 Boot 身份。");
        var (boot, info) = await Identify(Boot, expected, connect);
        using (boot) log(Describe(info));
        log("同一设备已进入 Boot。断开后约 10 秒将自动启动有效 APP。");
    }

    sealed class Mock(Func<byte[], byte[]> answer) : MemoryStream
    {
        byte[] reply = [];
        int pos;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> request, CancellationToken ct = default)
        {
            reply = answer(request.ToArray());
            pos = 0;
            return ValueTask.CompletedTask;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (pos == reply.Length || buffer.Length == 0) return ValueTask.FromResult(0);
            buffer.Span[0] = reply[pos++]; // split every reply into single bytes
            return ValueTask.FromResult(1);
        }
    }

    static async Task SelfTest()
    {
        Require(Crc16("123456789"u8) == 0x29B1 &&
                Convert.ToHexString(Frame(App, 1, [])) == "A55A011601000053B0", "CRC16");
        const string hex = "000102030405060708090A0B";
        byte[] uid = Convert.FromHexString(hex);
        byte[] id = [0x29, 4, 2, 1, 0, 0, 0, 4, 1, 0, 1, 0, 0xAD, 1, .. uid, 1, 0];
        byte[] bootId = [.. id];
        bootId[2] = 1; bootId[3] = 0; bootId[4] = 9; bootId[5] = 6;
        int resets = 0, connects = 0;
        byte status = 0;
        bool badCrc = false, loseAck = false;
        Task<Stream> Open(CancellationToken ct)
        {
            ++connects;
            return Task.FromResult<Stream>(new Mock(b => {
                if (b.SequenceEqual(Frame(App, 1, [])))
                {
                    var reply = Frame(0x96, 1, id);
                    if (badCrc) reply[^1] ^= 1;
                    return reply;
                }
                if (b.SequenceEqual(Frame(Boot, 1, []))) return Frame(0x83, 1, bootId);
                if (!b.SequenceEqual(Frame(Enter, 2, [1, 0, 0xAD, 1, .. uid])))
                    throw new Exception("意外命令或目标");
                ++resets;
                return loseAck ? [] : Frame(0x97, 2, [status]);
            }));
        }

        async Task Reject(string[] args)
        {
            try {
                var (enter, expected) = Parse(args);
                await Execute(enter, expected, Open, _ => {});
            }
            catch (InvalidDataException) { return; }
            throw new Exception("应拒绝此请求");
        }
        await Execute(false, null, Open, _ => {});
        Require(resets == 0 && connects == 1, "probe 发生副作用");
        await Reject(["enter-boot"]);
        await Reject(["enter-boot", "--uid", "123"]);
        await Reject(["enter-boot", "--uid", "100102030405060708090A0B"]);
        string[] request = ["enter-boot", "--uid", hex.ToLowerInvariant()];
        id[26] = 2; await Reject(request); id[26] = 1;
        badCrc = true; await Reject(request); badCrc = false;
        Require(resets == 0, "错误目标不应复位");
        status = 2; await Reject(request); status = 0;
        bootId[14] ^= 1; await Reject(request); bootId[14] ^= 1;
        loseAck = true;
        try { await Execute(true, hex, Open, _ => {}); throw new Exception("应拒绝缺失应答"); }
        catch (IOException) { }
        Require(resets == 3, "应答丢失时不能重发");
        loseAck = false;
        connects = 0;
        await Execute(true, hex, Open, _ => {});
        Require(resets == 4 && connects == 2, "应重连 Boot 并仅复位一次");
        Console.WriteLine("self-test 通过。使用内存模拟 APP 与 Boot，未连接设备。");
    }
}
