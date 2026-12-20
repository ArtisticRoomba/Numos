using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Numos.CoreSim.Solvers.Pipeline;
using Numos.CoreSim.State;
using Numos.Maths;

namespace Numos.CoreSim;

/// <summary>
///     Owns one simulation's chunk storage and grid checkpoints.
/// </summary>
internal sealed partial class AtmosKernel : IDisposable
{
    // Reused before minting a new id, so DenseId stays bounded by peak concurrent chunk count rather
    // than growing forever. See AtmosChunk.DenseId's remarks on why recycling ids is safe.
    private readonly Stack<int> _freeChunkDenseIds = new();

    /// <summary>
    ///     Number of completed fixed ticks on the owning world timeline.
    /// </summary>
    [NumosIgnore]
    internal long TickCount;

    [NumosIgnore]
    private long _chunkCollectionRevision;

    /// <summary>
    ///     Gets the revision that increases when the kernel registers or unregisters a chunk, and at each restore. Read
    ///     it on the tick thread or while you hold <see cref="StateGate" />.
    /// </summary>
    internal long ChunkCollectionRevision => _chunkCollectionRevision;
    [NumosIgnore]
    private ChunkActivity? _orderedChunks;
    [NumosIgnore]
    private ConcurrentDictionary<Int3, AtmosChunk> _chunkMap = new();
    [NumosIgnore]
    private AtmosConfigSnapshot _config = new AtmosConfig().CreateSnapshot();
    [NumosIgnore]
    private bool _isTickExecuting;
    // The managed thread that runs a world tick, or 0 when no tick runs. While this field is not 0, only that thread
    // holds StateGate. No thread has id 0, so a thread that reads its own id here is the tick thread.
    [NumosIgnore]
    private int _worldTickThreadId;
    [NumosIgnore]
    private int _nextChunkDenseId;
    [NumosIgnore]
    private ClassificationDisplacement? _displacement;

    internal AtmosKernel(
        int chunkWidth = AtmosChunkConstants.DefaultWidth,
        int chunkHeight = AtmosChunkConstants.DefaultHeight,
        int chunkDepth = AtmosChunkConstants.DefaultDepth,
        ChunkLifecycleClock? lifecycleClock = null)
    {
        _dimensions = new Int3(chunkWidth, chunkHeight, chunkDepth);
        LifecycleClock = lifecycleClock ?? new ChunkLifecycleClock();
        CurrentTickConfig.Capture(_config);
    }

    /// <summary>
    ///     Gets the clock that the chunks of this kernel increase. The world gives its own clock, so all simulations of
    ///     a world use the same clock.
    /// </summary>
    internal ChunkLifecycleClock LifecycleClock { get; }

    /// <summary>
    ///     Gets the state gate used by a containing world to make a multi-kernel tick externally atomic.
    /// </summary>
    internal object StateGate { get; } = new();

    /// <summary>
    ///     Gets the solver data and the applied configuration that the solver data comes from.
    /// </summary>
    internal AtmosSolverConfigSnapshot CurrentTickConfig { get; } = new();

    public void Dispose()
    {
        lock (StateGate)
        {
            ThrowIfTickExecuting("dispose the simulation");
            foreach (var chunk in _chunkMap.Values)
                chunk.Release();

            _chunkMap.Clear();
            InvalidateChunkOrder();
            ClearSolverData();
        }
    }

    internal bool TryGetChunk(Int3 position, out AtmosChunk chunk)
    {
        return _chunkMap.TryGetValue(position, out chunk!);
    }

    /// <summary>
    ///     Resolves a cell for a world-owned explicit topology edge.
    /// </summary>
    /// <param name="chunkPosition">The owning chunk's grid position.</param>
    /// <param name="localVoxelIndex">The flat local voxel index.</param>
    /// <param name="chunk">The chunk that holds the cell.</param>
    /// <returns><see langword="true" /> when the chunk and voxel still exist.</returns>
    internal bool TryResolveExplicitEndpoint(
        Int3 chunkPosition,
        ushort localVoxelIndex,
        [NotNullWhen(true)] out AtmosChunk? chunk)
    {
        lock (StateGate)
        {
            if (!_chunkMap.TryGetValue(chunkPosition, out chunk) || localVoxelIndex >= chunk.VoxelCount)
            {
                chunk = null;
                return false;
            }

            return true;
        }
    }

