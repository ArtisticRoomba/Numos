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
///         A slot is a dense id with a position and dimensions. A new incarnation of the same slot reuses its
///         <see cref="TransportChunk" /> through <see cref="TransportChunk.Rebind" />, because the legacy stages keep
///         no work per incarnation between calls. A restore gives every chunk a new incarnation, so the reuse saves one
///         allocation per chunk on the next call. Within one call, two references are equal exactly when they name the
///         same chunk, which the stages use as chunk identity.
///     </para>
///     <para>
///         Every member runs on the tick thread, except <see cref="Chunks" /> and <see cref="TryGetChunk" />, which
///         workers of the call only read. <see cref="Get" /> binds one chunk, and <see cref="Bind" /> binds them all
///         and builds the position lookup.
///     </para>
/// </remarks>
internal sealed class LegacyChunks
{
    private readonly TransportChunkCache _cache = new(reuseOnMatch: true);

    /// <summary>
    ///     The simulation's chunks in the order of <see cref="AtmosSolverChunks" />, bound to the latest call of
    ///     <see cref="Bind" />.
    /// </summary>
    internal TransportChunk[] Chunks => _cache.Chunks;

    /// <summary>
    ///     Returns the instance of one chunk's incarnation, bound to this call.
    /// </summary>
    internal TransportChunk Get(AtmosSolverChunk solver)
    {
        return _cache.Get(solver);
    }

    /// <summary>
    ///     Binds every chunk of the simulation to this call, and rebuilds the position lookup when the chunk set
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
    ///     Drops the solver view of every instance and keeps the instances.
    /// </summary>
    /// <remarks>
    ///     Call it when the world restores a checkpoint. See <see cref="TransportChunkCache.Forget" />.
    /// </remarks>
    internal void Forget()
    {
        _cache.Forget();
    }

    /// <summary>
    ///     Returns a stage's instance for one simulation, and creates it on the first call.
    /// </summary>
    internal static LegacyChunks For(Dictionary<AtmosSimulation, LegacyChunks> stageChunks, AtmosSimulation simulation)
    {
        if (!stageChunks.TryGetValue(simulation, out LegacyChunks? chunks))
        {
            chunks = new LegacyChunks();
            stageChunks.Add(simulation, chunks);
        }

        return chunks;
    }

    /// <summary>
    ///     Removes the instances of simulations that are no longer in the world, so their chunks can be collected.
    /// </summary>
    /// <param name="stageChunks">The stage's instances by simulation.</param>
    /// <param name="simulations">The simulations of the running call.</param>
    internal static void DropRemoved(
        Dictionary<AtmosSimulation, LegacyChunks> stageChunks, IReadOnlyList<AtmosSimulation> simulations)
    {
        if (stageChunks.Count <= simulations.Count)
            return;

        foreach (AtmosSimulation simulation in stageChunks.Keys)
        {
            bool present = false;
            for (int index = 0; index < simulations.Count && !present; index++)
                present = ReferenceEquals(simulations[index], simulation);

            if (!present)
                stageChunks.Remove(simulation);
        }
    }

    /// <summary>
    ///     Calls <see cref="Forget" /> on every instance of a stage.
    /// </summary>
    internal static void ForgetAll(Dictionary<AtmosSimulation, LegacyChunks> stageChunks)
    {
        foreach (LegacyChunks chunks in stageChunks.Values)
            chunks.Forget();
    }
}
