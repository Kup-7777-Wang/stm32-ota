using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Stm32Ota.Core;

namespace Stm32Ota.Pack;

internal static class PackageSigner
{
    public static ECDsa ReadPublicKey(string pem)
    {
        pem = pem.Trim();
        if (!PemEncoding.TryFind(pem, out var fields) || pem[fields.Label] != "PUBLIC KEY" ||
            pem[fields.Location].Length != pem.Length)
            throw new InvalidDataException("公钥文件必须只包含一个 PUBLIC KEY。");

        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(pem);
            if (key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
                throw new InvalidDataException("公钥必须使用 ECDSA P-256。");
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    public static void CheckKey(ECDsa publicKey)
    {
        using var key = LoadKey(publicKey);
    }

    public static IReadOnlyList<PackagedFirmware> Create(ECDsa publicKey, IReadOnlyList<FirmwareInput> inputs,
        string outputPath, Action<IReadOnlyList<PackagedFirmware>>? validate = null)
    {
        if (!string.Equals(Path.GetExtension(outputPath), ".otapkg", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("固件包扩展名必须为 .otapkg。");
        IReadOnlyList<PackagedFirmware> verified = [];
        WriteNew(outputPath, temp =>
        {
            using (var signingKey = LoadKey(publicKey))
                FirmwarePackage.Create(temp, inputs, signingKey);
            verified = FirmwarePackage.Read(temp, publicKey);
            validate?.Invoke(verified);
        });
        return verified;
    }

    public static FirmwareInput[] ReadRelease(string path)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var inputs = JsonSerializer.Deserialize<FirmwareInput[]>(File.ReadAllText(path), new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            AllowDuplicateProperties = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        });
        if (inputs is not { Length: > 0 })
            throw new InvalidDataException("发版清单须为非空数组。");
        for (int i = 0; i < inputs.Length; i++)
        {
            var input = inputs[i];
            if (input is null || string.IsNullOrWhiteSpace(input.Path) || string.IsNullOrWhiteSpace(input.Version))
                throw new InvalidDataException($"发版清单第 {i + 1} 项缺少固件路径或版本。");
            inputs[i] = input with { Path = Path.GetFullPath(input.Path, folder) };
        }
        return inputs;
    }

    // 先在同一目录完整写入，成功后再发布。Move 默认不允许覆盖并发创建的同名文件。
    internal static void WriteNew(string path, Action<string> write)
    {
        path = Path.GetFullPath(path);
        if (File.Exists(path) || Directory.Exists(path))
            throw new IOException($"目标已存在，未覆盖 {path}");
        string directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, $".{Guid.NewGuid():N}{Path.GetExtension(path)}");
        try
        {
            write(temp);
            File.Move(temp, path);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    public static string Fingerprint(ECDsa key) => Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));

    private static string KeyPath(ECDsa key)
    {
        var directory = Environment.GetEnvironmentVariable("STM32_OTA_KEY_DIR");
        if (string.IsNullOrWhiteSpace(directory))
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(profile))
                throw new IOException("无法确定 Windows 用户目录。");
            directory = Path.Combine(profile, "Documents", "Codex", "STM32-OTA-Signing");
        }
        return Path.Combine(directory, Fingerprint(key) + ".key");
    }

    internal static void StoreKey(ECDsa signingKey)
    {
        byte[] secret = signingKey.ExportPkcs8PrivateKey();
        try
        {
            byte[] encrypted = ProtectedData.Protect(secret, null, DataProtectionScope.CurrentUser);
            WriteNew(KeyPath(signingKey), temp => File.WriteAllBytes(temp, encrypted));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    internal static ECDsa LoadKey(ECDsa publicKey)
    {
        string path = KeyPath(publicKey);
        if (!File.Exists(path))
            throw new IOException("未找到与公钥对应的签名私钥，请切换至发版用户或用 import 恢复备份。");
        byte[] secret = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try
        {
            var key = ECDsa.Create();
            try
            {
                key.ImportPkcs8PrivateKey(secret, out int consumed);
                if (consumed != secret.Length)
                    throw new InvalidDataException("签名私钥格式无效。");
                EnsurePair(publicKey, key);
                return key;
            }
            catch
            {
                key.Dispose();
                throw;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    internal static void EnsurePair(ECDsa publicKey, ECDsa signingKey)
    {
        if (!publicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(signingKey.ExportSubjectPublicKeyInfo()))
            throw new InvalidDataException("签名私钥与指定的公钥不匹配。");
    }
}
