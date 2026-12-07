using Numos.API;
using Numos.CoreSim.State;

namespace Numos.Solvers.Euler;

/// <summary>
///     Holds the per-simulation counters that the <c>euler-flow</c> stage carries from one call to the next.
/// </summary>
/// <remarks>
///     The stage creates the component on its first call. A simulation without it starts both counters at zero. Both
///     are checkpointed, so a restored world keeps the settle schedule and the sweep order of the run it came from.
/// </remarks>
[SimulationComponent("numos/euler-flow/counters")]
internal sealed partial class EulerFlowCounters
{
    /// <summary>
    ///     Ticks the stage has covered since its last settle pass. Never negative.
    /// </summary>
    [NumosSerialize] public int SettleTicks;

    /// <summary>
    ///     Position in the stage's six-order sweep cycle, in [0, 6). The stage advances it by one per substep.
    /// </summary>
    [NumosSerialize] public int SweepPhase;

    /// <summary>
    ///     Throws when a counter is out of range, as a restore or a host edit can leave it.
    /// </summary>
    /// <exception cref="InvalidOperationException">A counter is out of range.</exception>
    internal void Validate()
    {
        if (SettleTicks < 0)
            throw new InvalidOperationException("The euler-flow settle count cannot be negative.");

        if (SweepPhase is < 0 or >= 6)
            throw new InvalidOperationException("The euler-flow sweep phase must be in [0, 6).");
    }
}
