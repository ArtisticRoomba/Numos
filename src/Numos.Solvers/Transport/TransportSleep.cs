using Numos.API;
using Numos.CoreSim.State;

namespace Numos.Solvers.Transport;

/// <summary>
///     Holds the sleep timer of the transport stages for one chunk.
/// </summary>
/// <remarks>
///     <para>
///         <c>euler-flow</c> and <c>advection</c> add their interval to <see cref="Timer" /> on each run that finds
///         the chunk at rest. On a run that does not, they set it to zero. The chunk goes to sleep when the timer
///         is more than <see cref="GasTransportConfig.SleepDelay" /> converted to ticks. The stages that move gas
///         into a chunk, such as <c>boundary-flow</c> and the explicit link stages, set the timer to zero.
///     </para>
///     <para>
///         Each wake resets the timer. This includes the wake of an awake chunk by a host write, so a host write
///         keeps the chunk awake for a minimum of the sleep delay. A chunk without the storage has a timer of zero.
///         The stages make it on the first run that increases the timer.
///     </para>
/// </remarks>
[ChunkComponent("numos/transport/sleep", ClearOnWake = true)]
public partial struct TransportSleep
{
    /// <summary>
    ///     The number of ticks that the chunk stayed at rest. The value saturates at <see cref="int.MaxValue" />.
    /// </summary>
    [NumosSerialize, PerChunk] public int Timer;
}
