using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Stm32Ota.Core;

// A real TCP connection, with an in-process gateway bound only to loopback.
// The two devices have independent modes, addresses, UIDs and Flash state.
internal static class Ic2000TcpTests
{
    private const string GatewayUid = "0102030405060708090A0B0C";
    private const string PillarUid = "102030405060708090A0B0C0";
    private static readonly Version Target = new(1, 0, 2);
    private static readonly byte[] Image = [0, 0, 2, 0x20, 9, 0, 4, 8, .. new byte[504], 0xA5];
    // 513 bytes, CRC32 0x91851FAA. Deliberately exercise a 1-byte final block.
    private static readonly byte[] Metadata = [1, 2, 0, 0, 0xAA, 0x1F, 0x85, 0x91];

    public static void Run()
    {
        var gateway = new Gateway();
        gateway.Connect(client =>
        {
            var middle = client.ProbeGateway(default);
            Require(middle.InBootloader && middle.NodeId == 429 && middle.Uid == GatewayUid, "gateway identity");
            client.HoldGateway(GatewayUid, default);
            var pillar = client.ProbePillar(default);
            Require(pillar.InBootloader && pillar.NodeId == 205 && pillar.Uid == PillarUid, "pillar identity");
            Require(client.ReadAppStatus(pillar, default, out var v) == 20 && v == null, "blank pillar");
            Require(client.ReadAppStatus(middle, default, out _) == 20, "blank gateway");
            Reject(() => client.RunGateway(GatewayUid, default), "blank gateway RUN");
            List<int> progress = [];
            var running = client.Upgrade(pillar, Image, Target, progress.Add, default);
            Require(!running.InBootloader && running.Uid == PillarUid && running.AppVersion == Target, "pillar APP");
            Require(progress.Contains(512) && progress[^1] == 513, "pillar byte progress");
            Require(gateway.Middle.Begins == 0 && !gateway.Middle.App, "child never writes or starts gateway");
            running = client.Upgrade(middle, Image, Target, _ => { }, default);
            Require(!running.InBootloader && running.Uid == GatewayUid && running.AppVersion == Target, "gateway APP");
        });

        gateway.Connect(client =>
        {
            var app = client.ProbeGateway(default);
            Require(!app.InBootloader && app.AppVersion == Target && app.Uid == GatewayUid, "gateway APP probe");
            var boot = client.HoldGateway(GatewayUid, default);
            Require(boot.InBootloader && boot.Uid == GatewayUid, "gateway reconnected in Boot");
            var child = client.ProbePillar(default);
            Require(!child.InBootloader && child.Uid == PillarUid && child.AppVersion == Target, "pillar APP probe");
            client.Upgrade(child, Image, Target, _ => { }, default);
            Require(gateway.Pillar.Enters == 1 && gateway.Pillar.Begins == 2 && gateway.Middle.Begins == 1,
                "repeat pillar upgrade from APP");
            Require(client.RunGateway(GatewayUid, default).AppVersion == Target, "manual start gateway");
        });

        var mismatch = new Gateway();
        mismatch.Connect(client =>
        {
            Reject(() => client.HoldGateway(PillarUid, default), "wrong gateway UID");
        });
        mismatch.Connect(client =>
        {
            client.HoldGateway(GatewayUid, default);
            var wrong = client.ProbePillar(default) with { Uid = GatewayUid };
            Reject(() => client.Upgrade(wrong, Image, Target, _ => { }, default), "wrong pillar UID");
        });
        Require(mismatch.Middle.Begins == 0 && mismatch.Pillar.Begins == 0, "UID mismatch before erase");

        var old = new Gateway { Fault = Fault.OldBoot };
        old.Connect(client =>
        {
            client.HoldGateway(GatewayUid, default);
            Reject(() => client.ProbePillar(default), "gateway without CAN support");
        });
        Require(old.Routed == 0, "do not route over old Boot");

        new Gateway { Fault = Fault.BadCrc }.Connect(client =>
            Reject(() => client.ProbeGateway(default), "corrupt TCP reply"));

        foreach (var fault in new[] { Fault.WrongNode, Fault.RouteRejected, Fault.BadInnerCrc })
        {
            var invalid = new Gateway { Fault = fault };
            invalid.Connect(client =>
            {
                client.HoldGateway(GatewayUid, default);
                Reject(() => client.ProbePillar(default), $"bad CAN reply ({fault})");
            });
            Require(invalid.Routed == 1 && invalid.Middle.Begins == 0, "never retry CAN errors as direct requests");
        }

        var manual = new Gateway { Fault = Fault.OldBoot };
        manual.Middle.Unversioned = true;
        manual.Connect(client =>
        {
            var middle = client.HoldGateway(GatewayUid, default);
            var app = client.Upgrade(middle, Image, null, _ => { }, default);
            Require(app.AppVersion == Target && manual.Routed == 0, "gateway BIN without version metadata");
        });

        var wrongApp = new Gateway();
        wrongApp.Pillar.BadAppVersion = true;
        wrongApp.Connect(client =>
        {
            client.HoldGateway(GatewayUid, default);
            var d = client.ProbePillar(default);
            Reject(() => client.Upgrade(d, Image, Target, _ => { }, default), "wrong APP version after RUN");
        });
        Require(wrongApp.Pillar.App && wrongApp.Pillar.Begins == 1 && wrongApp.Middle.Begins == 0,
            "bad APP version never triggers a second write");

        var interrupted = new Gateway();
        interrupted.Connect(client =>
        {
            client.HoldGateway(GatewayUid, default);
            var target = client.ProbePillar(default);
            using var transfer = new CancellationTokenSource();
            try
            {
                client.Upgrade(target, Image, Target, sent =>
                {
                    if (sent == 512) transfer.Cancel();
                }, transfer.Token);
            }
            catch (OperationCanceledException) when (transfer.IsCancellationRequested) { return; }
            throw new InvalidOperationException("FAIL · transfer continued after cancellation");
        });
        Require(interrupted.Pillar is { Begins: 1, Aborts: 1, App: false } &&
            interrupted.Middle is { Begins: 0, Aborts: 0 }, "cancel after DATA only releases pillar session");

        new Gateway { Fault = Fault.Silent }.Connect(client =>
        {
            try { client.ProbeGateway(default); }
            catch (TimeoutException) { return; }
            throw new InvalidOperationException("FAIL · unresponsive gateway did not time out");
        });
        using var cancel = new CancellationTokenSource();
        new Gateway { Stall = cancel }.Connect(client =>
        {
            try { client.ProbeGateway(cancel.Token); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
            throw new InvalidOperationException("FAIL · canceled TCP read");
        });
        Console.WriteLine("PASS · IC2000 TCP gateway, CAN routing, APP handoff, safety checks, timeout and cancellation");
    }

    private static void Reject(Action action, string test)
    {
        try { action(); }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException) { return; }
        throw new InvalidOperationException($"FAIL · accepted {test}");
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException($"FAIL · IC2000 {message}");
    }

