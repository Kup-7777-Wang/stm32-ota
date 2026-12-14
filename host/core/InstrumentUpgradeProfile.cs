namespace Stm32Ota.Core;

public sealed record InstrumentModule(string NodeId, ushort Address, BoardType Board, string FirmwareName);

public sealed record InstrumentUpgradeStep(UpgradeStep Step, InstrumentModule Module);

/// <summary>The fixed board and firmware slots of a physical instrument.</summary>
public sealed class InstrumentUpgradeProfile
{
    private static readonly InstrumentUpgradeProfile Ic1000Pump = new(
        "IC1000-PUMP",
        new ProductProfile("ic1000-pump", "IC1000-PUMP", new UpgradeNode("103", "STM32F103", "串口", [])),
        [new("103", 103, BoardType.Ic1000HighPressurePump, "IC1000-PUMP.bin")]);

    public string Model { get; }
    public InstrumentModule EntryModule { get; }
    public IReadOnlyList<InstrumentUpgradeStep> Steps { get; }

    private InstrumentUpgradeProfile(string model, ProductProfile topology, IReadOnlyList<InstrumentModule> modules)
    {
        Model = model;
        var byNode = modules.ToDictionary(module => module.NodeId, StringComparer.Ordinal);
        EntryModule = byNode[topology.Root.Id];
        Steps = Array.AsReadOnly(UpgradePlan.Build(topology)
            .Select(step => new InstrumentUpgradeStep(step, byNode[step.Node.Id])).ToArray());
    }

    public static InstrumentUpgradeProfile? FindByEntryBoard(BoardType board) =>
        board == Ic1000Pump.EntryModule.Board ? Ic1000Pump : null;

    public IReadOnlyDictionary<string, string> FindFirmwareFiles(string folder)
    {
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (InstrumentUpgradeStep step in Steps)
        {
            string path = Path.Combine(folder, step.Module.FirmwareName);
            if (File.Exists(path))
                paths.Add(step.Module.NodeId, path);
        }
        return paths;
    }
}
