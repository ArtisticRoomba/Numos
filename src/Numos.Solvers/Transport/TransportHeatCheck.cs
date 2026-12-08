using Numos.API;
using Numos.CoreSim.State;

namespace Numos.Solvers.Transport;

/// <summary>
///     Holds the <see cref="AtmosSolverChunk.SleepStamp" /> of a sleeping chunk when a transport stage last looked at
///     it for heat and left it asleep.
/// </summary>
/// <remarks>
///     <para>
///         <c>euler-flow</c> and <c>advection</c> look at a sleeping chunk with a stamp that is different from
///         <see cref="SleepStamp" />, and do a test of it only when the stamp is odd. Each stage does the test with
///         its own face rule. The two stages use the same component. After a switch to the other layout, the new
///         stage does not test a chunk that the first stage tested until more heat arrives.
///     </para>
///     <para>
///         A chunk without the storage reads zero. The stages make the storage the first time that they look at
///         the chunk. Thus, each chunk that fell asleep while a transport stage was in the layout has it.
///     </para>
/// </remarks>
[ChunkComponent("numos/transport/heat-check")]
public partial struct TransportHeatCheck
{
    /// <summary>
    ///     The chunk's <see cref="AtmosSolverChunk.SleepStamp" /> when a transport stage last looked at it and left it
    ///     asleep.
    /// </summary>
    [NumosSerialize, PerChunk] public int SleepStamp;
}
