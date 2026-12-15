namespace Numos.CoreSim.Datatypes.Snapshots;

/// <summary>
///     Identifies one incarnation and state revision of an atmospheric chunk.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="Generation" /> changes when the kernel makes a new chunk at the same grid position.
///         <see cref="Revision" /> increases on each change to the chunk's state, and on each sleep or wake.
///     </para>
///     <para>
///         A revision that stays the same shows that the state did not change, if each stage marks its chunk field
///         writes. A changed revision does not show that the state changed. A host that writes through an array from
///         <c>Numos.API.Dangerous</c> after the call that returned it bypasses the revision.
///     </para>
/// </remarks>
public readonly record struct AtmosChunkVersion(long Generation, long Revision);