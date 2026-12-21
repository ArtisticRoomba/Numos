using Magnitudo;

namespace Numos.Solvers.Euler;

/// <summary>
///     What the <c>euler-flow</c> stage did during its last run on one simulation.
/// </summary>
/// <param name="Substeps">The largest number of CFL substeps in one batch in the run.</param>
/// <param name="SimulatedSeconds">
///     The gas time that the run moved forward, in seconds. The acoustic scaling factor does not change it. It is
///     equal to the stage's time step, unless <see cref="EulerFlowConfig.MaxSubstepsPerSecond" /> stopped the run
///     before its end.
/// </param>
/// <param name="SubstepCapEngaged">
///     <see langword="true" /> if the substep cap stopped the run before it completed all of the stage's time step.
/// </param>
/// <param name="MaxCourantNumber">
///     The largest <c>λ·Δt/Δx</c> of a substep, with the fastest signal speed <c>λ</c> that the stage found after
///     the sweeps of the substep. A value more than <see cref="EulerFlowConfig.CourantNumber" /> shows that a signal
///     became faster in a substep than the speed that set the length of the substep. Values less than 1 are linearly
///     stable.
/// </param>
/// <param name="MaxSignalSpeed">
///     The largest estimate of CFL signal speed in the run, in meters per second. When the stage runs a sweep, the
///     estimate includes signal speed bounds for the static chunks outside that sweep.
///     <paramref name="MaxSignalSpeed" /> and <paramref name="MaxCourantNumber" /> use the scaled solution.
/// </param>
/// <param name="ClampedVelocityCount">
///     The number of cell updates in which the stage decreased the speed to
///     <see cref="EulerFlowConfig.MaxVelocity" />. A value that is not zero shows that a state became incorrect. The
///     clamp is a safety net, not physics.
/// </param>
/// <param name="NegativeInternalEnergyCount">
///     The number of voxels with a kinetic energy more than their total energy at the write-back. The writer sets
///     their internal energy to zero. 0 K is not a permitted stored temperature, so the writer writes them at
///     <see cref="Numos.CoreSim.AtmosConfig.DefaultTemperatureFallback" />. A small count from rounding at a vacuum
///     front is permitted. A count that stays is a sign of a bug.
/// </param>
/// <param name="NegativeMolesCount">
///     The number of species updates that became less than zero, which the stage then set to zero. As with
///     <paramref name="NegativeInternalEnergyCount" />, a small count is permitted and a count that stays is a sign
///     of a bug. Here, a face removed more gas than the upwind cell held.
/// </param>
/// <param name="NonFiniteCellCount">
///     The number of cells with a state that a <see langword="float" /> could not contain. A value that is not zero
///     shows that a gas heat capacity or a voxel energy is far out of the range of the stage. You must examine the gas
///     registry first.
/// </param>
/// <param name="SoundSpeedReduction">
///     The largest value of the acoustic scaling factor α in the run. It is 1 when
///     <see cref="EulerFlowConfig.MaxSoundSpeedReduction" /> is 1 or when the run used the full sound speed. The
///     substeps and the signal speeds above are those of the scaled solution.
/// </param>
/// <param name="FlowGroups">
///     The number of flow groups before the stage puts groups with equal factors for acoustic scaling in one batch.
///     Each batch has one substep loop. The Courant number and signal speed are the largest values across batches.
///     The simulated time is the smallest. With <see cref="EulerFlowConfig.MaxSoundSpeedReduction" /> set to 1,
///     the stage calculates all active chunks as one group when it has work.
/// </param>
/// <param name="SlowedChunks">
///     The number of chunks that ran with a scaling factor more than 1.
/// </param>
/// <remarks>
///     All values are zero before the first Euler run and after a configuration change or a checkpoint restore.
///     A change to the legacy layout keeps the last Euler values until the next Euler run or reset.
/// </remarks>
public readonly record struct AtmosFlowDiagnostics(
    int Substeps,
    [Quantity("seconds64")] [property: Quantity("seconds64")] Second64 SimulatedSeconds,
    bool SubstepCapEngaged,
    [Quantity("dimensionless")] [property: Quantity("dimensionless")] Scalar MaxCourantNumber,
    [Quantity("velocity")] [property: Quantity("velocity")] MetrePerSecond MaxSignalSpeed,
    int ClampedVelocityCount,
    int NegativeInternalEnergyCount,
    int NegativeMolesCount,
    int NonFiniteCellCount,
    [Quantity("dimensionless")] [property: Quantity("dimensionless")] Scalar SoundSpeedReduction = 1f,
    int FlowGroups = 0,
    int SlowedChunks = 0);