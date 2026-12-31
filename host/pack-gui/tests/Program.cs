using System.Security.Cryptography;
using Stm32Ota.Core;
using Stm32Ota.Pack;

// Windows: dotnet run --project host/pack-gui/tests -- ./bin/IC1000
// Only read the input BINs. Keys, edited copies, packages and the import library are temporary.
if (args.Length != 1 || !Directory.Exists(args[0]))
    throw new ArgumentException("请传入包含五份 IC1000 BIN 的目录。");

const string keyVariable = "STM32_OTA_KEY_DIR";
string? previousKeyDir = Environment.GetEnvironmentVariable(keyVariable);
var temp = Directory.CreateTempSubdirectory("stm32-ota-pack-test-");
int checks = 0;
try
{
    string keyDir = Path.Combine(temp.FullName, "keys");
    Environment.SetEnvironmentVariable(keyVariable, keyDir);
    using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    string pem = signingKey.ExportSubjectPublicKeyInfoPem();
    using var publicKey = PackageSigner.ReadPublicKey(pem);
    Reject<IOException>(() => PackageSigner.CheckKey(publicKey), "missing signing key");
    PackageSigner.StoreKey(signingKey);
    PackageSigner.CheckKey(publicKey);
    Check(File.Exists(Path.Combine(keyDir, PackageSigner.Fingerprint(publicKey) + ".key")), "isolated signing key");
    Reject<IOException>(() => PackageSigner.StoreKey(signingKey), "overwrite signing key");
    Reject<InvalidDataException>(() => PackageSigner.ReadPublicKey(pem + "\n" + pem).Dispose(), "multiple public keys");

    var targets = new Dictionary<string, (int Board, int Node)>
    {
        ["IC1000-HOST.bin"] = (9, 107),
        ["IC1000-PUMP.bin"] = (16, 103),
        ["IC1000-EG.bin"] = (11, 108),
        ["IC1000-AS160.bin"] = (10, 109),
        ["IC1000-AS160-Tigger.bin"] = (10, 110)
    };
    var items = new List<ReleaseItem>();
    foreach (var (name, id) in targets)
    {
        var module = ReleaseDraft.Modules.Single(m => m.FirmwareName == name);
        Check(module.Address == id.Node && (ushort)module.Board == id.Board, name + " target");
        string copy = Path.Combine(temp.FullName, name);
        File.WriteAllBytes(copy, File.ReadAllBytes(Path.Combine(args[0], name)));
        var snapshot = ReleaseDraft.Inspect(module, copy);
        Check(snapshot.DeclaredVersion is null, name + " has no sidecar");
        items.Add(new(snapshot, $"1.0.{id.Node}"));
    }

    var pump = items.Single(i => i.Image.Module.Address == 103);
    string pumpPath = Path.Combine(temp.FullName, "IC1000-PUMP.bin");
    var pumpModule = pump.Image.Module;
    string output = temp.CreateSubdirectory("发布 文件").FullName;
    string single = Path.Combine(output, "pump.otapkg");
    string full = Path.Combine(output, "IC1000-Firmware-2.0.0.otapkg");
    Check(ReleaseDraft.Create(publicKey, [pump], "1.0.1", single).Count == 1, "single module");
    var library = new FirmwareLibrary(Path.Combine(temp.FullName, "library"), pem);
    Check(library.Import(single) == new FirmwareImportResult(1, 0, 0), "import single module");
    Check(library.Find(pumpModule)?.AppVersion == Version.Parse(pump.AppVersion), "single module APP version");
    Check(ReleaseDraft.Create(publicKey, items, "2.0.0", full).Count == 5, "five modules");
    Check(library.Import(full) == new FirmwareImportResult(5, 0, 0), "full upgrade");
    Check(library.Import(full) == new FirmwareImportResult(0, 5, 0), "duplicate import");
    Check(library.Import(single) == new FirmwareImportResult(0, 0, 1), "skip downgrade");
    library.Reload();
    Check(library.Items.Count == 5 && library.Warnings.Count == 0, "reload signed releases");
    foreach (var item in items)
    {
        var image = item.Image;
        var entry = library.Find(image.Module)!;
        using var pin = entry.Pin(image.Module);
        Check(entry.Version == new Version(2, 0, 0) && entry.AppVersion == Version.Parse(item.AppVersion)
            && entry.Sha256 == image.Sha256 && entry.Size == image.Size && entry.Crc32 == image.Crc32
            && File.ReadAllBytes(entry.Path).SequenceEqual(File.ReadAllBytes(image.Path)),
            image.Module.FirmwareName + " imported contents and metadata");
    }

    using var foreignKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var foreignLibrary = new FirmwareLibrary(Path.Combine(temp.FullName, "foreign"), foreignKey.ExportSubjectPublicKeyInfoPem());
    Reject<InvalidDataException>(() => foreignLibrary.Import(full), "untrusted signer");
    byte[] previous = File.ReadAllBytes(full);
    Reject<IOException>(() => ReleaseDraft.Create(publicKey, [pump], "3.0.0", full), "overwrite existing package");
    Check(previous.SequenceEqual(File.ReadAllBytes(full)), "existing package preserved");

    string failed = Path.Combine(output, "failed.otapkg");
    Reject<InvalidDataException>(() => ReleaseDraft.Create(publicKey, [], "1.0.0", failed), "empty selection");
    Reject<InvalidDataException>(() => ReleaseDraft.Create(publicKey, [pump, pump], "1.0.0", failed), "duplicate target");
    Reject<InvalidDataException>(() => ReleaseDraft.Create(publicKey, [pump], "1.0.256", failed), "invalid release version");
    Reject<InvalidDataException>(() => ReleaseDraft.Create(publicKey, [pump with { AppVersion = "1.0" }], "1.0.0", failed), "invalid APP version");
    Reject<InvalidDataException>(() => ReleaseDraft.Inspect(pumpModule, items[0].Image.Path), "wrong BIN name");
    var input = new FirmwareInput(16, 103, "3.0.0", pumpPath, pump.AppVersion);
    Reject<InvalidDataException>(() => PackageSigner.Create(publicKey, [input], failed,
        _ => throw new InvalidDataException("test rejection")), "final validation aborts publication");
    Check(Directory.GetFiles(output).Length == 2, "no output or staging files after rejection");

    // A sidecar from the real importer must be accepted and constrain the reported APP version.
    string cached = library.Find(pumpModule)!.Path;
    var declared = ReleaseDraft.Inspect(pumpModule, cached);
    Check(declared.DeclaredVersion == pump.AppVersion, "read .bin.json");
    Reject<InvalidDataException>(() => ReleaseDraft.Create(publicKey, [new ReleaseItem(declared, "1.2.3")], "3.0.0", failed),
        "APP version conflicts with .bin.json");

    // Keep file size, vectors and timestamp intact to exercise content checks after preview.
    var lastWrite = File.GetLastWriteTimeUtc(pumpPath);
    byte[] bytes = File.ReadAllBytes(pumpPath);
    bytes[^1] ^= 1;
    File.WriteAllBytes(pumpPath, bytes);
    File.SetLastWriteTimeUtc(pumpPath, lastWrite);
    Reject<InvalidDataException>(() => ReleaseDraft.Create(publicKey, items, "3.0.0", failed), "BIN changed after preview");
    Check(Directory.GetFiles(output).Length == 2, "no partial package");
    var changed = pump with { Image = ReleaseDraft.Inspect(pumpModule, pumpPath) };
    string conflict = Path.Combine(output, "conflict.otapkg");
    ReleaseDraft.Create(publicKey, [changed], "2.0.0", conflict);
    Reject<InvalidDataException>(() => library.Import(conflict), "different BIN with same release version");
    Check(library.Find(pumpModule)?.Sha256 == pump.Image.Sha256, "conflict preserves existing image");
    Array.Clear(bytes, 0, 8);
    File.WriteAllBytes(pumpPath, bytes);
    Reject<InvalidDataException>(() => ReleaseDraft.Inspect(pumpModule, pumpPath), "invalid APP vectors");
    Console.WriteLine($"PASS · {checks} pack GUI checks");
}
finally
{
    Environment.SetEnvironmentVariable(keyVariable, previousKeyDir);
    temp.Delete(recursive: true);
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
