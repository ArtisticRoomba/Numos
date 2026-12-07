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

    internal void AppendGasData(GasReactionData data, int reactionId)
    {
        data.SetChanges(reactionId, InputByName, OutputByName);
        foreach (KeyValuePair<GasProperties, float> factor in SpeedFactorsByName)
        {
            if (factor.Key.Name == data.GasName)
                data.StandardExponents[reactionId] = factor.Value;
        }
    }
}