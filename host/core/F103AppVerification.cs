using System.Globalization;
using System.Text.Json;

namespace Stm32Ota.Core;

public enum F103AppStatus
{
    Unconfirmed,
    IdentityMismatch,
    VersionMismatch,
    Running,
    VersionMatched
}

public sealed record F103AppLaunchResult(F103ImageInfo Image, F103AppStatus Status, Version? AppVersion,
    Version? ExpectedVersion, string? Detail = null)
{
    public string Summary => Status switch
    {
        F103AppStatus.Running => $"APP 已确认运行 · 版本 {AppVersion}",
        F103AppStatus.VersionMatched => $"APP 版本 {AppVersion} · 与目标版本一致",
        F103AppStatus.VersionMismatch => $"APP 已应答 · 实际版本 {AppVersion}，目标版本 {ExpectedVersion}",
        F103AppStatus.IdentityMismatch => "APP 应答身份与升级设备不一致",
        _ => $"APP 启动待确认 · {Detail ?? "等待 APP 身份应答超时"}"
    };

    internal static F103AppLaunchResult Check(F103ImageInfo image, F103DeviceIdentity target,
        F103AppIdentity app, Version? expectedVersion)
    {
        if (app.Board != target.Board || app.NodeId != target.NodeId ||
            !string.Equals(app.Uid, target.Uid, StringComparison.Ordinal))
            return new F103AppLaunchResult(image, F103AppStatus.IdentityMismatch, null, expectedVersion);

        F103AppStatus status = expectedVersion is null ? F103AppStatus.Running
            : expectedVersion == app.AppVersion ? F103AppStatus.VersionMatched : F103AppStatus.VersionMismatch;
        return new F103AppLaunchResult(image, status, app.AppVersion, expectedVersion);
    }
}

internal static class F103FirmwareManifest
{
    public static Version? ReadExpectedVersion(string imagePath, BoardType board, F103ImageInfo image)
    {
        string manifestPath = imagePath + ".json";
        FileStream file;
        try
        {
            file = File.OpenRead(manifestPath);
        }
        catch (FileNotFoundException)
        {
            return null;
        }

        using (file)
        {
            if (file.Length > 4096)
                throw new InvalidDataException("固件清单超过 4 KiB。");

            try
            {
                using var document = JsonDocument.Parse(file);
                JsonElement root = document.RootElement;
                string? crc = root.GetProperty("crc32").GetString();
                if (root.GetProperty("board").GetUInt16() != (ushort)board ||
                    root.GetProperty("size").GetUInt32() != image.Size ||
                    !uint.TryParse(crc, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint crc32) ||
                    crc32 != image.Crc32)
                    throw new InvalidDataException("固件清单中的底板、镜像大小或 CRC32 与本次升级不一致。");

                string? version = root.GetProperty("version").GetString();
                if (!Version.TryParse(version, out var value) || value.Major > 255 || value.Minor > 255 ||
                    value.Build is < 0 or > 255 || value.Revision != -1)
                    throw new InvalidDataException("固件清单的版本需为三段数字，每段为 0 至 255。");
                return value;
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or
                KeyNotFoundException or FormatException)
            {
                throw new InvalidDataException("固件清单无效，需填写 board、size、crc32、version。", error);
            }
        }
    }
}
