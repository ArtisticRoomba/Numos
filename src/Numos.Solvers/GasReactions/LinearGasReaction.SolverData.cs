using Numos.CoreSim;

namespace Numos.Solvers.GasReactions;

public readonly partial record struct LinearGasReaction
{
    internal void ValidateGasRegistry(IGasRegistry registry)
    {
        GasReactionData.ValidateNames(InputByName, registry);
        GasReactionData.ValidateNames(OutputByName, registry);
        GasReactionData.ValidateNames(OrderedSpeedFactors.Select(static factor => factor.Gas), registry, false);
    }

    internal ReactionRateFactors AppendGasData(GasRegistrySnapshot registry, GasReactionData[] data, int reactionId)
    {
        bool consumes = GasReactionData.AppendChanges(registry, data, reactionId, InputByName, OutputByName);
        List<(int GasId, ReadOnlyMemory<LinearSpeedFactor> Factors)> groups = [];
        int start = 0;
        while (start < OrderedSpeedFactors.Length)
        {
            string name = OrderedSpeedFactors[start].Gas.Name;
            int end = start + 1;
            while (end < OrderedSpeedFactors.Length && OrderedSpeedFactors[end].Gas.Name == name)
                end++;

            groups.Add((registry.GasIdToIndex(name), OrderedSpeedFactors.AsMemory(start, end - start)));
            start = end;
        }

        return new ReactionRateFactors(consumes, [.. groups], []);
    }
}