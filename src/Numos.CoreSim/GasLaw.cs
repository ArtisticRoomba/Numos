namespace Numos.CoreSim;

/// <summary>
///     The ideal-gas law, <c>P = nRT/V</c>, for each pressure that <c>Numos.CoreSim</c> writes or reports.
/// </summary>
internal static class GasLaw
{
    /// <summary>
    ///     Returns <c>moles · T · R/V</c>.
    /// </summary>
    /// <remarks>
    ///     The caller validates the temperature first. The product keeps this order, because a pressure cache that one
    ///     path writes must agree bit for bit with the pressure that a different path calculates.
    /// </remarks>
    internal static Pascal Pressure(
        Mole moles, Kelvin validatedTemperature, PascalPerMoleKelvin pressurePerMoleKelvin)
    {
        return moles * validatedTemperature * pressurePerMoleKelvin;
    }
}
