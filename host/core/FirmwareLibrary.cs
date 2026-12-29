using System.Security.Cryptography;
using System.Text.Json;

namespace Stm32Ota.Core;

/// <summary>Metadata from a verified package, never inferred from a BIN's file name or timestamp.</summary>
public sealed record LibraryFirmware(ushort Board, ushort Node, Version Version, string Path, string Sha256,
    uint Size, string Crc32, Version AppVersion)
{
    public bool Matches(InstrumentModule module) => Board == (ushort)module.Board && Node == module.Address;

    public bool IsUpgradeFor(InstrumentModule module, F103DetectedDevice? device) =>
        Matches(module) && device is { InBootloader: false, AppVersion: not null } &&
        device.Board == module.Board && device.NodeId == Node && AppVersion > device.AppVersion;

    // Hold both files read-only while the existing serial code reopens them by path.
    public IDisposable Pin(InstrumentModule module)
    {
        if (!Matches(module))
            throw new InvalidDataException("固件与当前底板或节点不匹配。");
        var image = File.OpenRead(Path);
        try
        {
            var sidecar = File.OpenRead(Path + ".json");
            try
            {
                if (image.Length != Size || Convert.ToHexString(SHA256.HashData(image)) != Sha256 ||
                    F103FirmwareManifest.ReadExpectedVersion(Path, module.Board,
                        new F103ImageInfo(Size, Convert.ToUInt32(Crc32, 16))) != AppVersion)
                    throw new InvalidDataException("固件缓存校验失败，请重新打开固件库。");
                return new FilePair(image, sidecar);
            }
            catch { sidecar.Dispose(); throw; }
        }
        catch { image.Dispose(); throw; }
    }

    private sealed class FilePair(FileStream image, FileStream sidecar) : IDisposable
    {
        public void Dispose() { image.Dispose(); sidecar.Dispose(); }
    }
}

public sealed record FirmwareImportResult(int Added, int Equal, int Older)
{
    public override string ToString() => $"新增 {Added} 个 · 已有 {Equal} 个 · 跳过旧版 {Older} 个";
}

/// <summary>The archive is the source of truth. Extracted BINs and sidecars are rebuildable.</summary>
public sealed class FirmwareLibrary(string root, string publicPem)
{
    private const int MaxPackageBytes = 2 * 1024 * 1024;
    private readonly string _root = Path.GetFullPath(root);
    private string Packages => Path.Combine(_root, "packages");
    private readonly Dictionary<(ushort Board, ushort Node), LibraryFirmware> _latest = [];
    private readonly List<string> _warnings = [];
    public IReadOnlyCollection<LibraryFirmware> Items => _latest.Values;
    public IReadOnlyList<string> Warnings => _warnings;
    public LibraryFirmware? Find(InstrumentModule module) => _latest.GetValueOrDefault(((ushort)module.Board, module.Address));

    private ECDsa OpenKey()
    {
        var key = ECDsa.Create();
        try { key.ImportFromPem(publicPem); return key; }
        catch { key.Dispose(); throw; }
    }

    public void Reload()
    {
        using var gate = AcquireLock();
        using var key = OpenKey();
        LoadVerified(key);
    }

    private FileStream AcquireLock()
    {
        Directory.CreateDirectory(Packages);
        for (int attempt = 0; ; attempt++)
        {
            try { return File.Open(Path.Combine(_root, "library.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 40) { Thread.Sleep(50); }
        }
    }

    private void LoadVerified(ECDsa key)
    {
        var verified = new Dictionary<(ushort, ushort), PackagedFirmware>();
        _warnings.Clear();
        foreach (string file in Directory.EnumerateFiles(Packages, "*.otapkg").Order(StringComparer.Ordinal))
        {
            try
            {
                var images = FirmwarePackage.Read(file, key);
                foreach (var item in images)
                {
                    var id = (item.Board, item.Node);
                    if (!verified.TryGetValue(id, out var current) || Version.Parse(item.Version) > Version.Parse(current.Version))
                        verified[id] = item;
                    else if (current.Version == item.Version &&
                             (current.Sha256 != item.Sha256 || current.AppVersion != item.AppVersion))
                        _warnings.Add($"{item.FileName} 存在同版本冲突，请核查固件库。");
                }
            }
            catch (Exception e) when (IsFileError(e))
            {
                _warnings.Add($"已忽略异常固件包 {Path.GetFileName(file)} · {e.Message}");
            }
        }
        var items = verified.Values.Select(Materialize).ToArray();
        _latest.Clear();
        foreach (var item in items)
            _latest.Add((item.Board, item.Node), item);
    }

    public static bool IsFileError(Exception e) => e is IOException or UnauthorizedAccessException or InvalidDataException
        or CryptographicException or ArgumentException or JsonException or FormatException or NotSupportedException;

    public FirmwareImportResult Import(string source)
    {
        if (!string.Equals(Path.GetExtension(source), ".otapkg", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("仅支持 .otapkg 离线固件包。");
        using var gate = AcquireLock();
        using var key = OpenKey();
        var stage = Path.Combine(Packages, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = File.OpenRead(source))
            {
                if (file.Length is <= 0 or > MaxPackageBytes)
                    throw new InvalidDataException("固件包为空或超过 2 MiB。");
                using var target = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                file.CopyTo(target);
                target.Flush(true);
            }

            using var snapshot = File.Open(stage, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var incoming = FirmwarePackage.Read(stage, key);
            LoadVerified(key);
            int equal = 0, older = 0;
            List<PackagedFirmware> newer = [];
            foreach (var item in incoming)
            {
                var id = (item.Board, item.Node);
                if (!_latest.TryGetValue(id, out var current) || Version.Parse(item.Version) > current.Version)
                    newer.Add(item);
                else if (Version.Parse(item.Version) < current.Version)
                    older++;
                else if (item.Sha256 == current.Sha256 && Version.Parse(item.AppVersion) == current.AppVersion)
                    equal++;
                else
                    throw new InvalidDataException($"{item.FileName} {item.Version} 与已发布固件内容不同，整包未导入。请提升发布版本号。");
            }
            if (newer.Count > 0)
            {
                // Publish only once the entire package and all new cache entries have passed validation.
                var entries = newer.Select(Materialize).ToArray();
                string final = Path.Combine(Packages, Convert.ToHexString(SHA256.HashData(snapshot)) + ".otapkg");
                File.Move(stage, final, overwrite: true);
                foreach (var entry in entries)
                    _latest[(entry.Board, entry.Node)] = entry;
            }
            return new(newer.Count, equal, older);
        }
        finally { File.Delete(stage); }
    }

    private LibraryFirmware Materialize(PackagedFirmware item)
    {
        string directory = Path.Combine(_root, "cache", $"{item.Board}-{item.Node}", item.Version, item.Sha256);
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, item.FileName);
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            board = item.Board, node = item.Node, version = item.AppVersion, releaseVersion = item.Version,
            size = item.Size, crc32 = item.Crc32
        });
        WriteIfChanged(path, item.Data);
        WriteIfChanged(path + ".json", manifest);
        return new(item.Board, item.Node, Version.Parse(item.Version), path, item.Sha256, item.Size, item.Crc32,
            Version.Parse(item.AppVersion));
    }

    private static void WriteIfChanged(string path, byte[] content)
    {
        if (File.Exists(path) && new FileInfo(path).Length == content.Length &&
            File.ReadAllBytes(path).AsSpan().SequenceEqual(content))
            return;
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, content);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
