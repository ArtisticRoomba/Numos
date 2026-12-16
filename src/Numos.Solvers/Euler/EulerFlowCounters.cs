using Numos.API;
using Numos.CoreSim.State;

namespace Numos.Solvers.Euler;

/// <summary>
///     Holds the counters of one simulation that the <c>euler-flow</c> stage keeps from one call to the next.
/// </summary>
/// <remarks>
///     The stage makes the component on its first call. A simulation without it starts the two counters at zero. A
///     restored world keeps the settle schedule and the sweep order of the run that made the checkpoint.
/// </remarks>
[SimulationComponent("numos/euler-flow/counters")]
internal sealed partial class EulerFlowCounters
{
    /// <summary>
    ///     The number of ticks since the last settle pass of the stage. It is not negative.
    /// </summary>
    [NumosSerialize]
    public int SettleTicks;

    /// <summary>
    ///     The position in the six-order sweep cycle of the stage, in [0, 6). The stage moves it forward by one for
    ///     each substep.
    /// </summary>
    [NumosSerialize]
    public int SweepPhase;

    /// <summary>
    ///     Throws when a counter is out of range, which a restore or a host edit can cause.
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