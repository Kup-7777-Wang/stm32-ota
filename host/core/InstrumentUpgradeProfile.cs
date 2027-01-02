namespace Stm32Ota.Core;

public sealed record InstrumentModule(string NodeId, ushort Address, BoardType Board, string FirmwareName)
{
    public bool AcceptsFileName(string name) =>
        name.Equals(FirmwareName, StringComparison.OrdinalIgnoreCase) ||
        (Address == BootInfoFrame.TiggerNode && name.Equals("AS160-Tigger.bin", StringComparison.OrdinalIgnoreCase));
}

public sealed record InstrumentUpgradeStep(UpgradeStep Step, InstrumentModule Module);

/// <summary>The currently available board and firmware slots of a physical instrument.</summary>
public sealed class InstrumentUpgradeProfile
{
    private static readonly InstrumentUpgradeProfile Ic1000Pump = new(
        "IC1000-PUMP",
        new ProductProfile("ic1000-pump", "IC1000-PUMP", new UpgradeNode("103", "STM32F103", "串口", [])),
        [new("103", 103, BoardType.Ic1000HighPressurePump, "IC1000-PUMP.bin")]);

    private static readonly InstrumentModule EgModule =
        new("ic1000-eluent", BootInfoFrame.EgNode, BoardType.Ic1000Generator, "IC1000-EG.bin");

    private static readonly InstrumentUpgradeProfile Ic1000Eg = new(
        "IC1000-EG",
        ProductProfiles.All.Single(profile => profile.Id == "ic1000-eg"),
        [EgModule]);

    private static readonly InstrumentUpgradeProfile Ic1000As160 = new(
        "IC1000-AS160进样器",
        ProductProfiles.All.Single(profile => profile.Id == "ic1000-as160"),
        [
            new("ic1000-as160", BootInfoFrame.As160Node, BoardType.Ic1000As160Sampler, "IC1000-AS160.bin"),
            new("as160-tigger", BootInfoFrame.TiggerNode, BoardType.Ic1000As160Sampler, "IC1000-AS160-Tigger.bin")
        ]);

    private static readonly InstrumentUpgradeProfile Ic1000Host = new(
        "IC1000-主控板",
        ProductProfiles.All.Single(profile => profile.Id == "ic1000-host"),
        [
            new("ic1000-host", 107, BoardType.Ic1000Host, "IC1000-HOST.bin"),
            new("ic1000-pump", BootInfoFrame.PumpRelayNode, BoardType.Ic1000HighPressurePump, "IC1000-PUMP.bin"),
            EgModule
        ]);

    private static readonly InstrumentUpgradeProfile Ic2000Middle = new(
        "IC2000-中位机",
        ProductProfiles.All.Single(profile => profile.Id == "f429-network"),
        [
            new("ic2000-middle", Ic2000Image.GatewayNode, BoardType.Ic2000MidController, "IC2000-MIDDLE.bin"),
            new("ic2000-pillar", Ic2000Image.PillarNode, BoardType.Ic2000ColumnOven, "IC2000-PILLARBOX.bin")
        ]);

    public string Model { get; }
    public InstrumentModule EntryModule { get; }
    public IReadOnlyList<InstrumentUpgradeStep> Steps { get; }

    private InstrumentUpgradeProfile(string model, ProductProfile topology, IReadOnlyList<InstrumentModule> modules)
    {
        Model = model;
        var byNode = modules.ToDictionary(module => module.NodeId, StringComparer.Ordinal);
        EntryModule = byNode[topology.Root.Id];
        Steps = Array.AsReadOnly(UpgradePlan.Build(topology)
            .Where(step => byNode.ContainsKey(step.Node.Id))
            .Select(step => new InstrumentUpgradeStep(step, byNode[step.Node.Id])).ToArray());
    }

    public static InstrumentUpgradeProfile? FindByEntryBoard(BoardType board) => board switch
    {
        BoardType.Ic1000HighPressurePump => Ic1000Pump,
        BoardType.Ic1000Host => Ic1000Host,
        BoardType.Ic1000Generator => Ic1000Eg,
        BoardType.Ic1000As160Sampler => Ic1000As160,
        BoardType.Ic2000MidController => Ic2000Middle,
        _ => null
    };

    internal static InstrumentUpgradeStep? FindModule(BoardType board, ushort node)
    {
        // The column oven is addressed through the gateway, never as a PC entry point.
        var profile = board == BoardType.Ic2000ColumnOven ? Ic2000Middle : FindByEntryBoard(board);
        return profile?.Steps.SingleOrDefault(s => s.Module.Board == board && s.Module.Address == node);
    }

    public IReadOnlyDictionary<string, string> FindFirmwareFiles(string folder)
    {
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (InstrumentUpgradeStep step in Steps)
        {
            string path = Path.Combine(folder, step.Module.FirmwareName);
            if (!File.Exists(path) && step.Module.Address == BootInfoFrame.TiggerNode)
                path = Path.Combine(folder, "AS160-Tigger.bin");
            if (File.Exists(path))
                paths.Add(step.Module.NodeId, path);
        }
        return paths;
    }
}
