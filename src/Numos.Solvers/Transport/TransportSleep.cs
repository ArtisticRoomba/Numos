using Numos.API;
using Numos.CoreSim.State;

namespace Numos.Solvers.Transport;

/// <summary>
///     Holds the sleep timer of the transport stages for one chunk.
/// </summary>
/// <remarks>
///     <para>
///         For an awake chunk at rest, <c>advection</c> adds its interval in ticks to <see cref="Timer" /> on each run.
///         <c>euler-flow</c> adds the elapsed ticks on each settle pass. If the chunk is not at rest, the pass sets the
///         timer to zero. The chunk goes to sleep when the timer is more than
///         <see cref="GasTransportConfig.SleepDelay" /> converted to ticks. <c>boundary-flow</c> and the explicit link
///         stages can also reset the timer when they move gas.
///     </para>
///     <para>
///         A host write that wakes the chunk resets the timer. The next pass adds its full interval, which can
///         include ticks before the write.
///     </para>
/// </remarks>
[ChunkComponent("numos/transport/sleep", ClearOnWake = true)]
public partial struct TransportSleep
{
    /// <summary>
    ///     The number of ticks that the chunk stayed at rest. The value saturates at <see cref="int.MaxValue" />.
    /// </summary>
    [NumosSerialize, PerChunk]
    public int Timer;
}