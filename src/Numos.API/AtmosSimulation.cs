using JetBrains.Annotations;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Replay;
using Numos.CoreSim.State;
using Numos.Maths;

namespace Numos.API;

/// <summary>
///     Provides the supported, engine-agnostic facade for running a voxel-based atmospheric simulation.
/// </summary>
/// <remarks>
///     The simulation owns every chunk created through <see cref="CreateAndRegisterChunk" />. Call
///     <see cref="Dispose" /> to release those chunks and the worker-local buffers. Its <see cref="World" /> owns
///     fixed-step time, shared physics configuration, and explicit links to other simulations. Compatibility
///     constructors create a private one-simulation world.
///     Unless noted otherwise, members that access kernel state throw <see cref="ObjectDisposedException" /> after
///     disposal. A solver callback can use the simulation API and edit the solver pipeline. During the current tick
///     it must not recursively execute the simulation, dispose it, or change chunk ownership.
/// </remarks>
public sealed partial class AtmosSimulation : IDisposable
{
    private readonly int _chunkDepth;
    private readonly int _chunkHeight;
    private readonly int _chunkWidth;
    private readonly AtmosKernel _kernel;
    private readonly bool _ownsWorld;
    [NumosIgnore]
    private bool _disposed;

    /// <summary>
    ///     Initializes a simulation with a default <see cref="AtmosConfig" /> and fixed chunk dimensions.
    /// </summary>
    /// <param name="chunkWidth">The number of voxels along each chunk's local x-axis.</param>
    /// <param name="chunkHeight">The number of voxels along each chunk's local y-axis.</param>
    /// <param name="chunkDepth">The number of voxels along each chunk's local z-axis.</param>
    /// <param name="layout">
    ///     The stages the private world starts with, or <see langword="null" /> for
    ///     <see cref="AtmosSolverLayoutCatalog.Default" />.
    /// </param>
    /// <param name="tickRate">
    ///     Ticks per second of the private world. See <see cref="AtmosWorld.TickRate" />.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A chunk dimension is zero or negative, the combined voxel count exceeds
    ///     <see cref="ushort.MaxValue" />, or <paramref name="tickRate" /> is not a multiple of 20 from 20 to 100000.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     <paramref name="layout" /> is <see langword="null" /> and no assembly registered a default layout, because
    ///     its generated <c>NumosModule.EnsureRegistered()</c> did not run. Or a stage of the layout has no <see
    ///     cref="AtmosSolverCatalog" /> entry.
    /// </exception>
    /// <exception cref="InvalidDataException">
    ///     The constructor state of a stage holds the name of a gas that is not in the gas registry of the world.
    /// </exception>
    public AtmosSimulation(
        int chunkWidth = AtmosChunkConstants.DefaultWidth,
        int chunkHeight = AtmosChunkConstants.DefaultHeight,
        int chunkDepth = AtmosChunkConstants.DefaultDepth,
        AtmosSolverLayout? layout = null,
        int tickRate = AtmosWorld.DefaultTickRate)
        : this(new AtmosConfig(), chunkWidth, chunkHeight, chunkDepth, layout, tickRate)
    {
    }

    /// <summary>
    ///     Initializes a simulation with a detached copy of a configuration and fixed chunk dimensions.
    /// </summary>
    /// <param name="config">
    ///     The editable configuration to copy. Later changes to this instance do not affect the simulation until
    ///     <see cref="SetAtmosConfig(AtmosConfig)" /> is called.
    /// </param>
    /// <param name="chunkWidth">The number of voxels along each chunk's local x-axis.</param>
    /// <param name="chunkHeight">The number of voxels along each chunk's local y-axis.</param>
    /// <param name="chunkDepth">The number of voxels along each chunk's local z-axis.</param>
    /// <param name="layout">
    ///     The stages the private world starts with, or <see langword="null" /> for
    ///     <see cref="AtmosSolverLayoutCatalog.Default" />.
    /// </param>
    /// <param name="tickRate">
    ///     Ticks per second of the private world. See <see cref="AtmosWorld.TickRate" />.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="config" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A chunk dimension is zero or negative, the combined voxel count exceeds
    ///     <see cref="ushort.MaxValue" />, or <paramref name="tickRate" /> is not a multiple of 20 from 20 to 100000.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     <paramref name="layout" /> is <see langword="null" /> and no assembly registered a default layout, because
    ///     its generated <c>NumosModule.EnsureRegistered()</c> did not run. Or a stage of the layout has no <see
    ///     cref="AtmosSolverCatalog" /> entry.
    /// </exception>
    /// <exception cref="InvalidDataException">
    ///     The constructor state of a stage holds the name of a gas that is not in the gas registry of the world.
    /// </exception>
    public AtmosSimulation(
        AtmosConfig config,
        int chunkWidth = AtmosChunkConstants.DefaultWidth,
        int chunkHeight = AtmosChunkConstants.DefaultHeight,
        int chunkDepth = AtmosChunkConstants.DefaultDepth,
        AtmosSolverLayout? layout = null,
        int tickRate = AtmosWorld.DefaultTickRate)
        : this(
            CreateOwnedWorld(config, chunkWidth, chunkHeight, chunkDepth, layout, tickRate),
            true,
            chunkWidth,
            chunkHeight,
            chunkDepth)
    {
    }

    /// <summary>
    ///     Initializes storage for a simulation registered in an existing world.
    /// </summary>
    internal AtmosSimulation(
        AtmosWorld world,
        bool ownsWorld,
        int chunkWidth,
        int chunkHeight,
        int chunkDepth,
        AtmosSimulationId? requestedRegistration = null)
        : this(world, ownsWorld, chunkWidth, chunkHeight, chunkDepth, requestedRegistration, true)
    {
    }

    /// <summary>
    ///     Initializes storage for a simulation, registering it in the world only when <paramref name="register" /> is
    ///     set.
    /// </summary>
    /// <remarks>
    ///     Without registration, <paramref name="requestedRegistration" /> must hold the identifier the world will give
    ///     the simulation when the world puts the simulation in the slot. When <paramref name="ownsWorld" /> is true
    ///     and the constructor throws, the constructor disposes <paramref name="world" />, because the caller gets no
    ///     simulation that can dispose it.
    /// </remarks>
    private AtmosSimulation(
        AtmosWorld world,
        bool ownsWorld,
        int chunkWidth,
        int chunkHeight,
        int chunkDepth,
        AtmosSimulationId? requestedRegistration,
        bool register)
    {
        ArgumentNullException.ThrowIfNull(world);
        try
        {
            ValidateChunkDimensions(chunkWidth, chunkHeight, chunkDepth);

            _chunkWidth = chunkWidth;
            _chunkHeight = chunkHeight;
            _chunkDepth = chunkDepth;
            _ownsWorld = ownsWorld;
            World = world;
            _kernel = new AtmosKernel(chunkWidth, chunkHeight, chunkDepth, world.LifecycleClock);
            _kernel.SetAtmosConfig(world.Config);
            Id = register ? world.RegisterSimulation(this, requestedRegistration) : requestedRegistration!.Value;
        }
        catch (Exception constructionFailure)
        {
            if (!ownsWorld)
                throw;

            try
            {
                world.Dispose();
            }
            catch (Exception disposeFailure)
            {
                throw new AggregateException(constructionFailure, disposeFailure);
            }

            throw;
        }
    }

    /// <summary>
    ///     Validates the arguments, then makes the world that the simulation will own.
    /// </summary>
    /// <remarks>
    ///     The checks run before Numos makes the world, so a bad argument makes no world and no stage instance. They
    ///     also run before the lookup of the default layout, so the method reports a bad argument first, also when
    ///     there is no default layout.
    /// </remarks>
    private static AtmosWorld CreateOwnedWorld(
        AtmosConfig config,
        int chunkWidth,
        int chunkHeight,
        int chunkDepth,
        AtmosSolverLayout? layout,
        int tickRate)
    {
        ArgumentNullException.ThrowIfNull(config);
        ValidateChunkDimensions(chunkWidth, chunkHeight, chunkDepth);
        AtmosWorld.ValidateTickRate(tickRate, nameof(tickRate));
        return new AtmosWorld(config, layout ?? AtmosSolverLayoutCatalog.RequireDefault(), tickRate);
    }

