namespace Stm32Ota.Core;

public sealed class SimulatedUpgradeSession(string? failedNodeId = null) : IUpgradeSession
{
    private static readonly string[] Stages =
        ["进入 Bootloader", "模拟写入镜像", "模拟校验", "模拟重启并读取版本"];

    public async Task UpgradeAsync(
        UpgradeNode node, Action<string> report, CancellationToken cancellationToken)
    {
        foreach (string stage in Stages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            report(stage);
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(node.Id, failedNodeId, StringComparison.Ordinal))
            throw new IOException("模拟故障：复位后版本查询超时");
    }
}
