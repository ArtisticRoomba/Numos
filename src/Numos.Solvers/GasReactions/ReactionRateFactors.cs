namespace Numos.Solvers.GasReactions;

/// <summary>
///     Stores one reaction's factors in ordinal gas name order, independent of the registry indices.
/// </summary>
internal readonly struct ReactionRateFactors(
    bool consumesAnything,
    (int GasId, ReadOnlyMemory<LinearGasReaction.LinearSpeedFactor> Factors)[] linear,
    (int GasId, float Exponent)[] standard)
{
    internal bool ConsumesAnything { get; } = consumesAnything;

    internal ConcentrationPerSecond64 Apply(
        ReadOnlySpan<Mole> mixture, CubicMetre volume, ConcentrationPerSecond64 speed)
    {
        foreach (var (gasId, factors) in linear)
        {
            MolePerCubicMetre concentration = (MolePerCubicMetre)((Mole64)mixture[gasId] / volume);
            foreach (var factor in factors.Span)
            {
                speed = LinearGasReaction.ApplyFactor(speed, factor.GetFactor(concentration));
                if (speed == 0)
                    break;
            }
        }

        // A negative exponent on a trace gas can push the rate past float range. The solver caps the
        // extent after the last factor because a later factor can bring the rate back into range.
        foreach (var (gasId, exponent) in standard)
        {
            speed = StandardGasReaction.ApplyExponent(speed, (Mole64)mixture[gasId] / volume, exponent);
            if (speed == 0)
                return 0;
        }

        return speed;
    }
}
