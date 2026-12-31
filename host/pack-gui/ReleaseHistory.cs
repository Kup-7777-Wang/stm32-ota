using System.IO;
using System.Text.Json;
using Stm32Ota.Core;

namespace Stm32Ota.Pack;

internal sealed record PreviousImage(ushort Board, ushort Node, string Version, string AppVersion, string Sha256);

// 仅用于预填。发布历史不参与上位机信任判断，不保存私钥或 BIN。
internal sealed class ReleaseHistory
{
    private static readonly string Cache = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "STM32 OTA", "Packager", "history.json");

    private readonly Dictionary<ushort, PreviousImage> _latest = new();
    public PreviousImage? Find(ushort node) => _latest.GetValueOrDefault(node);
    public Version LastRelease => _latest.Values.Max(x => Version.Parse(x.Version))!;

    public ReleaseHistory()
    {
        using var source = typeof(App).Assembly.GetManifestResourceStream("InitialRelease.json")!;
        foreach (var record in JsonSerializer.Deserialize<PreviousImage[]>(source)!)
            _latest.Add(record.Node, record);

        try
        {
            if (!File.Exists(Cache) || new FileInfo(Cache).Length > 65536) return;
            var saved = JsonSerializer.Deserialize<PreviousImage[]>(File.ReadAllBytes(Cache));
            foreach (var record in saved ?? [])
            {
                if (record == null || !_latest.TryGetValue(record.Node, out var previous) ||
                    record.Board != previous.Board || !ReleaseDraft.IsVersion(record.Version) ||
                    !ReleaseDraft.IsVersion(record.AppVersion) || record.Sha256?.Length != 64) continue;
                if (Version.Parse(record.Version) > Version.Parse(previous.Version))
                    _latest[record.Node] = record;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // 历史损坏不妨碍重新选取文件。
        }
    }

    public string NextRelease()
    {
        var v = LastRelease;
        if (v.Build < 255) return $"{v.Major}.{v.Minor}.{v.Build + 1}";
        if (v.Minor < 255) return $"{v.Major}.{v.Minor + 1}.0";
        return v.Major < 255 ? $"{v.Major + 1}.0.0" : "";
    }

    public void Remember(IReadOnlyList<PackagedFirmware> verified)
    {
        foreach (var image in verified)
            _latest[image.Node] = new(image.Board, image.Node, image.Version, image.AppVersion, image.Sha256);
        Directory.CreateDirectory(Path.GetDirectoryName(Cache)!);
        var temp = Cache + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(_latest.Values));
            File.Move(temp, Cache, true);
        }
        finally { File.Delete(temp); }
    }
}
