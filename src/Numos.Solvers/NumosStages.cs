using Numos.API;

namespace Numos.Solvers;

/// <summary>
///     Holds the names and default rates of the stages in <c>Numos.Solvers</c>.
/// </summary>
/// <remarks>
///     Each stage here is an ordinary registered stage. A host can disable, replace, or change the order of each of
///     them with <see cref="AtmosWorldSolverPipeline" />, as it can with its own custom stage.
/// </remarks>
public static class NumosStages
{
    /// <summary>
    ///     The default runs per second of the gas transport and reaction stages.
    /// </summary>
    public const int GasRunsPerSecond = 20;

    /// <summary>
    ///     The default runs per second of the thermal stages. The configured conductance and condensation rate factor
    ///     apply to one run at this rate.
    /// </summary>
    public const int ThermalRunsPerSecond = 10;

    /// <summary>
    ///     The default runs per second of the <see cref="EulerFlow" /> stage.
    /// </summary>
    /// <remarks>
    ///     Each call has the cost of a gather and a write-back, and it rounds its CFL substep count up. At 960 Hz, a
    ///     run on each tick costs as much as two times a run at this rate.
    /// </remarks>
    public const int EulerFlowRunsPerSecond = 60;

    /// <summary>
    ///     Intra-chunk pressure-relaxation gas advection. This stage is part of the
    ///     <see cref="AtmosTransportModel.Legacy" /> model and the <see cref="NumosLayouts.Legacy" /> layout. A new
    ///     world runs <see cref="EulerFlow" />, unless the host gives it the legacy layout.
    /// </summary>
    public const string Advection = "advection";

    /// <summary>
    ///     Compressible Euler gas transport in and between chunks, with CFL substeps. This stage is the default
    ///     transport stage (<see cref="AtmosTransportModel.Euler" />) and replaces the two stages
    ///     <see cref="Advection" /> and <see cref="BoundaryFlow" />. <c>EulerFlowConfig</c> holds its settings, and
    ///     <c>GetLastFlowDiagnostics()</c> gives its diagnostics.
    /// </summary>
    public const string EulerFlow = "euler-flow";

    /// <summary>
    ///     Removes the gas from an air voxel when its pressure is less than
    ///     <c>GasTransportConfig.VacuumThreshold</c> and all neighboring air voxels are less than it too. A neighbor
    ///     behind a blocked face does not count. This stage is in the two transport models, immediately after
    ///     the intra-chunk flow stage. Without it, trace gas that transport does not move stays in the grid.
    /// </summary>
    public const string VacuumCleanup = "vacuum-cleanup";

    /// <summary>
    ///     Sparse gas transport across explicit portal, dock, and arbitrary links that have
    ///     <see cref="ExplicitLinkFlags.GasTransport" /> in their flags. This stage is in the two
    ///     transport models, immediately after <c>vacuum-cleanup</c>.
    /// </summary>
    public const string ExplicitGasTransport = "explicit-gas-transport";

    /// <summary>
    ///     Cartesian gas transport across ordinary chunk boundaries in the
    ///     <see cref="AtmosTransportModel.Legacy" /> model. <see cref="NumosLayouts.Legacy" /> runs it after
    ///     <see cref="Advection" />. <see cref="EulerFlow" /> moves gas across chunk faces in its own sweeps.
    /// </summary>
    public const string BoundaryFlow = "boundary-flow";

    /// <summary>
    ///     Intra-chunk thermal diffusion and phase changes.
    /// </summary>
    public const string Thermodynamics = "thermodynamics";

    /// <summary>
    ///     Sparse thermal transport across explicit portal, dock, and arbitrary links that have
    ///     <see cref="ExplicitLinkFlags.ThermalTransport" /> in their flags. This stage runs at the same rate as
    ///     <see cref="Thermodynamics" />, by default one run for each 100 ms of simulated time.
    /// </summary>
    public const string ExplicitThermalTransport = "explicit-thermal-transport";

    /// <summary>
    ///     Cartesian thermal transport across ordinary chunk boundaries.
    /// </summary>
    public const string ThermalBoundary = "thermal-boundary";

    /// <summary>
    ///     Per-cell gas reactions.
    /// </summary>
    public const string GasReactions = "gas-reactions";
}
