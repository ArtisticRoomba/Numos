using Numos.CoreSim;

namespace Numos.Solvers.GasReactions;

public readonly partial record struct StandardGasReaction
{
    internal void ValidateGasRegistry(IGasRegistry registry)
    {
        GasReactionData.ValidateNames(InputByName, registry);
        GasReactionData.ValidateNames(OutputByName, registry);
        GasReactionData.ValidateNames(SpeedFactorsByName, registry);
    }

    internal ReactionRateFactors AppendGasData(GasRegistrySnapshot registry, GasReactionData[] data, int reactionId)
    {
        bool consumes = GasReactionData.AppendChanges(registry, data, reactionId, InputByName, OutputByName);
        var factors = new (int GasId, float Exponent)[SpeedFactorsByName.Length];
        for (int i = 0; i < factors.Length; i++)
        {
            var factor = SpeedFactorsByName[i];
            factors[i] = (registry.GasIdToIndex(factor.Key.Name), factor.Value);
        }

        return new ReactionRateFactors(consumes, [], factors);
    }
}