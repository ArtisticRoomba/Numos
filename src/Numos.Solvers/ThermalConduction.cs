using Numos.CoreSim;
using Numos.Solvers.Transport;

namespace Numos.Solvers;

/// <summary>
///     The thermal rate and its step scale, which the thermal stages share.
/// </summary>
internal static class ThermalConduction
{
    /// <summary>
    ///     Gets the number of default thermal intervals in a gap of <paramref name="elapsedTicks" />.
    /// </summary>
    /// <returns>
    ///     Exactly 1 for a gap of one default interval, so a run at the default rate uses the configured values bit for
    ///     bit. A gap of 0 ticks also gives 1. Any other gap gives <c>elapsedTicks / defaultInterval</c>.
    /// </returns>
    internal static Scalar GetStepScale(long elapsedTicks, int tickRate)
    {
        int defaultInterval = Math.Max(1, tickRate / NumosStages.ThermalRunsPerSecond);
        if (elapsedTicks == 0 || elapsedTicks == defaultInterval)
            return 1f;

        Scalar scale = (float)((double)elapsedTicks / defaultInterval);
        return scale;
    }

    /// <summary>
    ///     Scales the configured thermal conductance to a run of <paramref name="stepScale" /> default thermal
    ///     intervals.
    /// </summary>
    /// <remarks>
    ///     At a scale of 1, the method returns the conductance with no change. A result that overflows becomes
    ///     <see cref="float.MaxValue" />, so the heat-capacity cap in
    ///     <see cref="TransportPhysics.LimitThermalConductance" /> sets the limit for each edge.
    /// </remarks>
    internal static JoulePerKelvin ScaleThermalConductance(JoulePerKelvin thermalConductance, Scalar stepScale)
    {
        if (stepScale == 1f)
            return thermalConductance;

        JoulePerKelvin scaled = MathF.Min(thermalConductance * stepScale, float.MaxValue);
        return scaled;
    }
}
