using Numos.API;
using Numos.Maths;

namespace Numos.Solvers;

/// <summary>
///     Carries the chunk-face voxels that one stage finds to a later stage in the same tick: <c>thermodynamics</c> to
///     <c>thermal-boundary</c> through <see cref="ThermalKey" />, and <c>advection</c> to <c>boundary-flow</c> through
///     <see cref="FlowKey" />.
/// </summary>
/// <remarks>
///     <para>
///         The storage is per simulation. Numos drops it on restore and on a configuration change, so a restored world
///         starts with no events. The consumer reads only events from its own tick. A disabled producer, or stages on
///         intervals that do not run on the same tick, thus gives the consumer nothing to do.
///     </para>
///     <para>
///         The producer reserves one batch per chunk on the tick thread before its parallel phase. Each worker then
///         writes only its own chunk's batch, so no event write is shared. The consumer reads the batches after that
///         phase has finished.
///     </para>
/// </remarks>
internal sealed class ChunkBoundaryEvents
{
    /// <summary>
    ///     The key that both thermal stages read the storage through.
    /// </summary>
    internal static readonly SolverDataKey<ChunkBoundaryEvents> ThermalKey =
        new("numos/thermodynamics/boundary-events", static _ => new ChunkBoundaryEvents());

    /// <summary>
    ///     The key that <c>advection</c> and <c>boundary-flow</c> read the storage through.
    /// </summary>
    internal static readonly SolverDataKey<ChunkBoundaryEvents> FlowKey =
        new("numos/advection/boundary-events", static _ => new ChunkBoundaryEvents());

    private Batch?[] _batches = [];
    private long _producedTick = -1;

    internal int Count { get; private set; }

    internal Batch this[int index] => _batches[index]!;

    /// <summary>
    ///     Drops any unconsumed events and starts collecting batches for a new tick.
    /// </summary>
    internal void BeginTick(long tickCount)
    {
        _producedTick = tickCount;
        Count = 0;
    }

    /// <summary>
    ///     Reserves the next batch for one chunk before the parallel phase starts.
    /// </summary>
    /// <param name="chunk">The position of the chunk that owns the batch.</param>
    /// <param name="capacity">The most events the chunk can write.</param>
    internal Batch AddBatch(Int3 chunk, int capacity)
    {
        if (Count == _batches.Length)
            Array.Resize(ref _batches, Math.Max(4, Count * 2));

        Batch batch = _batches[Count] ??= new Batch();
        Count++;
        batch.Reset(chunk, capacity);
        return batch;
    }

    /// <summary>
    ///     Claims the batches produced for this tick, so they cannot be consumed twice.
    /// </summary>
    /// <returns><see langword="true" /> when the producer ran in <paramref name="tickCount" />.</returns>
    internal bool TryConsume(long tickCount)
    {
        bool isCurrent = _producedTick == tickCount;
        _producedTick = -1;
        return isCurrent;
    }

    /// <summary>
    ///     Holds one chunk's events in voxel-index order. The array only grows, so a steady tick allocates nothing.
    /// </summary>
    internal sealed class Batch
    {
        private ushort[] _voxels = [];

        internal int Count { get; set; }

        internal Int3 Chunk { get; private set; }

        /// <summary>
        ///     Gets the event storage. It holds at least the capacity of the latest <see cref="Reset" />.
        /// </summary>
        internal ushort[] Voxels => _voxels;

        internal void Reset(Int3 chunk, int capacity)
        {
            if (_voxels.Length < capacity)
                Array.Resize(ref _voxels, capacity);

            Chunk = chunk;
            Count = 0;
        }
    }
}
