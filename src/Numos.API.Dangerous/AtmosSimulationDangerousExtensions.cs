using JetBrains.Annotations;

namespace Numos.API.Dangerous;

/// <summary>
///     Opt-in entry point for the low-level <see cref="AtmosSimulation" /> APIs.
/// </summary>
public static class AtmosSimulationDangerousExtensions
{
    /// <summary>
    ///     Opens the low-level API for <paramref name="simulation" />.
    /// </summary>
    /// <param name="simulation">The simulation to access.</param>
    /// <returns>
    ///     A wrapper for the unrecorded APIs. The method does not change simulation state when it makes the wrapper.
    ///     <see cref="AtmosDangerousApi" /> gives the effects on recording and replay.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="simulation" /> is <see langword="null" />.</exception>
    [PublicAPI]
    public static AtmosDangerousApi Dangerous(this AtmosSimulation simulation)
    {
        ArgumentNullException.ThrowIfNull(simulation);
        return new AtmosDangerousApi(simulation);
    }
}