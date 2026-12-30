using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using JetBrains.Annotations;
using Numos.CoreSim;
using Numos.CoreSim.Replay;
using Numos.CoreSim.Solvers;
using Numos.CoreSim.Solvers.Pipeline;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;
using Numos.Maths;

namespace Numos.API;

/// <summary>
///     Owns shared atmospheric time, physics configuration, simulation registration, and sparse topology.
/// </summary>
/// <remarks>
///     Simulations created by one world keep independent chunk storage. They can exchange gas and heat through explicit
///     links. Topology mutations wait in a queue until the start of the next fixed tick, so a solver always sees one
///     immutable topology version. Disposing the world disposes every simulation still registered in it.
/// </remarks>
/// <example>
///     Create simulations through the same world when they need to share time or explicit topology:
///     <code>
///     using var world = new AtmosWorld();
///     AtmosSimulation station = world.CreateSimulation(16, 16, 16);
///     AtmosSimulation shuttle = world.CreateSimulation(8, 8, 8);
/// 
///     AtmosChunkHandle stationChunk = station.CreateAndRegisterChunk(new Int3(0, 0, 0));
///     AtmosChunkHandle shuttleChunk = shuttle.CreateAndRegisterChunk(new Int3(0, 0, 0));
///     AtmosCellRef stationCell = station.GetCellRef(stationChunk, 0);
///     AtmosCellRef shuttleCell = shuttle.GetCellRef(shuttleChunk, 0);
///     AtmosPortalHandle portal = world.CreatePortal(stationCell, shuttleCell);
///     world.Tick(); // Activates the portal, then advances both simulations.
///     </code>
/// </example>
public sealed partial class AtmosWorld : IDisposable
{
    /// <summary>
    ///     The tick rate, in ticks per second, that <see cref="AtmosWorld(AtmosConfig, AtmosSolverLayout)" /> and the
    ///     other constructors without a tick rate give the world.
    /// </summary>
    [PublicAPI]
    public const int DefaultTickRate = 960;

    private const int MinimumTickRate = 20;
    private const int MaximumTickRate = 100_000;

    /// <summary>
    ///     The clock that the chunks of each simulation move forward. <see cref="AtmosWorldSolverContext.SleepRevision"
    ///     /> reads it.
    /// </summary>
    [NumosIgnore]
    internal readonly ChunkLifecycleClock LifecycleClock = new();
    private readonly SortedSet<int> _freeLinkSlots = [];
    private readonly SortedSet<int> _freeSimulationSlots = [];
    private readonly List<LinkSetSlot> _linkSlots = [];
    private readonly Dictionary<AtmosChunkKey, HashSet<int>> _linkSlotsByChunk = [];
    private readonly Dictionary<AtmosSimulationId, HashSet<int>> _linkSlotsBySimulation = [];
    private readonly SortedSet<int> _pendingLinkSlots = [];
    private readonly HashSet<ExplicitEdgeKey> _reservedEdges = [];
    private readonly List<SimulationSlot> _simulationSlots = [];
    // Host frame pacing, not tick state. Replay runs recorded ticks, and a restore sets it to zero.
    [NumosIgnore]
    private double _accumulator;

    [NumosIgnore]
    private ExplicitAtmosEdge[] _activeEdges = [];
    [NumosIgnore]
    private Dictionary<AtmosChunkKey, int> _activeEdgesByChunk = [];
    [NumosIgnore]
    private AtmosConfigSnapshot _config;
    [NumosIgnore]
    private bool _disposed;
    [NumosIgnore]
    private volatile bool _isTickExecuting;
    [NumosIgnore]
    private long _linkSetCollectionRevision;
    [NumosIgnore]
    private AtmosSimulation[] _orderedSimulations = [];
    [NumosIgnore]
    private AtmosSimulation[] _participatingSimulations = [];
    [NumosIgnore]
    internal IReadOnlyList<AtmosSimulation> ParticipatingSimulations { get; private set; } = AtmosSimulationList.Empty;

    internal bool HasSuspendedSimulations => _participatingSimulations.Length != _orderedSimulations.Length;

    // Only a solver callback queues a configuration, and the same tick applies it before it ends.
    [NumosIgnore]
    private AtmosConfigSnapshot? _pendingConfig;
    [NumosIgnore]
    private long _simulationCollectionRevision;

    /// <summary>
    ///     Initializes an empty world with the default atmospheric configuration and the default solver layout.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     No assembly registered a default layout, because its generated <c>NumosModule.EnsureRegistered()</c> did not
    ///     run. Or a stage of the default layout has no <see cref="AtmosSolverCatalog" /> entry.
    /// </exception>
    /// <exception cref="InvalidDataException">
    ///     The constructor state of a stage holds the name of a gas that is not in the gas registry of the world.
    /// </exception>
    public AtmosWorld()
        : this(new AtmosConfig())
    {
    }

    /// <summary>
    ///     Initializes an empty world with a detached copy of a physics configuration and the default solver layout.
    /// </summary>
    /// <inheritdoc cref="AtmosWorld(AtmosConfig, AtmosSolverLayout, int)" path="/param[@name='config']" />
    /// <remarks>
    ///     The world starts with <see cref="AtmosSolverLayoutCatalog.Default" />. A solver package registers it.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="config" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">
    ///     No assembly registered a default layout, because its generated <c>NumosModule.EnsureRegistered()</c> did not
    ///     run. Or a stage of the default layout has no <see cref="AtmosSolverCatalog" /> entry.
    /// </exception>
    /// <exception cref="InvalidDataException">
    ///     The constructor state of a stage holds the name of a gas that is not in the gas registry of the world.
    /// </exception>
    public AtmosWorld(AtmosConfig config)
        : this(RequireConfig(config), AtmosSolverLayoutCatalog.RequireDefault())
    {
    }

    /// <summary>
    ///     Initializes an empty world with a detached copy of a physics configuration and the stages of a layout.
    /// </summary>
    /// <param name="config">
    ///     The editable configuration to copy. Later edits to it do not affect this world until
    ///     <see cref="SetAtmosConfig" /> is called.
    /// </param>
    /// <param name="layout">
    ///     The stages the world starts with. A restore puts in the layout of the checkpoint, but the host-registered
    ///     stages must be the same as in the checkpoint.
    /// </param>
    /// <remarks>
    ///     This overload has the same result as <see cref="AtmosWorld(AtmosConfig)" /> and a call to <see
    ///     cref="AtmosWorldSolverPipeline.ResetToLayout" /> before all other calls. This overload selects the layout
    ///     before a recorder or timeline can attach.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="config" /> or <paramref name="layout" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A stage of <paramref name="layout" /> has no <see cref="AtmosSolverCatalog" /> entry.
    /// </exception>
    /// <exception cref="InvalidDataException">
    ///     The constructor state of a stage holds the name of a gas that is not in the gas registry of the world.
    /// </exception>
    public AtmosWorld(AtmosConfig config, AtmosSolverLayout layout)
        : this(config, layout, DefaultTickRate)
    {
    }

    /// <summary>
    ///     Initializes an empty world with a detached copy of a physics configuration, the stages of a layout, and a
    ///     tick rate.
    /// </summary>
    /// <param name="config">
    ///     The editable configuration to copy. Later edits to it do not affect this world until
    ///     <see cref="SetAtmosConfig" /> is called.
    /// </param>
    /// <param name="layout">The stages the world starts with.</param>
    /// <param name="tickRate">
    ///     Ticks per second of atmospheric time. It must be a multiple of 20 from 20 to 100000, so stage rates of 10
    ///     and 20 runs each second have intervals of a full number of ticks.
    /// </param>
    /// <remarks>
    ///     The tick rate sets the default interval of each stage: <c>max(1, tickRate / runsPerSecond)</c> ticks,
    ///     rounded down. The stage dt is the elapsed time, <c>interval / tickRate</c> seconds. A restore uses the rate
    ///     of the checkpoint.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="config" /> or <paramref name="layout" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="tickRate" /> is not a multiple of 20 from 20 to 100000.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A stage of <paramref name="layout" /> has no <see cref="AtmosSolverCatalog" /> entry.
    /// </exception>
    /// <exception cref="InvalidDataException">
    ///     The constructor state of a stage holds the name of a gas that is not in the gas registry of the world.
    /// </exception>
    public AtmosWorld(AtmosConfig config, AtmosSolverLayout layout, int tickRate)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(layout);
        ValidateTickRate(tickRate, nameof(tickRate));
        AtmosWorldSolverPipeline.ThrowIfLayoutUnresolved(layout);
        TickRate = tickRate;
        _config = config.CreateSnapshot();
        GasMixtures = new AtmosGasMixturePool();
        try
        {
            GasMixtures.SetConfig(_config);
            Solvers = new AtmosWorldSolverPipeline(this, layout);
        }
        catch
        {
            // The caller gets no world to dispose, so only this call can dispose the pool.
            GasMixtures.Dispose();
            throw;
        }

