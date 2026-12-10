namespace Stm32Ota.Core;

public sealed record UpgradeNode(
    string Id,
    string Chip,
    string Link,
    IReadOnlyList<UpgradeNode> Children);

public sealed record ProductProfile(string Id, string Name, UpgradeNode Root)
{
    public override string ToString() => Name;
}

public static class ProductProfiles
{
    public static IReadOnlyList<ProductProfile> All { get; } = Array.AsReadOnly<ProductProfile>(
    [
        new("f103", "F103 串口单板", new("103", "STM32F103", "串口", [])),
        new("dual-f107", "双 F107 串口", new("107-01", "STM32F107", "串口",
            [new("107-02", "STM32F107", "串口", [])])),
        new("f429-network", "F429 网口多模块", new("429", "STM32F429", "以太网",
            Enumerable.Range(1, 4).Select(index => new UpgradeNode(
                $"407-{index:D2}", "STM32F407", "CAN",
                [
                    new($"407-{index:D2}/103-01", "STM32F103", "串口", []),
                    new($"407-{index:D2}/103-02", "STM32F103", "串口", [])
                ])).ToArray()))
    ]);
}
