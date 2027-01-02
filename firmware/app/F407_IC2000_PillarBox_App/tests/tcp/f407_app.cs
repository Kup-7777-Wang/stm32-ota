#:property PublishAot=false
#:property NuGetAudit=false
// .NET 10+ single-file F407 OTA test client. Only the gateway identity is read directly.
using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

static class F407App
{
    const uint AppBase = 0x08040000;
    const int Capacity = 0xC0000, Block = 512;
    const byte PillarBoard = 5, DefaultPillarNode = 205, GatewayCanAddress = 0xF1;
    const string Host = "192.168.110.200";
    const int Port = 5000;
    const string Usage = """
        dotnet run --file f407_app.cs -- [--node 205] 命令
            probe [--uid HEX24]                       识别柱箱 APP 或 Boot
            enter --uid HEX24                         切回柱箱 Boot 并确认
            upgrade APP.bin --uid HEX24 --version X.Y.Z  切换、预检、写入、启动并核对版本
            check APP.bin --uid HEX24                 仅预检，要求柱箱处于 Boot
            write APP.bin --uid HEX24 [--version X.Y.Z]  仅预检并写入，要求柱箱处于 Boot
            run --uid HEX24 [--version X.Y.Z]         启动并回读 APP 版本
            self-test                                 内存自检，不连接设备
        中位机须处于 Boot 0.9.7+，目标固定为 192.168.110.200:5000。只可使用柱箱专用 BIN。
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

            Console.WriteLine($"{Host}:{Port}  {options.Command}  柱箱节点 {options.Node}");
            using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            client.ConnectAsync(Host, Port).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            using var stream = client.GetStream();
            stream.ReadTimeout = stream.WriteTimeout = 20000; // gateway allows 15 s for BEGIN and END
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

    record Options(string Command, byte Node, string? FileName, string? Uid, byte[] Version);

    static Options Parse(string[] args)
    {
        string? uid = null, version = null;
        byte node = DefaultPillarNode;
        var positional = new List<string>();
        var seen = new HashSet<string>();
        for (int i = 0; i < args.Length; ++i)
        {
            string key = args[i];
            if (!key.StartsWith('-')) { positional.Add(key); continue; }
            Require(seen.Add(key), Usage);
            if (key == "--pillar") continue;  // optional compatibility flag, no gateway-write mode
            Require(++i < args.Length, Usage);
            switch (key)
            {
                case "--uid": uid = args[i].ToUpperInvariant(); break;
                case "--version": version = args[i]; break;
                case "--node":
                    Require(byte.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out node) &&
                            node is >= 1 and <= 254 && node != GatewayCanAddress,
                            "柱箱节点号为 1–254，不能与网关 CAN 地址 241 相同");
                    break;
                default: throw new ArgumentException(Usage);
            }
        }
        string command = positional.FirstOrDefault() ?? "probe";
        Require(command switch
        {
            "probe" => positional.Count <= 1,
            "enter" or "run" => positional.Count == 1,
            "upgrade" or "write" or "check" => positional.Count == 2,
            _ => false
        }, Usage);
        if (uid != null || command != "probe")
            Require(uid is {Length: 24} && uid.All(Uri.IsHexDigit), "请通过 --uid 指定 probe 返回的 24 位柱箱 UID");
        Require(command != "upgrade" || version != null, "upgrade 必须提供实际 APP 版本 --version X.Y.Z");
        byte[] bytes = [];
        if (version != null)
        {
            string[] parts = version.Split('.');
            Require((command is "write" or "upgrade" or "run") && parts.Length == 3, Usage);
            bytes = new byte[3];
            for (int i = 0; i < 3; i++)
                Require(byte.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out bytes[i]),
                        "APP 版本格式为 X.Y.Z，每项 0–255");
        }
        return new(command, node, positional.Count == 2 ? positional[1] : null, uid, bytes);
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
        uint sramEnd = 0x20020000u;
        Require(msp > 0x20000000 && msp <= sramEnd && (msp & 7) == 0, $"无效 MSP 0x{msp:X8}");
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

    static void CheckFrame(byte[] frame, byte command, byte seq, int payloadSize)
    {
        Require(frame.Length == 9 + payloadSize && frame[0] == 0xA5 && frame[1] == 0x5A &&
                frame[2] == 1 && frame[3] == command && frame[4] == seq && U16(frame, 5) == payloadSize,
                $"帧 0x{command:X2} 的帧头、命令、序号或长度错误");
        Require(U16(frame, frame.Length - 2) == Crc16(frame.AsSpan(2, 5 + payloadSize)),
                $"帧 0x{command:X2} 的 CRC16 错误");
    }

    // OTA v1 0x18/0x98 uses the uppercase ASCII hex of the complete inner frame.
    static byte[] WrapPillar(byte node, byte[] inner) =>
        Frame(0x18, inner[4], [PillarBoard, 0, node, 0, .. Encoding.ASCII.GetBytes(Convert.ToHexString(inner))]);

    static byte[] UnwrapPillar(byte node, byte[] reply)
    {
        Require(U16(reply, 7) == PillarBoard && U16(reply, 9) == node,
                "路由应答的底板或节点不匹配");
        byte status = reply[11];
        Require((status == 0) == (U16(reply, 5) > 5), "路由状态与应答长度不符");
        if (status != 0)
        {
            string detail = status switch
            {
                1 => throw new NoReply(),
                2 => "网关拒绝请求，请核对目标节点与网关配置",
                3 => "CAN 链路错误",
                _ => "未知路由错误"
            };
            throw new InvalidDataException($"柱箱路由失败，状态 {status}，{detail}");
        }
        ReadOnlySpan<byte> hex = reply.AsSpan(12, reply.Length - 14);
        foreach (byte b in hex)
            Require(b is (>= 0x30 and <= 0x39) or (>= 0x41 and <= 0x46), "路由应答十六进制编码错误");
        return Convert.FromHexString(hex);
    }

    sealed class NoReply() : IOException("柱箱未应答，请检查柱箱状态、节点与 CAN 接线。");

    sealed class Session(Stream stream)
    {
        byte sequence;

        byte[] Request(byte? node, byte cmd, byte[] data, int expectedSize)
        {
            Require(node != null || cmd == 0x03, "禁止向中位机直接发送柱箱命令");
            byte seq = unchecked(++sequence);
            byte[] request = Frame(cmd, seq, data);
            if (node.HasValue) request = WrapPillar(node.Value, request);
            stream.Write(request, 0, request.Length);
            int expectedWireSize = node.HasValue ? 5 + 2 * (9 + expectedSize) : expectedSize;
            byte[] reply = new byte[9 + expectedWireSize];
            stream.ReadExactly(reply.AsSpan(0, 7));
            int wireSize = U16(reply, 5);
            Require(wireSize == expectedWireSize || node.HasValue && wireSize == 5,
                    $"命令 0x{cmd:X2} 的响应长度错误");
            if (wireSize != expectedWireSize) Array.Resize(ref reply, 9 + wireSize);
            stream.ReadExactly(reply.AsSpan(7));
            if (node.HasValue)
            {
                CheckFrame(reply, 0x98, seq, wireSize);
                reply = UnwrapPillar(node.Value, reply);
            }
            CheckFrame(reply, (byte)(cmd | 0x80), seq, expectedSize);
            byte[] result = reply[7..^2];
            if (cmd == 0x17)
                Require(result[0] == 0, result[0] switch
                {
                    1 => "柱箱 APP 拒绝切换，底板、节点或 UID 不匹配",
                    2 => "柱箱 APP 忙，暂不能切换 Boot",
                    _ => $"柱箱 APP 拒绝切换，状态 {result[0]}"
                });
            else if (cmd is not (0x03 or 0x16 or 0x19))
                Require(result[0] == 0, $"命令 0x{cmd:X2} 被拒绝，状态 {result[0]} {Describe(result[0])}");
            return result;
        }

        record Identity(string Uid, bool App, byte[] Version, byte[] Address);

        Identity Identify(byte? node, string? expectedUid, bool app = false)
        {
            byte[] id = Request(node, app ? (byte)0x16 : (byte)0x03, [], 28);
            int chip = node.HasValue ? 0x0407 : 0x0429;
            int role = node.HasValue ? 2 : 1;
            int number = node.HasValue ? node.Value : 429;
            int board = node.HasValue ? PillarBoard : 1;
            Require(U16(id, 0) == chip && id[2] == (app ? 2 : 1) && U16(id, 6) == 1024 &&
                    U16(id, 8) == 1 && U16(id, 10) == role && U16(id, 12) == number && U16(id, 26) == board,
                    "目标芯片、模式、容量、仪器、角色、节点或底板不匹配");
            var version = new Version(id[3], id[4], id[5]);
            Require(node.HasValue || version >= new Version(0, 9, 7),
                    $"当前中位机 Boot {version}，柱箱透传需要 0.9.7 或更高版本");
            byte[] uid = id[14..26];
            string hex = Convert.ToHexString(uid);
            Require(!uid.All(v => v == 0) && !uid.All(v => v == 255), "设备 UID 无效");
            Require(expectedUid == null || hex == expectedUid, $"UID 不匹配，当前设备 {hex}");
            string name = node.HasValue ? "柱箱" : "中位机";
            Console.WriteLine($"IC2000-{name}  STM32F{chip:X3}  底板 {board}  节点 {number}  {(app ? "APP" : "Boot")} {version}  UID {hex}");
            return new(hex, app, id[3..6], [.. id[26..28], .. id[12..14], .. uid]);
        }

        // Keep the same gateway TCP connection. Only retry read-only identification
        // on a well-formed route timeout. Never replay ENTER, BEGIN, DATA or RUN.
        Identity AfterReset(byte node, string uid, bool app)
        {
            for (int attempt = 0; ; ++attempt)
            {
                if (stream is not Mock) Thread.Sleep(250);
                try { return Identify(node, uid, app); }
                catch (NoReply) when (attempt < 3) { }
                catch (NoReply) { throw new IOException($"柱箱切换后未确认{(app ? " APP" : " Boot")}，请重新 probe"); }
            }
        }

        public void Execute(Options options, byte[]? image)
        {
            byte node = options.Node;
            Identity gateway = Identify(null, null);
            Identity device;
            // Try Boot first to catch its short auto-start window. One missing
            // Boot reply is normal while the pillar is running its APP.
            try { device = Identify(node, options.Uid); }
            catch (NoReply) { device = Identify(node, options.Uid, app: true); }
            Require(gateway.Uid != device.Uid, "柱箱 UID 与中位机相同，请检查路由");

            if (device.App)
            {
                if (options.Command == "probe") return;
                Require(options.Command is "enter" or "upgrade", "柱箱正运行 APP，请先执行 enter 或直接 upgrade");
                Request(node, 0x17, device.Address, 1);
                Console.WriteLine("柱箱 APP 已接受切换，正在等待同一设备进入 Boot。");
                device = AfterReset(node, device.Uid, app: false);
            }
            byte[] status = Status(node);
            if (options.Command is "probe" or "enter") return;
            if (options.Command != "run")
            {
                Require(status[0] is not (7 or 19), "设备繁忙或 Flash 异常");
                ArgumentNullException.ThrowIfNull(image);
                byte[] info = [.. device.Address, .. LE((uint)image.Length), .. LE(Crc32(image))];
                byte[] check = Request(node, 0x10, info, 13);
                Require(U32(check, 1) == Capacity && check.AsSpan(5).SequenceEqual(info.AsSpan(16)),
                        "CHECK_IMAGE 返回容量、长度或 CRC32 不符");
                Console.WriteLine("CHECK_IMAGE 预检通过。");
                if (options.Command == "check") return;
                status = WriteImage(node, info, image, options.Version);
                if (options.Command == "write") return;
            }
            Require(status[0] == 0, "当前 APP 未通过检查，取消启动");
            byte[] expected = options.Version.Length > 0 ? options.Version : (status[9] == 1 ? status[10..] : []);
            Require(status[9] == 0 || status.AsSpan(10).SequenceEqual(expected), "记录版本与指定版本不符，取消启动");
            byte[] ack = Request(node, 0x15, [], 9);
            Require(ack.AsSpan().SequenceEqual(status.AsSpan(0, 9)), "RUN_APP 返回镜像信息与查询结果不符");
            Console.WriteLine("RUN_APP 已应答，正在回读同一柱箱的 APP 版本。");
            Identity actual = AfterReset(node, device.Uid, app: true);
            Require(expected.Length == 0 || actual.Version.SequenceEqual(expected),
                    $"APP 版本不符，预期 {string.Join(".", expected)}，实际 {string.Join(".", actual.Version)}");
            Console.WriteLine(expected.Length == 0 ? "柱箱 APP 已运行，未提供目标版本。" : "柱箱 APP 已运行，UID 与目标版本核对通过。");
        }

        byte[] Status(byte node)
        {
            byte[] s = Request(node, 0x19, [], 13);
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

        byte[] WriteImage(byte node, byte[] info, byte[] image, byte[] version)
        {
            uint token = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
            void Transfer(byte cmd, byte[] payload, int next)
            {
                byte[] ack = Request(node, cmd, [.. LE(token), .. payload], 9);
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
            byte[] final = Status(node);
            Require(final[0] == 0 && final.AsSpan(1, 8).SequenceEqual(info.AsSpan(16)) &&
                    (version.Length == 0 ? final[9] == 0 :
                     final[9] == 1 && final.AsSpan(10).SequenceEqual(version)),
                    "END 后 APP_STATUS 与 BIN 或指定版本不一致");
            Console.WriteLine("柱箱 Flash 回读与提交校验通过。");
            return final;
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
        Console.WriteLine("以下为内存模拟，不访问设备。");
        Require(Crc16("123456789"u8) == 0x29B1 && Crc32("123456789"u8) == 0xCBF43926, "CRC 错误");
        const string uid = "102030405060708090A0B0C0";
        byte[] gateway = Convert.FromHexString("290401000907000401000100AD010102030405060708090A0B0C0100");
        byte[] boot = Convert.FromHexString($"070401000906000401000200CD00{uid}0500");
        byte[] app = Convert.FromHexString($"070402010000000401000200CD00{uid}0500");
        byte[] address = Convert.FromHexString("0500CD00" + uid);
        byte[] image = [.. LE(0x20020000), .. LE(AppBase + 9), .. new byte[256 * Block - 7]];
        ValidateImage(image);
        Reject(() => ValidateImage([.. LE(0x20030000), .. image[4..]]), "MSP");
        Reject(() => ValidateImage([.. image[..4], .. LE(AppBase + 8), 0, 0]), "复位向量");
        Reject(() => Parse(["run"]), "UID");
        Reject(() => Parse(["upgrade", "a.bin", "--uid", uid]), "--version");
        Reject(() => Parse(["probe", "--node", "241"]), "节点号");
        Require(Parse(["--node", "204"]).Node == 204, "节点选项错误");
        var probe = Parse(["probe"]);
        var upgrade = Parse(["upgrade", "a.bin", "--uid", uid, "--version", "1.0.0"]);
        var run = Parse(["run", "--uid", uid]);
        var enter = Parse(["enter", "--uid", uid]);

        byte[] meta = [.. LE((uint)image.Length), .. LE(Crc32(image))];
        byte[] committed = [0, .. meta, 1, 1, 0, 0];
        byte[] current = [20, .. new byte[12]];
        bool running = false, rebooting = false;
        int blocks = 0, enters = 0, launches = 0;
        Mock Gateway(Func<byte[], byte[]>? edit = null, Func<byte[], byte[]>? editOuter = null)
        {
            bool first = true;
            return new Mock((seq, b) =>
            {
                if (first)
                {
                    first = false;
                    Require(b.SequenceEqual(Frame(3, 1, [])), "首帧必须识别网关");
                    return Frame(0x83, seq, gateway);
                }
                Require(b[3] == 0x18 && U16(b, 7) == 5 && U16(b, 9) == 205, "未寻址到柱箱");
                byte[] inner = Convert.FromHexString(b.AsSpan(11, b.Length - 13));
                byte cmd = inner[3];
                CheckFrame(inner, cmd, seq, inner.Length - 9);
                byte[] data = inner[7..^2];
                if (rebooting || (running && cmd == 3) || (!running && cmd == 0x16))
                {
                    rebooting = false;
                    return Frame(0x98, seq, [5, 0, 205, 0, 1]);
                }
                Require(running == (cmd is 0x16 or 0x17), "模拟设备模式错误");
                byte[] ack = cmd switch
                {
                    0x03 => boot,
                    0x16 => app,
                    0x17 when data.SequenceEqual(address) => [0],
                    0x19 => current,
                    0x10 when data.SequenceEqual([.. address, .. meta]) => [0, .. LE(Capacity), .. meta],
                    0x11 when data.Length == 43 && data.AsSpan(4, 16).SequenceEqual(address) &&
                              U32(data, 36) == AppBase && data.AsSpan(40).SequenceEqual(committed.AsSpan(10))
                              => [0, .. data[..4], .. LE(0)],
                    0x12 when data.Length is 520 or 9 &&
                              data.AsSpan(8).SequenceEqual(image.AsSpan((int)U32(data, 4), data.Length - 8))
                              => [0, .. data[..4], .. LE(U32(data, 4) + (uint)data.Length - 8)],
                    0x13 => [0, .. data, .. LE((uint)image.Length)],
                    0x15 => committed[..9],
                    _ => throw new InvalidOperationException("模拟请求参数错误")
                };
                if (cmd == 0x12) ++blocks;
                if (cmd == 0x13) current = committed;
                if (cmd == 0x17) { ++enters; running = false; rebooting = true; }
                if (cmd == 0x15) { ++launches; running = true; rebooting = true; }
                byte[] frame = Frame((byte)(cmd | 0x80), seq, ack);
                if (edit != null) frame = edit(frame);
                byte[] outer = Frame(0x98, seq, [5, 0, 205, 0, 0, .. Encoding.ASCII.GetBytes(Convert.ToHexString(frame))]);
                return editOuter?.Invoke(outer) ?? outer;
            });
        }
        void Execute(Options o) => new Session(Gateway()).Execute(o, o.FileName == null ? null : image);
        Reject(() => Execute(run), "取消启动");
        Execute(probe);
        Execute(upgrade with { Command = "check" });
        Require(blocks == 0 && launches == 0, "预检不应写入");
        Execute(upgrade); // from blank Boot
        Require(running && blocks == 257 && enters == 0 && launches == 1, "空板升级状态错误");
        Execute(probe);
        Reject(() => Execute(upgrade with { Uid = new string('F', 24) }), "UID 不匹配");
        Execute(upgrade); // from running APP
        Require(running && blocks == 514 && enters == 1 && launches == 2, "APP 升级状态错误");
        Execute(enter);
        Execute(upgrade with { Command = "write" });
        Require(!running && blocks == 771 && enters == 2 && launches == 2, "写入后应停留在 Boot");
        Reject(() => Execute(run with { Version = [1, 0, 1] }), "记录版本");
        Reject(() => new Session(Gateway(a => { a[^1] ^= 1; return a; })).Execute(probe, null), "CRC16");
        Reject(() => new Session(Gateway(null, a => { a[^1] ^= 1; return a; })).Execute(probe, null), "CRC16");
        Reject(() => new Session(Gateway(a => Frame(0x83, 3, boot))).Execute(probe, null), "序号");
        Reject(() => new Session(Gateway(a => Frame(0x83, 2, [.. boot[..26], 1, 0]))).Execute(probe, null), "底板");
        Reject(() => new Session(Gateway(null, a => Frame(0x98, 2, [5, 0, 204, 0, 1]))).Execute(probe, null), "节点");
        Reject(() => new Session(Gateway(a => a[3] == 0x90 ? Frame(0x90, a[4], [3, .. a[8..^2]]) : a))
            .Execute(upgrade, image), "UID 错误");
        app[5] = 2;
        Reject(() => Execute(run), "APP 版本不符");
        boot[14] ^= 1;
        Reject(() => Execute(enter), "UID 不匹配");
        gateway[5] = 6;
        Reject(() => Execute(probe), "0.9.7");
        Console.WriteLine("self-test 通过（模拟数据，未连接设备）。");
    }
}
