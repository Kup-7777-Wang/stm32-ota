namespace Stm32Ota.Core;

public sealed record UpgradeStep(UpgradeNode Node, string Route);

public static class UpgradePlan
{
    public static IReadOnlyList<UpgradeStep> Build(ProductProfile profile)
    {
        var steps = new List<UpgradeStep>();
        var addresses = new HashSet<string>(StringComparer.Ordinal);
        Visit(profile.Root, "PC");
        return steps.AsReadOnly();

        void Visit(UpgradeNode node, string parentRoute)
        {
            if (!addresses.Add(node.Id))
                throw new ArgumentException($"拓扑中的节点地址重复：{node.Id}", nameof(profile));

            string route = $"{parentRoute} → {node.Id}";
            foreach (UpgradeNode child in node.Children)
                Visit(child, route);

            steps.Add(new UpgradeStep(node, route));
        }
    }
}
