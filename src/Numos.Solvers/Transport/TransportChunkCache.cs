using Numos.API;
using Numos.Maths;

namespace Numos.Solvers.Transport;

/// <summary>
///     The <see cref="TransportChunk" /> instances of one simulation for one transport stage,
///     bound to the running call.
/// </summary>
/// <remarks>
///     <para>
///         An instance stands for one dense id. A chunk with a new generation at the same dense id reuses the instance
///         through <see cref="TransportChunk.Rebind" /> when the reuse policy allows it and the position and dimensions
///         still match. Otherwise it gets a new instance. Within one call, two references are equal exactly when they
///         name the same chunk.
///     </para>
///     <para>
///         Every member runs on the tick thread, except <see cref="Chunks" /> and <see cref="TryGetChunk" />, which
///         workers of the call only read.
///     </para>
/// </remarks>
internal sealed class TransportChunkCache
{
    private readonly bool _reuseOnMatch;
    private readonly Dictionary<Int3, TransportChunk> _byPosition = new();
    private TransportChunk?[] _byDenseId = [];
    private bool _rebindNextBind;

    /// <param name="reuseOnMatch">
    ///     When true, a new generation reuses the instance whenever the position and dimensions match. When false, it
    ///     does so only in the first <see cref="Bind" /> after <see cref="Forget" />, so a stage that keys caches by
    ///     instance can drop them first.
    /// </param>
    internal TransportChunkCache(bool reuseOnMatch)
    {
        _reuseOnMatch = reuseOnMatch;
    }

    /// <summary>
    ///     The simulation's chunks in the order of <see cref="AtmosSolverChunks" />, bound to the latest call of
    ///     <see cref="Bind" />.
    /// </summary>
    internal TransportChunk[] Chunks { get; private set; } = [];

    /// <summary>
    ///     Returns the instance of one chunk's incarnation, bound to this call.
    /// </summary>
    internal TransportChunk Get(AtmosSolverChunk solver)
    {
        AtmosSolverChunk view = solver;
        int denseId = view.DenseId;
        long generation = view.Version.Generation;
        TransportChunk? chunk = denseId < _byDenseId.Length ? _byDenseId[denseId] : null;
        if (chunk == null || chunk.Generation != generation)
        {
            Int3 position = solver.Position;
            Int3 dimensions = solver.Dimensions;
            if ((_reuseOnMatch || _rebindNextBind) && chunk != null && chunk.GridPosition == position &&
                chunk.Dimensions == dimensions)
            {
                chunk.Rebind(generation);
            }
            else
            {
                chunk = new TransportChunk(denseId, generation, position, dimensions);
                if (denseId >= _byDenseId.Length)
                    Array.Resize(ref _byDenseId, Math.Max(denseId + 1, Math.Max(4, _byDenseId.Length * 2)));

                _byDenseId[denseId] = chunk;
            }
        }

        chunk.Solver = solver;
        return chunk;
    }

    /// <summary>
    ///     Binds every chunk of the simulation to this call, and rebuilds the position lookup when the chunk set
    ///     changed.
    /// </summary>
    /// <param name="chunks">The simulation's chunks for this call.</param>
    /// <param name="awakeCount">How many of the chunks were awake. It is 0 when the bind was skipped.</param>
    /// <param name="skipWhenAsleep">
    ///     When true and no chunk is awake, the call binds nothing and keeps <see cref="Chunks" /> and
    ///     <see cref="TryGetChunk" /> as the last bind left them, so the caller must not read them.
    /// </param>
    /// <returns>Whether the set of chunk instances changed.</returns>
    internal bool Bind(AtmosSolverChunks chunks, out int awakeCount, bool skipWhenAsleep)
    {
        awakeCount = 0;
        if (skipWhenAsleep && !AnyAwake(chunks))
            return false;

        int count = chunks.Count;
        bool changed = count != Chunks.Length;
        if (changed)
            Chunks = new TransportChunk[count];

        TransportChunk[] bound = Chunks;
        int index = -1;
        int awake = 0;
        // The enumerator checks the tick once for the loop, where the indexer checks it on every access.
        foreach (AtmosSolverChunk solver in chunks)
        {
            index++;
            AtmosSolverChunk view = solver;
            awake += view.IsAwake ? 1 : 0;
            TransportChunk chunk = Get(solver);
            if (!ReferenceEquals(bound[index], chunk))
            {
                bound[index] = chunk;
                changed = true;
            }
        }

        awakeCount = awake;
        _rebindNextBind = false;
        if (!changed)
            return false;

        _byPosition.Clear();
        foreach (TransportChunk chunk in bound)
            _byPosition.Add(chunk.GridPosition, chunk);

        return true;
    }

    // A world of sleeping chunks pays this scan instead of the bind, about 10 instructions per chunk.
    private static bool AnyAwake(AtmosSolverChunks chunks)
    {
        foreach (AtmosSolverChunk chunk in chunks)
        {
            if (chunk.IsAwake)
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Looks up a chunk of the simulation by its grid position, as of the latest <see cref="Bind" />.
    /// </summary>
    internal bool TryGetChunk(Int3 position, out TransportChunk chunk)
    {
        return _byPosition.TryGetValue(position, out chunk!);
    }

    /// <summary>
    ///     Drops the solver view of every instance, keeps the instances, and lets the next <see cref="Bind" /> that
    ///     binds move them to new incarnations.
    /// </summary>
    /// <remarks>
    ///     Call it when the world restores a checkpoint. The restore replaces every chunk, and a kept view would keep
    ///     the replaced chunk's storage alive until the next bind. A stage that caches work by
    ///     <see cref="TransportChunk" /> instance must drop those caches before that bind, or else a moved instance
    ///     carries a cache of the replaced chunk.
    /// </remarks>
    internal void Forget()
    {
        _rebindNextBind = true;
        foreach (TransportChunk? chunk in _byDenseId)
        {
            if (chunk != null)
                chunk.Solver = default;
        }
    }
}
