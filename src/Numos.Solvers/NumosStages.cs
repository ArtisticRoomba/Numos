using Numos.API;

namespace Numos.Solvers;

/// <summary>
///     Names and default rates of the stages in <c>Numos.Solvers</c>.
/// </summary>
/// <remarks>
///     Every stage here is an ordinary registered stage. A host can disable, reorder, or replace any of them with
///     <see cref="AtmosWorldSolverPipeline" />, as it would its own custom stage.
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
    ///     Each call pays for a gather and a write-back, and it rounds its CFL substep count up. At 960 Hz a run on
    ///     every tick costs up to twice as much as a run at this rate.
    /// </remarks>
    public const int EulerFlowRunsPerSecond = 60;

    /// <summary>
    ///     Intra-chunk pressure-relaxation gas advection. Part of the <see cref="AtmosTransportModel.Legacy" />
    ///     model and the <see cref="NumosLayouts.Legacy" /> layout. A new world runs <see cref="EulerFlow" />
    ///     instead.
    /// </summary>
    public const string Advection = "advection";

    /// <summary>
    ///     Compressible Euler gas transport within and between chunks, with CFL substeps. The default transport
    ///     stage (<see cref="AtmosTransportModel.Euler" />), taking the place of both <see cref="Advection" /> and
    ///     <see cref="BoundaryFlow" />. Configure it through <c>EulerFlowConfig</c>. Read its results through
    ///     <c>GetLastFlowDiagnostics()</c>.
    /// </summary>
    public const string EulerFlow = "euler-flow";

    /// <summary>
    ///     Empties air voxels whose pressure is below <c>GasTransportConfig.VacuumThreshold</c> when every
    ///     neighboring air voxel is below it too. A neighbor behind a blocked face does not count. Present under both
    ///     transport models, right after the intra-chunk flow stage. Without it, trace gas that transport leaves behind
    ///     stays in the grid.
    /// </summary>
    public const string VacuumCleanup = "vacuum-cleanup";

    /// <summary>
    ///     Sparse gas transport across explicit portal, dock, and arbitrary links whose flags include
    ///     <see cref="ExplicitLinkFlags.GasTransport" />. Present under both transport models, right after the
    ///     intra-chunk flow stage.
    /// </summary>
    public const string ExplicitGasTransport = "explicit-gas-transport";

    /// <summary>
    ///     Cartesian gas transport across ordinary chunk boundaries under the
    ///     <see cref="AtmosTransportModel.Legacy" /> model. <see cref="NumosLayouts.Legacy" /> runs it after
    ///     <see cref="Advection" />. <see cref="EulerFlow" /> sweeps across chunk faces itself.
    /// </summary>
    public const string BoundaryFlow = "boundary-flow";

    /// <summary>
    ///     Intra-chunk thermal diffusion and phase changes.
    /// </summary>
    public const string Thermodynamics = "thermodynamics";

    /// <summary>
    ///     Sparse thermal transport across explicit portal, dock, and arbitrary links whose flags include
    ///     <see cref="ExplicitLinkFlags.ThermalTransport" />. Runs on the same cadence as
    ///     <see cref="Thermodynamics" />, which is every 100 ms of simulated time by default.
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
