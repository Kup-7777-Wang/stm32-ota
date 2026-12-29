namespace Stm32Ota.Core;

public sealed record F103ImageInfo(uint Size, uint Crc32)
{
    private const int MinImageSize = 8;
    private const int MaxReadSize = 1024 * 1024;

    public static F103ImageInfo Read(string path) => Calculate(ReadImage(path));

    internal static byte[] ReadImage(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".bin", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 .bin 镜像。");

        using FileStream file = File.OpenRead(path);
        if (file.Length is < MinImageSize or > MaxReadSize)
            throw new InvalidDataException("预检文件大小必须介于 8 字节和 1 MiB 之间。");

        var image = new byte[(int)file.Length];
        file.ReadExactly(image);
        if (file.ReadByte() != -1)
            throw new InvalidDataException("读取镜像期间文件大小发生变化。");

        return image;
    }

    internal static F103ImageInfo Calculate(ReadOnlySpan<byte> image)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte value in image)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xEDB88320);
        }

        return new F103ImageInfo((uint)image.Length, crc ^ 0xFFFFFFFF);
    }
}

public sealed record F103ImageCheckResult(F103DeviceIdentity Device, F103ImageInfo Image, uint Capacity)
{
    public F103AppLaunchResult? AppLaunch { get; init; }
    public int? DataBlockSize { get; init; }

    public override string ToString() =>
        $"升级预检通过 · {Device}\n" +
        $"镜像 {Image.Size:N0} / {Capacity:N0} 字节 · CRC32 {Image.Crc32:X8}";
}
