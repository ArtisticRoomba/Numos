namespace Numos.CoreSim;

/// <summary>
///     The ideal-gas law, <c>P = nRT/V</c>, for every pressure that <c>Numos.CoreSim</c> writes or reports.
/// </summary>
internal static class GasLaw
{
    /// <summary>
    ///     Returns <c>moles · T · R/V</c>.
    /// </summary>
    /// <remarks>
    ///     The caller validates the temperature first. The product keeps this order, because a pressure cache
    ///     written by one path must match bit for bit the pressure that another path computes.
    /// </remarks>
    internal static Pascal Pressure(
        Mole moles, Kelvin validatedTemperature, PascalPerMoleKelvin pressurePerMoleKelvin)
    {
        return moles * validatedTemperature * pressurePerMoleKelvin;
    }
}
