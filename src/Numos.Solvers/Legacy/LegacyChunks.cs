using Numos.API;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Legacy;

/// <summary>
///     The chunks of one simulation as one legacy stage sees them: one <see cref="TransportChunk" /> per chunk slot,
///     bound to the running call.
/// </summary>
/// <remarks>
///     <para>
///         <c>advection</c> and <c>boundary-flow</c> each keep one instance per simulation across calls and restores.
///         The legacy stages keep no cache for each chunk instance, so each new incarnation of a slot uses the same
///         <see cref="TransportChunk" /> again (refer to <see cref="TransportChunkCache" />).
///     </para>
///     <para>
///         Every member runs on the tick thread. A worker of the call can read <see cref="TryGetChunk" />, but must
///         not call another member. <see cref="Get" /> binds one chunk, and <see cref="Bind" /> binds them all and
///         builds the position lookup.
///     </para>
/// </remarks>
internal sealed class LegacyChunks
{
    private readonly TransportChunkCache _cache = new(reuseOnMatch: true);

    /// <summary>
    ///     Returns the instance of one chunk's incarnation, bound to this call.
    /// </summary>
    internal TransportChunk Get(AtmosSolverChunk solver)
    {
        return _cache.Get(solver);
    }

    /// <summary>
    ///     Binds each chunk of the simulation to this call, and rebuilds the position lookup when the chunk set
    ///     changed.
    /// </summary>
    internal void Bind(AtmosSolverChunks chunks)
    {
        _cache.Bind(chunks, out _, skipWhenAsleep: false);
    }

    /// <summary>
    ///     Looks up a chunk of the simulation by its grid position, as of the latest <see cref="Bind" />.
    /// </summary>
    internal bool TryGetChunk(Int3 position, out TransportChunk chunk)
    {
        return _cache.TryGetChunk(position, out chunk);
    }

    /// <summary>
    ///     Discards the solver view of each instance and keeps the instances.
    /// </summary>
    /// <remarks>
    ///     When the world restores a checkpoint, call this method. See <see cref="TransportChunkCache.Forget" />.
    /// </remarks>
    internal void Forget()
    {
        _cache.Forget();
    }
}

/// <summary>
///     Keeps one chunk cache per simulation across calls and restores of a legacy stage.
/// </summary>
internal sealed class LegacyStageChunks
{
    private readonly Dictionary<AtmosSimulation, LegacyChunks> _bySimulation = new();
    private IReadOnlyList<AtmosSimulation>? _simulations;

    internal LegacyChunks For(AtmosSimulation simulation)
    {
        if (!_bySimulation.TryGetValue(simulation, out LegacyChunks? chunks))
        {
            chunks = new LegacyChunks();
            _bySimulation.Add(simulation, chunks);
        }

        return chunks;
    }

    internal void DropRemoved(IReadOnlyList<AtmosSimulation> simulations)
    {
        // The world replaces the view on each membership change, even when the count stays the same.
        if (ReferenceEquals(_simulations, simulations))
            return;

        _simulations = simulations;
        if (_bySimulation.Count == 0)
            return;

        var current = new HashSet<AtmosSimulation>(simulations);
        foreach (AtmosSimulation simulation in _bySimulation.Keys)
        {
            if (!current.Contains(simulation))
                _bySimulation.Remove(simulation);
        }
    }

    internal void ForgetAll()
    {
        foreach (LegacyChunks chunks in _bySimulation.Values)
            chunks.Forget();
    }
}