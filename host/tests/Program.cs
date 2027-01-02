using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Stm32Ota.Core;

// No device, production key or external BIN required. Run with dotnet run --project host/tests.
var root = Directory.CreateTempSubdirectory("stm32-ota-test-");
using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
using var publicKey = ECDsa.Create(key.ExportParameters(false));
int checks = 0;
try
{
    var pump = Input(16, 103, "1.0.3", "IC1000-PUMP.bin");
    var main = Input(9, 107, "1.0.2", "IC1000-HOST.bin");
    var eg = Input(11, 108, "1.0.1", "IC1000-EG.bin") with { AppVersion = "2.2.0" };
    var sampler = Input(10, 109, "1.2.0", "IC1000-AS160.bin");
    var tigger = Input(10, 110, "1.2.0", "IC1000-AS160-Tigger.bin");
    FirmwareInput[] inputs = [pump, main, eg, sampler, tigger];
    string original = Pack(inputs);
    var images = FirmwarePackage.Read(original, publicKey);
    Check(images.Count == inputs.Length && inputs.All(input => images.Any(image =>
        image.Board == input.Board && image.Node == input.Node && image.Version == input.Version &&
        image.Data.SequenceEqual(File.ReadAllBytes(input.Path)))), "five-module round trip");
    using var foreignKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    using var wrongCurve = ECDsa.Create(ECCurve.NamedCurves.nistP384);
    Reject<InvalidDataException>(() => FirmwarePackage.Read(original, foreignKey), "unknown signer");
    Reject<InvalidDataException>(() => FirmwarePackage.Read(original, wrongCurve), "wrong curve");
    Reject<IOException>(() => FirmwarePackage.Create(original, inputs, key), "overwrite");
    Reject<InvalidDataException>(() => Pack(sampler with { Node = tigger.Node }), "AS160 and Tigger swapped");
    Reject<InvalidDataException>(() => Pack(pump with { Version = "1.0.256" }), "invalid version");
    Reject<InvalidDataException>(() => Pack(main, main), "duplicate module");
    RejectArchive("duplicate entry", z => z.CreateEntry("manifest.json"));
    RejectArchive("extra path", z => z.CreateEntry("../unexpected"));
    RejectArchive("missing image", z => z.GetEntry("IC1000-EG.bin")!.Delete());
    RejectArchive("tampered image", z => Write(z, "IC1000-PUMP.bin", new byte[0x2F800]));
    RejectArchive("bad signature", z => Write(z, "manifest.sig", new byte[64]));
    RejectArchive("length mismatch", z => Write(z, "IC1000-HOST.bin", [0]));
    RejectManifest("unexpected field", s => s.Replace("\"format\":1", "\"format\":1,\"extra\":0"));
    RejectManifest("duplicate field", s => s.Replace("\"format\":1", "\"format\":1,\"format\":1"));
    RejectManifest("invalid node", s => s.Replace("\"node\":103", "\"node\":104"));
    RejectManifest("SHA mismatch", s => s.Replace(images[0].Sha256, new string('A', 64)));
    RejectManifest("null list", _ => """{"format":1,"images":null}""");
    File.WriteAllText(eg.Path + ".json", "{}");
    Reject<InvalidDataException>(() => Pack(eg), "invalid sidecar");
    File.Delete(eg.Path + ".json");

    var libraryPath = Path.Combine(root.FullName, "固件库");
    FirmwareLibrary Open() => new(libraryPath, publicKey.ExportSubjectPublicKeyInfoPem());
    var library = Open();
    var module = InstrumentUpgradeProfile.FindByEntryBoard(BoardType.Ic1000HighPressurePump)!.EntryModule;
    Check(library.Import(original) == new FirmwareImportResult(5, 0, 0), "first install");
    var egImage = library.Items.Single(i => i.Node == 108);
    using (egImage.Pin(InstrumentUpgradeProfile.FindByEntryBoard(BoardType.Ic1000Generator)!.EntryModule))
        Check(egImage.Version.ToString() == "1.0.1" && egImage.AppVersion.ToString() == "2.2.0", "separate release and APP versions");
    Reject<InvalidDataException>(() => library.Import(Pack(eg with { AppVersion = "1.0.2" })), "conflicting APP version");
    Reject<InvalidDataException>(() => Pack(eg with { AppVersion = "abc" }), "invalid APP version");
    Check(library.Import(original) == new FirmwareImportResult(0, 5, 0), "idempotent import");
    Check(library.Import(Pack(pump with { Version = "1.0.10" })) == new FirmwareImportResult(1, 0, 0), "newer version");
    Check(library.Import(original) == new FirmwareImportResult(0, 4, 1), "reinstall skips older image");
    using (var stream = File.OpenWrite(pump.Path)) { stream.Position = 10; stream.WriteByte(9); }
    var conflict = Pack(main with { Version = "2.0.0" }, pump with { Version = "1.0.10" });
    Reject<InvalidDataException>(() => library.Import(conflict), "same version, different bytes");
    library = Open();
    library.Reload();
    var latest = library.Find(module)!;
    Check(latest.Version == new Version(1, 0, 10), "restart preserves newest image");
    Check(library.Items.Single(i => i.Node == main.Node).Version == new Version(1, 0, 2)
        && library.Warnings.Count == 0, "conflict never publishes a partial update");

    var device = new F103DetectedDevice(module.Board, module.Address, "test", false, AppVersion: new Version(1, 0, 9));
    Check(latest.IsUpgradeFor(module, device), "matching older APP");
    Check(!latest.IsUpgradeFor(module, device with { AppVersion = latest.Version }) &&
        !latest.IsUpgradeFor(module, device with { AppVersion = new Version(1, 1, 0) }), "no downgrade or reinstall");
    Check(!latest.IsUpgradeFor(module, null) && !latest.IsUpgradeFor(module, device with { AppVersion = null }) &&
        !latest.IsUpgradeFor(module, device with { InBootloader = true }), "unknown APP excluded");
    Check(!latest.IsUpgradeFor(module, device with { NodeId = 109 }) &&
        !latest.IsUpgradeFor(module, device with { Board = BoardType.Ic1000Host }), "identity mismatch");
    Reject<InvalidDataException>(() => latest.Pin(module with { Address = 109 }), "pin wrong node");
    using (latest.Pin(module))
    {
        F103SerialProbe.ValidateUpgradeImage(latest.Path, module.Board);
        Check(File.Exists(latest.Path + ".json"), "readable while pinned");
        if (OperatingSystem.IsWindows())
        {
            Reject<IOException>(() => File.OpenWrite(latest.Path).Dispose(), "pinned image blocks writers");
            Reject<IOException>(() => File.OpenWrite(latest.Path + ".json").Dispose(), "pinned manifest blocks writers");
        }
    }
    File.WriteAllBytes(latest.Path, new byte[latest.Size]);
    Reject<InvalidDataException>(() => latest.Pin(module), "reject changed cache");
    library.Reload();
    File.WriteAllText(latest.Path + ".json", "{}");
    Reject<InvalidDataException>(() => latest.Pin(module), "reject changed sidecar");
    library.Reload();
    using (latest.Pin(module))
        Check(library.Find(module) == latest, "cache repaired from signed package");

    var network = InstrumentUpgradeProfile.FindByEntryBoard(BoardType.Ic2000MidController)!;
    var pillar = network.Steps[0].Module;
    var middle = network.EntryModule;
    Check(network.Steps.Count == 2 && network.Steps[1].Module == middle &&
          pillar is { Board: BoardType.Ic2000ColumnOven, Address: 205, FirmwareName: "IC2000-PILLARBOX.bin" } &&
          middle is { Board: BoardType.Ic2000MidController, Address: 429, FirmwareName: "IC2000-MIDDLE.bin" },
          "IC2000 CAN child before TCP gateway");
    Check(InstrumentUpgradeProfile.FindByEntryBoard(pillar.Board) == null, "no direct PC entry for CAN pillar");
    FirmwareInput Ic2000Input(InstrumentModule target, uint stack)
    {
        string path = Path.Combine(root.FullName, target.FirmwareName);
        byte[] bin = new byte[10];
        BinaryPrimitives.WriteUInt32LittleEndian(bin, stack);
        BinaryPrimitives.WriteUInt32LittleEndian(bin.AsSpan(4), 0x08040009);
        File.WriteAllBytes(path, bin);
        return new((ushort)target.Board, target.Address, "1.0.0", path);
    }
    var ovenBin = Ic2000Input(pillar, 0x20020000);
    var gatewayBin = Ic2000Input(middle, 0x20030000);
    string networkPackage = Pack(ovenBin, gatewayBin);
    Check(library.Import(networkPackage) == new FirmwareImportResult(2, 0, 0), "IC2000 package round trip");
    foreach (var step in network.Steps)
    {
        var item = library.Find(step.Module)!;
        using (item.Pin(step.Module))
            Ic2000Image.Load(item.Path, step.Module);
        Check(item.AppVersion == new Version(1, 0, 0), "IC2000 pinned version");
    }
    Reject<InvalidDataException>(() => Ic2000Image.Load(ovenBin.Path, middle), "pillar BIN in gateway slot");
    Reject<InvalidDataException>(() => Ic2000Image.Load(gatewayBin.Path, pillar), "gateway BIN in pillar slot");
    Reject<InvalidDataException>(() => Ic2000Image.Load(Ic2000Input(pillar, 0x20030000).Path, pillar),
        "F407 MSP out of range");
    File.WriteAllBytes(gatewayBin.Path, [0, 0, 3, 0x20, 9, 0, 0, 8, 0, 0]);
    Reject<InvalidDataException>(() => Ic2000Image.Load(gatewayBin.Path, middle), "reset vector in Boot");
    Console.WriteLine($"PASS · {checks} firmware checks");
    Ic2000TcpTests.Run();

    void RejectArchive(string name, Action<ZipArchive> edit)
    {
        string file = TempPackage();
        File.Copy(original, file);
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update)) edit(zip);
        Reject<InvalidDataException>(() => FirmwarePackage.Read(file, publicKey), name);
    }

    // Keep the signature valid to exercise the actual manifest checks.
    void RejectManifest(string name, Func<string, string> edit) => RejectArchive(name, zip =>
    {
        string json;
        using (var reader = new StreamReader(zip.GetEntry("manifest.json")!.Open())) json = reader.ReadToEnd();
        var bytes = Encoding.UTF8.GetBytes(edit(json));
        Write(zip, "manifest.json", bytes);
        Write(zip, "manifest.sig", key.SignData(bytes, HashAlgorithmName.SHA256));
    });
}
finally { root.Delete(recursive: true); }

FirmwareInput Input(ushort board, ushort node, string version, string name)
{
    byte[] data = new byte[0x2F800];
    BinaryPrimitives.WriteUInt32LittleEndian(data, 0x2000C000);
    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 0x08010809);
    data[10] = (byte)node;
    string path = Path.Combine(root.FullName, name);
    File.WriteAllBytes(path, data);
    return new(board, node, version, path);
}

string TempPackage() => Path.Combine(root.FullName, $"{Guid.NewGuid():N}.otapkg");
string Pack(params FirmwareInput[] inputs)
{
    string path = TempPackage();
    FirmwarePackage.Create(path, inputs, key);
    return path;
}

static void Write(ZipArchive archive, string name, byte[] data)
{
    using var stream = archive.GetEntry(name)!.Open();
    stream.SetLength(0);
    stream.Write(data);
}

void Check(bool success, string name)
{
    if (!success) throw new InvalidOperationException($"FAIL · {name}");
    checks++;
}

void Reject<T>(Action action, string name) where T : Exception
{
    try { action(); }
    catch (T) { checks++; return; }
    throw new InvalidOperationException($"FAIL · {name} should raise {typeof(T).Name}");
}
