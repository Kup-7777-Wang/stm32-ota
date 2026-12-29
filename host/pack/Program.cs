using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Stm32Ota.Core;

Console.OutputEncoding = Encoding.UTF8;
if (args is [] or ["-h"] or ["--help"])
{
    Console.WriteLine("""
        STM32 OTA 离线固件包工具
          init   <public.pem>                              首次生成发版密钥
          create <public.pem> <release.json> <out.otapkg>   签名并验证固件包
          verify <public.pem> <package.otapkg>              只用公钥验证固件包
          export <public.pem> <backup.pem>                  用密码加密备份私钥
          import <public.pem> <backup.pem>                  向当前用户恢复对应私钥

        release.json 是数组，BIN 路径以 JSON 所在目录为准。例如
          [{"board":16,"node":103,"version":"1.0.3","path":"IC1000-PUMP.bin"}]
        各输出文件均不覆盖已有文件。只分发公钥和固件包，私钥备份请离线保管。
        """);
    return 0;
}

try
{
    if (args is ["init", string newPublicPath])
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        WriteNew(newPublicPath, temp =>
        {
            File.WriteAllText(temp, signingKey.ExportSubjectPublicKeyInfoPem());
            StoreKey(signingKey);
        });
        Console.WriteLine($"已生成公钥 {Path.GetFullPath(newPublicPath)}");
        Console.WriteLine($"公钥指纹 SHA-256 {Fingerprint(signingKey)}");
        Console.WriteLine("私钥仅当前 Windows 用户可用。请用 export 备份并离线保管。");
        return 0;
    }

    if (args is not (["create", _, _, _] or ["verify" or "export" or "import", _, _]))
    {
        Console.Error.WriteLine("命令或参数不正确，请使用 --help 查看用法。");
        return 2;
    }

    using var publicKey = ECDsa.Create();
    string pem = File.ReadAllText(args[1]).Trim();
    if (!PemEncoding.TryFind(pem, out var fields) || pem[fields.Label] != "PUBLIC KEY" ||
        pem[fields.Location].Length != pem.Length)
        throw new InvalidDataException("公钥文件必须只包含一个 PUBLIC KEY。");
    publicKey.ImportFromPem(pem);
    if (publicKey.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
        throw new InvalidDataException("公钥必须使用 ECDSA P-256。");
    Console.WriteLine($"公钥指纹 SHA-256 {Fingerprint(publicKey)}");

    switch (args[0])
    {
        case "verify":
            PrintDetails(FirmwarePackage.Read(args[2], publicKey));
            break;
        case "create":
            if (!Path.GetExtension(args[3]).Equals(".otapkg", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("固件包扩展名必须为 .otapkg。");
            var inputs = ReadRelease(args[2]);
            using (var signingKey = LoadKey(publicKey))
            {
                IReadOnlyList<PackagedFirmware> verified = [];
                WriteNew(args[3], temp =>
                {
                    FirmwarePackage.Create(temp, inputs, signingKey);
                    verified = FirmwarePackage.Read(temp, publicKey);
                });
                Console.WriteLine($"已生成固件包 {Path.GetFullPath(args[3])}");
                PrintDetails(verified);
            }
            break;
        case "export":
        case "import":
            TransferBackup(publicKey, args[2], export: args[0] == "export");
            break;
    }
    return 0;
}
catch (JsonException error)
{
    Console.Error.WriteLine($"发版清单格式错误，检查 {error.Path ?? "$"} 的 board、node、version 和 path。");
    return 1;
}
catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
    or CryptographicException or ArgumentException or InvalidOperationException or NotSupportedException
    or OperationCanceledException or FormatException)
{
    Console.Error.WriteLine($"操作失败。{error.Message}");
    return 1;
}

static FirmwareInput[] ReadRelease(string path)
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

static void PrintDetails(IReadOnlyList<PackagedFirmware> images)
{
    Console.WriteLine($"固件包验证通过，共 {images.Count} 个模块。");
    foreach (var image in images)
    {
        Console.WriteLine($"底板 {image.Board} · 节点 {image.Node} · {image.FileName} · 发布 {image.Version} · APP {image.AppVersion} · {image.Size} 字节");
        Console.WriteLine($"  CRC32 {image.Crc32} · SHA-256 {image.Sha256}");
    }
}

// 先在同一目录完整写入，成功后再发布。Move 默认不允许覆盖并发创建的同名文件。
static void WriteNew(string path, Action<string> write)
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

static string Fingerprint(ECDsa key) => Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));

static string KeyPath(ECDsa key)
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

static void StoreKey(ECDsa signingKey)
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

static ECDsa LoadKey(ECDsa publicKey)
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

static void EnsurePair(ECDsa publicKey, ECDsa signingKey)
{
    if (!publicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(signingKey.ExportSubjectPublicKeyInfo()))
        throw new InvalidDataException("签名私钥与指定的公钥不匹配。");
}

static void TransferBackup(ECDsa publicKey, string path, bool export)
{
    if (Console.IsInputRedirected)
        throw new InvalidOperationException("备份和恢复仅支持在交互式终端输入密码。");
    Span<char> password = stackalloc char[256];
    Span<char> confirm = stackalloc char[256];
    try
    {
        int length = ReadPassword(password, "请输入备份密码");
        if (export)
        {
            if (length < 12)
                throw new InvalidDataException("请使用至少 12 个字符的备份密码。");
            int count = ReadPassword(confirm, "请再次输入备份密码");
            if (!password[..length].SequenceEqual(confirm[..count]))
                throw new InvalidDataException("两次输入的密码不一致。");
            using var key = LoadKey(publicKey);
            var pbe = new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000);
            string encrypted = key.ExportEncryptedPkcs8PrivateKeyPem(password[..length], pbe);
            WriteNew(path, temp => File.WriteAllText(temp, encrypted));
            Console.WriteLine("私钥已加密备份。请离线保管备份，并单独保存密码。");
        }
        else
        {
            using var key = ECDsa.Create();
            key.ImportFromEncryptedPem(File.ReadAllText(path), password[..length]);
            EnsurePair(publicKey, key);
            StoreKey(key);
            Console.WriteLine("已为当前 Windows 用户恢复签名私钥。");
        }
    }
    finally
    {
        password.Clear();
        confirm.Clear();
    }
}

static int ReadPassword(Span<char> buffer, string prompt)
{
    Console.Write($"{prompt}（不回显） ");
    int count = 0;
    while (true)
    {
        ConsoleKeyInfo input = Console.ReadKey(intercept: true);
        if (input.Key == ConsoleKey.Enter)
        {
            Console.WriteLine();
            return count;
        }
        if (input.Key == ConsoleKey.Escape)
            throw new OperationCanceledException("已取消。");
        if (input.Key == ConsoleKey.Backspace && count > 0)
            count--;
        else if (!char.IsControl(input.KeyChar))
        {
            if (count == buffer.Length)
                throw new InvalidDataException($"密码最多为 {buffer.Length} 个字符。");
            buffer[count++] = input.KeyChar;
        }
    }
}
