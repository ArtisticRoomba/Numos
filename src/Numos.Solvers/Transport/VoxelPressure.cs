using System.Diagnostics;
using Numos.CoreSim;
using Numos.Maths;

namespace Numos.Solvers.Transport;

/// <summary>
///     The ideal-gas pressure of a voxel, <c>P = nRT/V</c>.
/// </summary>
internal static class VoxelPressure
{
    /// <summary>
    ///     Returns <c>moles · T · R/V</c> with the validated temperature and the configured voxel volume.
    /// </summary>
    internal static Pascal Calculate(TransportConfig config, Mole moles, Kelvin temperature)
    {
        return Calculate(config, moles, temperature, config.PressurePerMoleKelvin);
    }

    /// <summary>
    ///     Returns <c>moles · T · R/V</c> with the validated temperature and a cell's own <c>R / V</c>, through
    ///     <see cref="AtmosConfigSnapshot.CalculatePressure(Mole, Kelvin, PascalPerMoleKelvin)" />.
    /// </summary>
    internal static Pascal Calculate(
        TransportConfig config, Mole moles, Kelvin temperature, PascalPerMoleKelvin pressurePerMoleKelvin)
    {
        Debug.Assert(float.IsFinite(moles) && moles >= 0f);
        return config.Source.CalculatePressure(moles, temperature, pressurePerMoleKelvin);
    }
}
