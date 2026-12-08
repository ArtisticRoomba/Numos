using Numos.CoreSim.Solvers.Pipeline;

namespace Numos.CoreSim;

/// <summary>
///     Connects the solver data of a simulation to the applied configuration that the solver data comes from.
/// </summary>
internal sealed class AtmosSolverConfigSnapshot
{
    private AtmosConfigSnapshot? _sourceConfig;

    /// <summary>
    ///     Gets the simulation's solver data. Every capture of a different configuration clears it, so values must be
    ///     caches a factory can rebuild from the configuration and authoritative state.
    /// </summary>
    /// <remarks>
    ///     The data lives here, not on the kernel, so it stays tied to the configuration it was built from.
    ///     Recapturing the same <see cref="AtmosConfigSnapshot" /> returns early, so the data survives from tick to
    ///     tick.
    /// </remarks>
    internal SolverDataStorage SolverData { get; } = new();

    /// <summary>
    ///     Records <paramref name="config" /> as the source of <see cref="SolverData" />. When
    ///     <paramref name="config" /> is a different object from the last capture, the method also clears the data.
    /// </summary>
    /// <param name="config">The applied configuration.</param>
    internal void Capture(AtmosConfigSnapshot config)
    {
        if (ReferenceEquals(config, _sourceConfig))
            return;

        SolverData.Clear();
        _sourceConfig = config;
    }
}
