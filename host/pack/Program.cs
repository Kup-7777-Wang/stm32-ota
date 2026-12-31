using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Stm32Ota.Pack.PackageSigner;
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

    using var publicKey = ReadPublicKey(File.ReadAllText(args[1]));
    Console.WriteLine($"公钥指纹 SHA-256 {Fingerprint(publicKey)}");

    switch (args[0])
    {
        case "verify":
            PrintDetails(FirmwarePackage.Read(args[2], publicKey));
            break;
        case "create":
            var verified = Create(publicKey, ReadRelease(args[2]), args[3]);
            Console.WriteLine($"已生成固件包 {Path.GetFullPath(args[3])}");
            PrintDetails(verified);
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

static void PrintDetails(IReadOnlyList<PackagedFirmware> images)
{
    Console.WriteLine($"固件包验证通过，共 {images.Count} 个模块。");
    foreach (var image in images)
    {
        Console.WriteLine($"底板 {image.Board} · 节点 {image.Node} · {image.FileName} · 发布 {image.Version} · APP {image.AppVersion} · {image.Size} 字节");
        Console.WriteLine($"  CRC32 {image.Crc32} · SHA-256 {image.Sha256}");
    }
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
