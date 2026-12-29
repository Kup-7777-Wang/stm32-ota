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

if (args is ["probe-f103" or "info-f103" or "identify-f103" or "identify-f107" or "run-f107", string portName])
{
    try
    {
        string result = args[0] switch
        {
            "identify-f103" => F103SerialProbe.Identify(portName).ToString(),
            "identify-f107" => F103SerialProbe.Identify(portName, chip: OtaChip.STM32F107).ToString(),
            "info-f103" => F103SerialProbe.ReadInfo(portName).ToString(),
            "run-f107" => FormatF107Launch(F103SerialProbe.RunApp(portName, BoardType.Ic1000Host, expectedNode: 107)),
            _ => F103SerialProbe.Check(portName)
        };
        Console.WriteLine(result);
        return 0;
    }
    catch (Exception error) when (error is IOException or InvalidDataException
        or ArgumentException or PlatformNotSupportedException)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}

if (args is ["probe-pump-via-host", _] or ["upgrade-pump-via-host", _, _])
    return RunAddressedOta(args[1], args.Length == 3 ? args[2] : null);

if (args is ["upgrade-eg-rs485", string egPort, string egImage])
    return RunAddressedOta(egPort, egImage, egDirect: true);

if (args is ["hold-f107-boot", string bootPort])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    try
    {
        Console.WriteLine(F103SerialProbe.CaptureBootloader(
            bootPort, BoardType.Ic1000Host, expectedNode: 107, cancellationToken: timeout.Token));
        return 0;
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("30 秒内未锁定主控板 Bootloader。可复位主控板后重试。");
        return 1;
    }
    catch (Exception error) when (error is IOException or InvalidDataException
        or ArgumentException or PlatformNotSupportedException)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}

if (args is ["check-f107" or "write-f107", string hostPort, string hostImage])
{
    try
    {
        if (args[0] == "write-f107")
            return WriteImage(hostPort, BoardType.Ic1000Host, hostImage, expectedNode: 107);

        Console.WriteLine(F103SerialProbe.CheckImage(hostPort, BoardType.Ic1000Host, hostImage, expectedNode: 107));
        return 0;
    }
    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or PlatformNotSupportedException)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}

if (args is ["check-f103" or "write-f103", string checkPort, string board, string imagePath])
{
    if (!ushort.TryParse(board, out ushort boardNumber))
    {
        Console.Error.WriteLine("请输入底板枚举的十进制编号。");
        return 2;
    }

    try
    {
        if (args[0] == "write-f103")
            return WriteImage(checkPort, (BoardType)boardNumber, imagePath);

        Console.WriteLine(F103SerialProbe.CheckImage(checkPort, (BoardType)boardNumber, imagePath));
        return 0;
    }
    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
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

static string FormatF107Launch(F103ImageInfo image) =>
    $"RUN_APP 已应答 · 镜像 {image.Size:N0} 字节 · CRC32 {image.Crc32:X8}";

static int RunAddressedOta(string port, string? image, bool egDirect = false)
{
    using var cancellation = new CancellationTokenSource();
    void CancelRelay(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        cancellation.Cancel();
    }

    Console.CancelKeyPress += CancelRelay;
    try
    {
        if (image is null)
        {
            F103DetectedDevice device = F103SerialProbe.DiscoverPumpViaHost(port, cancellation.Token);
            string mode = device.InBootloader ? $"Bootloader {device.BootInfo?.BootloaderVersion}" : $"APP {device.AppVersion}";
            Console.WriteLine($"IC1000-高压泵 · 底板 {(ushort)device.Board} · 节点 {device.NodeId} · {mode} · UID {device.Uid}");
            return 0;
        }
        Console.WriteLine(egDirect ? $"RS485 直连升级 EG · {port} · 9600 / 8N1 · 底板 11 · 节点 108"
            : $"经主控板升级泵板 · {port} · 底板 16 · 节点 103");
        void ReportProgress(uint done, uint total)
        {
            if (done % 2048 == 0 || done == total)
                Console.WriteLine($"已写入 {done:N0} / {total:N0} 字节");
        }
        F103ImageCheckResult result = egDirect
            ? F103SerialProbe.UpgradeEgRs485(port, image, ReportProgress, cancellation.Token)
            : F103SerialProbe.UpgradePumpViaHost(port, image, ReportProgress, cancellation.Token);
        Console.WriteLine($"Flash 回读校验通过 · 镜像 {result.Image.Size:N0} 字节 · CRC32 {result.Image.Crc32:X8}");
        Console.WriteLine($"DATA 块上限 {result.DataBlockSize} 字节");
        if (result.AppLaunch is F103AppLaunchResult launch)
        {
            Console.WriteLine(launch.Summary);
            return launch.Status is F103AppStatus.Running or F103AppStatus.VersionMatched ? 0 : 1;
        }
        return 1;
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
    {
        Console.Error.WriteLine(egDirect ? "已取消 EG 升级。" : "已取消泵板升级。");
        return 130;
    }
    catch (Exception error) when (error is IOException or InvalidDataException or
        UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
    finally
    {
        Console.CancelKeyPress -= CancelRelay;
    }
}

static int WriteImage(string port, BoardType board, string imagePath, ushort? expectedNode = null)
{
    using var cancellation = new CancellationTokenSource();
    void CancelWrite(object? sender, ConsoleCancelEventArgs args)
    {
        args.Cancel = true;
        cancellation.Cancel();
    }

    Console.CancelKeyPress += CancelWrite;
    try
    {
        Console.WriteLine($"准备写入镜像区 · {port} · 底板 {(ushort)board}");
        F103ImageCheckResult result = F103SerialProbe.WriteImage(port, board, imagePath, (done, total) =>
        {
            if (done % 2048 == 0 || done == total)
                Console.WriteLine($"已写入 {done:N0} / {total:N0} 字节");
        }, cancellation.Token, expectedNode: expectedNode);

        Console.WriteLine($"Flash 回读校验通过 · 模块 {result.Device.NodeId} · 底板 {board.GetDisplayName()}");
        Console.WriteLine($"镜像 {result.Image.Size:N0} 字节 · CRC32 {result.Image.Crc32:X8}");
        Console.WriteLine($"DATA 块上限 {result.DataBlockSize} 字节");
        return 0;
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("已取消写入，可重新发起升级。");
        return 130;
    }
    finally
    {
        Console.CancelKeyPress -= CancelWrite;
    }
}

static void PrintUsage() =>
    Console.WriteLine("""
        Stm32Ota.Cli
          ports
          probe-f103 <COM>
          info-f103 <COM>
          identify-f103 <COM>
          check-f103 <COM> <board-type> <image.bin>
          write-f103 <COM> <board-type> <image.bin>
          identify-f107 <COM>
          check-f107 <COM> <image.bin>
          write-f107 <COM> <image.bin>
          run-f107 <COM>
          hold-f107-boot <COM>
          probe-pump-via-host <COM>
          upgrade-pump-via-host <COM> <image.bin>
          upgrade-eg-rs485 <COM> <image.bin>
          profiles
          plan <profile>
          simulate <profile> [--fail <node>]
        """);

sealed class ConsoleUpgradeProgress : IProgress<UpgradeUpdate>
{
    public void Report(UpgradeUpdate update) =>
        Console.WriteLine($"[{update.NodeId}] {update.Status,-9} {update.Message}");
}
