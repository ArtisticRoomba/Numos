using Magnitudo;

namespace Numos.Solvers.Euler;

/// <summary>
///     What the <c>euler-flow</c> stage did during its last run on one simulation.
/// </summary>
/// <param name="Substeps">The number of CFL substeps in the run.</param>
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
///     The fastest <c>|u| + c</c> of an active voxel during the run, in metres per second. With acoustic scaling,
///     <c>u</c> is the scaled velocity. Thus, this value and <paramref name="MaxCourantNumber" /> are for the scaled
///     solution, not for the unscaled flow.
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
///     The number of cell states, from the gather or the sweeps, with an energy density, temperature, pressure, or
///     sound speed that <see langword="float" /> cannot hold. It also counts each cell with a species update that is
///     not finite (the stage writes it as zero). It also counts each written-back voxel with a pressure that is not
///     finite (the chunk stays awake). A non-finite cell keeps its gas, but for the remaining part of the sweep it
///     moves gas as a vacuum does, with no momentum. If the value is not zero, a gas heat capacity or a voxel energy
///     is far from the range of the stage. You must examine the gas registry first.
/// </param>
/// <param name="SoundSpeedReduction">
///     The largest value of the acoustic scaling factor α in the run. It is 1 when
///     <see cref="EulerFlowConfig.MaxSoundSpeedReduction" /> is 1 or when the run used the full sound speed. The
///     substeps and the signal speeds above are those of the scaled solution.
/// </param>
/// <param name="FlowGroups">
///     The number of flow groups in the run. A flow group is a set of active chunks that shares no open face with a
///     different set. Each group has its own substep loop and scaling factor. It is 1 when
///     <see cref="EulerFlowConfig.MaxSoundSpeedReduction" /> is 1. The substeps, Courant number, and signal speed
///     above are the largest values of all groups, and the simulated time is the smallest value.
/// </param>
/// <param name="SlowedChunks">
///     The number of chunks in groups with a scaling factor more than 1. It includes the chunks that became active
///     during the run.
/// </param>
/// <remarks>
///     This record is a measurement, not simulation state. The checkpoint and the state hash do not include it. It is
///     all zeros with the legacy transport model, after a configuration change or a checkpoint restore, and before
///     the first run. The values stay the same on the ticks between runs.
/// </remarks>
public readonly record struct AtmosFlowDiagnostics(
    int Substeps,
    [property: Quantity("seconds64")] Second64 SimulatedSeconds,
    bool SubstepCapEngaged,
    [property: Quantity("dimensionless")] Scalar MaxCourantNumber,
    [property: Quantity("velocity")] MetrePerSecond MaxSignalSpeed,
    int ClampedVelocityCount,
    int NegativeInternalEnergyCount,
    int NegativeMolesCount,
    int NonFiniteCellCount,
    [property: Quantity("dimensionless")] Scalar SoundSpeedReduction = 1f,
    int FlowGroups = 0,
    int SlowedChunks = 0);
