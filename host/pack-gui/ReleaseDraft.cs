using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Stm32Ota.Core;

namespace Stm32Ota.Pack;

internal sealed record BinSnapshot(InstrumentModule Module, string Path, uint Size, string Crc32,
    string Sha256, string? DeclaredVersion);
internal sealed record ReleaseItem(BinSnapshot Image, string AppVersion);

internal static class ReleaseDraft
{
    public static IReadOnlyList<InstrumentModule> Modules { get; } =
        new[] { BoardType.Ic1000Host, BoardType.Ic1000As160Sampler }
            .SelectMany(b => InstrumentUpgradeProfile.FindByEntryBoard(b)!.Steps.Select(s => s.Module))
            .OrderBy(m => m.Address switch { 107 => 0, 108 => 1, 103 => 2, 109 => 3, _ => 4 })
            .ToArray();

    public static bool IsVersion(string? text) =>
        Version.TryParse(text, out var v) && v.Major <= 255 && v.Minor <= 255 &&
        v.Build is >= 0 and <= 255 && v.Revision == -1 && v.ToString() == text;

    public static BinSnapshot Inspect(InstrumentModule module, string path)
    {
        path = Path.GetFullPath(path);
        if (!Modules.Contains(module) || !module.AcceptsFileName(Path.GetFileName(path)))
            throw new InvalidDataException($"文件名与模块不匹配，应为 {module.FirmwareName}。");

        // 在整个校验期间保持同一个只读快照，避免编译器同时替换 BIN 或清单。
        using var pin = File.OpenRead(path);
        using var manifest = File.Exists(path + ".json") ? File.OpenRead(path + ".json") : null;
        F103SerialProbe.ValidateUpgradeImage(path, module.Board);
        var info = F103ImageInfo.Read(path);
        string? version = null;
        if (manifest != null)
        {
            using var document = JsonDocument.Parse(manifest);
            var root = document.RootElement;
            if (root.TryGetProperty("node", out var node) &&
                (node.ValueKind != JsonValueKind.Number || !node.TryGetUInt16(out var address) || address != module.Address))
                throw new InvalidDataException("固件清单中的节点与模块不匹配。");
            version = Version.Parse(root.GetProperty("version").GetString()!).ToString();
        }
        return new(module, path, info.Size, info.Crc32.ToString("X8"),
            Convert.ToHexString(SHA256.HashData(pin)), version);
    }

    public static IReadOnlyList<PackagedFirmware> Create(ECDsa publicKey, IReadOnlyList<ReleaseItem> selected,
        string releaseVersion, string outputPath)
    {
        if (!IsVersion(releaseVersion))
            throw new InvalidDataException("发布版本应为三段数字，每段 0 至 255。");
        if (selected.Count == 0 || selected.Select(x => x.Image.Module.Address).Distinct().Count() != selected.Count)
            throw new InvalidDataException("请选择至少一个模块，每个模块只能选择一次。");

        var inputs = new List<FirmwareInput>();
        foreach (var (image, appVersion) in selected)
        {
            var m = image.Module;
            if (!IsVersion(appVersion) || (image.DeclaredVersion != null && appVersion != image.DeclaredVersion))
                throw new InvalidDataException($"{m.FirmwareName} 的 APP 版本无效或与清单不一致。");
            if (Inspect(m, image.Path) != image)
                throw new InvalidDataException($"{m.FirmwareName} 或清单已变化，请重新扫描后确认版本。");
            inputs.Add(new((ushort)m.Board, m.Address, releaseVersion, image.Path, appVersion));
        }

        // 复用上位机的读包逻辑，确认即将发布的实际字节与预览一致。
        return PackageSigner.Create(publicKey, inputs, outputPath, verified =>
        {
            if (verified.Count != selected.Count || selected.Any(s => !verified.Any(v =>
                v.Board == (ushort)s.Image.Module.Board && v.Node == s.Image.Module.Address &&
                v.Version == releaseVersion && v.AppVersion == s.AppVersion &&
                v.Size == s.Image.Size && v.Crc32 == s.Image.Crc32 && v.Sha256 == s.Image.Sha256)))
                throw new InvalidDataException("签名后的固件内容与预览不符，请重新扫描。");
        });
    }
}
