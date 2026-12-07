using Numos.API;
using Numos.CoreSim.State;

namespace Numos.Solvers.Transport;

/// <summary>
///     Holds the <see cref="AtmosSolverChunk.SleepStamp" /> of a sleeping chunk when a transport stage last looked at
///     it for heat and left it asleep.
/// </summary>
/// <remarks>
///     <para>
///         <c>euler-flow</c> and <c>advection</c> look at a sleeping chunk whose stamp differs from
///         <see cref="SleepStamp" />, and test it only when the stamp is odd. Each tests the chunk with its own face
///         rule. Both stages share the component, so a chunk checked under one layout is not checked again after a
///         switch to the other until more heat arrives.
///     </para>
///     <para>
///         A chunk without the storage reads zero. The stages create the storage the first time they look at the
///         chunk, so every chunk that fell asleep while a transport stage was in the layout has it.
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