    private static ushort U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
    private static byte[] Le(uint n) => [(byte)n, (byte)(n >> 8), (byte)(n >> 16), (byte)(n >> 24)];

    private static byte[] Frame(byte cmd, byte seq, byte[] payload)
    {
        byte[] frame = [0xA5, 0x5A, 1, cmd, seq, (byte)payload.Length, (byte)(payload.Length >> 8), .. payload, 0, 0];
        ushort crc = 0xFFFF;
        foreach (byte b in frame.AsSpan(2, frame.Length - 4))
        {
            crc ^= (ushort)(b << 8);
            for (int i = 0; i < 8; i++)
                crc = (ushort)((crc << 1) ^ ((crc & 0x8000) == 0 ? 0 : 0x1021));
        }
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(frame.Length - 2), crc);
        return frame;
    }

    private sealed class Device(bool child)
    {
        private readonly byte[] address = Convert.FromHexString(child ? "0500CD00" + PillarUid : "0100AD01" + GatewayUid);
        private uint session, offset;
        private byte[] status = [20, .. new byte[12]];
        public bool App, BadAppVersion, Unversioned;
        public int Begins, Enters, Aborts;

        public byte[]? Reply(byte[] request, bool oldBoot = false)
        {
            byte cmd = request[3], seq = request[4];
            byte[] data = request[7..^2];
            Require(request.SequenceEqual(Frame(cmd, seq, data)), "frame CRC, sequence or length");
            if (App != (cmd is 0x16 or 0x17)) return null;
            byte[] payload;
            switch (cmd)
            {
                case 0x03:
                case 0x16:
                    byte[] prefix = child ? [7, 4] : [0x29, 4];
                    byte[] version = App ? [2, 1, 0, (byte)(BadAppVersion ? 3 : 2)] :
                        [1, 0, 9, (byte)(child || oldBoot ? 6 : 7)];
                    payload = [.. prefix, .. version, 0, 4, 1, 0, (byte)(child ? 2 : 1), 0,
                        .. address[2..], .. address[..2]];
                    break;
                case 0x17:
                    Require(data.SequenceEqual(address), "ENTER address");
                    Enters++;
                    App = false;
                    payload = [0];
                    break;
                case 0x19: payload = status; break;
                case 0x10:
                    Require(data.SequenceEqual([.. address, .. Metadata]), "CHECK_IMAGE address, length and CRC32");
                    payload = [0, .. Le(0xC0000), .. Metadata];
                    break;
                case 0x11:
                    byte[] begin = [.. address, .. Metadata, .. Image[..8], .. Le(0x08040000)];
                    if (!Unversioned) begin = [.. begin, 1, 0, 2];
                    Require(data[4..].SequenceEqual(begin),
                        "BEGIN address, vectors, base and version");
                    session = U32(data, 0);
                    offset = 0;
                    Begins++;
                    payload = [0, .. Le(session), .. Le(0)];
                    break;
                case 0x12:
                    int count = offset == 0 ? 512 : 1;
                    Require(U32(data, 0) == session && U32(data, 4) == offset &&
                        data.AsSpan(8).SequenceEqual(Image.AsSpan((int)offset, count)), "DATA token, offset or bytes");
                    offset += (uint)count;
                    payload = [0, .. Le(session), .. Le(offset)];
                    break;
                case 0x13:
                    Require(U32(data, 0) == session && offset == Image.Length, "END length");
                    status = Unversioned ? [0, .. Metadata, 0, 0, 0, 0] : [0, .. Metadata, 1, 1, 0, 2];
                    payload = [0, .. Le(session), .. Le(offset)];
                    break;
                case 0x14:
                    Require(data.Length == 4 && U32(data, 0) == session && offset == 512, "ABORT token and offset");
                    Aborts++;
                    offset = 0;
                    payload = [0, .. Le(session), .. Le(offset)];
                    break;
                case 0x15:
                    Require(status[0] == 0 && data.Length == 0, "RUN without valid image");
                    payload = status[..9];
                    App = true;
                    break;
                default: throw new InvalidOperationException($"Unexpected command 0x{cmd:X2}");
            }
            return Frame((byte)(cmd | 0x80), seq, payload);
        }
    }

    private enum Fault { None, OldBoot, BadCrc, WrongNode, RouteRejected, BadInnerCrc, Silent }

    private sealed class Gateway
    {
        public readonly Device Middle = new(false), Pillar = new(true);
        public Fault Fault;
        public int Routed;
        public CancellationTokenSource? Stall;

        public void Connect(Action<Ic2000Client> scenario)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Task server = Serve(listener, stop.Token);
            try
            {
                using var client = new Ic2000Client("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
                scenario(client);
            }
            finally
            {
                stop.Cancel();
                try { server.GetAwaiter().GetResult(); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }

        private async Task Serve(TcpListener listener, CancellationToken token)
        {
            while (true)
            {
                using var socket = await listener.AcceptTcpClientAsync(token);
                socket.NoDelay = true;
                using var stream = socket.GetStream();
                var header = new byte[7];
                while (await stream.ReadAsync(header.AsMemory(0, 1), token) > 0)
                {
                    await stream.ReadExactlyAsync(header.AsMemory(1), token);
                    byte[] raw = new byte[9 + U16(header, 5)];
                    header.CopyTo(raw, 0);
                    await stream.ReadExactlyAsync(raw.AsMemory(7), token);
                    if (Stall != null || Fault == Fault.Silent)
                    {
                        Stall?.CancelAfter(50);
                        continue;
                    }
                    byte[]? answer;
                    if (raw[3] == 0x18)
                    {
                        Routed++;
                        Require(!Middle.App && Fault != Fault.OldBoot && U16(raw, 7) == 5 && U16(raw, 9) == 205 &&
                            raw.SequenceEqual(Frame(0x18, raw[4], raw[7..^2])), "gateway envelope");
                        byte[] inner = Convert.FromHexString(raw.AsSpan(11, raw.Length - 13));
                        Require(inner[4] == raw[4], "inner/outer sequence");
                        byte[]? response = Pillar.Reply(inner);
                        if (Fault == Fault.BadInnerCrc && response != null) response[^1] ^= 1;
                        byte[] payload = response == null ? [5, 0, 205, 0, 1] :
                            [5, 0, 205, 0, 0, .. Encoding.ASCII.GetBytes(Convert.ToHexString(response))];
                        if (Fault == Fault.WrongNode) payload[2] = 204;
                        if (Fault == Fault.RouteRejected) payload = [5, 0, 205, 0, 2];
                        answer = Frame(0x98, raw[4], payload);
                    }
                    else answer = Middle.Reply(raw, Fault == Fault.OldBoot);
                    if (answer == null) break; // wrong gateway mode, reconnect
                    if (Fault == Fault.BadCrc) answer[^1] ^= 1;
                    await stream.WriteAsync(answer.AsMemory(0, 3), token);
                    await stream.WriteAsync(answer.AsMemory(3), token);
                    if (raw[3] is 0x15 or 0x17) break; // gateway reboot
                }
            }
        }
    }
}
