#:property PublishAot=false
#:property NuGetAudit=false
// .NET 10+ single-file test client. No packages, no automatic write or RUN_APP.
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

static class F429Tcp
{
    const uint AppBase = 0x08040000;
    const int Capacity = 0xC0000, Block = 512;
    const string Usage = """
        dotnet run --file f429_tcp.cs -- [--host 192.168.110.200] [--port 5000] [--timeout 60]
            [probe | check APP.bin | write APP.bin --uid HEX24 [--version X.Y.Z] | run --uid HEX24 | self-test]
        probe / check 不写 Flash。write 擦除并写入 APP，只有 run 发送启动命令。
        """;

    static int Main(string[] args)
    {
        try
        {
            if (args is ["--help"] or ["-h"]) { Console.WriteLine(Usage); return 0; }
            if (args is ["self-test"]) { SelfTest(); return 0; }
            var options = Parse(args);
            byte[]? image = null;
            if (options.FileName != null)
            {
                using var file = File.OpenRead(options.FileName);
                Require(file.Length is >= 10 and <= Capacity, "BIN 长度超出 APP 范围");
                image = new byte[file.Length];
                file.ReadExactly(image);
                ValidateImage(image);
                Console.WriteLine($"BIN {image.Length} 字节  CRC32 {Crc32(image):X8}");
            }

            using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            var timeout = TimeSpan.FromSeconds(options.Timeout);
            Console.WriteLine($"{options.Host}:{options.Port}  {options.Command}");
            client.ConnectAsync(options.Host, options.Port).WaitAsync(timeout).GetAwaiter().GetResult();
            using var stream = client.GetStream();
            stream.ReadTimeout = stream.WriteTimeout = (int)timeout.TotalMilliseconds;
            new Session(stream).Execute(options, image);
            return 0;
        }
        catch (Exception e) when (e is IOException or SocketException or InvalidDataException or
                                    TimeoutException or ArgumentException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"错误：{e.Message}");
            return 1;
        }
    }

    record Options(string Command, IPAddress Host, int Port, int Timeout,
                   string? FileName, string? Uid, byte[] Version);

    static Options Parse(string[] args)
    {
        string host = "192.168.110.200", port = "5000", timeout = "60";
        string? uid = null, version = null;
        var positional = new List<string>();
        var seen = new HashSet<string>();
        for (int i = 0; i < args.Length; ++i)
        {
            string key = args[i];
            if (!key.StartsWith('-')) { positional.Add(key); continue; }
            Require(seen.Add(key) && ++i < args.Length, Usage);
            switch (key)
            {
                case "--host": host = args[i]; break;
                case "--port": port = args[i]; break;
                case "--timeout": timeout = args[i]; break;
                case "--uid": uid = args[i].ToUpperInvariant(); break;
                case "--version": version = args[i]; break;
                default: throw new ArgumentException(Usage);
            }
        }
        string command = positional.FirstOrDefault() ?? "probe";
        bool hasFile = command is "check" or "write";
        Require(command switch
        {
            "probe" => positional.Count <= 1,
            "run" => positional.Count == 1,
            "write" or "check" => positional.Count == 2,
            _ => false
        }, Usage);
        Require(IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork,
                "请使用 IPv4 地址");
        Require(int.TryParse(port, out int p) && p is >= 1 and <= 65535, "端口范围 1–65535");
        Require(int.TryParse(timeout, out int t) && t is >= 1 and <= 3600, "超时范围 1–3600 秒");
        if (uid != null || command is "write" or "run")
            Require(uid is {Length: 24} && uid.All(Uri.IsHexDigit), "请通过 --uid 指定 probe 返回的 24 位 UID");
        byte[] bytes = [];
        if (version != null)
        {
            string[] parts = version.Split('.');
            Require(command == "write" && parts.Length == 3, Usage);
            bytes = new byte[3];
            for (int i = 0; i < 3; i++)
                Require(byte.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out bytes[i]),
                        "APP 版本格式为 X.Y.Z，每项 0–255");
        }
        return new(command, ip!, p, t, hasFile ? positional[1] : null, uid, bytes);
    }

    static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    static ushort U16(byte[] b, int pos) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(pos));
    static uint U32(byte[] b, int pos) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(pos));
    static byte[] LE(uint n)
    {
        byte[] b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, n);
        return b;
    }

    static void ValidateImage(byte[] image)
    {
        Require(image.Length is >= 10 and <= Capacity, "BIN 长度超出 APP 范围");
        uint msp = U32(image, 0), reset = U32(image, 4), entry = reset & ~1u;
        Require(msp is > 0x20000000 and <= 0x20030000 && (msp & 7) == 0, $"无效 MSP 0x{msp:X8}");
        Require((reset & 1) == 1 && entry >= AppBase + 8 && entry <= AppBase + image.Length - 2,
                $"无效复位向量 0x{reset:X8}，必须为链接到 0x{AppBase:X8} 的 APP");
    }

    static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (byte b in data)
        {
            crc ^= (ushort)(b << 8);
            for (int i = 0; i < 8; i++)
                crc = (ushort)((crc << 1) ^ ((crc & 0x8000) == 0 ? 0 : 0x1021));
        }
        return crc;
    }

    static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xEDB88320u);
        }
        return ~crc;
    }

    static byte[] Frame(byte cmd, byte seq, byte[] data)
    {
        byte[] frame = [0xA5, 0x5A, 1, cmd, seq, (byte)data.Length, (byte)(data.Length >> 8), .. data, 0, 0];
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(frame.Length - 2),
                                                 Crc16(frame.AsSpan(2, frame.Length - 4)));
        return frame;
    }

    static string Describe(byte code) => code switch
    {
        0 => "有效", 1 => "底板错误", 2 => "节点错误", 3 => "UID 错误", 4 => "镜像长度错误",
        5 => "容量不符", 6 => "会话不匹配", 7 => "会话忙", 8 => "数据块错误", 9 => "Flash 操作失败",
        10 => "回读 CRC32 不符", 11 => "数据不完整", 12 => "向量错误", 13 => "分区错误",
        14 => "无有效记录", 15 => "记录损坏", 16 => "镜像越界", 17 => "镜像 CRC32 不符",
        18 => "向量无效", 19 => "Flash 错误", 20 => "空板", _ => "未知状态"
    };

    sealed class Session(Stream stream)
    {
        byte sequence;

        byte[] Request(byte cmd, byte[] data, int expectedSize)
        {
            byte seq = unchecked(++sequence);
            byte[] request = Frame(cmd, seq, data);
            stream.Write(request, 0, request.Length);
            // TCP has no message boundaries. Only read a bounded, command-specific reply.
            byte[] reply = new byte[9 + expectedSize];
            stream.ReadExactly(reply.AsSpan(0, 7));
            Require(reply[0] == 0xA5 && reply[1] == 0x5A && reply[2] == 1 &&
                    reply[3] == (cmd | 0x80) && reply[4] == seq && U16(reply, 5) == expectedSize,
                    $"命令 0x{cmd:X2} 的响应帧头、命令、序号或长度错误");
            stream.ReadExactly(reply.AsSpan(7));
            Require(U16(reply, reply.Length - 2) == Crc16(reply.AsSpan(2, 5 + expectedSize)),
                    $"命令 0x{cmd:X2} 的响应 CRC16 错误");
            byte[] result = reply[7..^2];
            if (cmd is not (0x03 or 0x19))
                Require(result[0] == 0, $"命令 0x{cmd:X2} 被拒绝，状态 {result[0]} {Describe(result[0])}");
            return result;
        }

        byte[] Identify(string? expectedUid)
        {
            byte[] id = Request(0x03, [], 28);
            Require(U16(id, 0) == 0x0429 && id[2] == 1 && U16(id, 6) == 1024 &&
                    U16(id, 8) == 1 && U16(id, 10) == 1 && U16(id, 12) == 429 && U16(id, 26) == 1,
                    "目标芯片、模式、容量、仪器、角色、节点或底板不匹配");
            byte[] uid = id[14..26];
            string hex = Convert.ToHexString(uid);
            Require(!uid.All(v => v == 0) && !uid.All(v => v == 255), "设备 UID 无效");
            Require(expectedUid == null || hex == expectedUid, $"UID 不匹配，当前设备 {hex}");
            Console.WriteLine($"IC2000-中位机  STM32F429  底板 1  节点 429  Flash 1024 KiB  Boot {id[3]}.{id[4]}.{id[5]}  UID {hex}");
            return [.. id[26..28], .. id[12..14], .. uid];
        }

        byte[] Status()
        {
            byte[] s = Request(0x19, [], 13);
            uint size = U32(s, 1), crc = U32(s, 5);
            Require(s[0] is 0 or 7 or (>= 14 and <= 20) &&
                    (s[9] == 1 && s[0] == 0 || s[9] == 0 && s[10..].All(v => v == 0)) &&
                    (s[0] != 0 || size is >= 10 and <= Capacity) &&
                    (s[0] is not (7 or 14 or 15 or 20) || size == 0 && crc == 0),
                    "APP_STATUS 字段无效");
            string version = s[9] == 1 ? $"{s[10]}.{s[11]}.{s[12]}" : "未知";
            Console.WriteLine($"APP_STATUS {s[0]} {Describe(s[0])}  {size} 字节  CRC32 {crc:X8}  记录版本 {version}");
            return s;
        }

        public void Execute(Options options, byte[]? image)
        {
            byte[] identity = Identify(options.Uid);
            byte[] status = Status();
            switch (options.Command)
            {
                case "probe": return;
                case "run":
                    Require(status[0] == 0, "当前 APP 未通过检查，取消启动");
                    byte[] ack = Request(0x15, [], 9);
                    Require(ack.AsSpan().SequenceEqual(status.AsSpan(0, 9)), "RUN_APP 返回镜像信息与查询结果不符");
                    Console.WriteLine("RUN_APP 已应答，请在设备上确认 APP 运行状态。");
                    return;
                case "check":
                case "write":
                    Require(status[0] is not (7 or 19), "设备繁忙或 Flash 异常");
                    ArgumentNullException.ThrowIfNull(image);
                    byte[] info = [.. identity, .. LE((uint)image.Length), .. LE(Crc32(image))];
                    byte[] check = Request(0x10, info, 13);
                    Require(U32(check, 1) == Capacity && check.AsSpan(5).SequenceEqual(info.AsSpan(16)),
                            "CHECK_IMAGE 返回容量、长度或 CRC32 不符");
                    Console.WriteLine("CHECK_IMAGE 预检通过。");
                    if (options.Command == "write") WriteImage(info, image, options.Version);
                    return;
                default: throw new ArgumentException(Usage);
            }
        }

        void WriteImage(byte[] info, byte[] image, byte[] version)
        {
            uint token = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
            void Transfer(byte cmd, byte[] payload, int next)
            {
                byte[] ack = Request(cmd, [.. LE(token), .. payload], 9);
                Require(U32(ack, 1) == token && U32(ack, 5) == next,
                        $"命令 0x{cmd:X2} 会话号或下一偏移不符，期望偏移 {next}");
            }

            Console.WriteLine("BEGIN 擦除 APP，请保持连接。");
            Transfer(0x11, [.. info, .. image[..8], .. LE(AppBase), .. version], 0);
            for (int pos = 0; pos < image.Length; pos += Block)
            {
                int next = Math.Min(pos + Block, image.Length);
                Transfer(0x12, [.. LE((uint)pos), .. image[pos..next]], next);
                if (next % 16384 == 0 || next == image.Length)
                    Console.WriteLine($"已写入 {next} / {image.Length} 字节");
            }
            Transfer(0x13, [], image.Length);
            byte[] final = Status();
            Require(final[0] == 0 && final.AsSpan(1, 8).SequenceEqual(info.AsSpan(16)) &&
                    (version.Length == 0 ? final[9] == 0 :
                     final[9] == 1 && final.AsSpan(10).SequenceEqual(version)),
                    "END 后 APP_STATUS 与 BIN 或指定版本不一致");
            Console.WriteLine("Flash 回读与提交校验通过。未发送 RUN_APP，断开后 Boot 将按自身配置自动启动有效 APP。");
        }
    }

    // Entirely in memory. Deliver a single byte per read to exercise split TCP frames.
    sealed class Mock(Func<byte, byte[], byte[]> reply) : MemoryStream
    {
        byte[] pending = [];
        int index;
        byte seq;
        public override void Write(byte[] buffer, int offset, int count)
        {
            byte[] b = buffer[offset..(offset + count)];
            Require(index == pending.Length && b[4] == unchecked(++seq) && U16(b, 5) == count - 9 &&
                    Frame(b[3], seq, b[7..^2]).SequenceEqual(b), "模拟请求帧异常");
            pending = reply(seq, b);
            index = 0;
        }
        public override int Read(Span<byte> destination)
        {
            if (index == pending.Length || destination.IsEmpty) return 0;
            destination[0] = pending[index++];
            return 1;
        }
    }

    static void SelfTest()
    {
        static void Reject(Action action, string reason)
        {
            try { action(); }
            catch (InvalidDataException e) when (e.Message.Contains(reason)) { return; }
            throw new InvalidOperationException($"没有拦截 {reason}");
        }
        Require(Crc16("123456789"u8) == 0x29B1 && Crc32("123456789"u8) == 0xCBF43926 &&
                Convert.ToHexString(Frame(0x19, 1, [])) == "A55A0119010000BD64", "CRC 或帧格式错误");
        const string uid = "0102030405060708090A0B0C";
        byte[] id = Convert.FromHexString($"290401000901000401000100AD01{uid}0100");
        // More than 256 blocks, ending with one byte. Exercise sequence wrap and a short tail.
        byte[] image = [.. LE(0x20030000), .. LE(AppBase + 9), .. new byte[256 * Block - 7]];
        ValidateImage(image);
        Reject(() => ValidateImage([.. LE(0x10010000), .. image[4..]]), "MSP");
        Reject(() => ValidateImage([.. image[..4], .. LE(AppBase + 8), 0, 0]), "复位向量");
        Reject(() => Parse(["write", "a.bin"]), "UID");
        Reject(() => Parse(["run"]), "UID");
        Require(Parse([]).Command == "probe", "默认模式错误");
        byte[] empty = [20, .. new byte[12]];
        byte[] meta = [.. LE((uint)image.Length), .. LE(Crc32(image))];
        byte[] committed = [0, .. meta, 1, 1, 2, 3];
        byte[] current = empty;
        byte[] Response(byte seq, byte[] b)
        {
            byte[] data = b[7..^2];
            if (b[3] == 0x13)
                current = committed;
            byte[] ack = b[3] switch
            {
                0x03 => id,
                0x19 => current,
                0x10 when data.Length == 24 && data.AsSpan(16).SequenceEqual(meta)
                    => [0, .. LE(Capacity), .. meta],
                0x11 when data.Length == 43 && U32(data, 36) == AppBase &&
                          data.AsSpan(40).SequenceEqual(committed.AsSpan(10)) => [0, .. data[..4], .. LE(0)],
                0x12 when data.Length is 520 or 9 &&
                          data.AsSpan(8).SequenceEqual(image.AsSpan((int)U32(data, 4), data.Length - 8))
                    => [0, .. data[..4], .. LE(U32(data, 4) + (uint)data.Length - 8)],
                0x13 => [0, .. data, .. LE((uint)image.Length)],
                0x15 => committed[..9],
                _ => throw new InvalidOperationException("模拟请求参数错误")
            };
            return Frame((byte)(b[3] | 0x80), seq, ack);
        }
        var write = Parse(["write", "a.bin", "--uid", uid, "--version", "1.2.3"]);
        var run = Parse(["run", "--uid", uid]);
        Console.WriteLine("以下为内存模拟，不访问设备。");
        Reject(() => new Session(new Mock(Response)).Execute(run, null), "取消启动");
        new Session(new Mock(Response)).Execute(write, image);
        new Session(new Mock(Response)).Execute(run, null);
        Reject(() => new Session(new Mock(Response)).Execute(run with {Uid = new string('F', 24)}, null),
               "UID 不匹配");
        Reject(() => new Session(new Mock((seq, b) => Frame(0x83, 0, id))).Execute(write, image), "序号");
        Reject(() => new Session(new Mock((seq, b) => {
            byte[] frame = Response(seq, b);
            frame[^1] ^= 1;
            return frame;
        })).Execute(write, image), "CRC16");
        Reject(() => new Session(new Mock((seq, b) => b[3] == 0x12
            ? Frame(0x92, seq, new byte[9]) : Response(seq, b))).Execute(write, image), "会话号");
        Console.WriteLine("self-test 通过（模拟数据，未连接设备）。");
    }
}
