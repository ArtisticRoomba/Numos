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

    internal void AppendGasData(GasReactionData data, int reactionId)
    {
        data.SetChanges(reactionId, InputByName, OutputByName);
        // Gas-name order is handled by the solver; multiple factors for this gas retain their canonical order.
        data.LinearFactors[reactionId] = OrderedSpeedFactors.Where(factor => factor.Gas.Name == data.GasName).ToArray();
    }
}