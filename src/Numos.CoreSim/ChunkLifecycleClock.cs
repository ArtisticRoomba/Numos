namespace Numos.CoreSim;

/// <summary>
///     Tracks sleep stamp changes across the world. A change in the set of participating grids or chunks
///     also invalidates a stage's last scan, even if no stamp changed.
/// </summary>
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