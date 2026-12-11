using System.ComponentModel;
using System.Text;
using Stm32Ota.Core;

Console.OutputEncoding = Encoding.UTF8;
if (args is [] or ["--help"] or ["-h"])
{
    PrintUsage();
    return 0;
}

if (args is ["ports"])
{
    try
    {
        string[] ports = SerialPortDiscovery.GetPortNames();
        if (ports.Length == 0)
            Console.WriteLine("未检测到串口。");
        foreach (string port in ports)
            Console.WriteLine(port);
        return 0;
    }
    catch (Exception error) when (error is Win32Exception or PlatformNotSupportedException)
    {
        Console.Error.WriteLine($"无法读取串口列表：{error.Message}");
        return 1;
    }
}

if (args is ["probe-f103" or "info-f103", string portName])
{
    try
    {
        Console.WriteLine(args[0] == "info-f103"
            ? F103SerialProbe.ReadInfo(portName).ToString()
            : F103SerialProbe.Check(portName));
        return 0;
    }
    catch (Exception error) when (error is IOException or InvalidDataException
        or ArgumentException or PlatformNotSupportedException)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}

if (args is ["profiles"])
{
    foreach (ProductProfile profile in ProductProfiles.All)
        Console.WriteLine($"{profile.Id,-14} {profile.Name}");
    return 0;
}

bool isPlan = args is ["plan", _];
bool isSimulation = args is ["simulate", _] or ["simulate", _, "--fail", _];
if (!isPlan && !isSimulation)
{
    PrintUsage();
    return 2;
}

ProductProfile? selected = ProductProfiles.All.FirstOrDefault(profile => profile.Id == args[1]);
if (selected is null)
{
    Console.Error.WriteLine($"未知拓扑：{args[1]}。运行 profiles 查看可用拓扑。");
    return 2;
}

IReadOnlyList<UpgradeStep> plan = UpgradePlan.Build(selected);
if (isPlan)
{
    for (int i = 0; i < plan.Count; i++)
        Console.WriteLine($"{i + 1,2}. {plan[i].Route} | {plan[i].Node.Chip} | {plan[i].Node.Link}");
    return 0;
}

string? failedNodeId = args.Length == 4 ? args[3] : null;
if (failedNodeId is not null && plan.All(step => step.Node.Id != failedNodeId))
{
    Console.Error.WriteLine($"拓扑中没有节点：{failedNodeId}");
    return 2;
}

Console.WriteLine($"离线模拟 · {selected.Name} · {plan.Count} 个模块");
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += Cancel;
try
{
    var runner = new UpgradeRunner(new SimulatedUpgradeSession(failedNodeId));
    var results = await runner.RunAsync(selected, new ConsoleUpgradeProgress(), cancellation.Token);
    var counts = results.Values.GroupBy(status => status);
    Console.WriteLine(string.Join("  ", counts.Select(group => $"{group.Key}: {group.Count()}")));
    if (results.Values.Contains(UpgradeStatus.Cancelled))
        return 130;
    return results.Values.All(status => status == UpgradeStatus.Succeeded) ? 0 : 1;
}
finally
{
    Console.CancelKeyPress -= Cancel;
}

void Cancel(object? sender, ConsoleCancelEventArgs eventArgs)
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
}

static void PrintUsage() =>
    Console.WriteLine("""
        Stm32Ota.Cli
          ports
          probe-f103 <COM>
          info-f103 <COM>
          profiles
          plan <profile>
          simulate <profile> [--fail <node>]
        """);

sealed class ConsoleUpgradeProgress : IProgress<UpgradeUpdate>
{
    public void Report(UpgradeUpdate update) =>
        Console.WriteLine($"[{update.NodeId}] {update.Status,-9} {update.Message}");
}