    /// <summary>
    ///     Begins one tick whose pipeline stages will be coordinated by a containing world.
    /// </summary>
    /// <param name="tick">The one-based world tick that is starting. The kernel adopts it as its tick count.</param>
    /// <param name="tickRate">The world's ticks per second.</param>
    /// <returns>The tick's solver execution context.</returns>
    internal AtmosSolverExecutionContext BeginWorldTick(long tick, int tickRate)
    {
        lock (StateGate)
        {
            var context = BeginTickSimulation(GetChunkOrder(), tick, tickRate);
            _worldTickThreadId = Environment.CurrentManagedThreadId;
            return context;
        }
    }

    // Callback guards still apply to suspended grids until CompleteWorldTick.
    internal void BeginSuspendedTick(long tick)
    {
        Debug.Assert(Monitor.IsEntered(StateGate) && IsSuspended);
        ThrowIfTickExecuting("run a recursive simulation tick");
        _isTickExecuting = true;
        TickCount = tick;
    }

    /// <summary>
    ///     Advances the tick count for a world tick on which no stage runs.
    /// </summary>
    /// <param name="tick">The one-based world tick that is completing. It must follow the kernel's current count.</param>
    /// <remarks>
    ///     Skips the config capture and gas registry check that a full tick does. With no stage running, neither can
    ///     have changed anything.
    /// </remarks>
    internal void AdvanceIdleTick(long tick)
    {
        lock (StateGate)
        {
            ThrowIfTickExecuting("advance a tick");
            if (tick != checked(TickCount + 1L))
                throw new InvalidOperationException("The world tick does not follow the simulation's tick count.");

            TickCount = tick;
        }
    }

    /// <summary>
    ///     Ends a world-coordinated tick after the world has run every enabled stage.
    /// </summary>
    internal void CompleteWorldTick()
    {
        lock (StateGate)
        {
            _worldTickThreadId = 0;
            _isTickExecuting = false;
        }
    }

    private AtmosSolverExecutionContext BeginTickSimulation(ChunkActivity order, long tick, int tickRate)
    {
        ThrowIfTickExecuting("run a recursive simulation tick");
        _isTickExecuting = true;
        try
        {
            CurrentTickConfig.Capture(_config);
            TickCount = tick;

            var context = new AtmosSolverExecutionContext(this, order, TickCount, tickRate);
            return context;
        }
        catch
        {
            _isTickExecuting = false;
            throw;
        }
    }

    private void ThrowIfTickExecuting(string operation)
    {
        if (_isTickExecuting)
            throw new InvalidOperationException($"A solver callback cannot {operation}.");
    }

    private void InvalidateChunkOrder()
    {
        _chunkCollectionRevision++;
        if (_orderedChunks == null)
            return;

        foreach (var chunk in _orderedChunks.Chunks)
            chunk.Activity = null;

        _orderedChunks = null;
    }

    private ChunkActivity GetChunkOrder()
    {
        if (_orderedChunks != null)
            return _orderedChunks;

        AtmosChunk[] chunks = _chunkMap.Values.ToArray();
        Array.Sort(chunks, static (first, second) => Int3.CompareXYZ(first.GridPosition, second.GridPosition));
        var activity = new ChunkActivity(chunks);
        for (int index = 0; index < chunks.Length; index++)
        {
            var chunk = chunks[index];
            chunk.GridIndex = index;
            chunk.Activity = activity;
            if (chunk.IsAwake)
                activity.Awake.Add(index);
        }

        return _orderedChunks = activity;
    }
}