namespace Stm32Ota.Core;

public enum UpgradeStatus
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Blocked,
    Cancelled
}

public sealed record UpgradeUpdate(string NodeId, UpgradeStatus Status, string Message);

/// <summary>Executes an upgrade and completes after the target reports the expected version.</summary>
public interface IUpgradeSession
{
    Task UpgradeAsync(UpgradeNode node, Action<string> report, CancellationToken cancellationToken);
}

public sealed class UpgradeRunner(IUpgradeSession session)
{
    public async Task<IReadOnlyDictionary<string, UpgradeStatus>> RunAsync(
        ProductProfile profile,
        IProgress<UpgradeUpdate> progress,
        CancellationToken cancellationToken)
    {
        var results = new Dictionary<string, UpgradeStatus>(StringComparer.Ordinal);

        foreach (UpgradeStep step in UpgradePlan.Build(profile))
        {
            UpgradeNode node = step.Node;
            if (cancellationToken.IsCancellationRequested)
            {
                Complete(UpgradeStatus.Cancelled, "升级已取消");
                continue;
            }

            if (node.Children.Any(child => results[child.Id] != UpgradeStatus.Succeeded))
            {
                Complete(UpgradeStatus.Blocked, "等待下游模块升级成功");
                continue;
            }

            Report(UpgradeStatus.Running, "开始升级");
            try
            {
                await session.UpgradeAsync(node, message => Report(UpgradeStatus.Running, message),
                    cancellationToken).ConfigureAwait(false);
                Complete(UpgradeStatus.Succeeded, "已确认新版本");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Complete(UpgradeStatus.Cancelled, "升级已取消");
            }
            catch (IOException error)
            {
                Complete(UpgradeStatus.Failed, error.Message);
            }

            void Complete(UpgradeStatus status, string message)
            {
                results.Add(node.Id, status);
                Report(status, message);
            }

            void Report(UpgradeStatus status, string message) =>
                progress.Report(new UpgradeUpdate(node.Id, status, message));
        }

        return new System.Collections.ObjectModel.ReadOnlyDictionary<string, UpgradeStatus>(results);
    }
}
