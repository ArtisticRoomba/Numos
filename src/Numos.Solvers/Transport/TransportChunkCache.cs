using Numos.API;
using Numos.Maths;

namespace Numos.Solvers.Transport;

/// <summary>
///     The <see cref="TransportChunk" /> instances of one simulation for one transport stage,
///     bound to the current call.
/// </summary>
/// <remarks>
///     <para>
///         An instance is for one dense id. A chunk with a new generation can use the instance again through
///         <see cref="TransportChunk.Rebind" />. This occurs when the reuse policy permits it and the position and
///         dimensions are the same. If not, the chunk receives a new instance. In one call, two references are equal
///         only when they refer to the same chunk.
///     </para>
///     <para>
///         Each member runs on the tick thread, but the workers of the call can read <see cref="Chunks" /> and
///         <see cref="TryGetChunk" />.
///     </para>
/// </remarks>
internal sealed class TransportChunkCache
{
    private readonly bool _reuseOnMatch;
    private readonly Dictionary<Int3, TransportChunk> _byPosition = new();
    private TransportChunk?[] _byDenseId = [];
    private bool _rebindNextBind;

    /// <param name="reuseOnMatch">
    ///     If the value is <see langword="true" />, a new generation uses the instance again each time the position
    ///     and dimensions agree.
    ///     If the value is <see langword="false" />, it does this only in the first <see cref="Bind" /> after
    ///     <see cref="Forget" />, so a stage that keeps caches for each instance can discard them first.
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
    ///     Binds each chunk of the simulation to this call, and rebuilds the position lookup when the chunk set
    ///     changed.
    /// </summary>
    /// <param name="chunks">The simulation's chunks for this call.</param>
    /// <param name="awakeCount">The number of awake chunks. It is 0 when the method skips the bind.</param>
    /// <param name="skipWhenAsleep">
    ///     If the value is <see langword="true" /> and no chunk is awake, the call does not bind a chunk, and
    ///     <see cref="Chunks" /> and <see cref="TryGetChunk" /> stay as the last bind left them. Thus, the caller
    ///     must not read them.
    /// </param>
    /// <returns><see langword="true" /> if the set of chunk instances changed.</returns>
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
        // The enumerator does a check of the tick one time for the loop, but the indexer does a check at each access.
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

    // In a world of sleeping chunks, this scan replaces the bind and uses approximately 10 instructions for each chunk.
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
    ///     Clears the solver view of each instance, keeps the instances, and lets the next <see cref="Bind" /> that
    ///     binds move them to new incarnations.
    /// </summary>
    /// <remarks>
    ///     Call it when the world restores a checkpoint. The restore replaces each chunk, and a kept view can keep
    ///     the storage of the replaced chunk in memory until the next bind. A stage that keeps caches for each
    ///     <see cref="TransportChunk" /> instance must discard those caches before that bind, or else a moved
    ///     instance keeps a cache of the replaced chunk.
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
