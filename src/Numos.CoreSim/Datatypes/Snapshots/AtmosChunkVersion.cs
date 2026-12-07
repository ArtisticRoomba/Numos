namespace Numos.CoreSim.Datatypes.Snapshots;

/// <summary>
///     Identifies one incarnation and state revision of an atmospheric chunk.
/// </summary>
/// <remarks>
///     <see cref="Generation" /> changes when a chunk is recreated at the same grid position.
///     <para>
///         <see cref="Revision" /> advances when a supported mutation changes the chunk, and when a solver stage
///         writes it through a chunk writer or a transfer batch. A sleep or a wake advances it too, and so does a
///         stage that marks a write to its rollback chunk fields (<c>AtmosSolverChunk.MarkChanged</c>). A stage
///         that writes nothing to a chunk does not change the revision of that chunk.
///     </para>
///     <para>
///         A revision that moved does not prove the state changed. A revision that held proves it did not, as long
///         as every stage marks its chunk field writes. A host that writes through an array
///         from <c>Numos.API.Dangerous</c> after the call that returned it bypasses the revision.
///     </para>
/// </remarks>
public readonly record struct AtmosChunkVersion(long Generation, long Revision);