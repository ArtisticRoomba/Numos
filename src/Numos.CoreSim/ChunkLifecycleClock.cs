namespace Numos.CoreSim;

/// <summary>
///     A revision that every kernel of one world shares. It advances when any chunk's
///     <see cref="AtmosChunk.SleepStamp" /> advances, when a chunk or simulation joins or leaves, and on every
///     restore.
/// </summary>
/// <remarks>
///     A stage keeps the revision it last read and skips its scan of the sleep stamps while the revision holds.
/// </remarks>
internal sealed class ChunkLifecycleClock
{
    private long _revision;

    /// <summary>
    ///     Gets the current revision. It only grows.
    /// </summary>
    internal long Revision => Volatile.Read(ref _revision);

    /// <summary>
    ///     Advances the revision by one. Safe from parallel workers.
    /// </summary>
    internal void Advance()
    {
        Interlocked.Increment(ref _revision);
    }
}
