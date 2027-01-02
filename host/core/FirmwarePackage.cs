using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Stm32Ota.Core;

public sealed record FirmwareInput(ushort Board, ushort Node, string Version, string Path, string? AppVersion = null);

public sealed record PackagedFirmware(ushort Board, ushort Node, string Version, string FileName,
    uint Size, string Crc32, string Sha256, byte[] Data, string AppVersion);

/// <summary>Signed OTA archive shared by the installer, desktop importer and release tool.</summary>
public static class FirmwarePackage
{
    private const int Format = 1;
    private const int MaxImages = 8;
    private const int MaxArchive = 2 * 1024 * 1024;
    private const int MaxManifest = 16 * 1024;
    private const int MaxImage = 1024 * 1024;
    private const DSASignatureFormat SignatureFormat = DSASignatureFormat.IeeeP1363FixedFieldConcatenation;

    private sealed record Manifest(int Format, Image[] Images);
    private sealed record Image(ushort Board, ushort Node, string Version, string FileName,
        uint Size, string Crc32, string Sha256, string AppVersion);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 4
    };

    public static void Create(string outputPath, IReadOnlyList<FirmwareInput> inputs, ECDsa signingKey)
    {
        CheckKey(signingKey);
        if (!string.Equals(Path.GetExtension(outputPath), ".otapkg", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("离线固件包的扩展名应为 .otapkg。");
        if (inputs.Count is < 1 or > MaxImages)
            throw new InvalidDataException($"每个固件包需要 1 至 {MaxImages} 份固件。");
        if (File.Exists(outputPath))
            throw new IOException("同名固件包已存在，请更换输出文件名。");

        var images = new List<Image>();
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var item in inputs)
            {
                var target = Resolve(item.Board, item.Node, item.Version);
                string name = target.Module.FirmwareName;
                if (!target.Module.AcceptsFileName(Path.GetFileName(item.Path)))
                    throw new InvalidDataException($"底板 {item.Board}、节点 {item.Node} 的镜像应命名为 {name}。");
                if (images.Any(i => i.FileName == name))
                    throw new InvalidDataException($"一个固件包只能包含一份 {name}。");

                byte[] data = F103ImageInfo.ReadImage(item.Path);
                Image description = Describe(target, item.Version, data, item.AppVersion ?? item.Version);
                Version? supplied = F103FirmwareManifest.ReadExpectedVersion(item.Path, target.Module.Board,
                    new F103ImageInfo(description.Size, Convert.ToUInt32(description.Crc32, 16)));
                if (supplied is not null && supplied.ToString() != description.AppVersion)
                    throw new InvalidDataException($"{name} 的版本与旁边的 .bin.json 清单不一致。");
                images.Add(description);
                WriteEntry(archive, name, data);
            }

            byte[] json = JsonSerializer.SerializeToUtf8Bytes(new Manifest(Format, images.ToArray()), JsonOptions);
            WriteEntry(archive, "manifest.json", json);
            WriteEntry(archive, "manifest.sig", signingKey.SignData(json, HashAlgorithmName.SHA256, SignatureFormat));
        }

        if (buffer.Length > MaxArchive)
            throw new InvalidDataException("生成的离线固件包超过 2 MiB。");
        string temp = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                buffer.WriteTo(output);
            File.Move(temp, outputPath, overwrite: false);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    public static IReadOnlyList<PackagedFirmware> Read(string path, ECDsa publicKey)
    {
        CheckKey(publicKey);
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > MaxArchive)
            throw new InvalidDataException("离线固件包为空或超过 2 MiB。");

        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        if (archive.Entries.Count is < 3 or > MaxImages + 2)
            throw new InvalidDataException("固件包缺少必要文件或包含过多文件。");
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
            if (!entries.TryAdd(entry.FullName, entry))
                throw new InvalidDataException("固件包中存在重名文件。");

        // Authenticate the exact manifest bytes before trusting its fields or reading any BIN.
        byte[] json = TakeEntry(entries, "manifest.json", 1, MaxManifest);
        byte[] signature = TakeEntry(entries, "manifest.sig", 64, 64);
        if (!publicKey.VerifyData(json, signature, HashAlgorithmName.SHA256, SignatureFormat))
            throw new InvalidDataException("固件包签名验证失败，请使用受信任的发布包。");

        Manifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<Manifest>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("固件清单字段或格式无效。", ex);
        }

        if (manifest is not { Format: Format, Images.Length: >= 1 and <= MaxImages } ||
            manifest.Images.Length != entries.Count)
            throw new InvalidDataException("固件包格式版本不支持，或文件数量与清单不一致。");

        var result = new List<PackagedFirmware>();
        foreach (var item in manifest.Images)
        {
            if (item is null || item.Size is < 8 or > MaxImage)
                throw new InvalidDataException("固件包包含无效的镜像记录或长度。");
            var target = Resolve(item.Board, item.Node, item.Version);
            if (item.FileName != target.Module.FirmwareName)
                throw new InvalidDataException($"底板 {item.Board}、节点 {item.Node} 的固件名称不匹配。");

            // Consume only canonical names once. Archive paths are never used as filesystem paths.
            byte[] data = TakeEntry(entries, target.Module.FirmwareName, (int)item.Size, (int)item.Size);
            if (Describe(target, item.Version, data, item.AppVersion) != item)
                throw new InvalidDataException($"{item.FileName} 的长度、CRC32 或 SHA-256 校验失败。");
            result.Add(new PackagedFirmware(item.Board, item.Node, item.Version, item.FileName,
                item.Size, item.Crc32, item.Sha256, data, item.AppVersion));
        }
        return result;
    }

    private static InstrumentUpgradeStep Resolve(ushort board, ushort node, string version)
    {
        ValidateVersion(version);
        return InstrumentUpgradeProfile.FindModule((BoardType)board, node)
            ?? throw new InvalidDataException($"不支持的固件目标，底板 {board}、节点 {node}。");
    }

    private static void ValidateVersion(string version)
    {
        if (!Version.TryParse(version, out var v) || v.Major > 255 || v.Minor > 255 ||
            v.Build is < 0 or > 255 || v.Revision != -1 || v.ToString() != version)
            throw new InvalidDataException("固件版本应为三段 0 至 255 的整数，例如 1.0.3。");
    }

    private static Image Describe(InstrumentUpgradeStep target, string version, byte[] data, string appVersion)
    {
        ValidateVersion(appVersion);
        var module = target.Module;
        var chip = Enum.Parse<OtaChip>(target.Step.Node.Chip);
        if (chip is OtaChip.STM32F407 or OtaChip.STM32F429)
            Ic2000Image.Validate(data, chip);
        else
            F103SerialProbe.ValidateVectors(data, chip);
        F103ImageInfo info = F103ImageInfo.Calculate(data);
        return new Image((ushort)module.Board, module.Address, version, module.FirmwareName, info.Size,
            info.Crc32.ToString("X8"), Convert.ToHexString(SHA256.HashData(data)), appVersion);
    }

    private static void CheckKey(ECDsa key)
    {
        if (key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
            throw new InvalidDataException("离线固件包需要 ECDSA P-256 密钥。");
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] data)
    {
        using var stream = archive.CreateEntry(name).Open();
        stream.Write(data);
    }

    private static byte[] TakeEntry(Dictionary<string, ZipArchiveEntry> entries, string name, int min, int max)
    {
        if (!entries.Remove(name, out var entry) || entry.Length < min || entry.Length > max)
            throw new InvalidDataException($"固件包缺少 {name}、重复引用该文件或文件长度异常。");
        byte[] data = new byte[(int)entry.Length];
        using var stream = entry.Open();
        stream.ReadExactly(data);
        if (stream.ReadByte() != -1)
            throw new InvalidDataException($"固件包中 {name} 解压后的长度异常。");
        return data;
    }
}
