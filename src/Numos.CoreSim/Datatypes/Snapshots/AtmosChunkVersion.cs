namespace Numos.CoreSim.Datatypes.Snapshots;

/// <summary>
///     Identifies one incarnation and state revision of an atmospheric chunk.
/// </summary>
/// <remarks>
///     <see cref="Generation" /> changes when the kernel makes a new chunk at the same grid position.
///     <para>
///         <see cref="Revision" /> increases when a supported mutation changes the chunk, and when a solver stage
///         writes it through a chunk writer or a transfer batch. A sleep or a wake increases it too, and so does a
///         stage that marks a write to its rollback chunk fields (<c>AtmosSolverChunk.MarkChanged</c>). A stage that
///         writes nothing to a chunk does not change the revision of that chunk.
///     </para>
///     <para>
///         A changed revision does not show that the state changed. A revision that stays the same shows that the state
///         did not change, if each stage marks its chunk field writes. A host that writes through an array from
///         <c>Numos.API.Dangerous</c> after the call that returned it bypasses the revision.
///     </para>
/// </remarks>
public readonly record struct AtmosChunkVersion(long Generation, long Revision);