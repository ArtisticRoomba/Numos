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
        // The solver puts the gases in name order. The factors of this gas keep their canonical order.
        data.LinearFactors[reactionId] = OrderedSpeedFactors.Where(factor => factor.Gas.Name == data.GasName).ToArray();
    }
}