    private static void ValidateChunkDimensions(int chunkWidth, int chunkHeight, int chunkDepth)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkHeight);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkDepth);
        ThrowIfOverMaximum(chunkWidth, nameof(chunkWidth));
        ThrowIfOverMaximum(chunkHeight, nameof(chunkHeight));
        ThrowIfOverMaximum(chunkDepth, nameof(chunkDepth));

        long voxelCount = (long)chunkWidth * chunkHeight * chunkDepth;
        if (voxelCount > AtmosChunkConstants.MaximumVoxelCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(chunkWidth),
                $"{nameof(chunkWidth)} {chunkWidth}, {nameof(chunkHeight)} {chunkHeight}, and {nameof(chunkDepth)} " +
                $"{chunkDepth} give {voxelCount} voxels, but at most {AtmosChunkConstants.MaximumVoxelCount} are supported.");
        }
    }

    private static void ThrowIfOverMaximum(int dimension, string parameterName)
    {
        if (dimension > AtmosChunkConstants.MaximumVoxelCount)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                dimension,
                $"No chunk dimension may exceed {AtmosChunkConstants.MaximumVoxelCount}.");
        }
    }

    /// <summary>
    ///     Creates a simulation that the world has not registered, for a restore that installs it later.
    /// </summary>
    /// <param name="world">The world that will own the simulation.</param>
    /// <param name="chunkDimensions">The fixed chunk dimensions.</param>
    /// <param name="id">The identifier the simulation keeps once the world puts it in that slot.</param>
    /// <remarks>
    ///     Nothing in the world refers to the simulation until the caller installs it. A caller that abandons it must
    ///     call <see cref="DisposeFromWorld" />.
    /// </remarks>
    internal static AtmosSimulation CreateUnregistered(AtmosWorld world, Int3 chunkDimensions, AtmosSimulationId id)
    {
        return new AtmosSimulation(
            world,
            false,
            chunkDimensions.X,
            chunkDimensions.Y,
            chunkDimensions.Z,
            id,
            false);
    }

    /// <summary>
    ///     Gets the world that owns shared time, configuration, and cross-simulation topology.
    /// </summary>
    [PublicAPI]
    public AtmosWorld World { get; }

    /// <summary>
    ///     Gets this simulation's stable generational identifier within <see cref="World" />.
    /// </summary>
    [PublicAPI]
    [NumosSerialize("Simulation")]
    public AtmosSimulationId Id { get; }

    /// <summary>
    ///     Gets the fixed dimensions used by every chunk owned by this simulation.
    /// </summary>
    /// <remarks>
    ///     Simulations in the same <see cref="AtmosWorld" /> can use different chunk dimensions.
    ///     The dimensions cannot change after construction.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public Int3 ChunkDimensions
    {
        get
        {
            ThrowIfDisposed();
            return new Int3(_chunkWidth, _chunkHeight, _chunkDepth);
        }
    }

    /// <summary>
    ///     The simulation-owned grid state: chunk data, rollback solver arrays, and simulation components.
    /// </summary>
    [NumosSerialize("Checkpoint")]
    internal AtmosSimulationCheckpoint GridCheckpoint
    {
        get
        {
            var checkpoint = _kernel.CaptureCheckpoint();
            checkpoint.SimulationComponents = CaptureComponentCheckpoints();
            return checkpoint;
        }
    }

    /// <summary>
    ///     Kernel accessor for the dangerous API.
    /// </summary>
    internal AtmosKernel Kernel
    {
        get
        {
            ThrowIfDisposed();
            return _kernel;
        }
    }

    /// <summary>
    ///     Gets the immutable configuration used by subsequent simulation operations.
    /// </summary>
    /// <remarks>
    ///     Create an editable copy with <c>new AtmosConfig(simulation.Config)</c>, then call
    ///     <see cref="SetAtmosConfig(AtmosConfig)" /> to apply it to every simulation in <see cref="World" /> through
    ///     the deterministic operation boundary. During a tick it returns the configuration the tick started with.
    /// </remarks>
    [PublicAPI]
    public AtmosConfigSnapshot Config
    {
        get
        {
            ThrowIfDisposed();
            // The world gives every registered kernel the exact same snapshot instance.
            return _kernel.GetAtmosConfig();
        }
    }

    /// <summary>
    ///     Gets whether the owning world is recording external semantic operations.
    /// </summary>
    /// <remarks>Recording always covers the whole <see cref="World" />; see <see cref="AtmosWorld.StartRecording()" />.</remarks>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public bool IsRecording
    {
        get
        {
            ThrowIfDisposed();
            return World.IsRecording;
        }
    }

    /// <summary>
    ///     Gets the number of chunks currently owned by the simulation.
    /// </summary>
    /// <remarks>The count includes both awake and sleeping chunks.</remarks>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public int ChunkCount
    {
        get
        {
            ThrowIfDisposed();
            return _kernel.ChunkCount;
        }
    }

    /// <summary>
    ///     Gets the owning world's completed fixed-tick count.
    /// </summary>
    /// <remarks>
    ///     A simulation created after its world has advanced starts at the current world count.
    ///     <see cref="Update(float)" /> and <see cref="Tick" /> both advance every simulation in that world.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public long TickCount
    {
        get
        {
            ThrowIfDisposed();
            return _kernel.TickCount;
        }
    }

    /// <summary>
    ///     Releases all registered chunks and resources owned by the simulation.
    /// </summary>
    /// <remarks>Disposal is idempotent outside solver execution.</remarks>
    /// <exception cref="InvalidOperationException">
    ///     Called from a solver callback. A simulation built by a public constructor disposes its private world too, so
    ///     it also throws from an event handler or a solver command.
    /// </exception>
    [PublicAPI]
    public void Dispose()
    {
        // The world gate comes first, as on every path that takes both. Unregistering takes it, and a voxel mixture
        // operation takes the world's mixture gate before this simulation's gate.
        lock (World.Gate)
        lock (_mixtureGate)
        {
            if (_disposed)
                return;

            _kernel.EnsureCanExecuteTick();

            // Before anything changes, so a world that refuses disposal keeps this simulation too.
            if (_ownsWorld)
                World.ThrowIfCannotDispose();

            World.UnregisterSimulation(this);
            _kernel.Dispose();
            ClearComponents();
            _disposed = true;
        }

        if (_ownsWorld)
            World.Dispose();
    }

    /// <summary>
    ///     Disposes storage while the containing world already owns registry teardown.
    /// </summary>
    internal void DisposeFromWorld()
    {
        lock (_mixtureGate)
        {
            if (_disposed)
                return;

            _kernel.Dispose();
            ClearComponents();
            _disposed = true;
        }
    }

    /// <summary>
    ///     Adds elapsed real time to the owning world's fixed-step accumulator and processes complete world ticks.
    /// </summary>
    /// <param name="elapsedSeconds">Elapsed real time, in seconds, since the previous update.</param>
    /// <remarks>
    ///     Fractions of a fixed step carry over to later calls. One update keeps at most a quarter second of backlog
    ///     and discards older time, so a long stall cannot start an unbounded catch-up loop. The number of ticks that
    ///     cap allows depends on <see cref="AtmosWorld.TickRate" />.
    ///     This method advances every simulation in the world. When the world owns several simulations, call
    ///     <see cref="AtmosWorld.Update" /> directly.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    /// <exception cref="InvalidOperationException">Called recursively from a solver callback.</exception>
    [PublicAPI]
    public void Update(float elapsedSeconds)
    {
        ThrowIfDisposed();
        World.Update(elapsedSeconds);
    }

    /// <summary>
    ///     Applies a detached configuration, then advances the fixed-step simulation.
    /// </summary>
    /// <param name="elapsedSeconds">Elapsed real time, in seconds, since the previous update.</param>
    /// <param name="config">
    ///     The editable configuration to copy and use for this update and subsequent simulation operations.
    /// </param>
    /// <remarks>
    ///     This replaces the single world-wide configuration, so it applies to every simulation in the owning
    ///     <see cref="AtmosWorld" />. The tick that follows also advances every simulation in the world.
    ///     When the world owns several simulations, call <see cref="AtmosWorld.SetAtmosConfig" /> and
    ///     <see cref="AtmosWorld.Update" /> directly.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="config" /> is <see langword="null" />.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    /// <exception cref="InvalidOperationException">Called recursively from a solver callback.</exception>
    [PublicAPI]
    public void Update(float elapsedSeconds, AtmosConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ThrowIfDisposed();
        _kernel.EnsureCanExecuteTick();
        SetAtmosConfig(config);
        Update(elapsedSeconds);
    }

    /// <summary>
    ///     Applies a detached configuration shared by subsequent operations in the owning world.
    /// </summary>
    /// <param name="config">
    ///     The editable configuration to copy. Later changes to this instance do not affect the simulation.
    /// </param>
    /// <returns><see langword="true" /> when the canonical configuration changed; otherwise <see langword="false" />.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="config" /> is <see langword="null" />.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public bool SetAtmosConfig(AtmosConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        // Not under this simulation's gate. The world takes its own gates, which come before this one.
        ThrowIfDisposed();
        return World.SetAtmosConfig(config);
    }

    /// <summary>
    ///     Creates and registers a chunk using this simulation's fixed chunk dimensions.
    /// </summary>
    /// <param name="position">
    ///     The chunk's position in the chunk grid. This is not a voxel-space position.
    /// </param>
    /// <returns>A lightweight handle that identifies the new chunk to this facade.</returns>
    /// <remarks>
    ///     The simulation owns the new chunk. A handle identifies its grid position and gives no direct access to
    ///     mutable kernel state. Registering the chunk wakes sleeping face neighbors, so they react to the new
    ///     boundary on the next tick.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     A chunk is already registered at <paramref name="position" />, or this is called from a solver callback.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public AtmosChunkHandle CreateAndRegisterChunk(Int3 position)
    {
        ThrowIfDisposed();
        _kernel.CreateAndRegisterChunk(position, _chunkWidth, _chunkHeight, _chunkDepth);
        return new AtmosChunkHandle(position);
    }

    /// <summary>
    ///     Removes a chunk from the simulation and releases the kernel resources it owns.
    /// </summary>
    /// <param name="chunk">A handle identifying the chunk-grid position to remove.</param>
    /// <returns><see langword="true" /> if a chunk was removed; otherwise, <see langword="false" />.</returns>
    /// <remarks>
    ///     Handles identify positions, so a handle from another simulation removes the chunk at the same position.
    ///     Callers must keep each handle with its owning simulation.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    /// <exception cref="InvalidOperationException">Called from a solver callback.</exception>
    [PublicAPI]
    public bool UnregisterChunk(AtmosChunkHandle chunk)
    {
        ThrowIfDisposed();
        bool removed = _kernel.UnregisterChunk(chunk.Position);
        if (removed)
            World.InvalidateLinksForChunk(this, chunk);

        return removed;
    }

    /// <summary>
    ///     Creates a stable reference to one voxel for use in explicit world topology.
    /// </summary>
    /// <param name="chunk">The chunk that owns the voxel.</param>
    /// <param name="localVoxelIndex">The flat local voxel index.</param>
    /// <returns>A value-only cell reference scoped to <see cref="World" />.</returns>
    /// <exception cref="KeyNotFoundException">The chunk is not registered.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The local voxel index is outside the chunk.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public AtmosCellRef GetCellRef(AtmosChunkHandle chunk, ushort localVoxelIndex)
    {
        ThrowIfDisposed();
        if (!_kernel.TryResolveExplicitEndpoint(chunk.Position, localVoxelIndex, out _))
        {
            if (!_kernel.GetChunkPositions().Contains(chunk.Position))
                throw new KeyNotFoundException($"No atmospheric chunk is registered at ({chunk.Position}).");

            throw new ArgumentOutOfRangeException(nameof(localVoxelIndex));
        }

        return new AtmosCellRef(Id, chunk, localVoxelIndex);
    }

    /// <summary>
    ///     Returns handles for every chunk currently registered with the simulation.
    /// </summary>
    /// <remarks>
    ///     The returned array is detached from the simulation. A retained consumer can compare it between calls to
    ///     find added and removed chunks without keeping a second chunk registry.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public AtmosChunkHandle[] GetChunkHandles()
    {
        ThrowIfDisposed();
        Int3[] positions = _kernel.GetChunkPositions();
        return CreateSortedHandles(positions);
    }

    /// <summary>
    ///     Returns a detached handle list only when chunks were added or removed.
    /// </summary>
    /// <param name="knownRevision">The collection revision held by the caller, or a negative value for none.</param>
    /// <param name="revision">The current collection revision.</param>
    /// <param name="handles">The current sorted handles when the method returns <see langword="true" />.</param>
    /// <returns>
    ///     <see langword="true" /> when the collection revision differs from <paramref name="knownRevision" />;
    ///     otherwise <see langword="false" /> and <paramref name="handles" /> is empty.
    /// </returns>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public bool TryGetChunkHandles(
        long knownRevision,
        out long revision,
        out AtmosChunkHandle[] handles)
    {
        ThrowIfDisposed();
        if (!_kernel.TryGetChunkPositions(knownRevision, out revision, out Int3[] positions))
        {
            handles = [];
            return false;
        }

        handles = CreateSortedHandles(positions);
        return true;
    }

    private static AtmosChunkHandle[] CreateSortedHandles(Int3[] positions)
    {
        Array.Sort(positions, Int3.CompareXYZ);

        var handles = new AtmosChunkHandle[positions.Length];
        for (int index = 0; index < positions.Length; index++)
            handles[index] = new AtmosChunkHandle(positions[index]);

        return handles;
    }

    /// <summary>
    ///     Returns a detached copy of the current state of a chunk.
    /// </summary>
    /// <param name="chunk">A handle identifying the chunk to inspect.</param>
    /// <returns>
    ///     A snapshot containing copied physical fields and the chunk's rollback <see cref="ChunkField{T}" /> storage.
    /// </returns>
    /// <remarks>Mutating the returned arrays does not mutate the simulation.</remarks>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public AtmosChunkSnapshot GetChunkSnapshot(AtmosChunkHandle chunk)
    {
        ThrowIfDisposed();
        return _kernel.GetChunkSnapshot(chunk.Position);
    }

    /// <summary>
    ///     Returns detached values for one voxel without copying the chunk's full field arrays.
    /// </summary>
    /// <param name="chunk">The chunk containing the voxel.</param>
    /// <param name="localVoxelIndex">The voxel's flat local index.</param>
    /// <returns>Scalar values plus one moles value per active gas channel.</returns>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="localVoxelIndex" /> is outside the chunk.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public AtmosVoxelSnapshot GetVoxelSnapshot(
        AtmosChunkHandle chunk,
        ushort localVoxelIndex)
    {
        ThrowIfDisposed();
        return _kernel.GetVoxelSnapshot(chunk.Position, localVoxelIndex);
    }

    /// <summary>
    ///     Returns detached values for one voxel only if its chunk is still at an expected version.
    /// </summary>
    /// <remarks>
    ///     The version comparison and the scalar and gas copy run under the simulation state gate. A mismatch
    ///     returns without allocating a gas array, so this suits retained frame tooltips.
    /// </remarks>
    /// <param name="chunk">The chunk containing the voxel.</param>
    /// <param name="localVoxelIndex">The voxel's flat local index.</param>
    /// <param name="expectedVersion">The exact chunk version represented by the caller's frame.</param>
    /// <param name="snapshot">The detached values when this method returns <see langword="true" />.</param>
    /// <returns><see langword="true" /> only when the expected version is still current.</returns>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is outside the chunk and the version matched.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public bool TryGetVoxelSnapshot(
        AtmosChunkHandle chunk,
        ushort localVoxelIndex,
        AtmosChunkVersion expectedVersion,
        out AtmosVoxelSnapshot snapshot)
    {
        ThrowIfDisposed();
        return _kernel.TryGetVoxelSnapshot(chunk.Position, localVoxelIndex, expectedVersion, out snapshot);
    }

    /// <summary>
    ///     Returns a detached snapshot when the version of a chunk is different from a known version.
    /// </summary>
    /// <remarks>
    ///     The snapshot holds all fields, the rollback <see cref="ChunkField{T}" /> storage included. A stage that
    ///     writes a rollback field marks the chunk changed (<see cref="AtmosSolverChunk.MarkChanged" />), so an
    ///     unchanged version also shows unchanged solver arrays.
    /// </remarks>
    /// <param name="chunk">A handle identifying the chunk to inspect.</param>
    /// <param name="knownVersion">The version held by the caller, or <see langword="default" /> for no version.</param>
    /// <param name="snapshot">The new detached snapshot when this method returns <see langword="true" />.</param>
    /// <returns><see langword="true" /> when a new snapshot was created; otherwise <see langword="false" />.</returns>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public bool TryGetChunkSnapshot(
        AtmosChunkHandle chunk,
        AtmosChunkVersion knownVersion,
        out AtmosChunkSnapshot snapshot)
    {
        ThrowIfDisposed();
        return _kernel.TryGetChunkSnapshot(chunk.Position, knownVersion, out snapshot);
    }

    /// <summary>
    ///     Returns selected detached fields when the version of a chunk is different from a known version.
    /// </summary>
    /// <remarks>
    ///     Version comparison and field copies are serialized with simulation ticks and direct API mutations. A
    ///     successful result is therefore a consistent snapshot for the returned version. Give a default known version
    ///     when you add more fields to a cached snapshot. The version also includes the rollback <see
    ///     cref="ChunkField{T}" /> storage that <see cref="AtmosChunkSnapshotFields.SolverArrays" /> copies.
    /// </remarks>
    /// <param name="chunk">A handle identifying the chunk to inspect.</param>
    /// <param name="knownVersion">The version held by the caller, or <see langword="default" /> for no version.</param>
    /// <param name="fields">Per-voxel fields to detach. Metadata and version are always included.</param>
    /// <param name="snapshot">The new detached snapshot when this method returns <see langword="true" />.</param>
    /// <returns><see langword="true" /> when a new snapshot was created; otherwise <see langword="false" />.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fields" /> contains undefined flags.</exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public bool TryGetChunkSnapshot(
        AtmosChunkHandle chunk,
        AtmosChunkVersion knownVersion,
        AtmosChunkSnapshotFields fields,
        out AtmosChunkSnapshot snapshot)
    {
        ThrowIfDisposed();
        return _kernel.TryGetChunkSnapshot(chunk.Position, knownVersion, fields, out snapshot);
    }

    /// <summary>
    ///     Captures all changed requests from one coherent simulation state.
    /// </summary>
    /// <remarks>
    ///     Version checks and requested field copies run under one state gate. The result omits handles that were
    ///     unregistered after a detached handle enumeration. Duplicate positions are rejected.
    /// </remarks>
    /// <param name="requests">Conditional per-chunk field requests.</param>
    /// <returns>The coherent tick count and changed detached chunk snapshots.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="requests" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">Two requests name the same chunk position.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A request contains undefined field flags.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public AtmosChunkSnapshotBatch GetChangedChunkSnapshots(
        IReadOnlyList<AtmosChunkSnapshotRequest> requests)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(requests);
        return _kernel.GetChangedChunkSnapshots(requests);
    }

    /// <summary>
    ///     Assigns one classification to every voxel in a chunk.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="classification">The air, solid, or void classification to assign.</param>
    /// <remarks>
    ///     Numos deletes the gas of an air voxel that becomes solid or void. A voxel that changes between air, solid
    ///     and void wakes the chunk. It also wakes the sleeping neighbor chunk across each chunk face that the voxel is
    ///     on. A change from one air room to a different air room wakes no chunk.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void SetChunkClassification(AtmosChunkHandle chunk, VoxelClassification classification)
    {
        ThrowIfDisposed();
        _kernel.SetChunkClassification(chunk.Position, classification);
    }

    /// <summary>
    ///     Gives one classification to all voxels in a chunk, and selects what occurs to the gas of the air voxels that
    ///     become solid.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="classification">The air, solid, or void classification to assign.</param>
    /// <param name="displacement">
    ///     What occurs to the gas of an air voxel that becomes solid. <see cref="GasDisplacement.Delete" /> deletes it.
    ///     <see cref="GasDisplacement.Displace" /> pushes it into the voxels around the edit.
    /// </param>
    /// <remarks>
    ///     A full chunk that becomes solid pushes its gas into the neighbor chunks, through the faces on the chunk
    ///     edge. A voxel that changes between air, solid and void wakes the chunk. It also wakes the sleeping neighbor
    ///     chunk across each face that the voxel is on. Each chunk that receives gas also wakes.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="displacement" /> is not a <see cref="GasDisplacement" /> value.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     A solver callback calls it during a tick with a solid <paramref name="classification" /> and
    ///     <see cref="GasDisplacement.Displace" />. Numos changes nothing and records nothing.
    /// </exception>
    [PublicAPI]
    public void SetChunkClassification(
        AtmosChunkHandle chunk, VoxelClassification classification, GasDisplacement displacement)
    {
        ThrowIfDisposed();
        _kernel.SetChunkClassification(chunk.Position, classification, displacement);
    }

    /// <summary>
    ///     Assigns one classification to the voxels on every simulated outer face of a chunk.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="classification">The air, solid, or void classification to assign.</param>
    /// <remarks>
    ///     X and Y faces are always included. Z faces are included only when the chunk has more than one layer, so a
    ///     two-dimensional chunk gets a perimeter and is not classified entirely. Numos deletes the gas of an air voxel
    ///     that becomes solid or void. A voxel that changes between air, solid and void wakes the chunk. It also wakes
    ///     the sleeping neighbor chunk across each chunk face that the voxel is on. A change from one air room to a
    ///     different air room wakes no chunk.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void SetChunkBoundaryClassification(
        AtmosChunkHandle chunk,
        VoxelClassification classification)
    {
        ThrowIfDisposed();
        _kernel.SetChunkBoundaryClassification(chunk.Position, classification);
    }

    /// <summary>
    ///     Gives one classification to the voxels on each simulated outer face of a chunk, and selects what occurs to
    ///     the gas of the air voxels that become solid.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="classification">The air, solid, or void classification to assign.</param>
    /// <param name="displacement">
    ///     What occurs to the gas of an air voxel that becomes solid. <see cref="GasDisplacement.Delete" /> deletes it.
    ///     <see cref="GasDisplacement.Displace" /> pushes it into the voxels around the edit.
    /// </param>
    /// <remarks>
    ///     X and Y faces are always included. Z faces are included only when the chunk has more than one layer, so a
    ///     two-dimensional chunk gets a perimeter and is not classified entirely. A solid shell pushes its gas into the
    ///     inner voxels of the chunk and into the neighbor chunks. A voxel that changes between air, solid and void
    ///     wakes the chunk. It also wakes the sleeping neighbor chunk across each face that the voxel is on. Each chunk
    ///     that receives gas also wakes.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="displacement" /> is not a <see cref="GasDisplacement" /> value.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     A solver callback calls it during a tick with a solid <paramref name="classification" /> and
    ///     <see cref="GasDisplacement.Displace" />. Numos changes nothing and records nothing.
    /// </exception>
    [PublicAPI]
    public void SetChunkBoundaryClassification(
        AtmosChunkHandle chunk,
        VoxelClassification classification,
        GasDisplacement displacement)
    {
        ThrowIfDisposed();
        _kernel.SetChunkBoundaryClassification(chunk.Position, classification, displacement);
    }

    /// <summary>
    ///     Assigns a classification to one voxel addressed by its flat local index.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="classification">The air, solid, or void classification to assign.</param>
    /// <remarks>
    ///     Numos deletes the gas of an air voxel that becomes solid or void. A voxel that changes between air, solid
    ///     and void wakes the chunk. It also wakes the sleeping neighbor chunk across each chunk face that the voxel is
    ///     on. A change from one air room to a different air room wakes no chunk.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="localVoxelIndex" /> is outside the chunk.</exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void SetVoxelClassification(
        AtmosChunkHandle chunk, ushort localVoxelIndex,
        VoxelClassification classification)
    {
        ThrowIfDisposed();
        _kernel.SetVoxelClassification(chunk.Position, localVoxelIndex, classification);
    }

    /// <summary>
    ///     Gives a classification to one voxel at its flat local index, and selects what occurs to its gas when it
    ///     changes from air to solid.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="classification">The air, solid, or void classification to assign.</param>
    /// <param name="displacement">
    ///     What occurs to the gas of an air voxel that becomes solid. <see cref="GasDisplacement.Delete" /> deletes it.
    ///     <see cref="GasDisplacement.Displace" /> pushes it into the voxels around the edit.
    /// </param>
    /// <remarks>
    ///     Use <see cref="GasDisplacement.Displace" /> for a door, shutter or wall that closes during play, so the
    ///     room keeps its gas. A voxel that changes between air, solid and void wakes the chunk. It also wakes the
    ///     sleeping neighbor chunk across each face that the voxel is on. Each chunk that receives gas also wakes.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk, or <paramref name="displacement" /> is not a <see
    ///     cref="GasDisplacement" /> value.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     A solver callback calls it during a tick with a solid <paramref name="classification" /> and
    ///     <see cref="GasDisplacement.Displace" />. Numos changes nothing and records nothing.
    /// </exception>
    [PublicAPI]
    public void SetVoxelClassification(
        AtmosChunkHandle chunk, ushort localVoxelIndex,
        VoxelClassification classification,
        GasDisplacement displacement)
    {
        ThrowIfDisposed();
        _kernel.SetVoxelClassification(chunk.Position, localVoxelIndex, classification, displacement);
    }

    /// <summary>
    ///     Assigns a classification to one voxel addressed by local coordinates.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="x">The zero-based local x-coordinate.</param>
    /// <param name="y">The zero-based local y-coordinate.</param>
    /// <param name="z">The zero-based local z-coordinate.</param>
    /// <param name="classification">The air, solid, or void classification to assign.</param>
    /// <remarks>
    ///     Numos deletes the gas of an air voxel that becomes solid or void. A voxel that changes between air, solid
    ///     and void wakes the chunk. It also wakes the sleeping neighbor chunk across each chunk face that the voxel is
    ///     on. A change from one air room to a different air room wakes no chunk.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">A local coordinate is outside the chunk.</exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void SetVoxelClassification(
        AtmosChunkHandle chunk, int x, int y, int z,
        VoxelClassification classification)
    {
        ThrowIfDisposed();
        _kernel.SetVoxelClassification(chunk.Position, x, y, z, classification);
    }

    /// <summary>
    ///     Gives a classification to one voxel at local coordinates, and selects what occurs to its gas when it changes
    ///     from air to solid.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="x">The zero-based local x-coordinate.</param>
    /// <param name="y">The zero-based local y-coordinate.</param>
    /// <param name="z">The zero-based local z-coordinate.</param>
    /// <param name="classification">The air, solid, or void classification to assign.</param>
    /// <param name="displacement">
    ///     What occurs to the gas of an air voxel that becomes solid. <see cref="GasDisplacement.Delete" /> deletes it.
    ///     <see cref="GasDisplacement.Displace" /> pushes it into the voxels around the edit.
    /// </param>
    /// <remarks>
    ///     Use <see cref="GasDisplacement.Displace" /> for a door, shutter or wall that closes during play, so the
    ///     room keeps its gas. A voxel that changes between air, solid and void wakes the chunk. It also wakes the
    ///     sleeping neighbor chunk across each face that the voxel is on. Each chunk that receives gas also wakes.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A local coordinate is not in the chunk, or <paramref name="displacement" /> is not a <see
    ///     cref="GasDisplacement" /> value.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     A solver callback calls it during a tick with a solid <paramref name="classification" /> and
    ///     <see cref="GasDisplacement.Displace" />. Numos changes nothing and records nothing.
    /// </exception>
    [PublicAPI]
    public void SetVoxelClassification(
        AtmosChunkHandle chunk, int x, int y, int z,
        VoxelClassification classification,
        GasDisplacement displacement)
    {
        ThrowIfDisposed();
        _kernel.SetVoxelClassification(chunk.Position, x, y, z, classification, displacement);
    }

    /// <summary>
    ///     Gives one classification to a set of voxels in the chunks of this simulation, as one edit, and selects what
    ///     occurs to the gas of the air voxels that become solid.
    /// </summary>
    /// <param name="voxels">
    ///     The voxels. Their order is not important. Each voxel must refer to this simulation (<see cref="Id" />). When
    ///     a voxel is in the list two times, Numos changes it one time. An empty list changes nothing and records
    ///     nothing.
    /// </param>
    /// <param name="classification">The air, solid, or void classification to assign.</param>
    /// <param name="displacement">
    ///     What happens to the gas of an air voxel that turns solid. <see cref="GasDisplacement.Delete" /> deletes it.
    ///     <see cref="GasDisplacement.Displace" /> pushes it into the open voxels adjacent to the set.
    /// </param>
    /// <remarks>
    ///     <para>
        ///         Use this overload when you close more than one voxel at the same time with <see
        ///         cref="GasDisplacement.Displace" />, such as a door that is more than one voxel wide. Numos collects
        ///         the gas of all of the set before it changes a voxel, so no voxel of the set receives gas. If you
        ///         make one call for each voxel, a call can push the gas of a voxel into a neighbor that a later call
        ///         closes. And when the earlier calls closed all open neighbors of a voxel, Numos deletes the gas of
        ///         that voxel. For a box, the result is the same as that of <see cref="EditVoxelBox" /> with the same
        ///         classification and displacement.
    ///     </para>
    ///     <para>
        ///         Numos validates each voxel before it changes one, and records one operation. A voxel that changes
        ///         between air, solid and void wakes its chunk. It also wakes the sleeping neighbor chunk across each
        ///         face that the voxel is on. Each chunk that receives gas also wakes.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="voxels" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    ///     A voxel refers to a different simulation, or the voxels are in more than 1,000,000 chunks.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A voxel index is not in its chunk, or <paramref name="displacement" /> is not a <see cref="GasDisplacement"
    ///     /> value.
    /// </exception>
    /// <exception cref="KeyNotFoundException">A voxel refers to a chunk that is not registered.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     A solver callback calls it during a tick with a solid <paramref name="classification" /> and
    ///     <see cref="GasDisplacement.Displace" />. Numos changes nothing and records nothing.
    /// </exception>
    [PublicAPI]
    public void SetVoxelClassification(
        IReadOnlyList<AtmosCellRef> voxels,
        VoxelClassification classification,
        GasDisplacement displacement)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(voxels);
        var addresses = new AtmosVoxelAddress[voxels.Count];
        for (int index = 0; index < addresses.Length; index++)
        {
            var cell = voxels[index];
            if (cell.Simulation != Id)
                throw new ArgumentException($"Voxel {index} names another simulation.", nameof(voxels));

            addresses[index] = new AtmosVoxelAddress(cell.Chunk.Position, cell.LocalVoxelIndex);
        }

        _kernel.SetVoxelSetClassification(addresses, classification, displacement);
    }

    /// <summary>
    ///     Stores the faces of one air voxel that stop gas flow, for a voxel at its flat local index.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="faces">
    ///     The blocked faces. <see cref="VoxelFaces.None" /> opens each face, and <see cref="VoxelFaces.All" /> seals
    ///     the voxel with its gas in it.
    /// </param>
    /// <remarks>
    ///     <para>
        ///         The face between two voxels is blocked when the mask of one of the two voxels closes its side of
        ///         that face (<see cref="VoxelFaceDirections.IsFaceBlocked" />). The mask does not write to the
        ///         neighbor.
    ///     </para>
    ///     <para>
        ///         Only air voxels have a mask. When a voxel becomes solid or void, Numos sets its mask to <see
        ///         cref="VoxelFaces.None" />, so send the mask again when the voxel becomes air again.
    ///     </para>
    ///     <para>
        ///         Numos records the call also when the mask does not change. A change wakes the chunk. It also wakes
        ///         the sleeping neighbor chunk across each changed face that is on the chunk edge.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is outside the chunk, or <paramref name="faces" /> sets a bit outside
    ///     <see cref="VoxelFaces.All" />.
    /// </exception>
    /// <exception cref="InvalidOperationException">The voxel is solid or void. Numos records nothing.</exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void SetVoxelBlockedFaces(AtmosChunkHandle chunk, ushort localVoxelIndex, VoxelFaces faces)
    {
        ThrowIfDisposed();
        _kernel.SetVoxelBlockedFaces(chunk.Position, localVoxelIndex, faces);
    }

    /// <summary>
    ///     Stores the faces of one air voxel that stop gas flow, for a voxel at local coordinates.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="x">The zero-based local x-coordinate.</param>
    /// <param name="y">The zero-based local y-coordinate.</param>
    /// <param name="z">The zero-based local z-coordinate.</param>
    /// <param name="faces">The blocked faces.</param>
    /// <remarks>
    ///     This overload does the same as <see cref="SetVoxelBlockedFaces(AtmosChunkHandle, ushort, VoxelFaces)" />.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A local coordinate is not in the chunk, or <paramref name="faces" /> sets a bit that is not in <see
    ///     cref="VoxelFaces.All" />.
    /// </exception>
    /// <exception cref="InvalidOperationException">The voxel is solid or void. Numos records nothing.</exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void SetVoxelBlockedFaces(AtmosChunkHandle chunk, int x, int y, int z, VoxelFaces faces)
    {
        ThrowIfDisposed();
        _kernel.SetVoxelBlockedFaces(chunk.Position, x, y, z, faces);
    }

    /// <summary>
    ///     Gets the blocked faces stored on one voxel.
    /// </summary>
    /// <param name="chunk">A handle identifying the chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <returns>
    ///     The own mask of the voxel, without the masks of the neighbors. For a solid or void voxel, the method returns
    ///     <see cref="VoxelFaces.None" />.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public VoxelFaces GetBlockedFaces(AtmosChunkHandle chunk, ushort localVoxelIndex)
    {
        ThrowIfDisposed();
        return _kernel.GetBlockedFaces(chunk.Position, localVoxelIndex);
    }

    /// <summary>
    ///     Stores how easily gas goes through one air voxel, for a voxel at its flat local index.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="permeability">
    ///     The permeability relative to open air, a normal float that is more than 0 and not more than 1 (see
    ///     <see cref="VoxelPermeability.IsValid" />). <see cref="VoxelPermeability.Open" /> is open air.
    /// </param>
    /// <remarks>
    ///     <para>
        ///         The value applies to all six faces of the voxel. For each face, <see
        ///         cref="VoxelPermeability.FaceFactor" /> calculates one value from the values of the two voxels, and
        ///         <see cref="GetFaceFactor" /> returns the result. To seal a voxel, set its blocked faces with <see
        ///         cref="SetVoxelBlockedFaces(AtmosChunkHandle, ushort, VoxelFaces)" />.
    ///     </para>
    ///     <para>
        ///         Only air voxels have a permeability. When a voxel becomes solid or void, Numos sets its permeability
        ///         to <see cref="VoxelPermeability.Open" />, so send the value again when the voxel becomes air again.
    ///     </para>
    ///     <para>
        ///         Numos records the call also when the value does not change. A change wakes the chunk. It also wakes
        ///         the sleeping neighbor chunk across each chunk edge that the voxel is on.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk, or <paramref name="permeability" /> does not pass
    ///     <see cref="VoxelPermeability.IsValid" />. Numos records nothing.
    /// </exception>
    /// <exception cref="InvalidOperationException">The voxel is solid or void. Numos records nothing.</exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void SetVoxelPermeability(AtmosChunkHandle chunk, ushort localVoxelIndex, float permeability)
    {
        ThrowIfDisposed();
        _kernel.SetVoxelPermeability(chunk.Position, localVoxelIndex, permeability);
    }

    /// <summary>
    ///     Stores how easily gas goes through one air voxel, for a voxel at local coordinates.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="x">The zero-based local x-coordinate.</param>
    /// <param name="y">The zero-based local y-coordinate.</param>
    /// <param name="z">The zero-based local z-coordinate.</param>
    /// <param name="permeability">The permeability relative to open air, in (0, 1].</param>
    /// <remarks>
    ///     This overload does the same as <see cref="SetVoxelPermeability(AtmosChunkHandle, ushort, float)" />.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A local coordinate is not in the chunk, or <paramref name="permeability" /> does not pass <see
    ///     cref="VoxelPermeability.IsValid" />. Numos records nothing.
    /// </exception>
    /// <exception cref="InvalidOperationException">The voxel is solid or void. Numos records nothing.</exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void SetVoxelPermeability(AtmosChunkHandle chunk, int x, int y, int z, float permeability)
    {
        ThrowIfDisposed();
        _kernel.SetVoxelPermeability(chunk.Position, x, y, z, permeability);
    }

    /// <summary>
    ///     Gets the permeability stored on one voxel.
    /// </summary>
    /// <param name="chunk">A handle identifying the chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <returns>
    ///     The own permeability of the voxel, in (0, 1], without the values of the neighbors. For a solid or void
    ///     voxel, the method returns <see cref="VoxelPermeability.Open" />.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public float GetPermeability(AtmosChunkHandle chunk, ushort localVoxelIndex)
    {
        ThrowIfDisposed();
        return _kernel.GetPermeability(chunk.Position, localVoxelIndex);
    }

    /// <summary>
    ///     Gets how much gas the face between one voxel and its neighbor lets go through, relative to an open face.
    /// </summary>
    /// <param name="chunk">A handle identifying the chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="face">Only one face of the voxel. It selects the neighbor.</param>
    /// <returns>
    ///     A factor in [0, 1]. It is 0 when one of the two voxels is solid, when the two voxels are void, or when the
    ///     mask of one of the two voxels closes the face. It is also 0 when the neighbor is in a chunk that is not
    ///     registered. In all other conditions, it is <see cref="VoxelPermeability.FaceFactor" /> of the two
    ///     permeabilities.
    /// </returns>
    /// <remarks>
    ///     The neighbor can be in the next chunk of this simulation. Explicit links (portals and docks) are not faces,
    ///     and this method ignores them. The result is the same from the two sides of the face.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="face" /> does not set one face only.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    /// <example>
    ///     <code>
    ///     simulation.SetVoxelPermeability(chunk, 5, 0.1f);
    ///     float k = simulation.GetFaceFactor(chunk, 5, VoxelFaces.PosX); // about 0.18 beside open air
    ///     </code>
    /// </example>
    [PublicAPI]
    public float GetFaceFactor(AtmosChunkHandle chunk, ushort localVoxelIndex, VoxelFaces face)
    {
        ThrowIfDisposed();
        return _kernel.GetFaceFactor(chunk.Position, localVoxelIndex, face);
    }

    /// <summary>
    ///     Sets the stored temperature of one voxel addressed by its flat local index.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="temperature">The raw temperature value to store, in kelvins.</param>
    /// <remarks>
    ///     Numos stores the value without validation or normalization. Snapshots show that raw value until a later
    ///     operation overwrites it. Numos updates the pressure cache immediately. The call wakes a sleeping chunk, so
    ///     the next tick uses the new temperature and pressure. When Numos calculates pressure and sensible energy for
    ///     a voxel with gas, it uses <see cref="AtmosConfig.DefaultTemperatureFallback" /> if the stored value is not
    ///     finite or not positive.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void SetVoxelTemperature(AtmosChunkHandle chunk, ushort localVoxelIndex, float temperature)
    {
        ThrowIfDisposed();
        _kernel.SetVoxelTemperature(chunk.Position, localVoxelIndex, temperature);
    }

    /// <summary>
    ///     Sets the stored temperature of one voxel addressed by local coordinates.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="x">The zero-based local x-coordinate.</param>
    /// <param name="y">The zero-based local y-coordinate.</param>
    /// <param name="z">The zero-based local z-coordinate.</param>
    /// <param name="temperature">The raw temperature value to store, in kelvins.</param>
    /// <remarks>
    ///     Numos stores the value without validation or normalization. Snapshots show that raw value until a later
    ///     operation overwrites it. Numos updates the pressure cache immediately. The call wakes a sleeping chunk, so
    ///     the next tick uses the new temperature and pressure. When Numos calculates pressure and sensible energy for
    ///     a voxel with gas, it uses <see cref="AtmosConfig.DefaultTemperatureFallback" /> if the stored value is not
    ///     finite or not positive.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">A local coordinate is not in the chunk.</exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void SetVoxelTemperature(AtmosChunkHandle chunk, int x, int y, int z, float temperature)
    {
        ThrowIfDisposed();
        _kernel.SetVoxelTemperature(chunk.Position, x, y, z, temperature);
    }

    /// <summary>
    ///     Adds gas to one voxel addressed by its flat local index and wakes its chunk.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="gasId">The registered gas channel identifier. Prefer the gas-name overload for application code.</param>
    /// <param name="moles">The amount of gas to add, in moles.</param>
    /// <param name="temperature">The temperature of the added gas, in kelvins.</param>
    /// <remarks>
    ///     Injection into a solid or void voxel is silently ignored and does not wake the chunk.
    ///     The added gas carries sensible internal energy from its molar heat capacity at constant volume. Numos
    ///     updates the stored temperature by energy balance.
    ///     Before blending, Numos recomputes the heat capacity of the gas already in the voxel from the current
    ///     <see cref="Config" />. A non-finite or nonpositive configured heat capacity uses
    ///     <see cref="AtmosConfig.DefaultMolarHeatCapacityAtConstantVolume" />.
    ///     When gas is already present and the stored temperature is non-finite or nonpositive, the prior sensible
    ///     energy uses <see cref="AtmosConfig.DefaultTemperatureFallback" />. An empty voxel adopts the incoming
    ///     temperature.
    ///     The gas appears in the voxel with only its internal energy. For gas pushed in by a vent, use
    ///     <see cref="VentGasToVoxel(AtmosChunkHandle, ushort, int, float, float)" />.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="localVoxelIndex" /> is outside the chunk.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="gasId" /> is not registered, <paramref name="moles" /> is not positive and finite, or
    ///     <paramref name="temperature" /> is negative or non-finite.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void AddGasToVoxel(
        AtmosChunkHandle chunk, ushort localVoxelIndex, int gasId, float moles,
        float temperature)
    {
        lock (_mixtureGate)
        {
            ThrowIfDisposed();
            _kernel.AddGasToVoxel(chunk.Position, localVoxelIndex, gasId, moles, temperature);
        }
    }

    /// <summary>
    ///     Adds gas to one voxel addressed by local coordinates and wakes its chunk.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="x">The zero-based local x-coordinate.</param>
    /// <param name="y">The zero-based local y-coordinate.</param>
    /// <param name="z">The zero-based local z-coordinate.</param>
    /// <param name="gasId">The registered gas channel identifier. Prefer the gas-name overload for application code.</param>
    /// <param name="moles">The amount of gas to add, in moles.</param>
    /// <param name="temperature">The temperature of the added gas, in kelvins.</param>
    /// <remarks>
    ///     Injection into a solid or void voxel is silently ignored and does not wake the chunk.
    ///     The added gas carries sensible internal energy from its molar heat capacity at constant volume. Numos
    ///     updates the stored temperature by energy balance.
    ///     Before blending, Numos recomputes the heat capacity of the gas already in the voxel from the current
    ///     <see cref="Config" />. A non-finite or nonpositive configured heat capacity uses
    ///     <see cref="AtmosConfig.DefaultMolarHeatCapacityAtConstantVolume" />.
    ///     When gas is already present and the stored temperature is non-finite or nonpositive, the prior sensible
    ///     energy uses <see cref="AtmosConfig.DefaultTemperatureFallback" />. An empty voxel adopts the incoming
    ///     temperature.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">A local coordinate is outside the chunk.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="gasId" /> is not registered, <paramref name="moles" /> is not positive and finite, or
    ///     <paramref name="temperature" /> is negative or non-finite.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void AddGasToVoxel(
        AtmosChunkHandle chunk, int x, int y, int z, int gasId, float moles,
        float temperature)
    {
        lock (_mixtureGate)
        {
            ThrowIfDisposed();
            _kernel.AddGasToVoxel(chunk.Position, x, y, z, gasId, moles, temperature);
        }
    }


    /// <summary>
    ///     Adds a registered gas by name to one voxel addressed by its flat local index and wakes its chunk.
    /// </summary>
    /// <param name="chunk">The target chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based flat index.</param>
    /// <param name="gasName">The exact, case-sensitive name in the simulation's gas registry.</param>
    /// <param name="moles">The positive, finite amount to add, in moles.</param>
    /// <param name="temperature">The nonnegative, finite incoming temperature, in kelvins.</param>
    /// <remarks>
    ///     Resolves <paramref name="gasName" /> and forwards to the gas-ID overload. Solid and void voxels ignore the
    ///     injection, and the incoming sensible energy mixes with the voxel's gas the same way.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">The gas name or chunk is not registered.</exception>
    /// <exception cref="ArgumentException">The gas name is null or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The voxel address, amount, or temperature is invalid.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void AddGasToVoxel(
        AtmosChunkHandle chunk, ushort localVoxelIndex,
        string gasName, float moles, float temperature)
    {
        lock (_mixtureGate)
        {
            AddGasToVoxel(chunk, localVoxelIndex, ResolveGasName(gasName), moles, temperature);
        }
    }

    /// <summary>
    ///     Adds a registered gas by name to one voxel addressed by local coordinates and wakes its chunk.
    /// </summary>
    /// <param name="chunk">The target chunk.</param>
    /// <param name="x">The local x-coordinate.</param>
    /// <param name="y">The local y-coordinate.</param>
    /// <param name="z">The local z-coordinate.</param>
    /// <param name="gasName">The exact, case-sensitive name in the simulation's gas registry.</param>
    /// <param name="moles">The positive, finite amount to add, in moles.</param>
    /// <param name="temperature">The nonnegative, finite incoming temperature, in kelvins.</param>
    /// <remarks>
    ///     Resolves <paramref name="gasName" /> and forwards to the gas-ID overload. Solid and void voxels ignore the
    ///     injection, and the incoming sensible energy mixes with the voxel's gas the same way.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">The gas name or chunk is not registered.</exception>
    /// <exception cref="ArgumentException">The gas name is null or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The voxel address, amount, or temperature is invalid.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void AddGasToVoxel(
        AtmosChunkHandle chunk, int x, int y, int z,
        string gasName, float moles, float temperature)
    {
        lock (_mixtureGate)
        {
            AddGasToVoxel(chunk, x, y, z, ResolveGasName(gasName), moles, temperature);
        }
    }

    /// <summary>
    ///     Vents gas into one voxel addressed by its flat local index and wakes its chunk.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="gasId">The registered gas channel identifier. Prefer the gas-name overload for application code.</param>
    /// <param name="moles">The amount of gas to vent in, in moles.</param>
    /// <param name="temperature">The temperature of the vented gas, in kelvins.</param>
    /// <remarks>
    ///     A vent pushes gas in through a pipe and does flow work, so the voxel gains the enthalpy
    ///     <c>n * (cv + R) * T</c> instead of the internal energy <c>n * cv * T</c>. An empty voxel settles at
    ///     gamma times <paramref name="temperature" />. Use this method for vents and other pressurized sources. Use
    ///     <see cref="AddGasToVoxel(AtmosChunkHandle, ushort, int, float, float)" /> for gas that appears in the voxel
    ///     at the given temperature. The wake, validation, and recording rules match that method.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The voxel address is outside the chunk, the gas is not registered, <paramref name="moles" /> is not positive
    ///     and finite, or <paramref name="temperature" /> is negative or non-finite.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void VentGasToVoxel(
        AtmosChunkHandle chunk, ushort localVoxelIndex, int gasId, float moles,
        float temperature)
    {
        lock (_mixtureGate)
        {
            ThrowIfDisposed();
            _kernel.VentGasToVoxel(chunk.Position, localVoxelIndex, gasId, moles, temperature);
        }
    }

    /// <summary>
    ///     Vents gas into one voxel addressed by local coordinates and wakes its chunk.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="x">The zero-based local x-coordinate.</param>
    /// <param name="y">The zero-based local y-coordinate.</param>
    /// <param name="z">The zero-based local z-coordinate.</param>
    /// <param name="gasId">The registered gas channel identifier. Prefer the gas-name overload for application code.</param>
    /// <param name="moles">The amount of gas to vent in, in moles.</param>
    /// <param name="temperature">The temperature of the vented gas, in kelvins.</param>
    /// <remarks>
    ///     A vent pushes gas in through a pipe and does flow work, so the voxel gains the enthalpy
    ///     <c>n * (cv + R) * T</c> instead of the internal energy <c>n * cv * T</c>. An empty voxel settles at
    ///     gamma times <paramref name="temperature" />. Use this method for vents and other pressurized sources. Use
    ///     <see cref="AddGasToVoxel(AtmosChunkHandle, ushort, int, float, float)" /> for gas that appears in the voxel
    ///     at the given temperature. The wake, validation, and recording rules match that method.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The voxel address is outside the chunk, the gas is not registered, <paramref name="moles" /> is not positive
    ///     and finite, or <paramref name="temperature" /> is negative or non-finite.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void VentGasToVoxel(
        AtmosChunkHandle chunk, int x, int y, int z, int gasId, float moles,
        float temperature)
    {
        lock (_mixtureGate)
        {
            ThrowIfDisposed();
            _kernel.VentGasToVoxel(chunk.Position, x, y, z, gasId, moles, temperature);
        }
    }

    /// <summary>
    ///     Vents a registered gas by name into one voxel addressed by its flat local index and wakes its chunk.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="gasName">The exact, case-sensitive name in the simulation's gas registry.</param>
    /// <param name="moles">The amount of gas to vent in, in moles.</param>
    /// <param name="temperature">The temperature of the vented gas, in kelvins.</param>
    /// <remarks>
    ///     A vent pushes gas in through a pipe and does flow work, so the voxel gains the enthalpy
    ///     <c>n * (cv + R) * T</c> instead of the internal energy <c>n * cv * T</c>. An empty voxel settles at
    ///     gamma times <paramref name="temperature" />. Use this method for vents and other pressurized sources. Use
    ///     <see cref="AddGasToVoxel(AtmosChunkHandle, ushort, int, float, float)" /> for gas that appears in the voxel
    ///     at the given temperature. The wake, validation, and recording rules match that method.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The voxel address is outside the chunk, the gas is not registered, <paramref name="moles" /> is not positive
    ///     and finite, or <paramref name="temperature" /> is negative or non-finite.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void VentGasToVoxel(
        AtmosChunkHandle chunk, ushort localVoxelIndex,
        string gasName, float moles, float temperature)
    {
        lock (_mixtureGate)
        {
            ThrowIfDisposed();
            VentGasToVoxel(chunk, localVoxelIndex, ResolveGasName(gasName), moles, temperature);
        }
    }

    /// <summary>
    ///     Vents a registered gas by name into one voxel addressed by local coordinates and wakes its chunk.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="x">The zero-based local x-coordinate.</param>
    /// <param name="y">The zero-based local y-coordinate.</param>
    /// <param name="z">The zero-based local z-coordinate.</param>
    /// <param name="gasName">The exact, case-sensitive name in the simulation's gas registry.</param>
    /// <param name="moles">The amount of gas to vent in, in moles.</param>
    /// <param name="temperature">The temperature of the vented gas, in kelvins.</param>
    /// <remarks>
    ///     A vent pushes gas in through a pipe and does flow work, so the voxel gains the enthalpy
    ///     <c>n * (cv + R) * T</c> instead of the internal energy <c>n * cv * T</c>. An empty voxel settles at
    ///     gamma times <paramref name="temperature" />. Use this method for vents and other pressurized sources. Use
    ///     <see cref="AddGasToVoxel(AtmosChunkHandle, ushort, int, float, float)" /> for gas that appears in the voxel
    ///     at the given temperature. The wake, validation, and recording rules match that method.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The voxel address is outside the chunk, the gas is not registered, <paramref name="moles" /> is not positive
    ///     and finite, or <paramref name="temperature" /> is negative or non-finite.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void VentGasToVoxel(
        AtmosChunkHandle chunk, int x, int y, int z,
        string gasName, float moles, float temperature)
    {
        lock (_mixtureGate)
        {
            ThrowIfDisposed();
            VentGasToVoxel(chunk, x, y, z, ResolveGasName(gasName), moles, temperature);
        }
    }

    /// <summary>
    ///     Wakes a chunk so its gas-bearing voxels participate in subsequent simulation ticks.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void WakeChunk(AtmosChunkHandle chunk)
    {
        ThrowIfDisposed();
        _kernel.WakeChunk(chunk.Position);
    }

    /// <summary>
    ///     Puts a chunk to sleep so it is skipped by subsequent simulation ticks.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <remarks>Calling <see cref="WakeChunk" /> or adding gas to a non-solid, non-void voxel wakes it again.</remarks>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public void SleepChunk(AtmosChunkHandle chunk)
    {
        ThrowIfDisposed();
        _kernel.SleepChunk(chunk.Position);
    }

    /// <summary>
    ///     Runs exactly one fixed tick for every simulation in the owning <see cref="World" />.
    /// </summary>
    /// <remarks>
    ///     This bypasses the elapsed-time accumulator and increments <see cref="TickCount" /> by one. It suits
    ///     deterministic driving and tests. When the world owns several simulations, call
    ///     <see cref="AtmosWorld.Tick" /> directly.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    /// <exception cref="InvalidOperationException">Called recursively from a solver callback.</exception>
    [PublicAPI]
    public void Tick()
    {
        ThrowIfDisposed();
        World.Tick();
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}