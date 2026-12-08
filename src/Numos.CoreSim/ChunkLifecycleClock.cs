namespace Numos.CoreSim;

/// <summary>
///     A revision that all kernels of one world use. It increases when the <see cref="AtmosChunk.SleepStamp" /> of a
///     chunk increases, when a kernel registers or unregisters a chunk, when the world adds or removes a simulation,
///     and at each restore.
/// </summary>
/// <remarks>
///     A stage keeps the revision that it read last. While the revision stays the same, the stage does not scan the
///     sleep stamps.
/// </remarks>
internal sealed class ChunkLifecycleClock
{
    private long _revision;

    /// <summary>
    ///     Gets the current revision. It only increases.
    /// </summary>
    internal long Revision => Volatile.Read(ref _revision);

    /// <summary>
    ///     Increases the revision by one. Parallel workers can call this method at the same time.
    /// </summary>
    internal void Advance()
    {
        Interlocked.Increment(ref _revision);
    }
}
