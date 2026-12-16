using Numos.API;
using Numos.CoreSim.State;

namespace Numos.Solvers.Transport;

/// <summary>
///     Holds the <see cref="AtmosSolverChunk.SleepStamp" /> of a sleeping chunk when a transport stage last looked at
///     it for heat and left it asleep.
/// </summary>
/// <remarks>
///     <c>euler-flow</c> and <c>advection</c> use this component, and each does its test with its own face rule. After
///     a change to the other layout, the new stage does not do a test of a chunk that the first stage examined until
///     more heat comes into the chunk.
/// </remarks>
[ChunkComponent("numos/transport/heat-check")]
public partial struct TransportHeatCheck
{
    /// <summary>
    ///     The chunk's <see cref="AtmosSolverChunk.SleepStamp" /> when a transport stage last looked at it and left it
    ///     asleep.
    /// </summary>
    [NumosSerialize, PerChunk]
    public int SleepStamp;
}