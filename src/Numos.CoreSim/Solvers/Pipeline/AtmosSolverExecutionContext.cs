using Numos.Maths;

namespace Numos.CoreSim.Solvers.Pipeline;

/// <summary>
///     Tick-scoped inputs that all solver stages share.
/// </summary>
internal sealed class AtmosSolverExecutionContext
{
    private readonly AtmosKernel _world;
    internal ChunkActivity Activity { get; }

    internal AtmosSolverExecutionContext(
        AtmosKernel world, ChunkActivity order, long tickCount, int tickRate = 20)
    {
        _world = world;
        Activity = order;
        TickCount = tickCount;
        TickRate = tickRate;
        DeltaTime = 1f / tickRate;
    }

    internal AtmosChunk[] Chunks => Activity.Chunks;

    internal int AwakeCount => Activity.Awake.Count;

    internal ReadOnlySpan<int> AwakeIndices => Activity.Awake.Ordered();

    /// <summary>
    ///     Gets the kernel's chunk collection revision, which no stage can change.
    /// </summary>
    internal long ChunkCollectionRevision => _world.ChunkCollectionRevision;

    internal long TickCount { get; }

    /// <summary>
    ///     The gas time that the current stage advances, in seconds.
    /// </summary>
    internal Second DeltaTime { get; private set; }

    /// <summary>
    ///     The ticks since the current stage last ran. <see cref="DeltaTime" /> is the same time in seconds. 0 until
    ///     <see cref="BeginStage" /> runs.
    /// </summary>
    internal long ElapsedTicks { get; private set; }

    /// <summary>
    ///     Ticks per second of atmospheric time.
    /// </summary>
    internal int TickRate { get; }

    /// <summary>
    ///     Prepares this context for the next stage of the tick.
    /// </summary>
    internal void BeginStage(long elapsedTicks, Second deltaTime)
    {
        ElapsedTicks = elapsedTicks;
        DeltaTime = deltaTime;
    }

    /// <summary>
    ///     Looks up a chunk by its grid position.
    /// </summary>
    /// <remarks>
    ///     This is the only kernel operation that cross-chunk solvers use. It is narrow on purpose: parallel solver
    ///     stages must not touch the other members of <see cref="AtmosKernel" />, so the context does not give access
    ///     to the kernel.
    /// </remarks>
    internal bool TryGetChunk(Int3 position, out AtmosChunk chunk)
    {
        return _world.TryGetChunk(position, out chunk);
    }
}