        Services = new AtmosWorldServices(this);
        Events = new AtmosWorldEvents(this);
    }

    internal object Gate { get; } = new();

    /// <summary>
    ///     Gets the writer states that <see cref="AtmosSolverChunk.BeginWrite" /> rents for this world's chunks.
    /// </summary>
    internal ChunkCommitPool CommitPool { get; } = new();

    /// <summary>
    ///     Gets the standalone gas mixtures of this world. The world ticks, checkpoints, and disposes the pool.
    /// </summary>
    internal AtmosGasMixturePool GasMixtures { get; }

    /// <summary>
    ///     Gets whether the world has been disposed. Safe to read without <see cref="Gate" />.
    /// </summary>
    internal bool IsDisposed => Volatile.Read(ref _disposed);

    /// <summary>
    ///     Gets whether a tick is running its solver pipeline. Safe to read from any thread.
    /// </summary>
    internal bool IsTickExecuting => _isTickExecuting;

    /// <summary>
    ///     Gets whether replay is running, without the recording lock. Only the thread that holds <see cref="Gate" />
    ///     may read it, because replay changes it only under that lock.
    /// </summary>
    internal bool IsReplayingWorld => _isReplayingWorld;

    /// <summary>
    ///     Gets the epoch that solver dependency injection is current against.
    /// </summary>
    /// <remarks>
    ///     Advances whenever a service or solver is registered or removed, because either can change what a dependency
    ///     resolves to. Enabling and disabling do not count. Injection skips a disabled solver, so that solver is
    ///     already stale when it returns if anything changed meanwhile. Numos only touches this under
    ///     <see cref="Gate" />.
    /// </remarks>
    [NumosIgnore]
    internal int SolverDependencyEpoch { get; private set; }

    /// <summary>
    ///     Gets the ordered solver pipeline used by subsequent world ticks.
    /// </summary>
    [PublicAPI]
    public AtmosWorldSolverPipeline Solvers { get; }

    /// <summary>
    ///     Gets the host-owned services solvers can look up by type.
    /// </summary>
    /// <remarks>
    ///     Services are not checkpointed and survive <see cref="RestoreCheckpoint(AtmosWorldCheckpoint)" />. See
    ///     <see cref="AtmosWorldServices" /> for keying and threading rules.
    /// </remarks>
    [PublicAPI]
    public AtmosWorldServices Services { get; }

    /// <summary>
    ///     Gets the outbox that delivers stage events to host handlers after each tick.
    /// </summary>
    /// <remarks>
    ///     Stages emit with <see cref="AtmosWorldSolverContext.Emit{T}" />. Events are not checkpointed, hashed, or
    ///     recorded. See <see cref="AtmosWorldEvents" /> for delivery order, replay, and threading rules.
    /// </remarks>
    [PublicAPI]
    public AtmosWorldEvents Events { get; }

    /// <summary>
    ///     Gets the immutable physics configuration shared by every registered simulation.
    /// </summary>
    /// <remarks>
    ///     During a tick, it returns the configuration the tick started with. A change made from a solver callback
    ///     applies when the tick ends.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public AtmosConfigSnapshot Config
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return Volatile.Read(ref _config);
        }
    }

    /// <summary>
    ///     Gets the number of completed fixed world ticks.
    /// </summary>
    [PublicAPI]
    [NumosIgnore]
    public long TickCount { get; private set; }

    /// <summary>
    ///     Gets the number of fixed ticks per second of atmospheric time.
    /// </summary>
    /// <remarks>
    ///     A multiple of 20 from 20 to 100000. The constructor sets it, and a checkpoint restore adopts the
    ///     checkpoint's value.
    /// </remarks>
    [PublicAPI]
    [NumosSerialize]
    public int TickRate { get; private set; }

    /// <summary>
    ///     Gets the atmospheric time the world has simulated so far, in seconds.
    /// </summary>
    /// <remarks>
    ///     Equal to <see cref="TickCount" /> divided by <see cref="TickRate" />.
    /// </remarks>
    [PublicAPI]
    public double SimulatedTime => (double)TickCount / TickRate;

    /// <summary>
    ///     Gets the topology version as of the last tick boundary.
    /// </summary>
    /// <remarks>
    ///     Suspending or resuming a grid changes which links solvers see without advancing this version.
    /// </remarks>
    [PublicAPI]
    [NumosSerialize]
    public ulong TopologyVersion { get; private set; }

    /// <summary>
    ///     Gets a detached list of all registered simulations in ID order, including suspended grids.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public IReadOnlyList<AtmosSimulation> Simulations
    {
        get
        {
            lock (Gate)
            {
                ThrowIfDisposed();
                return _orderedSimulations.ToArray();
            }
        }
    }

    /// <summary>
    ///     Gets a monotonic revision that changes whenever simulation membership changes.
    /// </summary>
    /// <remarks>
    ///     Presentation code can compare this value before it requests a new detached simulation list. Do not compare
    ///     it between worlds.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public long SimulationCollectionRevision
    {
        get
        {
            lock (Gate)
            {
                ThrowIfDisposed();
                return _simulationCollectionRevision;
            }
        }
    }

    /// <summary>
    ///     Gets a monotonic revision that changes whenever a link set or its lifecycle state changes.
    /// </summary>
    /// <remarks>
    ///     Unlike <see cref="TopologyVersion" />, this revision changes as soon as a mutation is queued. Tools can show
    ///     pending activation and removal before the next tick. Do not compare it between worlds.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public long LinkSetCollectionRevision
    {
        get
        {
            lock (Gate)
            {
                ThrowIfDisposed();
                return _linkSetCollectionRevision;
            }
        }
    }

    /// <summary>
    ///     Counts applied explicit edges, including those on suspended grids.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public int ActiveLinkCount
    {
        get
        {
            lock (Gate)
            {
                ThrowIfDisposed();
                return _activeEdges.Length;
            }
        }
    }

    // The checkpoint reads world state under the gate CaptureCheckpoint already holds, so these skip the public
    // accessors' locking and disposal checks.

    /// <summary>
    ///     The completed tick and highest world operation sequence incorporated by the checkpoint.
    /// </summary>
    [NumosSerialize("Position")]
    internal AtmosTimelinePosition CheckpointPosition => new(checked((ulong)TickCount), _lastWorldOperationSequence);

    /// <summary>
    ///     The shared immutable physics configuration.
    /// </summary>
    [NumosSerialize("Config", Codec = typeof(AtmosConfigSnapshotCodec))]
    internal AtmosConfigSnapshot CheckpointConfig => _config;

    /// <summary>
    ///     Every registered simulation in stable simulation-ID order.
    /// </summary>
    [NumosSerialize("Simulations")]
    internal AtmosSimulation[] CheckpointSimulations => _orderedSimulations;

    /// <summary>
    ///     World solver metadata in deterministic execution order.
    /// </summary>
    [NumosSerialize("Solvers")]
    internal IReadOnlyList<AtmosWorldSolverCheckpoint> SolverCheckpoints => Solvers.CaptureCheckpoints();

    /// <summary>
    ///     The <c>[NumosSerialize]</c> state of every class solver that has some, in pipeline order.
    /// </summary>
    [NumosSerialize("SolverStates")]
    internal IReadOnlyList<AtmosWorldSolverStateCheckpoint> SolverStateCheckpoints => CaptureSolverStates();

    /// <summary>
    ///     The generation of every simulation slot, free ones included, so restored identifiers keep their meaning.
    /// </summary>
    [NumosSerialize]
    internal uint[] SimulationGenerations
    {
        get
        {
            var generations = new uint[_simulationSlots.Count];
            for (int index = 0; index < generations.Length; index++)
                generations[index] = _simulationSlots[index].Generation;

            return generations;
        }
    }

    /// <summary>
    ///     Every link-set slot as canonical definitions, free slots and topology waiting for a tick boundary included.
    /// </summary>
    /// <remarks>Numos does not save derived sparse indexes. Restore rebuilds them from these slots.</remarks>
    [NumosSerialize("LinkSlots")]
    internal IReadOnlyList<AtmosWorldLinkSlotCheckpoint> LinkSlotCheckpoints
    {
        get
        {
            var slots = new AtmosWorldLinkSlotCheckpoint[_linkSlots.Count];
            for (int index = 0; index < slots.Length; index++)
            {
                var slot = _linkSlots[index];
                slots[index] = new AtmosWorldLinkSlotCheckpoint(
                    slot.Generation,
                    (byte)slot.State,
                    slot.Kind,
                    ToDefinitions(slot.Edges));
            }

            return slots;
        }
    }

    /// <summary>
    ///     Every standalone gas mixture: the pool's pages, volumes, slot generations, and allocation flags.
    /// </summary>
    [NumosSerialize("GasMixtures")]
    internal AtmosGasMixturePoolCheckpoint CheckpointGasMixtures => GasMixtures.CaptureCheckpoint();

    /// <summary>
    ///     Disposes each registered simulation and each catalog solver that the world owns, and releases the topology
    ///     storage.
    /// </summary>
    /// <remarks>
    ///     Numos disposes each catalog instance that the world made, one time, when the instance is
    ///     <see cref="IDisposable" />. This includes the instance of a removed catalog stage. Numos disposes these
    ///     instances after the simulations. The caller owns each instance that it gives to <c>Register</c>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     The call occurs during a world tick, from an event handler, or from a solver command.
    /// </exception>
    public void Dispose()
    {
        AtmosSimulation[] simulations;
        List<IAtmosWorldSolver>? ownedSolvers;
        lock (Gate)
        {
            if (_disposed)
                return;

            ThrowIfCannotDispose();
            ownedSolvers = Solvers.CollectCatalogSolvers();
            lock (_mixtureGate)
            {
                simulations = _orderedSimulations;
                _simulationSlots.Clear();
                _linkSlots.Clear();
                _activeEdges = [];
                SetOrderedSimulations([]);
                _activeEdgesByChunk.Clear();
                _linkSlotsByChunk.Clear();
                _linkSlotsBySimulation.Clear();
                _pendingLinkSlots.Clear();
                _reservedEdges.Clear();
                _disposed = true;
            }
        }

        foreach (var simulation in simulations)
            simulation.DisposeFromWorld();

        // After the simulations, and under the mixture gate so no mixture operation races the pool teardown.
        lock (_mixtureGate)
        {
            GasMixtures.Dispose();
        }

        AtmosWorldSolverPipeline.DisposeAll(ownedSolvers);
    }

    private static AtmosConfig RequireConfig(AtmosConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config;
    }

    /// <summary>
    ///     Reports whether a tick rate is one that the constructor accepts.
    /// </summary>
    /// <param name="tickRate">The candidate rate, in ticks per second.</param>
    /// <returns><see langword="true" /> for a multiple of 20 from 20 to 100000.</returns>
    [PublicAPI]
    public static bool IsValidTickRate(int tickRate)
    {
        return tickRate is >= MinimumTickRate and <= MaximumTickRate && tickRate % MinimumTickRate == 0;
    }

    /// <summary>
    ///     Throws unless a tick rate is a multiple of 20 from 20 to 100000.
    /// </summary>
    internal static void ValidateTickRate(int tickRate, string parameterName)
    {
        if (!IsValidTickRate(tickRate))
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                tickRate,
                $"The tick rate must be a multiple of {MinimumTickRate} from {MinimumTickRate} to {MaximumTickRate}.");
        }
    }

    /// <summary>
    ///     Runs the checks <see cref="Dispose" /> makes before it changes anything. The caller holds
    ///     <see cref="Gate" />.
    /// </summary>
    /// <remarks>
    ///     A simulation that owns its world calls this before it unregisters itself. Otherwise a rejected world
    ///     disposal would leave the simulation disposed and the world alive.
    /// </remarks>
    internal void ThrowIfCannotDispose()
    {
        ThrowIfTickExecuting("dispose the world");
        ThrowIfDeliveringEvents("dispose the world");
        ThrowIfRunningSolverCommand("dispose the world");
    }

    /// <summary>
    ///     Returns simulation membership only when it changed after a caller's retained revision.
    /// </summary>
    /// <param name="knownRevision">The revision attached to the caller's retained list.</param>
    /// <param name="revision">The current collection revision.</param>
    /// <param name="simulations">A stable-ID-ordered detached array when changed; otherwise an empty array.</param>
    /// <returns><see langword="true" /> when a replacement list was returned.</returns>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public bool TryGetSimulations(
        long knownRevision,
        out long revision,
        out AtmosSimulation[] simulations)
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            revision = _simulationCollectionRevision;
            if (knownRevision == revision)
            {
                simulations = [];
                return false;
            }

            simulations = _orderedSimulations.ToArray();
            return true;
        }
    }

    /// <summary>
    ///     Returns current and pending link sets only when their collection revision changed.
    /// </summary>
    /// <param name="knownRevision">The revision attached to the caller's retained snapshots.</param>
    /// <param name="revision">The current link-set collection revision.</param>
    /// <param name="linkSets">Detached handle-ordered snapshots when changed; otherwise an empty array.</param>
    /// <returns><see langword="true" /> when replacement snapshots were returned.</returns>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public bool TryGetLinkSets(
        long knownRevision,
        out long revision,
        out AtmosWorldLinkSetSnapshot[] linkSets)
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            revision = _linkSetCollectionRevision;
            if (knownRevision == revision)
            {
                linkSets = [];
                return false;
            }

            linkSets = CreateLinkSetSnapshots();
            return true;
        }
    }

    /// <summary>
    ///     Returns detached snapshots of every current or pending link set in handle order.
    /// </summary>
    /// <returns>Immutable link-set snapshots suitable for diagnostics and presentation.</returns>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public IReadOnlyList<AtmosWorldLinkSetSnapshot> GetLinkSets()
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            return CreateLinkSetSnapshots();
        }
    }

    /// <summary>
    ///     Lists applied links, including those that touch suspended grids.
    /// </summary>
    /// <returns>A detached list in canonical endpoint order.</returns>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public IReadOnlyList<ExplicitLinkDefinition> GetActiveLinks()
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            return ToDefinitions(_activeEdges);
        }
    }

    /// <summary>
    ///     Creates and registers a simulation whose chunks have fixed dimensions.
    /// </summary>
    /// <param name="chunkWidth">The number of voxels along a chunk's local x-axis.</param>
    /// <param name="chunkHeight">The number of voxels along a chunk's local y-axis.</param>
    /// <param name="chunkDepth">The number of voxels along a chunk's local z-axis.</param>
    /// <returns>A simulation using this world's shared configuration and time.</returns>
    /// <remarks>
    ///     The world owns the registration. Disposing the returned simulation unregisters it and queues removal of its
    ///     explicit links. Disposing the world disposes every simulation that remains registered.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    /// <exception cref="InvalidOperationException">Called while a world tick is executing.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A chunk dimension or combined voxel count is invalid.</exception>
    [PublicAPI]
    public AtmosSimulation CreateSimulation(
        int chunkWidth = AtmosChunkConstants.DefaultWidth,
        int chunkHeight = AtmosChunkConstants.DefaultHeight,
        int chunkDepth = AtmosChunkConstants.DefaultDepth)
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            ThrowIfTickExecuting("create a simulation");
            var simulation = new AtmosSimulation(this, false, chunkWidth, chunkHeight, chunkDepth);
            AttachWorldRecorder(simulation);
            RecordWorldOperation(new CreateAtmosSimulationOperation(simulation.Id, simulation.ChunkDimensions));
            return simulation;
        }
    }

    /// <summary>
    ///     Applies a detached physics configuration to every simulation at one deterministic boundary.
    /// </summary>
    /// <param name="config">The editable configuration to copy.</param>
    /// <returns>
    ///     <see langword="true" /> if the configuration is different from the pending request, or from the current
    ///     configuration if there is no pending request.
    /// </returns>
    /// <remarks>
    ///     Numos applies a change from a solver callback after the stages of that tick finish and before the tick
    ///     event handlers run. All stages use the configuration from the start of the tick. Numos applies other calls
    ///     immediately.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="config" /> is <see langword="null" />.</exception>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public bool SetAtmosConfig(AtmosConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var snapshot = config.CreateSnapshot();
        lock (Gate)
        {
            ThrowIfDisposed();
            var comparison = _pendingConfig ?? _config;
            if (comparison.SemanticallyEquals(snapshot))
                return false;

            if (_isTickExecuting)
            {
                _pendingConfig = snapshot;
                return true;
            }

            // A mixture operation reads the configuration several times and then records its result. The mixture
            // gate makes it see one configuration and land on one side of this operation in the recording.
            lock (_mixtureGate)
            {
                ApplyConfigChange(snapshot);
                RecordWorldOperation(new SetAtmosWorldConfigOperation(snapshot));
            }

            return true;
        }
    }

    /// <summary>
    ///     Queues a canonical batch of sparse links for activation at the next world tick.
    /// </summary>
    /// <param name="links">The links to own and later remove as one unit.</param>
    /// <returns>A generational handle for the new link set.</returns>
    /// <remarks>
    ///     Links are undirected. Numos canonicalizes endpoint order and owns the complete batch as one lifecycle unit.
    ///     The returned handle can inspect or remove the pending batch before it becomes active.
    /// </remarks>
    /// <exception cref="ArgumentException">
    ///     The batch is empty, or an edge has an endpoint outside this world, connects a cell to itself or to one of
    ///     its ordinary Cartesian neighbors, has <see cref="ExplicitLinkFlags.None" />, or duplicates an edge already
    ///     in this batch or in another link set that is active or pending activation.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     An edge's <see cref="ExplicitLinkDefinition.AreaFraction" /> is not finite or lies outside [0, 1].
    /// </exception>
    /// <exception cref="InvalidOperationException">Called from a solver callback.</exception>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public ExplicitLinkSetHandle CreateLinks(ReadOnlySpan<ExplicitLinkDefinition> links)
    {
        return CreateLinksCore(links, ExplicitLinkSetKind.Arbitrary);
    }

    private ExplicitLinkSetHandle CreateLinksCore(
        ReadOnlySpan<ExplicitLinkDefinition> links,
        ExplicitLinkSetKind kind)
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            ThrowIfTickExecuting("create explicit links");
            if (links.IsEmpty)
                throw new ArgumentException("A link set must contain at least one edge.", nameof(links));

            var canonical = new ExplicitAtmosEdge[links.Length];
            var batchKeys = new HashSet<ExplicitEdgeKey>();
            for (int index = 0; index < links.Length; index++)
            {
                var definition = links[index];
                ValidateFlags(definition.Flags, nameof(links));
                ValidateAreaFraction(definition.AreaFraction, nameof(links));
                ValidateCell(definition.First, nameof(links));
                ValidateCell(definition.Second, nameof(links));
                if (definition.First == definition.Second)
                    throw new ArgumentException("An explicit link cannot connect a cell to itself.", nameof(links));

                var dimensions = TryGetSimulationCore(definition.First.Simulation)?.ChunkDimensions;
                if (AreImplicitNeighbors(definition.First, definition.Second, dimensions))
                {
                    throw new ArgumentException(
                        "An explicit link cannot duplicate an ordinary Cartesian neighbor edge.",
                        nameof(links));
                }

                var first = definition.First;
                var second = definition.Second;
                if (second.CompareTo(first) < 0)
                    (first, second) = (second, first);

                var key = new ExplicitEdgeKey(first, second);
                if (!batchKeys.Add(key) || _reservedEdges.Contains(key))
                    throw new ArgumentException("A physical explicit edge may be registered only once.", nameof(links));

                canonical[index] = new ExplicitAtmosEdge(first, second, definition.Flags, definition.AreaFraction);
            }

            Array.Sort(canonical, ExplicitAtmosEdgeComparer.Instance);
            int slotIndex = AllocateLinkSlot(canonical, kind);
            var slot = _linkSlots[slotIndex];
            var handle = new ExplicitLinkSetHandle(slotIndex, slot.Generation);
            foreach (var edge in canonical)
            {
                _reservedEdges.Add(new ExplicitEdgeKey(edge.First, edge.Second));
                IndexLinkSlot(slotIndex, edge.First);
                IndexLinkSlot(slotIndex, edge.Second);
            }

            _pendingLinkSlots.Add(slotIndex);
            IncrementLinkSetCollectionRevision();
            RecordWorldOperation(new CreateAtmosLinkSetOperation(handle, kind, ToDefinitions(canonical)));
            return handle;
        }
    }

    /// <summary>
    ///     Queues removal of a complete link set at the next world tick boundary.
    /// </summary>
    /// <param name="handle">The current generational handle returned by <see cref="CreateLinks" />.</param>
    /// <remarks>
    ///     The edges stop being reserved immediately, so the same physical edges can be queued again in a new link set
    ///     before the next tick.
    /// </remarks>
    /// <exception cref="ArgumentException">The handle is invalid or stale.</exception>
    /// <exception cref="InvalidOperationException">
    ///     Removal of this set is already pending, or this is called from a solver callback.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public void DestroyLinks(ExplicitLinkSetHandle handle)
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            ThrowIfTickExecuting("destroy explicit links");
            DestroyLinksCore(handle);
            RecordWorldOperation(new DestroyAtmosLinkSetOperation(handle));
        }
    }

    /// <summary>
    ///     Queues a one-edge portal for activation at the next world tick.
    /// </summary>
    /// <param name="first">One portal endpoint.</param>
    /// <param name="second">The other portal endpoint.</param>
    /// <param name="flags">The physical interactions permitted through the portal.</param>
    /// <param name="areaFraction">
    ///     The portal's open area as a fraction of one voxel face, in [0, 1], or <see langword="null" /> to use
    ///     the gas transport stage's configured default. Gas transport through the portal scales with it. Thermal
    ///     conduction does not change with it.
    /// </param>
    /// <returns>A portal handle that removes the underlying link as one unit.</returns>
    /// <remarks>
    ///     Equivalent to <see cref="CreateLinks" /> with a single definition, except that snapshots and recordings
    ///     tag the link set as a portal.
    /// </remarks>
    /// <example>
    ///     <code>
    ///     // A half-open hatch: moves half the gas per tick of a full-face portal, conducts heat as before.
    ///     AtmosPortalHandle hatch = world.CreatePortal(cabinCell, airlockCell, areaFraction: 0.5f);
    ///     </code>
    /// </example>
    /// <exception cref="ArgumentException">
    ///     An endpoint is outside this world, both endpoints identify the same cell or ordinary Cartesian neighbors,
    ///     <paramref name="flags" /> is <see cref="ExplicitLinkFlags.None" />, or the physical edge is already
    ///     registered.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="areaFraction" /> is not finite or lies outside [0, 1].
    /// </exception>
    /// <exception cref="InvalidOperationException">Called from a solver callback.</exception>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public AtmosPortalHandle CreatePortal(
        AtmosCellRef first,
        AtmosCellRef second,
        ExplicitLinkFlags flags = ExplicitLinkFlags.All,
        float? areaFraction = null)
    {
        ExplicitLinkDefinition definition = new(first, second, flags, areaFraction);
        return new AtmosPortalHandle(
            CreateLinksCore(new ReadOnlySpan<ExplicitLinkDefinition>(in definition), ExplicitLinkSetKind.Portal));
    }

    /// <summary>
    ///     Queues portal removal at the next world tick boundary.
    /// </summary>
    /// <param name="portal">The portal to remove.</param>
    /// <exception cref="ArgumentException">The underlying link-set handle is invalid or stale.</exception>
    /// <exception cref="InvalidOperationException">
    ///     Removal of this portal is already pending, or this is called from a solver callback.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public void DestroyPortal(AtmosPortalHandle portal)
    {
        DestroyLinks(portal.Links);
    }

    /// <summary>
    ///     Queues a dock, supplied as one batch of corresponding surface cells, for activation at the next world tick.
    /// </summary>
    /// <param name="surfaceLinks">
    ///     Corresponding cell pairs across the dock. Cost is proportional to this interface, not either grid's size.
    /// </param>
    /// <returns>A dock handle that owns every generated edge.</returns>
    /// <remarks>
    ///     Validation matches <see cref="CreateLinks" />. Snapshots and recordings tag the link set as a dock.
    /// </remarks>
    /// <exception cref="ArgumentException">
    ///     The surface is empty, or an edge has an endpoint outside this world, connects a cell to itself or to one
    ///     of its ordinary Cartesian neighbors, has <see cref="ExplicitLinkFlags.None" />, or duplicates an edge
    ///     already in this batch or in another link set that is active or pending activation.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     An edge's <see cref="ExplicitLinkDefinition.AreaFraction" /> is not finite or lies outside [0, 1].
    /// </exception>
    /// <exception cref="InvalidOperationException">Called from a solver callback.</exception>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public AtmosDockHandle CreateDock(ReadOnlySpan<ExplicitLinkDefinition> surfaceLinks)
    {
        return new AtmosDockHandle(CreateLinksCore(surfaceLinks, ExplicitLinkSetKind.Dock));
    }

    /// <summary>
    ///     Queues every edge in a dock for removal at the next world tick boundary.
    /// </summary>
    /// <param name="dock">The dock to remove.</param>
    /// <exception cref="ArgumentException">The underlying link-set handle is invalid or stale.</exception>
    /// <exception cref="InvalidOperationException">
    ///     Removal of this dock is already pending, or this is called from a solver callback.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public void DestroyDock(AtmosDockHandle dock)
    {
        DestroyLinks(dock.Links);
    }

    /// <summary>
    ///     Returns a detached canonical edge list for a current or pending link set.
    /// </summary>
    /// <param name="handle">The link set to inspect.</param>
    /// <returns>Definitions ordered by canonical stable endpoint address.</returns>
    /// <exception cref="ArgumentException">The handle is invalid or stale.</exception>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public IReadOnlyList<ExplicitLinkDefinition> GetLinks(ExplicitLinkSetHandle handle)
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            var slot = GetLinkSlot(handle);
            var result = new ExplicitLinkDefinition[slot.Edges.Length];
            for (int index = 0; index < result.Length; index++)
            {
                var edge = slot.Edges[index];
                result[index] = new ExplicitLinkDefinition(edge.First, edge.Second, edge.Flags, edge.AreaFraction);
            }

            return result;
        }
    }

    /// <summary>
    ///     Captures a coherent detached continuation state for all simulations and explicit topology.
    /// </summary>
    /// <returns>A checkpoint that can restore this compatible world at an idle boundary.</returns>
    /// <remarks>
    ///     Called inside a solver command, the checkpoint holds the command's changes so far but carries the position
    ///     from before the command. A replay from that checkpoint therefore applies the command twice.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    /// <exception cref="InvalidOperationException">Called from a solver callback.</exception>
    [PublicAPI]
    public AtmosWorldCheckpoint CaptureCheckpoint()
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            ThrowIfTickExecuting("capture a world checkpoint during a tick");
            RecordSolverStateEdits();
            return CaptureCheckpointCore();
        }
    }

    /// <summary>
    ///     Captures a checkpoint without the solver-state recording boundary. The caller holds <see cref="Gate" />
    ///     outside a tick.
    /// </summary>
    private AtmosWorldCheckpoint CaptureCheckpointCore()
    {
        AtmosSimulation[] simulations = _orderedSimulations;
        int enteredGates = EnterSimulationGates(simulations);
        try
        {
            lock (GasMixtures.StateGate)
            {
                return AtmosWorldCheckpoint.Capture(this);
            }
        }
        finally
        {
            ExitSimulationGates(simulations, enteredGates);
        }
    }

    /// <summary>
    ///     Restores all simulation storage and explicit topology into this compatible existing world.
    /// </summary>
    /// <param name="checkpoint">The detached world continuation state to restore.</param>
    /// <remarks>
    ///     <para>
    ///         Numos restores each simulation and solver stage that is also in the checkpoint in place, so host
    ///         references and custom solver delegates stay attached. It disposes the simulations that are not in the
    ///         checkpoint, and makes the missing simulations again with their saved identifiers. The restore does not
    ///         change <see cref="Services" />.
    ///     </para>
    ///     <para>
    ///         The world uses the solver layout of the checkpoint, so you can restore a checkpoint into a world that
    ///         runs a different layout. Numos adds or removes catalog stages (<see cref="AtmosSolverCatalog" />) to
    ///         agree with the layout. A catalog stage that the restore adds again is the instance the world kept, so a
    ///         reference from <see cref="AtmosWorldSolverPipeline.Add{T}" /> continues to operate. The restore discards
    ///         the fraction of a step that <see cref="Update" /> kept.
    ///     </para>
    ///     <para>
    ///         The host-registered stages must be the same as in the checkpoint, because Numos cannot make a host
    ///         delegate or instance again. Their order can be different.
    ///     </para>
    ///     <para>
    ///         If a failure occurs before Numos installs the state, the world stays as it was. This includes an
    ///         unknown solver name, a rejected solver state setter, and a neighbor selection that throws. After Numos
    ///         installs the state, it calls <see cref="IAtmosWorldSolver.OnRestored" /> on each custom
    ///         <see cref="IAtmosWorldSolver" />. An exception from it goes to the caller, and the restored state stays
    ///         installed.
    ///     </para>
    ///     <para>
    ///         Numos restores a class solver or component that has a different state schema in the checkpoint, and
    ///         gives no report. To get the names, or to make the restore throw, call
    ///         <see cref="RestoreCheckpoint(AtmosWorldCheckpoint, AtmosSchemaCheck)" />.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="checkpoint" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    ///     The checkpoint has an incorrect format or is not compatible with this world.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The call occurs from a solver callback or a solver command, or when the world records.
    /// </exception>
    [PublicAPI]
    public void RestoreCheckpoint(AtmosWorldCheckpoint checkpoint)
    {
        RestoreCheckpoint(checkpoint, AtmosSchemaCheck.Tolerant);
    }

    /// <summary>
    ///     Restores a checkpoint like <see cref="RestoreCheckpoint(AtmosWorldCheckpoint)" />, and reports the class
    ///     solvers and simulation components whose saved state has another schema than their registered type.
    /// </summary>
    /// <param name="checkpoint">The detached world continuation state to restore.</param>
    /// <param name="schemaCheck">Whether a schema difference is reported or fails the restore.</param>
    /// <returns>
    ///     The solver names and component keys whose saved
    ///     <see cref="AtmosWorldSolverStateCheckpoint.SchemaFingerprint" /> or
    ///     <see cref="AtmosSimulationComponentCheckpoint.SchemaFingerprint" /> differs from the receiving type's
    ///     <see cref="INumosStateSchema.SchemaFingerprint" />. Solver names come first, in pipeline order, then
    ///     component keys in checkpoint order. Each name appears once. The list is empty when every schema matches.
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         A difference means the type gained, lost, or renamed a wire field, or changed what a field writes, since
    ///         the checkpoint was captured. With <see cref="AtmosSchemaCheck.Tolerant" /> the restore still applies the
    ///         entry. The generated reader discards fields that the type does not know, and missing members keep their
    ///         current value. Replay from such a checkpoint can diverge from the history that made it.
    ///     </para>
    ///     <para>
    ///         An entry with no recorded fingerprint, or a type that the generator did not write, is never reported.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="checkpoint" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">The checkpoint is malformed or incompatible with this world.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="schemaCheck" /> is not a defined value.</exception>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     Called from a solver callback or a solver command, or while the world is recording, or
    ///     <paramref name="schemaCheck" /> is <see cref="AtmosSchemaCheck.Strict" /> and an entry's schema differs. The
    ///     strict failure names the type and leaves the world as it was.
    /// </exception>
    [PublicAPI]
    public IReadOnlyList<string> RestoreCheckpoint(AtmosWorldCheckpoint checkpoint, AtmosSchemaCheck schemaCheck)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (!Enum.IsDefined(schemaCheck))
            throw new ArgumentOutOfRangeException(nameof(schemaCheck), schemaCheck, "Unknown schema check.");

        var schemas = new SchemaReport(schemaCheck);
        lock (Gate)
        {
            ThrowIfDisposed();
            ThrowIfTickExecuting("restore a world checkpoint during a tick");
            ThrowIfRunningSolverCommand("restore a world checkpoint");

            // Replay restores through this method too. It needs no exemption, because recording cannot start or resume
            // during a replay.
            lock (_recordingGate)
            {
                if (_isWorldRecording)
                    throw new InvalidOperationException("Stop world recording before restoring a checkpoint.");
            }

            ValidateCheckpoint(checkpoint);

            // A mixture transaction cannot run at the same time as the restore.
            lock (_mixtureGate)
            {
                RestoreCheckpointCore(checkpoint, schemas);
            }

            // Only a handler that restores while Numos sends events can find events here. The restore discards the
            // remaining events of that tick.
            Events.ClearPending();

            // This runs before the solver hooks, so OnRestored reads the scratch data of each component as a new
            // instance has it.
            ResetComponentScratch();

            // This runs last, so each hook reads the restored time, configuration, and topology of the world. It also
            // calls the hook on each kept catalog instance that the layout put back.
            Solvers.NotifyRestored();
        }

        return schemas.ToList();
    }

    private AtmosWorldSolverStateCheckpoint[] CaptureSolverStates()
    {
        WorldSolverRegistration[] stateful = Solvers.StatefulSteps;
        if (stateful.Length == 0)
            return [];

        var states = new AtmosWorldSolverStateCheckpoint[stateful.Length];
        var sink = new StateBinarySink();
        for (int index = 0; index < stateful.Length; index++)
        {
            WorldSolverRegistration registration = stateful[index];
            states[index] = new AtmosWorldSolverStateCheckpoint(registration.Name, registration.CaptureState(ref sink))
            {
                SchemaFingerprint = SchemaReport.FingerprintOf(registration.State!),
            };
        }

        return states;
    }

    /// <summary>
    ///     Installs a validated checkpoint in two phases, so a failure leaves the world as it was.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The first phase builds everything that can fail on an allocation or on host code. It materializes every
    ///         grid and the mixture pool, builds the simulations the checkpoint adds without registering them, and
    ///         restores the simulation components (<see cref="PrepareComponents" />). It then runs
    ///         <see cref="RestoreSolvers" />. A failure releases what the phase built, puts the component state back, and
    ///         rethrows.
    ///     </para>
    ///     <para>
    ///         The second phase swaps the prepared objects in and updates bookkeeping. It runs no host code.
    ///     </para>
    /// </remarks>
    private void RestoreCheckpointCore(AtmosWorldCheckpoint checkpoint, SchemaReport schemas)
    {
        var grids = new List<PreparedGrid>(checkpoint.Simulations.Count);
        var chunkDimensions = new Dictionary<AtmosSimulationId, Int3>(checkpoint.Simulations.Count);
        AtmosGasMixturePool.PreparedCheckpoint? pool = null;
        PreparedComponents? components = null;
        CompiledTopology topology;
        LinkSetSlot[] linkSlots;
        try
        {
            foreach (var saved in checkpoint.Simulations)
            {
                var dimensions = saved.Checkpoint.Dimensions;
                var simulation = TryGetSimulationCore(saved.Simulation);
                bool isNew = simulation == null;
                simulation ??= AtmosSimulation.CreateUnregistered(this, dimensions, saved.Simulation);

                // Listed before the grid is prepared, so a failure there still disposes the new simulation.
                var grid = new PreparedGrid(simulation, isNew);
                grids.Add(grid);
                grid.Checkpoint = AtmosKernel.PrepareCheckpoint(saved.Checkpoint);
                chunkDimensions.Add(saved.Simulation, dimensions);
            }

            pool = AtmosGasMixturePool.PrepareCheckpoint(checkpoint.GasMixtures);
            linkSlots = ReadLinkSlots(checkpoint.LinkSlots);

            // Before the solvers, so the topology selectors that RestoreSolvers compiles see the restored components.
            components = PrepareComponents(grids, checkpoint.Config.GasRegistry, schemas);
            topology = RestoreSolvers(checkpoint, linkSlots, chunkDimensions, schemas);
        }
        catch
        {
            if (components is not null)
                RollBackComponents(components);

            pool?.Release();
            foreach (var grid in grids)
            {
                grid.Checkpoint?.Release();
                if (grid.IsNew)
                    grid.Simulation.DisposeFromWorld();
            }

            throw;
        }

        foreach (var simulation in _orderedSimulations.ToArray())
        {
            if (checkpoint.Simulations.All(saved => saved.Simulation != simulation.Id))
            {
                UnregisterSimulationCore(simulation, false);
                simulation.DisposeFromWorld();
            }
        }

        while (_simulationSlots.Count < checkpoint.SimulationGenerations.Count)
            _simulationSlots.Add(new SimulationSlot(null, 1));

        if (_simulationSlots.Count > checkpoint.SimulationGenerations.Count)
        {
            _simulationSlots.RemoveRange(
                checkpoint.SimulationGenerations.Count,
                _simulationSlots.Count - checkpoint.SimulationGenerations.Count);
        }

        _freeSimulationSlots.Clear();
        for (int index = 0; index < _simulationSlots.Count; index++)
        {
            var slot = _simulationSlots[index];
            _simulationSlots[index] = slot with { Generation = checkpoint.SimulationGenerations[index] };
            if (slot.Simulation == null)
                _freeSimulationSlots.Add(index);
        }

        // The slots a new simulation takes are free here: the loop above disposed whatever else held them.
        foreach (var grid in grids)
        {
            if (!grid.IsNew)
                continue;

            int index = grid.Simulation.Id.Index;
            _simulationSlots[index] = _simulationSlots[index] with { Simulation = grid.Simulation };
            _freeSimulationSlots.Remove(index);
        }

        RebuildOrderedSimulations();
        foreach ((AtmosSimulation simulation, var slots) in components!.Sets)
            simulation.InstallComponents(slots);

        // After registration, so the new simulations take the restored configuration too, and before the kernels
        // install, because each one captures it for its next tick.
        ApplyConfig(checkpoint.Config);
        foreach (var grid in grids)
            grid.Simulation.Kernel.InstallPreparedCheckpoint(grid.Checkpoint!, checkpoint.TickCount);

        RebuildParticipation();

        // After the configuration, so the pool also holds the restored one.
        GasMixtures.InstallPreparedCheckpoint(pool!);

        InstallLinkSlots(linkSlots, topology);
        TickCount = checkpoint.TickCount;
        _lastWorldOperationSequence = checkpoint.Position.OperationSequence;
        TopologyVersion = checkpoint.TopologyVersion;
        _accumulator = 0d;
        _pendingConfig = null;
        IncrementSimulationCollectionRevision();
        IncrementLinkSetCollectionRevision();
    }

    /// <summary>
    ///     Applies the tick rate, solver layout, schedules, and solver state of the checkpoint, then compiles the
    ///     topology that its link slots give. If a failure occurs, the method puts the previous values back and throws
    ///     the exception again.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         This is the part of a restore that runs host code. The constructor of a catalog solver, a
    ///         <c>[NumosSerialize]</c> setter, a codec, or a neighbor selection predicate can throw here. The setters
    ///         write into the world's solver objects, and the selectors must read the restored solver state, so the two
    ///         cannot run on a copy. The selectors run before Numos installs the grids of the checkpoint. At that time,
    ///         the world configuration is the previous one, so the rollback reads the previous state with its gas
    ///         registry.
    ///     </para>
    ///     <para>
    ///         The layout adds the catalog stages that are in the checkpoint and not in the world. It removes the
    ///         catalog stages that are not in the checkpoint. The world keeps each catalog instance, so the rollback
    ///         can put the previous stages back with their instances.
    ///     </para>
    /// </remarks>
    private CompiledTopology RestoreSolvers(
        AtmosWorldCheckpoint checkpoint,
        LinkSetSlot[] linkSlots,
        IReadOnlyDictionary<AtmosSimulationId, Int3> chunkDimensions,
        SchemaReport schemas)
    {
        int previousTickRate = TickRate;
        var previousLayout = Solvers.CaptureLayoutSnapshot();
        AtmosWorldSolverStateCheckpoint[] previousStates = CaptureSolverStates();
        try
        {
            // Before the layout, because a stage the layout creates takes its default interval from the rate.
            TickRate = checkpoint.TickRate;

            // The restore calls the hook of each stage after it installs the state. This includes the catalog stages
            // that this call adds. Numos installs the configuration of the checkpoint later, so this call reads the
            // constructor states with the gas registry of the checkpoint, as the solver states below do.
            Solvers.SetLayoutCore(
                checkpoint.Solvers
                    .Select(static solver => new AtmosWorldSolverLayoutEntry(solver.Name, solver.Enabled, solver.Interval))
                    .ToArray(),
                checkpoint.Config.GasRegistry,
                notifyInserted: false);

            Solvers.RestoreSchedules(checkpoint.Solvers);

            // Validation checked the stages the world kept. The stages the layout just created from the catalog are
            // only known now.
            ValidateSolverStateTargets(checkpoint, true);

            // Before any payload is read, so a strict failure has no solver state to put back.
            foreach (var saved in checkpoint.SolverStates)
            {
                schemas.Check(Solvers.Find(saved.Name)!.State!, saved.SchemaFingerprint, saved.Name, false);
            }

            // Right after the layout, so nothing the rest of the restore runs (topology selectors) can see the
            // solvers' pre-restore state.
            foreach (var saved in checkpoint.SolverStates)
                Solvers.Find(saved.Name)!.RestoreState(saved.State.Span, checkpoint.Config.GasRegistry);

            return CompileTopology(linkSlots, false, chunkDimensions);
        }
        catch
        {
            TickRate = previousTickRate;
            Solvers.RestoreLayoutSnapshot(previousLayout);

            // The generated reader assigns members one at a time, so a setter that throws leaves the earlier ones
            // written. Writing the captured state back undoes that. A solver that rejects its own earlier state is
            // left as it is, and the original failure still propagates.
            foreach (var previous in previousStates)
            {
                try
                {
                    Solvers.Find(previous.Name)!.RestoreState(previous.State.Span, _config.GasRegistry);
                }
                catch (Exception)
                {
                }
            }

            throw;
        }
    }

    /// <summary>
    ///     Adds elapsed real time and advances the world through complete fixed steps.
    /// </summary>
    /// <param name="elapsedSeconds">
    ///     Elapsed time, in seconds, since the previous update. NaN and values of zero or less add no time.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         Numos keeps fractions of a step. One call keeps at most a quarter second of backlog and discards any older
    ///         time, which is five steps at 20 Hz.
    ///     </para>
    ///     <para>
    ///         Numos delivers the <see cref="Events" /> of each tick before the next tick starts. An exception from a
    ///         handler ends the call after the tick that emitted the event. The unspent time stays for the next call.
    ///     </para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     Called recursively from a solver callback, a solver command, or an event handler, or a class solver's
    ///     dependency is missing or ambiguous. A dependency failure leaves the world and its accumulated time unchanged.
    /// </exception>
    [PublicAPI]
    public void Update(float elapsedSeconds)
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            ThrowIfTickExecuting("update the world recursively");
            ThrowIfRunningSolverCommand("update the world");
            ThrowIfDeliveringEvents("update the world");
            // NaN would stick in the accumulator and stop every later update, and negative time would become a debt.
            double elapsed = elapsedSeconds > 0f ? elapsedSeconds : 0d;
            double accumulator = Math.Min(_accumulator + elapsed, AtmosSolverConstants.MaximumUpdateBacklog);

            // TickCore injects too, but by then the accumulator has been spent. Injecting first means a missing
            // dependency does not consume time that was never simulated.
            if (HasWholeTick(accumulator))
                InjectSolverDependencies(false);

            _accumulator = accumulator;

            // Only ticks and event handlers can change solver state while this loop has the gate lock.
            // The first tick and each tick after event delivery record host edits. The loop updates the baseline before
            // handlers run and after the last tick if there were no events for that tick.
            bool recordEdits = true;
            bool baselineStale = false;
            try
            {
                while (HasWholeTick(_accumulator))
                {
                    _accumulator = Math.Max(0d, _accumulator - 1d / TickRate);
                    TickCore(recordEdits, false);
                    recordEdits = false;
                    baselineStale = true;
                    if (Events.HasPending)
                    {
                        // The baseline must hold the tick's solver work before handlers run. A handler's edit then
                        // counts as a host edit at the next tick instead of as derived work.
                        if (_isWorldRecording)
                            RefreshSolverStateHashes();

                        baselineStale = false;
                        recordEdits = true;
                        DeliverTickEvents();
                    }
                }
            }
            finally
            {
                if (baselineStale && _isWorldRecording)
                    RefreshSolverStateHashes();
            }
        }
    }

    // Repeated subtraction leaves rounding error of order 1e-17 s, which would otherwise turn a frame of exactly N ticks
    // into N - 1 ticks now and N + 1 on the next frame.
    private bool HasWholeTick(double accumulator)
    {
        return accumulator * TickRate >= 1d - 1e-9;
    }

    /// <summary>
    ///     Advances the world by one fixed tick.
    /// </summary>
    /// <remarks>
    ///     Pending topology and configuration changes are applied before solver execution begins. After the tick,
    ///     Numos delivers its <see cref="Events" />. An exception from a handler leaves this call with the tick
    ///     complete.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     Called recursively from a solver callback, a solver command, or an event handler, or a class solver's
    ///     dependency is missing or ambiguous. A dependency failure is raised before the tick changes any state.
    /// </exception>
    [PublicAPI]
    public void Tick()
    {
        TickWithStageObserver(null);
    }

    // The observer runs on the tick thread with all gates held. It can take detached snapshots, but any
    // mutation here would go unrecorded because replay only runs the stages.
    internal void TickWithStageObserver(Action<AtmosWorldStageBoundary>? observer)
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            ThrowIfTickExecuting("tick the world recursively");
            ThrowIfRunningSolverCommand("tick the world");
            ThrowIfDeliveringEvents("tick the world");
            TickCore(observer: observer);
            DeliverTickEvents();
        }
    }

    internal bool HasScheduledSolverStage(string? stageName)
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            foreach (var step in Solvers.EnabledSteps)
            {
                if (stageName is null || string.Equals(step.Name, stageName, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }
    }

    /// <summary>
    ///     Removes and disposes one registered simulation and invalidates links that reference it.
    /// </summary>
    /// <param name="simulation">The simulation to remove.</param>
    /// <returns><see langword="true" /> when the simulation was registered and has now been disposed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="simulation" /> is <see langword="null" />.</exception>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    /// <exception cref="InvalidOperationException">Called while a world tick is executing.</exception>
    [PublicAPI]
    public bool DestroySimulation(AtmosSimulation simulation)
    {
        ArgumentNullException.ThrowIfNull(simulation);
        bool removed;
        lock (Gate)
        {
            ThrowIfDisposed();
            ThrowIfTickExecuting("destroy a simulation");
            removed = UnregisterSimulationCore(simulation, true);
        }

        if (removed)
            simulation.DisposeFromWorld();

        return removed;
    }

    /// <summary>
    ///     Registers a fully initialized simulation and returns its stable world identifier.
    /// </summary>
    internal AtmosSimulationId RegisterSimulation(
        AtmosSimulation simulation,
        AtmosSimulationId? requestedRegistration = null)
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            ThrowIfTickExecuting("register a simulation");
            int index;
            SimulationSlot slot;
            if (requestedRegistration is { } requested)
            {
                if (!requested.IsValid)
                    throw new ArgumentException("The requested simulation registration is invalid.", nameof(requestedRegistration));

                while (_simulationSlots.Count <= requested.Index)
                {
                    int addedIndex = _simulationSlots.Count;
                    _simulationSlots.Add(new SimulationSlot(null, 1));
                    _freeSimulationSlots.Add(addedIndex);
                }

                index = requested.Index;
                slot = _simulationSlots[index];
                if (slot.Simulation != null)
                    throw new InvalidOperationException("The requested simulation registration is already occupied.");

                slot = slot with { Generation = requested.Generation };
                _freeSimulationSlots.Remove(index);
            }
            else if (_freeSimulationSlots.Count > 0)
            {
                index = _freeSimulationSlots.Min;
                _freeSimulationSlots.Remove(index);
                slot = _simulationSlots[index];
            }
            else
            {
                index = _simulationSlots.Count;
                slot = new SimulationSlot(null, 1);
                _simulationSlots.Add(slot);
            }

            simulation.Kernel.SetInitialWorldTickCount(TickCount);
            slot = slot with { Simulation = simulation };
            _simulationSlots[index] = slot;
            RebuildOrderedSimulations();
            IncrementSimulationCollectionRevision();
            return new AtmosSimulationId(index, slot.Generation);
        }
    }

    /// <summary>
    ///     Removes a simulation registration after its caller has verified that no tick is executing.
    /// </summary>
    internal void UnregisterSimulation(AtmosSimulation simulation)
    {
        lock (Gate)
        {
            if (!_disposed)
                UnregisterSimulationCore(simulation, true);
        }
    }

    internal bool SetSimulationSuspended(AtmosSimulation simulation, bool suspended)
    {
        // A solver worker cannot wait for the gate held by its caller.
        ThrowIfTickExecuting("change simulation suspension");
        lock (Gate)
        {
            ThrowIfDisposed();
            ValidateSimulation(simulation, nameof(simulation));
            if (IsRunningRestoreHooks)
                throw new InvalidOperationException("A restore hook cannot change simulation suspension.");

            if (simulation.IsSuspended == suspended)
                return false;

            // A host edit on a linked grid must not come between waking its chunks and recording the resume.
            int entered = EnterSimulationGates(_orderedSimulations);
            try
            {
                simulation.Kernel.IsSuspended = suspended;
                RebuildParticipation();
                LifecycleClock.Advance();
                if (!suspended)
                    WakeResumedLinks(simulation.Id);

                RecordWorldOperation(new SetAtmosSimulationSuspendedOperation(simulation.Id, suspended));
                return true;
            }
            finally
            {
                ExitSimulationGates(_orderedSimulations, entered);
            }
        }
    }

    private bool UnregisterSimulationCore(AtmosSimulation simulation, bool record)
    {
        if (!ContainsSimulation(simulation))
            return false;

        InvalidateLinksForSimulation(simulation.Id);
        int index = simulation.Id.Index;
        var slot = _simulationSlots[index];
        slot = new SimulationSlot(null, NextGeneration(slot.Generation));
        _simulationSlots[index] = slot;
        _freeSimulationSlots.Add(index);
        RebuildOrderedSimulations();
        IncrementSimulationCollectionRevision();
        if (record)
            RecordWorldOperation(new DestroyAtmosSimulationOperation(simulation.Id));

        return true;
    }

    /// <summary>
    ///     Invalidates link sets that reference a chunk removed from its owning simulation.
    /// </summary>
    internal void InvalidateLinksForChunk(AtmosSimulation simulation, AtmosChunkHandle chunk)
    {
        lock (Gate)
        {
            if (_disposed || !ContainsSimulation(simulation))
                return;

            var key = new AtmosChunkKey(simulation.Id, chunk.Position);
            if (!_linkSlotsByChunk.TryGetValue(key, out HashSet<int>? slots))
                return;

            int[] orderedSlots = slots.Order().ToArray();
            foreach (int slotIndex in orderedSlots)
                DestroyLinkSlot(slotIndex);
        }
    }

    /// <summary>
    ///     Invalidates link sets that reference a standalone mixture whose slot was just released.
    /// </summary>
    /// <remarks>
    ///     Like <see cref="InvalidateLinksForChunk" />, this does not record anything. Replay reaches the same call
    ///     when it applies the recorded release.
    /// </remarks>
    internal void InvalidateLinksForMixture(int slot, uint generation)
    {
        lock (Gate)
        {
            if (_disposed)
                return;

            var cell = AtmosCellRef.ForGasMixtureSlot(slot, generation);
            var key = new AtmosChunkKey(cell.Simulation, cell.Chunk.Position);
            if (!_linkSlotsByChunk.TryGetValue(key, out HashSet<int>? slots))
                return;

            // The index is per page, so keep only the sets that touch this cell.
            foreach (int slotIndex in slots.Order().ToArray())
            {
                foreach (var edge in _linkSlots[slotIndex].Edges)
                {
                    if (edge.First == cell || edge.Second == cell)
                    {
                        DestroyLinkSlot(slotIndex);
                        break;
                    }
                }
            }
        }
    }

    /// <summary>
    ///     Does the restore of <see cref="AtmosSimulation.RestoreCheckpoint" />, in the same two phases as a world
    ///     restore.
    /// </summary>
    /// <remarks>
    ///     The mixture gate stays held from the check to the end of the restore. A mixture created in between would
    ///     otherwise survive a restore that the check only allows without mixtures.
    /// </remarks>
    internal void RestoreSimulationCheckpoint(AtmosSimulation simulation, AtmosSimulationCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        lock (Gate)
        {
            ThrowIfTickExecuting("restore a checkpoint during a tick");
            lock (_mixtureGate)
            {
                EnsureSimulationRestoreAllowed(simulation);
                AtmosKernel.ValidateCheckpoint(checkpoint, simulation.ChunkDimensions);
                ValidateComponentEntries(checkpoint.SimulationComponents, "simulation checkpoint", nameof(checkpoint));

                var grid = new PreparedGrid(simulation, false);
                PreparedComponents components;
                try
                {
                    grid.Checkpoint = AtmosKernel.PrepareCheckpoint(checkpoint);

                    // This call is last, because it writes into the current instances. When it fails, it writes their
                    // earlier state back.
                    components = PrepareComponents([grid], _config.GasRegistry, new SchemaReport(AtmosSchemaCheck.Tolerant));
                }
                catch
                {
                    grid.Checkpoint?.Release();
                    throw;
                }

                simulation.InstallComponents(components.Sets[0].Slots);
                simulation.Kernel.InstallPreparedCheckpoint(grid.Checkpoint, TickCount);
                RebuildParticipation();

                // A grid checkpoint holds no configuration, so its caches can be from a different gas law. On caches
                // that the configuration of this world made, the refresh changes no bit.
                simulation.Kernel.RefreshDerivedState();
            }

            Events.ClearPending();
            ResetComponentScratch(simulation);
            Solvers.NotifyRestored();
        }
    }

    /// <summary>
    ///     Rejects a grid-only restore while the world is recording or replaying. It also rejects the restore when
    ///     other simulations or explicit links can refer to chunks that the restore removes.
    /// </summary>
    private void EnsureSimulationRestoreAllowed(AtmosSimulation simulation)
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            ValidateSimulation(simulation, nameof(simulation));

            // The pool gate comes before the recording gate in the lock order.
            bool hasGasMixtures;
            lock (GasMixtures.StateGate)
            {
                hasGasMixtures = GasMixtures.AllocatedCount > 0;
            }

            lock (_recordingGate)
            {
                if (_isWorldRecording ||
                    _isReplayingWorld ||
                    hasGasMixtures ||
                    _orderedSimulations.Length != 1 ||
                    _linkSlots.Any(static slot => slot.State != LinkSetState.Free))
                {
                    throw new InvalidOperationException(
                        "Restore the AtmosWorld checkpoint when a world has multiple simulations, explicit topology, live gas mixtures, or an active recording or replay.");
                }
            }
        }
    }

    /// <summary>
    ///     Runs one world tick. A tick with no scheduled stages or pending topology changes does no solver work.
    /// </summary>
    /// <param name="recordEdits">
    ///     <see langword="true" /> to record host edits first. <see cref="Update" /> does this on its first tick and
    ///     after each tick that delivered events.
    /// </param>
    /// <param name="refreshHashes">
    ///     <see langword="true" /> to update the solver-state hash baseline after the stages run.
    ///     <see cref="Update" /> updates it before event handlers run. If the last tick has no events, it updates
    ///     the baseline after that tick.
    /// </param>
    /// <param name="observer">Receives each completed stage before the world publishes the tick.</param>
    private void TickCore(
        bool recordEdits = true,
        bool refreshHashes = true,
        Action<AtmosWorldStageBoundary>? observer = null)
    {
        try
        {
            RunTick(recordEdits, refreshHashes, observer);
        }
        catch
        {
            // A failed tick delivers nothing, also for the events its stages emitted before the throw.
            Events.ClearPending();
            throw;
        }
    }

    /// <summary>
    ///     Delivers the events of the tick that just completed.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The caller holds <see cref="Gate" /> and has released every lock the tick took. A handler runs on this
    ///         thread, so its mutators re-enter <see cref="Gate" /> and take the simulation locks themselves. Another
    ///         thread waits for the whole call, as it does for a tick.
    ///     </para>
    ///     <para>
    ///         Delivery comes after the tick's trail hash and solver-state baseline. A handler's mutation then records
    ///         at the position after the tick, where replay applies it.
    ///     </para>
    /// </remarks>
    private void DeliverTickEvents()
    {
        Events.Deliver(TickCount, _isReplayingWorld);
    }

    private void RunTick(bool recordEdits, bool refreshHashes, Action<AtmosWorldStageBoundary>? observer)
    {
        // Before anything in the tick can read solver state, so replay applies the edit at the same point.
        if (recordEdits)
            RecordSolverStateEdits();

        _isTickExecuting = true;
        AtmosSimulation[] simulations = _orderedSimulations;
        int enteredGates = 0;
        int enteredSimulationGates = 0;
        int begunTicks = 0;
        bool mixtureGateEntered = false;
        bool poolGateEntered = false;
        bool poolBegun = false;
        AtmosSolverExecutionContext[]? contexts = null;
        WorldSolverRegistration[] worldSteps = Solvers.EnabledSteps;
        AtmosSolverTickScope? solverScope = null;
        bool idle = false;

        try
        {
            // Before anything changes. A missing dependency abandons the tick with the world as it was. The next
            // tick retries because the failed registration is still stale.
            Solvers.InjectDependencies(false);

            // The tick takes every gate a mixture operation can take, in the order that _mixtureGate documents. A
            // solver callback runs on this thread, so its mixture calls re-enter these gates. A host call on another
            // thread waits for the tick and never holds a gate that the callback needs.
            Monitor.Enter(_mixtureGate);
            mixtureGateEntered = true;

            if (_pendingConfig != null)
            {
                var pending = _pendingConfig;
                _pendingConfig = null;
                ApplyConfigChange(pending);
            }

            // An idle tick only moves time forward. Topology changes wait for a tick boundary, so a pending one
            // makes this a full tick.
            idle = _pendingLinkSlots.Count == 0 && !Solvers.AnyDueOnNextTick(worldSteps);

            for (; enteredSimulationGates < simulations.Length; enteredSimulationGates++)
                Monitor.Enter(simulations[enteredSimulationGates].MixtureGate);

            for (; enteredGates < simulations.Length; enteredGates++)
                Monitor.Enter(simulations[enteredGates].Kernel.StateGate);

            Monitor.Enter(GasMixtures.StateGate);
            poolGateEntered = true;

            long tick = checked(TickCount + 1);
            if (idle)
            {
                foreach (var simulation in simulations)
                    simulation.Kernel.AdvanceIdleTick(tick);

                TickCount = tick;
            }
            else
            {
                ApplyPendingTopology();
                contexts = new AtmosSolverExecutionContext[_participatingSimulations.Length];
                int participant = 0;
                for (; begunTicks < simulations.Length; begunTicks++)
                {
                    var kernel = simulations[begunTicks].Kernel;
                    if (kernel.IsSuspended)
                        kernel.BeginSuspendedTick(tick);
                    else
                        contexts[participant++] = kernel.BeginWorldTick(tick, TickRate);
                }

                GasMixtures.BeginTick(tick);
                poolBegun = true;

                solverScope = new AtmosSolverTickScope(
                    this, _participatingSimulations, ParticipatingSimulations, contexts, _config, tick);
                Solvers.Execute(worldSteps, solverScope, observer);

                if (_pendingConfig != null)
                {
                    var pending = _pendingConfig;
                    _pendingConfig = null;
                    ApplyConfigChange(pending);
                }

                TickCount = tick;
            }
        }
        finally
        {
            // Close before releasing the state locks. Solver chunk views hold raw chunk references that are only
            // safe while this tick owns every simulation.
            solverScope?.Close();

            if (poolBegun)
                GasMixtures.CompleteTick();

            for (int index = begunTicks - 1; index >= 0; index--)
                simulations[index].Kernel.CompleteWorldTick();

            if (poolGateEntered)
                Monitor.Exit(GasMixtures.StateGate);

            for (int index = enteredGates - 1; index >= 0; index--)
                Monitor.Exit(simulations[index].Kernel.StateGate);

            for (int index = enteredSimulationGates - 1; index >= 0; index--)
                Monitor.Exit(simulations[index].MixtureGate);

            if (mixtureGateEntered)
                Monitor.Exit(_mixtureGate);

            _isTickExecuting = false;
        }

        // Whatever the solvers changed during the tick is derived, so it becomes the new baseline rather than an edit.
        // An idle tick ran no solver.
        if (refreshHashes && !idle && _isWorldRecording)
            RefreshSolverStateHashes();

        if (_isWorldRecording)
            RecordTrailHash();
    }

    /// <summary>
    ///     Marks every class solver's injected dependencies as stale. The caller holds <see cref="Gate" />.
    /// </summary>
    internal void InvalidateSolverDependencies()
    {
        SolverDependencyEpoch++;
    }

    /// <summary>
    ///     Backs <see cref="AtmosWorldSolverPipeline.ResolveDependencies" />.
    /// </summary>
    internal void ResolveSolverDependencies()
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            ThrowIfTickExecuting("resolve solver dependencies");
            InjectSolverDependencies(true);
        }
    }

    /// <summary>
    ///     Runs an injection pass outside <see cref="TickCore" />. The pass is marked as ticking, so injection code
    ///     cannot change services, simulations, or time while it iterates.
    /// </summary>
    /// <remarks>The caller holds <see cref="Gate" /> and has checked that no tick is running.</remarks>
    private void InjectSolverDependencies(bool force)
    {
        _isTickExecuting = true;
        try
        {
            Solvers.InjectDependencies(force);
        }
        finally
        {
            _isTickExecuting = false;
        }
    }

    private void ValidateCheckpoint(AtmosWorldCheckpoint checkpoint)
    {
        // The format version cannot differ, because a checkpoint always reports the current one.
        if (checkpoint.Position.Tick > long.MaxValue)
            throw new ArgumentException("The world checkpoint timeline position is incompatible.", nameof(checkpoint));

        ValidateTickRate(checkpoint.TickRate, nameof(checkpoint));
        checkpoint.Config.ValidateGasRegistry();
        AtmosGasMixturePool.ValidateCheckpoint(checkpoint.GasMixtures);

        // This loop examines the names first, because the stage loop below is correct only when each name is unique.
        var seenSolvers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var solver in checkpoint.Solvers)
        {
            if (solver.Interval < 1 ||
                solver.LastRunTick < 0 ||
                solver.LastRunTick > checkpoint.TickCount ||
                solver.NextDueTick <= solver.LastRunTick)
            {
                throw new ArgumentException(
                    $"The world checkpoint has an invalid schedule for world solver '{solver.Name}'.",
                    nameof(checkpoint));
            }

            if (!seenSolvers.Add(solver.Name))
            {
                throw new ArgumentException($"The world checkpoint lists world solver '{solver.Name}' twice.", nameof(checkpoint));
            }
        }

        // Before the solver states, so a checkpoint that needs unknown solvers reports all of them at once.
        ValidateSolvers(checkpoint);
        ValidateSolverStates(checkpoint);

        var validCells = new Dictionary<AtmosSimulationId, (Int3 Dimensions, HashSet<Int3> Chunks)>();
        AtmosSimulationId? previousSimulation = null;
        foreach (var saved in checkpoint.Simulations)
        {
            if (!saved.Simulation.IsValid ||
                (uint)saved.Simulation.Index >= (uint)checkpoint.SimulationGenerations.Count ||
                checkpoint.SimulationGenerations[saved.Simulation.Index] != saved.Simulation.Generation ||
                previousSimulation is { } previous && previous.CompareTo(saved.Simulation) >= 0)
            {
                throw new ArgumentException("The world checkpoint has incompatible simulation identities.", nameof(checkpoint));
            }

            previousSimulation = saved.Simulation;
            var current = TryGetSimulationCore(saved.Simulation);
            if (current != null && current.ChunkDimensions != saved.Checkpoint.Dimensions)
                throw new ArgumentException("A retained simulation has incompatible chunk dimensions.", nameof(checkpoint));

            // Each kernel installs its checkpoint without validating it again.
            AtmosKernel.ValidateCheckpoint(saved.Checkpoint, saved.Checkpoint.Dimensions);
            var chunks = saved.Checkpoint.Chunks.Select(static chunk => chunk.Position).ToHashSet();
            validCells.Add(saved.Simulation, (saved.Checkpoint.Dimensions, chunks));
        }

        for (int index = 0; index < checkpoint.SimulationGenerations.Count; index++)
        {
            if (checkpoint.SimulationGenerations[index] == 0)
                throw new ArgumentException("The world checkpoint contains an invalid simulation generation.", nameof(checkpoint));
        }

        ValidateSimulationComponents(checkpoint);

        var currentPhysicalEdges = new HashSet<ExplicitEdgeKey>();
        var nextPhysicalEdges = new HashSet<ExplicitEdgeKey>();
        for (int slotIndex = 0; slotIndex < checkpoint.LinkSlots.Count; slotIndex++)
        {
            var slot = checkpoint.LinkSlots[slotIndex];
            if (slot.Generation == 0 || !Enum.IsDefined(slot.Kind))
                throw new ArgumentException("The world checkpoint contains an invalid link-set slot.", nameof(checkpoint));

            // AtmosWorldCheckpoint.OnDecoded already rejected unknown states, and capture only writes known ones.
            var state = (LinkSetState)slot.State;
            if (state == LinkSetState.Free != (slot.Links.Length == 0))
                throw new ArgumentException("The world checkpoint contains inconsistent free link storage.", nameof(checkpoint));

            ExplicitAtmosEdge? previous = null;
            foreach (var definition in slot.Links)
            {
                ValidateFlags(definition.Flags, nameof(checkpoint));
                ValidateAreaFraction(definition.AreaFraction, nameof(checkpoint));
                bool requiresLiveEndpoints = state is LinkSetState.PendingCreate or LinkSetState.Active;
                if (definition.First.CompareTo(definition.Second) >= 0 ||
                    requiresLiveEndpoints &&
                    (!CheckpointContainsCell(validCells, checkpoint.GasMixtures, definition.First, out var dimensions) ||
                     !CheckpointContainsCell(validCells, checkpoint.GasMixtures, definition.Second, out _) ||
                     AreImplicitNeighbors(definition.First, definition.Second, dimensions)))
                {
                    throw new ArgumentException("The world checkpoint contains an invalid or noncanonical edge.", nameof(checkpoint));
                }

                var edge = new ExplicitAtmosEdge(
                    definition.First,
                    definition.Second,
                    definition.Flags,
                    definition.AreaFraction);

                var edgeKey = new ExplicitEdgeKey(edge.First, edge.Second);
                bool duplicateInCurrent = IsSolverActive(state) && !currentPhysicalEdges.Add(edgeKey);
                bool duplicateAfterBoundary =
                    state is LinkSetState.Active or LinkSetState.PendingCreate &&
                    !nextPhysicalEdges.Add(edgeKey);

                if (previous is { } prior && ExplicitAtmosEdgeComparer.Instance.Compare(prior, edge) >= 0 ||
                    duplicateInCurrent ||
                    duplicateAfterBoundary)
                {
                    throw new ArgumentException("The world checkpoint contains duplicate or unordered edges.", nameof(checkpoint));
                }

                previous = edge;
            }
        }
    }

    /// <summary>
    ///     Makes sure that the restore can give each stage of the checkpoint a solver, and that it can remove each
    ///     stage that the checkpoint does not have.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The order of the stages can be different. A stage with the name of a checkpoint entry must have the kind
    ///         of the entry, because the layout keeps a registered stage and then runs the incorrect solver.
    ///     </para>
    ///     <para>
    ///         A catalog entry must have a descriptor with its name, neighbor selection key, and solver type. The
    ///         descriptor is the one that Numos made the stage of the world from, or the <see cref="AtmosSolverCatalog"
    ///         /> entry when the world does not have the stage and the layout makes it. The key identifies the topology
    ///         view, which a checkpoint does not store.
    ///     </para>
    ///     <para>
    ///         A host entry must have a host stage with its name and neighbor selection key. The layout removes a
    ///         catalog stage that the checkpoint does not have. When the checkpoint does not have a host stage of the
    ///         world, the restore throws, because only <see cref="AtmosWorldSolverPipeline.Unregister" /> removes a
    ///         host stage.
    ///     </para>
    /// </remarks>
    private void ValidateSolvers(AtmosWorldCheckpoint checkpoint)
    {
        List<string>? missingHosts = null;
        List<string>? missingCatalog = null;
        foreach (var saved in checkpoint.Solvers)
        {
            var current = Solvers.Find(saved.Name);
            if (current is not null && current.Kind != saved.Kind)
            {
                throw new ArgumentException(
                    $"The world checkpoint saved world solver '{saved.Name}' as a {DescribeKind(saved.Kind)}, but this " +
                    $"world has a {DescribeKind(current.Kind)} with that name.",
                    nameof(checkpoint));
            }

            if (saved.Kind == AtmosWorldSolverKind.Host)
            {
                if (current is null)
                {
                    (missingHosts ??= []).Add(saved.Name);
                    continue;
                }

                if (current.SelectionKey != saved.NeighborSelectionKey)
                    throw MismatchedSelection(saved, "the registered stage", current.SelectionKey);

                continue;
            }

            AtmosSolverDescriptor? descriptor = current?.Descriptor;
            if (descriptor is null && !AtmosSolverCatalog.TryGet(saved.Name, out descriptor))
            {
                (missingCatalog ??= []).Add(saved.Name);
                continue;
            }

            string? type = descriptor.SolverType.FullName;
            if (type != saved.SolverType)
            {
                throw new ArgumentException(
                    $"The world checkpoint saved world solver '{saved.Name}' as solver type '{saved.SolverType}', but " +
                    $"{(current is null ? "its solver catalog entry" : "this world's stage")} runs '{type}'.",
                    nameof(checkpoint));
            }

            string? key = descriptor.Neighbors?.Key;
            if (key != saved.NeighborSelectionKey)
                throw MismatchedSelection(saved, current is null ? "its solver catalog entry" : "this world's stage", key);
        }

        if (missingHosts is not null || missingCatalog is not null)
        {
            var message = new StringBuilder("The world checkpoint needs world solvers that aren't registered.");
            if (missingHosts is not null)
            {
                message.Append(" Register these host stages with Register: ")
                    .AppendJoin(", ", missingHosts.Select(static name => $"'{name}'"))
                    .Append('.');
            }

            if (missingCatalog is not null)
            {
                message.Append(" These catalog stages aren't in the solver catalog: ")
                    .AppendJoin(", ", missingCatalog.Select(static name => $"'{name}'"))
                    .Append(". Load the assemblies that declare them with [AtmosSolver], or call their ")
                    .Append("NumosModule.EnsureRegistered().");
            }

            throw new ArgumentException(message.ToString(), nameof(checkpoint));
        }

        foreach (var step in Solvers.CaptureCheckpoints())
        {
            if (step.Kind != AtmosWorldSolverKind.Host)
                continue;

            if (!checkpoint.Solvers.Any(saved => saved.Name == step.Name))
            {
                throw new ArgumentException(
                    $"This world has host stage '{step.Name}', which the world checkpoint lacks. Call Unregister to " +
                    "remove it before restoring.",
                    nameof(checkpoint));
            }
        }
    }

    private static ArgumentException MismatchedSelection(AtmosWorldSolverCheckpoint saved, string holder, string? key)
    {
        return new ArgumentException(
            $"The world checkpoint saved world solver '{saved.Name}' with neighbor selection " +
            $"{DescribeSelectionKey(saved.NeighborSelectionKey)}, but {holder} declares {DescribeSelectionKey(key)}.",
            "checkpoint");
    }

    private static string DescribeKind(AtmosWorldSolverKind kind)
    {
        return kind == AtmosWorldSolverKind.Catalog ? "catalog stage" : "host stage";
    }

    private static string DescribeSelectionKey(string? key)
    {
        return key is null ? "none" : $"'{key}'";
    }

    /// <summary>
    ///     Requires every state payload to be a well-formed field record, and checks the state of the stages the world
    ///     keeps (see <see cref="ValidateSolverStateTargets" />).
    /// </summary>
    private void ValidateSolverStates(AtmosWorldCheckpoint checkpoint)
    {
        foreach (var saved in checkpoint.SolverStates)
        {
            try
            {
                SkimStatePayload(saved.State.Span);
            }
            catch (InvalidDataException exception)
            {
                throw new ArgumentException(
                    $"The world checkpoint's state for world solver '{saved.Name}' is malformed.",
                    nameof(checkpoint),
                    exception);
            }
        }

        ValidateSolverStateTargets(checkpoint, false);
    }

    /// <summary>
    ///     Requires the checkpoint to hold state for exactly the stateful class solvers registered here.
    /// </summary>
    /// <param name="checkpoint">The checkpoint being restored.</param>
    /// <param name="afterLayout">
    ///     <see langword="false" /> before the restore changes anything. Stages the layout will create or remove are
    ///     skipped then. <see langword="true" /> once the checkpoint's layout is installed, when every stage is known.
    /// </param>
    /// <remarks>
    ///     Strict in both directions. An entry nothing here can take would silently drop state. A stateful solver
    ///     with no entry would keep whatever it held before the restore. In either case replay would diverge from the
    ///     history of the checkpoint. The entries follow the checkpoint's own stage order, which
    ///     <see cref="AtmosWorldCheckpoint" /> checks when it is decoded.
    /// </remarks>
    private void ValidateSolverStateTargets(AtmosWorldCheckpoint checkpoint, bool afterLayout)
    {
        foreach (var saved in checkpoint.SolverStates)
        {
            var registration = Solvers.Find(saved.Name);
            if (registration is null)
            {
                // The layout creates it from the catalog. The second pass checks the new instance.
                if (!afterLayout && AtmosSolverCatalog.TryGet(saved.Name, out _))
                    continue;

                throw new ArgumentException(
                    $"The world checkpoint holds state for world solver '{saved.Name}', which isn't registered.",
                    nameof(checkpoint));
            }

            if (registration.State is null)
            {
                throw new ArgumentException(
                    $"The world checkpoint holds state for world solver '{saved.Name}', but the registered solver " +
                    "has no [NumosSerialize] members to restore it into.",
                    nameof(checkpoint));
            }
        }

        foreach (var registration in Solvers.StatefulSteps)
        {
            // A catalog stage the checkpoint lacks is removed, so its state does not matter.
            if (!afterLayout && !checkpoint.Solvers.Any(saved => saved.Name == registration.Name))
                continue;

            if (!checkpoint.SolverStates.Any(saved => saved.Name == registration.Name))
            {
                throw new ArgumentException(
                    $"World solver '{registration.Name}' has [NumosSerialize] members, but the world checkpoint holds " +
                    "no state for it.",
                    nameof(checkpoint));
            }
        }
    }

    // Checks the field framing without knowing the field types, so a truncated or reordered payload is rejected
    // before restore starts changing things.
    private static void SkimStatePayload(ReadOnlySpan<byte> payload)
    {
        var reader = new StateReader(payload);
        reader.BeginObject();
        while (reader.TryReadField(out _))
            reader.SkipField();

        reader.EndObject();
    }

    private static LinkSetSlot[] ReadLinkSlots(IReadOnlyList<AtmosWorldLinkSlotCheckpoint> checkpoints)
    {
        var slots = new LinkSetSlot[checkpoints.Count];
        for (int slotIndex = 0; slotIndex < slots.Length; slotIndex++)
        {
            var checkpoint = checkpoints[slotIndex];
            ExplicitAtmosEdge[] edges = checkpoint.Links
                .Select(static link => new ExplicitAtmosEdge(link.First, link.Second, link.Flags, link.AreaFraction))
                .ToArray();

            slots[slotIndex] = new LinkSetSlot(checkpoint.Generation, (LinkSetState)checkpoint.State, checkpoint.Kind, edges);
        }

        return slots;
    }

    private void InstallLinkSlots(LinkSetSlot[] slots, CompiledTopology topology)
    {
        _linkSlots.Clear();
        _freeLinkSlots.Clear();
        _pendingLinkSlots.Clear();
        _reservedEdges.Clear();
        _linkSlotsByChunk.Clear();
        _linkSlotsBySimulation.Clear();

        for (int slotIndex = 0; slotIndex < slots.Length; slotIndex++)
        {
            var slot = slots[slotIndex];
            _linkSlots.Add(slot);

            if (slot.State == LinkSetState.Free)
            {
                _freeLinkSlots.Add(slotIndex);
                continue;
            }

            if (slot.State is LinkSetState.PendingCreate or LinkSetState.Active)
            {
                foreach (var edge in slot.Edges)
                {
                    _reservedEdges.Add(new ExplicitEdgeKey(edge.First, edge.Second));
                    IndexLinkSlot(slotIndex, edge.First);
                    IndexLinkSlot(slotIndex, edge.Second);
                }
            }

            if (slot.State is LinkSetState.PendingCreate or LinkSetState.PendingDestroyNew or LinkSetState.PendingDestroyActive)
                _pendingLinkSlots.Add(slotIndex);
        }

        InstallTopology(topology);
    }

    /// <summary>
    ///     Applies a configuration to the world, every kernel, and the mixture pool. The caller holds
    ///     <see cref="Gate" /> and <see cref="_mixtureGate" />.
    /// </summary>
    private void ApplyConfig(AtmosConfigSnapshot snapshot)
    {
        Debug.Assert(Monitor.IsEntered(_mixtureGate));
        Volatile.Write(ref _config, snapshot);
        foreach (var simulation in _orderedSimulations)
            simulation.Kernel.SetAtmosConfig(snapshot);

        GasMixtures.SetConfig(snapshot);
    }

    /// <summary>
    ///     Applies a configuration change and uses <see cref="AtmosConfigSnapshot.HasSameDerivedStateRule" /> to
    ///     determine if Numos must update grid gas volumes and the caches of grids and pooled mixtures.
    /// </summary>
    /// <remarks>
    ///     A checkpoint restore calls <see cref="ApplyConfig" />, not this method. The checkpoint has its own caches,
    ///     and each kernel builds the gas volumes of the restored chunks when it installs them.
    /// </remarks>
    private void ApplyConfigChange(AtmosConfigSnapshot snapshot)
    {
        bool refresh = !_config.HasSameDerivedStateRule(snapshot);
        ApplyConfig(snapshot);
        if (!refresh)
            return;

        foreach (var simulation in _orderedSimulations)
            simulation.Kernel.RefreshDerivedState();

        GasMixtures.RefreshDerivedState();
    }

    private void ApplyPendingTopology()
    {
        if (_pendingLinkSlots.Count == 0)
            return;

        ulong nextTopologyVersion = checked(TopologyVersion + 1);
        long nextCollectionRevision = checked(_linkSetCollectionRevision + 1);
        bool rebuild = _pendingLinkSlots.Any(slotIndex => _linkSlots[slotIndex].State is
            LinkSetState.PendingCreate or LinkSetState.PendingDestroyActive);

        // Compile selectors before changing authoritative link lifecycle state. A host selector can throw. The
        // pending boundary then stays intact and the previous active topology stays usable on a retry.
        if (rebuild)
            CompileActiveTopology(true);

        foreach (int slotIndex in _pendingLinkSlots)
        {
            var slot = _linkSlots[slotIndex];
            switch (slot.State)
            {
                case LinkSetState.PendingCreate:
                    slot.State = LinkSetState.Active;
                    WakeEndpoints(slot.Edges);
                    break;
                case LinkSetState.PendingDestroyActive:
                    FreeLinkSlot(slotIndex, ref slot);
                    break;
                case LinkSetState.PendingDestroyNew:
                    FreeLinkSlot(slotIndex, ref slot);
                    break;
            }

            _linkSlots[slotIndex] = slot;
        }

        _pendingLinkSlots.Clear();
        TopologyVersion = nextTopologyVersion;
        _linkSetCollectionRevision = nextCollectionRevision;
    }

    private void CompileActiveTopology(bool applyPendingChanges = false)
    {
        InstallTopology(CompileTopology(_linkSlots, applyPendingChanges, GetChunkDimensionsCore()));
    }

    /// <summary>
    ///     Builds the active edge list, its per-chunk counts, and every stage's neighbor topology from link slots,
    ///     without changing the world.
    /// </summary>
    /// <remarks>
    ///     A host selector can throw, and then the world's topology stays as it was.
    /// </remarks>
    private CompiledTopology CompileTopology(
        IReadOnlyList<LinkSetSlot> slots,
        bool applyPendingChanges,
        IReadOnlyDictionary<AtmosSimulationId, Int3> chunkDimensions)
    {
        int edgeCount = 0;
        foreach (var slot in slots)
        {
            if (IsSolverActive(slot.State, applyPendingChanges))
                edgeCount = checked(edgeCount + slot.Edges.Length);
        }

        var edges = new ExplicitAtmosEdge[edgeCount];
        int destination = 0;
        foreach (var slot in slots)
        {
            if (!IsSolverActive(slot.State, applyPendingChanges))
                continue;

            slot.Edges.CopyTo(edges, destination);
            destination += slot.Edges.Length;
        }

        Array.Sort(edges, ExplicitAtmosEdgeComparer.Instance);
        var chunkCounts = new Dictionary<AtmosChunkKey, int>();
        foreach (var edge in edges)
        {
            AddChunkEdgeCount(chunkCounts, edge.First);
            if (edge.First.Simulation != edge.Second.Simulation || edge.First.Chunk != edge.Second.Chunk)
                AddChunkEdgeCount(chunkCounts, edge.Second);
        }

        return new CompiledTopology(edges, chunkCounts, Solvers.CompileTopologies(ToDefinitions(edges), chunkDimensions));
    }

    private void InstallTopology(CompiledTopology topology)
    {
        Solvers.InstallTopologies(topology.SolverTopologies);
        _activeEdges = topology.Edges;
        _activeEdgesByChunk = topology.EdgesByChunk;
    }

    /// <summary>
    ///     Lists the chunk dimensions of every registered simulation. The caller holds <see cref="Gate" />.
    /// </summary>
    internal Dictionary<AtmosSimulationId, Int3> GetChunkDimensionsCore()
    {
        var dimensions = new Dictionary<AtmosSimulationId, Int3>(_orderedSimulations.Length);
        foreach (var simulation in _orderedSimulations)
            dimensions.Add(simulation.Id, simulation.ChunkDimensions);

        return dimensions;
    }

    internal bool Participates(AtmosCellRef cell)
    {
        return cell.IsGasMixture || TryGetSimulationCore(cell.Simulation) is { IsSuspended: false };
    }

    private void WakeResumedLinks(AtmosSimulationId id)
    {
        if (!_linkSlotsBySimulation.TryGetValue(id, out var slots))
            return;

        // An active slot can contain unrelated pairs. A pending creation gets its own wake at the boundary.
        var edges = new List<ExplicitAtmosEdge>();
        foreach (int index in slots)
        {
            var slot = _linkSlots[index];
            if (slot.State != LinkSetState.Active)
                continue;

            foreach (var edge in slot.Edges)
            {
                if (edge.First.Simulation == id || edge.Second.Simulation == id)
                    edges.Add(edge);
            }
        }

        edges.Sort(ExplicitAtmosEdgeComparer.Instance);
        WakeEndpoints(CollectionsMarshal.AsSpan(edges), sleepingOnly: true);
    }

    private void WakeEndpoints(ReadOnlySpan<ExplicitAtmosEdge> edges, bool sleepingOnly = false)
    {
        foreach (var edge in edges)
        {
            if (!Participates(edge.First) || !Participates(edge.Second))
                continue;

            WakeEndpoint(edge.First, sleepingOnly);
            WakeEndpoint(edge.Second, sleepingOnly);
        }
    }

    private void WakeEndpoint(AtmosCellRef cell, bool sleepingOnly)
    {
        // Pool pages never sleep.
        if (!cell.IsGasMixture &&
            TryGetSimulationCore(cell.Simulation) is { } simulation &&
            simulation.Kernel.TryResolveExplicitEndpoint(cell.Chunk.Position, cell.LocalVoxelIndex, out var chunk) &&
            (!sleepingOnly || !chunk.IsAwake))
        {
            chunk.Wake();
        }
    }

    /// <summary>
    ///     Returns <see langword="true" /> if a link endpoint refers to a voxel of a registered chunk or an allocated
    ///     standalone mixture. The caller holds <see cref="Gate" />.
    /// </summary>
    private bool IsLiveEndpoint(AtmosCellRef cell)
    {
        if (cell.IsGasMixture)
            return cell.TryGetGasMixtureSlot(out int slot, out uint generation) && GasMixtures.IsLive(slot, generation);

        return TryGetSimulationCore(cell.Simulation) is { } simulation &&
               simulation.Kernel.TryResolveExplicitEndpoint(cell.Chunk.Position, cell.LocalVoxelIndex, out _);
    }

    private int AllocateLinkSlot(ExplicitAtmosEdge[] edges, ExplicitLinkSetKind kind)
    {
        int index;
        LinkSetSlot slot;
        if (_freeLinkSlots.Count > 0)
        {
            index = _freeLinkSlots.Min;
            _freeLinkSlots.Remove(index);
            slot = _linkSlots[index];
            slot.Edges = edges;
            slot.State = LinkSetState.PendingCreate;
            slot.Kind = kind;
            _linkSlots[index] = slot;
        }
        else
        {
            index = _linkSlots.Count;
            slot = new LinkSetSlot(1, LinkSetState.PendingCreate, kind, edges);
            _linkSlots.Add(slot);
        }

        return index;
    }

    private void DestroyLinksCore(ExplicitLinkSetHandle handle)
    {
        var slot = GetLinkSlot(handle);
        if (slot.State is LinkSetState.PendingDestroyActive or LinkSetState.PendingDestroyNew)
            throw new InvalidOperationException("Removal of this explicit link set is already pending.");

        slot.State = slot.State == LinkSetState.Active
            ? LinkSetState.PendingDestroyActive
            : LinkSetState.PendingDestroyNew;

        _linkSlots[handle.Index] = slot;
        RemoveLinkSlotIndexes(handle.Index, slot.Edges);
        _pendingLinkSlots.Add(handle.Index);
        IncrementLinkSetCollectionRevision();
    }

    private void DestroyLinkSlot(int slotIndex)
    {
        var slot = _linkSlots[slotIndex];
        if (slot.State is LinkSetState.Free or LinkSetState.PendingDestroyActive or LinkSetState.PendingDestroyNew)
            return;

        DestroyLinksCore(new ExplicitLinkSetHandle(slotIndex, slot.Generation));
    }

    private void FreeLinkSlot(int slotIndex, ref LinkSetSlot slot)
    {
        slot.Generation = NextGeneration(slot.Generation);
        slot.State = LinkSetState.Free;
        slot.Kind = ExplicitLinkSetKind.Arbitrary;
        slot.Edges = [];
        _freeLinkSlots.Add(slotIndex);
    }

    private LinkSetSlot GetLinkSlot(ExplicitLinkSetHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_linkSlots.Count)
            throw new ArgumentException("The explicit link-set handle is invalid or stale.", nameof(handle));

        var slot = _linkSlots[handle.Index];
        if (slot.Generation != handle.Generation || slot.State == LinkSetState.Free)
            throw new ArgumentException("The explicit link-set handle is invalid or stale.", nameof(handle));

        return slot;
    }

    private void RemoveLinkSlotIndexes(int slotIndex, ExplicitAtmosEdge[] edges)
    {
        foreach (var edge in edges)
        {
            _reservedEdges.Remove(new ExplicitEdgeKey(edge.First, edge.Second));
            UnindexLinkSlot(_linkSlotsBySimulation, edge.First.Simulation, slotIndex);
            UnindexLinkSlot(_linkSlotsBySimulation, edge.Second.Simulation, slotIndex);
            UnindexLinkSlot(
                _linkSlotsByChunk,
                new AtmosChunkKey(edge.First.Simulation, edge.First.Chunk.Position),
                slotIndex);

            UnindexLinkSlot(
                _linkSlotsByChunk,
                new AtmosChunkKey(edge.Second.Simulation, edge.Second.Chunk.Position),
                slotIndex);
        }
    }

    private void IndexLinkSlot(int slotIndex, AtmosCellRef cell)
    {
        AddIndex(_linkSlotsBySimulation, cell.Simulation, slotIndex);
        AddIndex(_linkSlotsByChunk, new AtmosChunkKey(cell.Simulation, cell.Chunk.Position), slotIndex);
    }

    private static void AddIndex<TKey>(Dictionary<TKey, HashSet<int>> index, TKey key, int slotIndex)
        where TKey : notnull
    {
        if (!index.TryGetValue(key, out HashSet<int>? slots))
        {
            slots = [];
            index.Add(key, slots);
        }

        slots.Add(slotIndex);
    }

    private static void UnindexLinkSlot<TKey>(
        Dictionary<TKey, HashSet<int>> index,
        TKey key,
        int slotIndex)
        where TKey : notnull
    {
        if (!index.TryGetValue(key, out HashSet<int>? slots))
            return;

        slots.Remove(slotIndex);
        if (slots.Count == 0)
            index.Remove(key);
    }

    private void InvalidateLinksForSimulation(AtmosSimulationId simulationId)
    {
        if (!_linkSlotsBySimulation.TryGetValue(simulationId, out HashSet<int>? slots))
            return;

        int[] orderedSlots = slots.Order().ToArray();
        foreach (int slotIndex in orderedSlots)
            DestroyLinkSlot(slotIndex);
    }

    private void ValidateCell(AtmosCellRef cell, string parameterName)
    {
        if (!IsLiveEndpoint(cell))
            throw new ArgumentException("An explicit link endpoint does not identify a cell in this world.", parameterName);
    }

    private static void ValidateFlags(ExplicitLinkFlags flags, string parameterName)
    {
        // Bits outside GasTransport|ThermalTransport are reserved for host-defined capabilities. A link can carry
        // them, so that the AtmosExplicitLinkSelector of a host solver can select the link. A transport stage reads
        // only the bits that it knows, so it ignores these bits.
        if (flags == ExplicitLinkFlags.None)
            throw new ArgumentException("An explicit link must select at least one transport capability.", parameterName);
    }

    private static void ValidateAreaFraction(float? areaFraction, string parameterName)
    {
        // A null value uses the configured default of the gas transport stage at solve time, so a config change can
        // change the size of all unsized links at the same time. An explicit value must be a fraction of a face, from 0
        // to 1. NaN is not a second "unset".
        if (areaFraction is { } area && !(area >= 0f && area <= 1f))
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                area,
                "An explicit link's area fraction must be a finite value in [0, 1].");
        }
    }

    private void ValidateSimulation(AtmosSimulation simulation, string parameterName)
    {
        if (!ContainsSimulation(simulation))
            throw new ArgumentException("The simulation is not registered in this world.", parameterName);
    }

    private bool ContainsSimulation(AtmosSimulation simulation)
    {
        var id = simulation.Id;
        return ReferenceEquals(simulation.World, this) &&
               id.IsValid &&
               (uint)id.Index < (uint)_simulationSlots.Count &&
               _simulationSlots[id.Index].Generation == id.Generation &&
               ReferenceEquals(_simulationSlots[id.Index].Simulation, simulation);
    }

    /// <summary>
    ///     Attempts to resolve a current simulation registration by its complete generational identifier.
    /// </summary>
    /// <param name="id">The world-scoped identifier to resolve.</param>
    /// <param name="simulation">The registered simulation when resolution succeeds.</param>
    /// <returns><see langword="true" /> when <paramref name="id" /> identifies a live registration.</returns>
    /// <remarks>
    ///     Callers should reacquire simulations after replay seeks that cross creation or destruction operations.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    [PublicAPI]
    public bool TryGetSimulation(AtmosSimulationId id, [NotNullWhen(true)] out AtmosSimulation? simulation)
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            simulation = TryGetSimulationCore(id);
            return simulation != null;
        }
    }

    private AtmosSimulation? TryGetSimulationCore(AtmosSimulationId id)
    {
        if (!id.IsValid || (uint)id.Index >= (uint)_simulationSlots.Count)
            return null;

        var slot = _simulationSlots[id.Index];
        return slot.Generation == id.Generation ? slot.Simulation : null;
    }

    /// <summary>
    ///     Tells whether a cell reference names a voxel of a registered chunk or an allocated standalone mixture.
    /// </summary>
    /// <param name="cell">The reference to resolve.</param>
    /// <param name="simulation">The owning simulation, or <see langword="null" /> for a standalone mixture.</param>
    internal bool TryResolveCell(AtmosCellRef cell, out AtmosSimulation? simulation)
    {
        lock (Gate)
        {
            simulation = cell.IsGasMixture ? null : TryGetSimulationCore(cell.Simulation);
            return IsLiveEndpoint(cell);
        }
    }

    internal IReadOnlyList<ExplicitLinkDefinition> GetActiveLinksCore()
    {
        return ToDefinitions(_activeEdges);
    }

    internal void ThrowIfDisposedForPipeline()
    {
        ThrowIfDisposed();
    }

    private AtmosWorldLinkSetSnapshot[] CreateLinkSetSnapshots()
    {
        var result = new List<AtmosWorldLinkSetSnapshot>();
        for (int index = 0; index < _linkSlots.Count; index++)
        {
            var slot = _linkSlots[index];
            if (slot.State == LinkSetState.Free)
                continue;

            ExplicitLinkDefinition[] definitions = ToDefinitions(slot.Edges);
            result.Add(
                new AtmosWorldLinkSetSnapshot(
                    new ExplicitLinkSetHandle(index, slot.Generation),
                    slot.Kind,
                    ToPublicState(slot.State),
                    Array.AsReadOnly(definitions)));
        }

        return result.ToArray();
    }

    private static bool AreImplicitNeighbors(AtmosCellRef first, AtmosCellRef second, Int3? firstGridDimensions)
    {
        if (first.Simulation != second.Simulation || firstGridDimensions is not { } dimensions)
            return false;

        (int firstX, int firstY, int firstZ) = DecodeLocalIndex(first.LocalVoxelIndex, dimensions);
        (int secondX, int secondY, int secondZ) = DecodeLocalIndex(second.LocalVoxelIndex, dimensions);
        long deltaX = Math.Abs(
            (long)first.Chunk.Position.X * dimensions.X +
            firstX -
            ((long)second.Chunk.Position.X * dimensions.X + secondX));

        long deltaY = Math.Abs(
            (long)first.Chunk.Position.Y * dimensions.Y +
            firstY -
            ((long)second.Chunk.Position.Y * dimensions.Y + secondY));

        long deltaZ = Math.Abs(
            (long)first.Chunk.Position.Z * dimensions.Z +
            firstZ -
            ((long)second.Chunk.Position.Z * dimensions.Z + secondZ));

        return deltaX + deltaY + deltaZ == 1;
    }

    private static (int X, int Y, int Z) DecodeLocalIndex(ushort index, Int3 dimensions)
    {
        int x = index % dimensions.X;
        int yz = index / dimensions.X;
        int y = yz % dimensions.Y;
        return (x, y, yz / dimensions.Y);
    }

    private void RebuildOrderedSimulations()
    {
        var simulations = new AtmosSimulation[_simulationSlots.Count - _freeSimulationSlots.Count];
        int destination = 0;
        for (int index = 0; index < _simulationSlots.Count; index++)
        {
            var simulation = _simulationSlots[index].Simulation;
            if (simulation != null)
                simulations[destination++] = simulation;
        }

        SetOrderedSimulations(simulations);
    }

    private void SetOrderedSimulations(AtmosSimulation[] simulations)
    {
        _orderedSimulations = simulations;
        RebuildParticipation();
    }

    private void RebuildParticipation()
    {
        _participatingSimulations = Array.Exists(_orderedSimulations, static simulation => simulation.IsSuspended)
            ? Array.FindAll(_orderedSimulations, static simulation => !simulation.IsSuspended)
            : _orderedSimulations;
        ParticipatingSimulations = new AtmosSimulationList(_participatingSimulations);
    }

    private void IncrementSimulationCollectionRevision()
    {
        _simulationCollectionRevision = checked(_simulationCollectionRevision + 1);
        LifecycleClock.Advance();
    }

    private void IncrementLinkSetCollectionRevision()
    {
        _linkSetCollectionRevision = checked(_linkSetCollectionRevision + 1);
    }

    private static void AddChunkEdgeCount(Dictionary<AtmosChunkKey, int> counts, AtmosCellRef cell)
    {
        var key = new AtmosChunkKey(cell.Simulation, cell.Chunk.Position);
        counts.TryGetValue(key, out int count);
        counts[key] = checked(count + 1);
    }

    private static bool CheckpointContainsCell(
        Dictionary<AtmosSimulationId, (Int3 Dimensions, HashSet<Int3> Chunks)> validCells,
        AtmosGasMixturePoolCheckpoint mixtures,
        AtmosCellRef cell,
        out Int3? gridDimensions)
    {
        gridDimensions = null;

        // A mixture endpoint is valid only when the same checkpoint holds that allocation of the slot, because restore
        // installs the pool before the topology.
        if (cell.IsGasMixture)
        {
            return cell.TryGetGasMixtureSlot(out int slot, out uint generation) &&
                   slot < mixtures.Allocated.Count &&
                   mixtures.Allocated[slot] &&
                   mixtures.Generations[slot] == generation;
        }

        if (!validCells.TryGetValue(cell.Simulation, out var grid) || !grid.Chunks.Contains(cell.Chunk.Position))
            return false;

        var dimensions = grid.Dimensions;
        gridDimensions = dimensions;
        return cell.LocalVoxelIndex < dimensions.X * dimensions.Y * dimensions.Z;
    }

    private static bool IsSolverActive(LinkSetState state)
    {
        return state is LinkSetState.Active or LinkSetState.PendingDestroyActive;
    }

    private static bool IsSolverActive(LinkSetState state, bool applyPendingChanges)
    {
        return applyPendingChanges
            ? state is LinkSetState.Active or LinkSetState.PendingCreate
            : IsSolverActive(state);
    }

    private static ExplicitLinkDefinition[] ToDefinitions(ExplicitAtmosEdge[] edges)
    {
        var result = new ExplicitLinkDefinition[edges.Length];
        for (int index = 0; index < result.Length; index++)
        {
            var edge = edges[index];
            result[index] = new ExplicitLinkDefinition(edge.First, edge.Second, edge.Flags, edge.AreaFraction);
        }

        return result;
    }

    private static AtmosWorldLinkSetState ToPublicState(LinkSetState state)
    {
        return state switch
        {
            LinkSetState.PendingCreate => AtmosWorldLinkSetState.PendingActivation,
            LinkSetState.Active => AtmosWorldLinkSetState.Active,
            LinkSetState.PendingDestroyNew or LinkSetState.PendingDestroyActive =>
                AtmosWorldLinkSetState.PendingRemoval,
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };
    }

    private static int EnterSimulationGates(AtmosSimulation[] simulations)
    {
        int entered = 0;
        try
        {
            for (; entered < simulations.Length; entered++)
                Monitor.Enter(simulations[entered].Kernel.StateGate);

            return entered;
        }
        catch
        {
            ExitSimulationGates(simulations, entered);
            throw;
        }
    }

    private static void ExitSimulationGates(AtmosSimulation[] simulations, int entered)
    {
        for (int index = entered - 1; index >= 0; index--)
            Monitor.Exit(simulations[index].Kernel.StateGate);
    }

    private static uint NextGeneration(uint generation)
    {
        generation = unchecked(generation + 1);
        return generation == 0 ? 1 : generation;
    }

    private void ThrowIfTickExecuting(string operation)
    {
        if (_isTickExecuting)
            throw new InvalidOperationException($"A solver callback cannot {operation}.");
    }

    /// <summary>
    ///     Rejects a call that would tick or tear down the world from inside an event handler. Nested ticks would
    ///     deliver their events before the rest of the outer tick's events.
    /// </summary>
    private void ThrowIfDeliveringEvents(string operation)
    {
        if (Events.IsDelivering)
            throw new InvalidOperationException($"An event handler cannot {operation}.");
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    /// <summary>
    ///     Collects the solver states and components of one restore whose saved schema fingerprint differs from the
    ///     receiving type's, or throws on the first one when the check is strict.
    /// </summary>
    internal sealed class SchemaReport(AtmosSchemaCheck check)
    {
        private List<string>? _components;
        private List<string>? _solvers;

        /// <summary>
        ///     Gets the fingerprint the generator wrote into <paramref name="target" />'s type, or 0 for a type it did
        ///     not write.
        /// </summary>
        public static ulong FingerprintOf(INumosStateTarget target)
        {
            return target is INumosStateSchema schema ? schema.SchemaFingerprint : 0;
        }

        /// <summary>
        ///     Compares one entry before its payload is read into <paramref name="target" />.
        /// </summary>
        /// <param name="target">The instance the restore writes into.</param>
        /// <param name="saved">The fingerprint the entry recorded, or 0.</param>
        /// <param name="name">The solver name or component key to report.</param>
        /// <param name="component">Whether the entry is a simulation component.</param>
        /// <exception cref="InvalidOperationException">The check is strict and the fingerprints differ.</exception>
        public void Check(INumosStateTarget target, ulong saved, string name, bool component)
        {
            ulong current = FingerprintOf(target);
            if (saved == 0 || current == 0 || saved == current)
                return;

            if (check == AtmosSchemaCheck.Strict)
            {
                string owner = component ? "simulation component" : "world solver";
                throw new InvalidOperationException(
                    $"The saved state of {owner} '{name}' has another shape than type '{target.GetType().FullName}' " +
                    $"declares now (saved schema fingerprint 0x{saved:X16}, current 0x{current:X16}). Restore with " +
                    "AtmosSchemaCheck.Tolerant to read it anyway.");
            }

            List<string> names = component ? _components ??= [] : _solvers ??= [];
            if (!names.Contains(name))
                names.Add(name);
        }

        /// <summary>
        ///     Gets the solver names, then the component keys.
        /// </summary>
        public IReadOnlyList<string> ToList()
        {
            if (_solvers is null && _components is null)
                return [];

            return Array.AsReadOnly([.. _solvers ?? [], .. _components ?? []]);
        }
    }

    private readonly record struct SimulationSlot(AtmosSimulation? Simulation, uint Generation);

    /// <summary>
    ///     A simulation a restore keeps or adds, with its materialized grid.
    /// </summary>
    private sealed class PreparedGrid(AtmosSimulation simulation, bool isNew)
    {
        /// <summary>
        ///     Gets the retained simulation, or the unregistered one built for the checkpoint.
        /// </summary>
        internal AtmosSimulation Simulation { get; } = simulation;

        /// <summary>
        ///     Gets whether the restore built <see cref="Simulation" />.
        /// </summary>
        internal bool IsNew { get; } = isNew;

        /// <summary>
        ///     Gets or sets the prepared grid, or <see langword="null" /> until it is built.
        /// </summary>
        internal AtmosKernel.PreparedCheckpoint? Checkpoint { get; set; }
    }

    /// <summary>
    ///     The edge list, per-chunk edge counts, and per-stage neighbor topologies that a set of link slots yields.
    /// </summary>
    private readonly record struct CompiledTopology(
        ExplicitAtmosEdge[] Edges,
        Dictionary<AtmosChunkKey, int> EdgesByChunk,
        AtmosWorldNeighborTopology[] SolverTopologies);

    private readonly record struct AtmosChunkKey(AtmosSimulationId Simulation, Int3 ChunkPosition);

    private readonly record struct ExplicitEdgeKey(AtmosCellRef First, AtmosCellRef Second);

    private readonly record struct ExplicitAtmosEdge(
        AtmosCellRef First,
        AtmosCellRef Second,
        ExplicitLinkFlags Flags,
        float? AreaFraction);

    private sealed class ExplicitAtmosEdgeComparer : IComparer<ExplicitAtmosEdge>
    {
        internal readonly static ExplicitAtmosEdgeComparer Instance = new();

        public int Compare(ExplicitAtmosEdge left, ExplicitAtmosEdge right)
        {
            int comparison = left.First.CompareTo(right.First);
            if (comparison != 0)
                return comparison;

            comparison = left.Second.CompareTo(right.Second);
            if (comparison != 0)
                return comparison;

            comparison = left.Flags.CompareTo(right.Flags);
            return comparison != 0 ? comparison : Nullable.Compare(left.AreaFraction, right.AreaFraction);
        }
    }

    private struct LinkSetSlot(
        uint generation,
        LinkSetState state,
        ExplicitLinkSetKind kind,
        ExplicitAtmosEdge[] edges)
    {
        internal uint Generation = generation;
        internal LinkSetState State = state;
        internal ExplicitLinkSetKind Kind = kind;
        internal ExplicitAtmosEdge[] Edges = edges;
    }

    private enum LinkSetState : byte
    {
        Free,
        PendingCreate,
        Active,
        PendingDestroyNew,
        PendingDestroyActive
    }
}
