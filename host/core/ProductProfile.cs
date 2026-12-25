namespace Stm32Ota.Core;

public sealed record UpgradeNode(
    string Id,
    string Chip,
    string Link,
    IReadOnlyList<UpgradeNode> Children,
    string? Name = null);

public sealed record ProductProfile(string Id, string Name, UpgradeNode Root, bool ShowDirectRoutes = false)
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
        new("ic1000-eg", "IC1000-EG（串口直连）",
            new("ic1000-eluent", "STM32F107", "串口", [], Name: "IC1000-EG")),
        new("ic1000-as160", "IC1000-AS160进样器",
            new("ic1000-as160", "STM32F103", "串口",
                [new("as160-tigger", "STM32F103", "CAN", [], Name: "Tigger 触发板")],
                Name: "IC1000-AS160进样器"), ShowDirectRoutes: true),
        new("ic1000-host", "IC1000-主控板", new("ic1000-host", "STM32F107", "串口",
            [
                new("ic1000-eluent", "STM32F107", "RS485", [], Name: "IC1000-EG"),
                new("ic1000-pump", "STM32F103", "RS485", [], Name: "IC1000-高压泵")
            ], Name: "IC1000-主控板"), ShowDirectRoutes: true),
        new("f429-network", "F429 网口多模块", new("429", "STM32F429", "以太网",
            Enumerable.Range(1, 4).Select(index => new UpgradeNode(
                $"407-{index:D2}", "STM32F407", "CAN",
                [
                    new($"407-{index:D2}/103-01", "STM32F103", "串口", []),
                    new($"407-{index:D2}/103-02", "STM32F103", "串口", [])
                ])).ToArray()))
    ]);
}
