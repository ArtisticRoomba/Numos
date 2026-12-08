using Numos.API;
using Numos.Maths;

namespace Numos.Solvers;

/// <summary>
///     Gives the chunk-face voxels that one stage finds to a later stage in the same tick: <c>thermodynamics</c> to
///     <c>thermal-boundary</c> through <see cref="ThermalKey" />, and <c>advection</c> to <c>boundary-flow</c> through
///     <see cref="FlowKey" />.
/// </summary>
/// <remarks>
///     <para>
///         Each simulation has its own storage. Numos discards it at a restore and at a configuration change, so a
///         restored world starts with no events. The consumer reads only events from its own tick. Thus, if the
///         producer is disabled, or if the two stages do not run on the same tick, the consumer has nothing to do.
///     </para>
///     <para>
///         The producer reserves one batch for each chunk on the tick thread before its parallel phase. Then each
///         worker writes only the batch of its own chunk, so no two workers write the same batch. The consumer reads
///         the batches after that phase is completed.
///     </para>
/// </remarks>
internal sealed class ChunkBoundaryEvents
{
    /// <summary>
    ///     The key through which <c>thermodynamics</c> and <c>thermal-boundary</c> read the storage.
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
    ///     Discards the unconsumed events and starts the batches of a new tick.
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
    ///     Claims the batches of this tick, so no consumer can read them two times.
    /// </summary>
    /// <returns><see langword="true" /> if the producer ran in <paramref name="tickCount" />.</returns>
    internal bool TryConsume(long tickCount)
    {
        bool isCurrent = _producedTick == tickCount;
        _producedTick = -1;
        return isCurrent;
    }

    /// <summary>
    ///     Holds the events of one chunk in voxel-index order. The array size only increases, so a tick that needs no
    ///     larger array allocates no memory.
    /// </summary>
    internal sealed class Batch
    {
        private ushort[] _voxels = [];

        internal int Count { get; set; }

        internal Int3 Chunk { get; private set; }

        /// <summary>
        ///     Gets the event storage. It holds at least the capacity of the last <see cref="Reset" />.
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
