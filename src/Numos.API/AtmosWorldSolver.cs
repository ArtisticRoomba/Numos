using System.Diagnostics.CodeAnalysis;
using Magnitudo;
using Numos.CoreSim;
using Numos.CoreSim.Solvers;
using Numos.CoreSim.Solvers.Pipeline;

namespace Numos.API;

/// <summary>
///     Runs one caller-provided stage during an <see cref="AtmosWorld" /> tick.
/// </summary>
/// <param name="context">The tick-wide simulations, configuration, and compiled neighborhood view.</param>
public delegate void AtmosWorldSolver(AtmosWorldSolverContext context);

/// <summary>
///     A caller-provided world stage written as a class, for solvers that keep state between ticks or need to react
///     to checkpoint restores.
/// </summary>
/// <remarks>
///     <para>
///         Mark the class with <see cref="AtmosSolverAttribute" /> and add it with
///         <see cref="AtmosWorldSolverPipeline.Add{T}" />. The world then makes and owns the instance. Numos can also
///         make the stage by name for a replay, a checkpoint restore, or an imported replay file. A world keeps one
///         instance for each stage name for all of its life. When you remove a stage and add it again, it gets the
///         same instance.
///     </para>
///     <para>
///         The manual form registers an instance with
///         <see cref="AtmosWorldSolverPipeline.Register(string, IAtmosWorldSolver, AtmosNeighborSelection?, string?, string?, int)" />.
///         The caller owns that instance. Numos never clones or disposes it, and a restore needs it registered already.
///         The pipeline's checkpoint metadata is the same as for a delegate registered under the same name.
///     </para>
///     <para>
///         Fields marked <c>[NumosSerialize]</c> (the class must be <see langword="partial" />) are the solver's state.
///         Numos checkpoints, hashes, and saves them. On restore it writes them back into this instance. It records a
///         change the host makes between ticks as a <see cref="SetAtmosWorldSolverStateOperation" /> at the next tick
///         or checkpoint, so replay sees it too. Changes <see cref="Solve" /> makes are derived, like any other solver
///         work, and Numos does not record them. While recording, Numos hashes the marked members twice a tick. That
///         costs nothing for settings and counters but adds up for a large marked array.
///     </para>
///     <para>
///         A <see langword="partial" /> method marked <see cref="SolverCommandAttribute" /> is a recorded input. A host
///         call between ticks runs the method's <c>Apply{Name}</c> body and records one
///         <see cref="InvokeAtmosSolverCommandOperation" />, which replay runs again. If the body throws, the operation
///         that Numos records is an <see cref="InvokeAtmosSolverCommandThrownOperation" />. Numos does not record the
///         host calls in the body on their own.
///     </para>
///     <para>
///         Fields marked <c>[NumosScratch]</c> are scratch work. Numos never saves them, and it resets each one after a
///         checkpoint restore, before <see cref="OnRestored" />. The class must be <see langword="partial" /> for
///         that too. A class with scratch members and no <c>[NumosSerialize]</c> member has no checkpoint entry.
///     </para>
///     <para>
///         Unmarked fields are invisible to replay. Keep them to references to services, other solvers, and chunk
///         fields, plus scratch that <see cref="OnRestored" /> resets by hand. A mutable one without a mark is a
///         build warning (<c>NUMOSSTATE016</c>), even when the class marks nothing. So is a <see langword="readonly" />
///         array or collection. Per-voxel state belongs in a rollback <see cref="ChunkField{T}" />. Caches rebuilt from
///         authoritative inputs can live under a <see cref="SolverDataKey{T}" />.
///     </para>
///     <para>
///         Numos does not send the configuration to the solver. Read <see cref="AtmosWorldSolverContext.Config" /> each
///         tick, and keep data that you derive from it in the slot of a <see cref="SolverDataKey{T}" />. The simulation
///         discards that data when the configuration changes, and the next read builds it again.
///     </para>
/// </remarks>
/// <example>
///     A solver that ages per-voxel heat exposure and keeps a transient per-tick counter:
///     <code>
///     [ChunkComponent("my-mod/fire")]
///     public partial struct Fire
///     {
///         [NumosSerialize] public float Exposure;
///     }
/// 
///     [AtmosSolver("my-mod/exposure-decay", After = "my-mod/heat", RunsPerSecond = 10)]
///     public sealed partial class ExposureDecaySolver : IAtmosWorldSolver
///     {
///         [NumosScratch] private int _chunksVisited; // transient, reset on restore
/// 
///         public void Solve(AtmosWorldSolverContext context)
///         {
///             foreach (var simulation in context.Simulations)
///             {
///                 var chunks = context.Chunks(simulation);
///                 Parallel.For(0, chunks.Count, index =>
///                 {
///                     Span&lt;float&gt; exposure = chunks[index].Get(Fire.Fields.Exposure).AsSpan();
///                     for (int voxel = 0; voxel &lt; exposure.Length; voxel++)
///                         exposure[voxel] *= 0.9f;
///                 });
///                 _chunksVisited += chunks.Count;
///             }
///         }
///     }
/// 
///     world.Solvers.Add&lt;ExposureDecaySolver&gt;();
///     </code>
/// </example>
public interface IAtmosWorldSolver
{
    /// <summary>
    ///     Runs this stage for one world tick.
    /// </summary>
    /// <param name="context">The tick-wide simulations, configuration, and compiled neighborhood view.</param>
    /// <remarks>
    ///     Called on the tick's thread with every simulation's state lock held. Do not retain
    ///     <paramref name="context" /> or the chunk views it hands out after returning.
    /// </remarks>
    void Solve(AtmosWorldSolverContext context);

    /// <summary>
    ///     Discards transient state after a checkpoint has been restored into the world.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Numos calls this on every custom class solver, enabled or not, in pipeline order. The call happens once
    ///         the restored state is fully installed (including every solver's <c>[NumosSerialize]</c> members) and
    ///         before any replayed tick. The solver's <c>[NumosScratch]</c> members are already reset. That covers
    ///         <see cref="AtmosWorld.RestoreCheckpoint(AtmosWorldCheckpoint)" />, <see cref="AtmosSimulation.RestoreCheckpoint" />, both
    ///         <c>ReplayTo</c> methods, and the restore that puts the previous state back after a failed
    ///         <c>ReplayTo</c>. An instance that a restore created from <see cref="AtmosSolverCatalog" /> gets the call
    ///         too. One host call can call it more than one time, so make it idempotent.
    ///     </para>
    ///     <para>
    ///         A timeline seek that continues forward from the current inspection position restores nothing. The seek
    ///         calls the hook only when a replayed layout operation inserts a catalog stage, as the next paragraph
    ///         describes.
    ///     </para>
    ///     <para>
    ///         Numos also calls it on each catalog stage that a layout inserts, and also on a new one. That occurs in
    ///         <see cref="AtmosWorldSolverPipeline.Add{T}" />,
    ///         <see cref="AtmosWorldSolverPipeline.Add(string, string?, string?, int)" />,
    ///         <see cref="AtmosWorldSolverPipeline.SetLayout" />,
    ///         <see cref="AtmosWorldSolverPipeline.ResetToLayout" />,
    ///         <see cref="AtmosWorldSolverPipeline.ResetToDefaults" />, and a replayed layout operation. The
    ///         <c>[NumosSerialize]</c> members then hold the state that the instance had immediately after its
    ///         constructor ran. A live run, a replay in the same world, and a replay in a new world thus make the same
    ///         calls for the stages that their layout operations insert.
    ///     </para>
    ///     <para>
    ///         The hook resets the solver's own transient state. It must not change world state. A call from the hook
    ///         that changes the solver layout throws <see cref="InvalidOperationException" />, because replay
    ///         cannot do the change again.
    ///     </para>
    ///     <para>
    ///         When this method runs, the services and the other solvers stay registered. An exception does not stop
    ///         the hooks of the solvers later in the pipeline. After every hook has run, the exception goes to the
    ///         caller of the restore or of the layout call, and the restored state stays installed. When two or more
    ///         hooks throw, the caller gets one <see cref="AggregateException" /> in pipeline order.
    ///     </para>
    /// </remarks>
    void OnRestored()
    {
    }
}

/// <summary>
///     Selects an explicit link while Numos compiles a custom solver's neighborhood view.
/// </summary>
/// <param name="link">The canonical, value-only link being compiled.</param>
/// <returns><see langword="true" /> when the link participates in the solver.</returns>
/// <remarks>
///     Numos calls selectors only when topology or solver registration changes. Selectors must be deterministic and must
///     not mutate their world.
/// </remarks>
public delegate bool AtmosExplicitLinkSelector(AtmosExplicitLinkInfo link);

/// <summary>
///     Identifies the source of a world solver stage.
/// </summary>
public enum AtmosWorldSolverKind : byte
{
    /// <summary>
    ///     A stage that the world made from an <see cref="AtmosSolverDescriptor" /> in
    ///     <see cref="AtmosSolverCatalog" />. The world owns the instance, and a restore or replay can make the stage
    ///     again from its name.
    /// </summary>
    Catalog,

    /// <summary>
    ///     A stage that the host registered with <c>AtmosWorldSolverPipeline.Register</c>. The host owns the delegate
    ///     or instance, so a restore needs the same registration in the receiving world.
    /// </summary>
    Host
}

/// <summary>
///     Describes one canonical explicit link to a topology selector.
/// </summary>
/// <param name="First">The canonical first endpoint.</param>
/// <param name="Second">The canonical second endpoint.</param>
/// <param name="Flags">The interactions enabled by the link.</param>
public readonly record struct AtmosExplicitLinkInfo(
    AtmosCellRef First,
    AtmosCellRef Second,
    ExplicitLinkFlags Flags);

/// <summary>
///     Configures the neighborhood compiled for one custom world solver.
/// </summary>
/// <param name="key">A stable identifier describing the selection policy for checkpoint compatibility.</param>
/// <param name="includeCartesian">Whether ordinary Cartesian neighbors participate.</param>
/// <param name="explicitLinks">The selector evaluated for active explicit links.</param>
/// <remarks>
///     Set <paramref name="includeCartesian" /> to <see langword="false" /> for a solver that only interacts with
///     portals, docks, or other explicit links. The compiled view then stays limited to the sparse explicit edge
///     set. Numos does not re-derive all six ordinary neighbors of every voxel in every chunk. Use
///     <see langword="true" /> only when the same stage must also traverse ordinary walls, such as fire or sound
///     propagating through both open doorways and portals.
/// </remarks>
public sealed class AtmosNeighborSelection(
    string key,
    bool includeCartesian,
    AtmosExplicitLinkSelector explicitLinks)
{
    /// <summary>
    ///     Gets the stable compatibility key for this selection policy.
    /// </summary>
    /// <remarks>
    ///     Numos checkpoints this string with the solver's registration and folds it into world state hashing. A
    ///     restored checkpoint therefore compiles topology using the key it was captured with. Give a selection a new
    ///     key when its <see cref="AtmosExplicitLinkSelector" /> changes what it matches. If you reuse a key for a
    ///     different selection, a restored checkpoint silently compiles the wrong edges for it.
    /// </remarks>
    public string Key { get; } = string.IsNullOrWhiteSpace(key)
        ? throw new ArgumentException("A neighbor selection key cannot be empty.", nameof(key))
        : key;

    /// <summary>
    ///     Gets whether ordinary Cartesian neighbors participate.
    /// </summary>
    public bool IncludeCartesian { get; } = includeCartesian;

    internal AtmosExplicitLinkSelector ExplicitLinks { get; } =
        explicitLinks ?? throw new ArgumentNullException(nameof(explicitLinks));

    /// <summary>
    ///     Creates a selection that includes Cartesian neighbors and every active explicit link.
    /// </summary>
    /// <param name="key">The stable compatibility key for the consuming solver.</param>
    /// <returns>A selection covering the complete world topology.</returns>
    public static AtmosNeighborSelection All(string key)
    {
        return new AtmosNeighborSelection(key, true, static _ => true);
    }
}

/// <summary>
///     Tick-scoped inputs supplied to a world solver callback.
/// </summary>
/// <remarks>
///     The topology view is immutable for the callback. Do not retain the context, its topology, or its chunk views
///     after the callback returns; chunk views throw once the tick ends.
/// </remarks>
public sealed class AtmosWorldSolverContext
{
    private AtmosSolverTickScope _solverScope;

    internal AtmosWorldSolverContext(AtmosSolverTickScope solverScope, AtmosWorldNeighborTopology topology)
    {
        _solverScope = solverScope;
        Topology = topology;
    }

    /// <summary>
    ///     Points this context at the tick and topology of the next run of its stage.
    /// </summary>
    /// <remarks>
    ///     Each stage keeps one context and binds it on the tick thread before each run. Each other member reads
    ///     the scope when you call it, so no value from an earlier run stays. A kept context points at a closed
    ///     scope until its stage runs again, so a use from host code between ticks throws.
    /// </remarks>
    internal void Bind(AtmosSolverTickScope solverScope, AtmosWorldNeighborTopology topology)
    {
        _solverScope = solverScope;

        // The topology changes only with the links, so most runs do not do the store and its write barrier.
        if (!ReferenceEquals(Topology, topology))
            Topology = topology;
    }

    /// <summary>
    ///     Gets the world executing this callback.
    /// </summary>
    public AtmosWorld World => _solverScope.World;

    /// <summary>
    ///     Gets the one-based world tick currently being executed.
    /// </summary>
    public long TickCount => checked(World.TickCount + 1);

    /// <summary>
    ///     Gets how many ticks pass between runs of this stage.
    /// </summary>
    public int Interval => _solverScope.Interval;

    /// <summary>
    ///     Gets the atmospheric time this run covers, in seconds.
    /// </summary>
    /// <remarks>
    ///     The time since the stage last ran, which is <see cref="Interval" /> divided by
    ///     <see cref="AtmosWorld.TickRate" /> while neither changes. Scale rates by this value instead of assuming a
    ///     fixed step.
    /// </remarks>
    [Quantity("seconds")]
    public float DeltaTime => _solverScope.DeltaTime;

    /// <summary>
    ///     Gets the ticks since this stage last ran.
    /// </summary>
    /// <remarks>
    ///     <see cref="DeltaTime" /> is the same time in seconds. The count is equal to <see cref="Interval" /> while
    ///     the interval and the schedule do not change. A stage that scales a rate by whole intervals reads this
    ///     count, so its scale does not depend on how <see cref="DeltaTime" /> rounds.
    /// </remarks>
    public long ElapsedTicks => _solverScope.ElapsedTicks;

    /// <summary>
    ///     Gets the immutable configuration captured for this tick.
    /// </summary>
    /// <remarks>
    ///     The read never locks, so worker threads can use it.
    /// </remarks>
    public AtmosConfigSnapshot Config => _solverScope.Config;

    /// <summary>
    ///     Gets simulations in stable registration order.
    /// </summary>
    public IReadOnlyList<AtmosSimulation> Simulations => _solverScope.PublicSimulations;

    /// <summary>
    ///     Gets a revision that advances when the <see cref="AtmosSolverChunk.SleepStamp" /> of a chunk advances, when
    ///     a chunk or simulation goes into or out of the world, and at each restore.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A stage that scans the sleep stamps with <see cref="AtmosSolverChunks.FindSleepStampChanged" /> keeps
    ///         the revision it last read in scratch state. If the revision does not change, no stamp changed, so the
    ///         stage does not have to do the scan. A read of the revision costs a few loads, but the scan reads each
    ///         chunk.
    ///     </para>
    ///     <para>
    ///         The revision only increases. A wake does not advance it.
    ///     </para>
    /// </remarks>
    public long SleepRevision => _solverScope.World.LifecycleClock.Revision;

    /// <summary>
    ///     Gets the number of awake chunks over every simulation.
    /// </summary>
    /// <remarks>
    ///     The count reads each chunk one time and builds no view. A stage that has no work for a chunk that stays
    ///     asleep does not have to run when the count is zero and <see cref="SleepRevision" /> does not change.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The tick has ended.</exception>
    public int AwakeChunkCount
    {
        get
        {
            _solverScope.ThrowIfClosed();
            int awake = 0;
            foreach (AtmosSolverExecutionContext simulation in _solverScope.Contexts)
            {
                foreach (AtmosChunk chunk in simulation.Chunks)
                    awake += chunk.IsAwake ? 1 : 0;
            }

            return awake;
        }
    }

    /// <summary>
    ///     Gets the solver-specific compiled neighborhood view.
    /// </summary>
    /// <remarks>
    ///     A stage registered without a neighbor selection receives an empty view here. The view has no Cartesian
    ///     neighbors and no explicit edges, and access does not throw. Pass <c>neighbors</c> to
    ///     <see cref="AtmosWorldSolverPipeline.Register(string, AtmosWorldSolver, AtmosNeighborSelection?, string?, string?, int)" />
    ///     whenever the callback needs this property.
    /// </remarks>
    public AtmosWorldNeighborTopology Topology { get; private set; }

    /// <summary>
    ///     Gets lock-free views of one simulation's chunks for this tick.
    /// </summary>
    /// <param name="simulation">A simulation from <see cref="Simulations" />.</param>
    /// <returns>The simulation's chunks in grid order, valid until the tick ends.</returns>
    /// <remarks>
    ///     This is how solvers reach <see cref="ChunkField{T}" /> storage. The views never take the simulation's state
    ///     lock, so call this once on the callback thread and hand the result to <c>Parallel.For</c> workers.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="simulation" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="simulation" /> is not part of this tick.</exception>
    /// <exception cref="InvalidOperationException">The tick has ended.</exception>
    /// <example>
    ///     <code>
    ///     foreach (var simulation in context.Simulations)
    ///     {
    ///         var chunks = context.Chunks(simulation);
    ///         Parallel.For(0, chunks.Count, index => chunks[index].Get(FireData.Exposure).Clear());
    ///     }
    ///     </code>
    /// </example>
    public AtmosSolverChunks Chunks(AtmosSimulation simulation)
    {
        ArgumentNullException.ThrowIfNull(simulation);
        _solverScope.ThrowIfClosed();
        int index = _solverScope.IndexOf(simulation);
        if (index < 0)
            throw new ArgumentException("The simulation is not registered in the world running this tick.", nameof(simulation));

        return new AtmosSolverChunks(_solverScope, index);
    }

    /// <summary>
    ///     Gets one simulation's <typeparamref name="T" /> component, and creates it on first use.
    /// </summary>
    /// <param name="simulation">A simulation from <see cref="Simulations" />.</param>
    /// <typeparam name="T">A <see cref="SimulationComponentAttribute" /> class.</typeparam>
    /// <returns>The one instance of <typeparamref name="T" /> the simulation holds.</returns>
    /// <remarks>
    ///     <para>
    ///         What a stage does to a component is derived work, like its writes to chunk fields. Numos does not record
    ///         it, because replay runs the stage again. A component the stage creates is in the next checkpoint.
    ///     </para>
    ///     <para>
    ///         Worker threads can call this. The lookup takes a short lock of the simulation's own, so call it once per
    ///         simulation outside a voxel loop.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="simulation" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="simulation" /> is not part of this tick.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The tick has ended, or another class holds the key of <typeparamref name="T" />.
    /// </exception>
    /// <example>
    ///     <code>
    ///     foreach (var simulation in context.Simulations)
    ///     {
    ///         PipeNetwork pipes = context.Get&lt;PipeNetwork&gt;(simulation);
    ///         pipes.Nodes.Add(new PipeNode(pipes.NextId++));
    ///     }
    ///     </code>
    /// </example>
    public T Get<T>(AtmosSimulation simulation) where T : class, ISimulationComponentDefinition<T>
    {
        ThrowIfNotInTick(simulation);
        return simulation.GetOrCreateComponent<T>();
    }

    /// <summary>
    ///     Gets one simulation's <typeparamref name="T" /> component when it has one.
    /// </summary>
    /// <param name="simulation">A simulation from <see cref="Simulations" />.</param>
    /// <param name="component">The component, or <see langword="null" /> when the simulation has none.</param>
    /// <typeparam name="T">A <see cref="SimulationComponentAttribute" /> class.</typeparam>
    /// <returns><see langword="true" /> when the simulation holds the component.</returns>
    /// <remarks>
    ///     The call never creates a component. Worker threads can call it, as they can <see cref="Get{T}" />.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="simulation" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="simulation" /> is not part of this tick.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The tick has ended, or another class holds the key of <typeparamref name="T" />.
    /// </exception>
    public bool TryGet<T>(AtmosSimulation simulation, [NotNullWhen(true)] out T? component)
        where T : class, ISimulationComponentDefinition<T>
    {
        ThrowIfNotInTick(simulation);
        return simulation.TryGetComponentCore(out component);
    }

    private void ThrowIfNotInTick(AtmosSimulation simulation)
    {
        ArgumentNullException.ThrowIfNull(simulation);
        _solverScope.ThrowIfClosed();
        if (_solverScope.IndexOf(simulation) < 0)
            throw new ArgumentException("The simulation is not registered in the world running this tick.", nameof(simulation));
    }

    /// <summary>
    ///     Gets lock-free views of the pages that hold the world's standalone <see cref="GasMixture" /> instances, in
    ///     index order and valid until the tick ends.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Pages never appear in <see cref="Chunks" />, because cells of a page never neighbor each other and a page
    ///         index is not a position. A transport solver that walks chunks can ignore mixtures. A solver that keeps
    ///         per-mixture data reads it here. The view works when the world has no simulation.
    ///     </para>
    ///     <para>
    ///         Like <see cref="Chunks" />, the views never take a lock, so call this once on the callback thread and
    ///         hand the result to <c>Parallel.For</c> workers.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The tick has ended.</exception>
    /// <example>
    ///     <code>
    ///     foreach (var page in context.GasMixtures)
    ///     {
    ///         Span&lt;float&gt; exposure = page.Get(HeatData.Exposure).AsSpan();
    ///         for (ushort cell = 0; cell &lt; page.CellCount; cell++)
    ///         {
    ///             if (page.IsAllocated(cell))
    ///                 exposure[cell] += 1f;
    ///         }
    ///     }
    ///     </code>
    /// </example>
    public AtmosSolverGasMixtures GasMixtures
    {
        get
        {
            _solverScope.ThrowIfClosed();
            return new AtmosSolverGasMixtures(_solverScope);
        }
    }

    /// <summary>
    ///     Gets a lock-free view of the chunk that contains a world cell.
    /// </summary>
    /// <param name="cell">A cell in any simulation of this world, such as a portal or dock endpoint.</param>
    /// <param name="chunk">The chunk view when found; otherwise <see langword="default" />.</param>
    /// <returns>
    ///     <see langword="true" /> when the cell's simulation, chunk, and voxel index all exist in this tick.
    /// </returns>
    /// <remarks>
    ///     Index the chunk's fields with <see cref="AtmosCellRef.LocalVoxelIndex" /> to reach the cell itself. Like
    ///     <see cref="Chunks" />, this is safe to call from worker threads during the callback. A reference to a
    ///     standalone <see cref="GasMixture" /> has no chunk view, so this returns <see langword="false" /> for it.
    ///     Use <see cref="AtmosSolverGasMixtures.TryGetPage" /> on <see cref="GasMixtures" /> to reach a mixture.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The tick has ended.</exception>
    /// <example>
    ///     <code>
    ///     foreach (var neighbor in context.Topology.GetNeighbors(cell))
    ///     {
    ///         if (context.TryGetChunk(neighbor.Cell, out var other))
    ///             other.Get(FireData.Exposure)[neighbor.Cell.LocalVoxelIndex] += 0.1f;
    ///     }
    ///     </code>
    /// </example>
    public bool TryGetChunk(AtmosCellRef cell, out AtmosSolverChunk chunk)
    {
        _solverScope.ThrowIfClosed();
        int index = _solverScope.IndexOf(cell.Simulation);
        if (index >= 0 &&
            new AtmosSolverChunks(_solverScope, index).TryGet(cell.Chunk, out chunk) &&
            cell.LocalVoxelIndex < chunk.VoxelCount)
        {
            return true;
        }

        chunk = default;
        return false;
    }

    /// <summary>
    ///     Buffers an event for the host. Numos delivers it through <see cref="AtmosWorld.Events" /> after the tick.
    /// </summary>
    /// <typeparam name="T">The event type. Subscriptions match the exact type.</typeparam>
    /// <param name="value">The event. Numos copies it into the buffer.</param>
    /// <remarks>
    ///     <para>
    ///         Use this instead of calling a host service and checking <see cref="AtmosWorld.IsReplaying" />. Numos
    ///         delivers to each subscription only when its <see cref="AtmosEventDelivery" /> allows it, so a replay does
    ///         not repeat sounds or damage. An event that no subscription would receive costs one lookup and allocates
    ///         nothing.
    ///     </para>
    ///     <para>
    ///         Call it on the callback thread. Handlers see events in emit order, and a worker thread would make that
    ///         order differ from run to run. A parallel stage collects its events per chunk inside the loop. After the
    ///         loop it emits them in grid order.
    ///     </para>
    ///     <para>
    ///         Events are not simulation state. A stage must not rely on a handler to change the world, because a
    ///         <see cref="AtmosEventDelivery.LiveOnly" /> handler does not run during a replay.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     Called from a thread other than the callback thread, or after the tick has ended.
    /// </exception>
    /// <example>
    ///     <code>
    ///     var chunks = context.Chunks(simulation);
    ///     var spread = new List&lt;FireSpread&gt;[chunks.Count];
    ///     Parallel.For(0, chunks.Count, index => spread[index] = FindSpread(chunks[index]));
    ///     foreach (var list in spread)
    ///     {
    ///         foreach (var fire in list)
    ///             context.Emit(fire);
    ///     }
    ///     </code>
    /// </example>
    public void Emit<T>(in T value) where T : struct
    {
        _solverScope.ThrowIfClosed();
        if (Environment.CurrentManagedThreadId != _solverScope.ThreadId)
        {
            throw new InvalidOperationException(
                "Emit events on the solver callback thread. A parallel stage collects them per chunk and emits them " +
                "after the loop, in grid order.");
        }

        _solverScope.World.Events.Emit(in value);
    }

    /// <summary>
    ///     Wakes now each chunk whose wake the stage queued, simulations in tick order and chunks in grid order.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A commit that changes a sleeping chunk queues its wake, and so does
    ///         <see cref="AtmosSolverChunk.QueueWake" />. Numos runs the queue when the stage returns. Call this method
    ///         between two passes of a stage when the later pass must see those chunks awake, for example after an
    ///         <see cref="AtmosParallel.Run{TAction}" /> phase whose items commit.
    ///     </para>
    ///     <para>
    ///         The wakes run in grid order and each one changes only its own chunk, so the result does not change with
    ///         the worker count. A chunk that is awake already stays as it is.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     The tick has ended. Or the caller is not the solver callback thread, or the stage opened an
    ///     <see cref="AtmosParallel.Run{TAction}" /> phase on it.
    /// </exception>
    public void RunQueuedWakes()
    {
        _solverScope.ThrowIfClosed();
        if (!_solverScope.IsSerialTickThread)
            throw new InvalidOperationException(
                "Run the queued wakes on the solver callback thread, outside a parallel phase.");

        _solverScope.RunQueuedWakes();
    }

    /// <summary>
    ///     Opens a batch of gas and heat transfers between cells.
    /// </summary>
    /// <param name="overdraw">
    ///     What the batch does when the debits of a cell and gas add up to more than the cell holds. The two values
    ///     scale the debits. <see cref="AtmosOverdraw.Fail" /> also throws in checked mode.
    /// </param>
    /// <returns>The batch. Call <see cref="AtmosTransferBatch.Apply" /> on it before the stage returns.</returns>
    /// <remarks>
    ///     A stage has one open batch at a time. If a stage returns with an open batch, the pipeline throws after the
    ///     stage returns. A stage can apply a batch and then begin another. A batch allocates nothing after the
    ///     buffers of the world grow to the size of the stage.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="overdraw" /> is not a defined value.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The call comes from a thread that is not the callback thread or from an
    ///     <see cref="AtmosParallel.Run{TAction}" /> item, the tick has ended, or a batch is open.
    /// </exception>
    /// <example>
    ///     <code>
    ///     AtmosTransferBatch transfers = context.BeginTransfers(AtmosOverdraw.Share);
    ///     AtmosTransferLane lane = transfers.Lane(chunk);
    ///     lane.Move(voxel, neighbor, oxygenId, request);
    ///     AtmosCommitDiagnostics result = transfers.Apply();
    ///     </code>
    /// </example>
    public AtmosTransferBatch BeginTransfers(AtmosOverdraw overdraw = AtmosOverdraw.Fail)
    {
        _solverScope.ThrowIfClosed();
        if (!_solverScope.IsSerialTickThread)
            throw new InvalidOperationException(
                "Begin a transfer batch on the solver callback thread, outside a parallel phase.");

        if (overdraw is not (AtmosOverdraw.Fail or AtmosOverdraw.Share))
            throw new ArgumentOutOfRangeException(nameof(overdraw));

        AtmosWorldSolverPipeline solvers = _solverScope.World.Solvers;
        solvers.Transfers ??= new TransferEngine();
        return solvers.Transfers.Begin(_solverScope, overdraw);
    }

    /// <summary>
    ///     Resolves a world cell to a transfer cell.
    /// </summary>
    /// <param name="cell">
    ///     A grid voxel of any simulation of this tick, or a standalone <see cref="GasMixture" />.
    /// </param>
    /// <param name="result">The transfer cell, or <see langword="default" /> when the method does not find it.</param>
    /// <returns>
    ///     <see langword="true" /> for an air voxel of an existing chunk, or a live mixture. A simulation, chunk, or
    ///     page that does not exist, a solid or void voxel, and a disposed mixture give <see langword="false" />.
    /// </returns>
    /// <remarks>
    ///     The lookup finds the chunk or page at each call, so resolve each cell one time in each run, before the hot
    ///     loop. Worker threads can call it.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The tick has ended.</exception>
    public bool TryGetTransferCell(AtmosCellRef cell, out AtmosTransferCell result)
    {
        _solverScope.ThrowIfClosed();
        if (cell.IsGasMixture)
        {
            AtmosGasMixturePool pool = _solverScope.World.GasMixtures;
            if (cell.TryGetGasMixtureSlot(out int slot, out uint generation) && pool.IsLiveUnlocked(slot, generation))
            {
                int page = slot / AtmosGasMixturePool.PageSize;
                result = new AtmosTransferCell(
                    _solverScope, pool.GetPage(page), pool.GetPageVolumes(page), page,
                    (ushort)(slot % AtmosGasMixturePool.PageSize));
                return true;
            }
        }
        else
        {
            int index = _solverScope.IndexOf(cell.Simulation);
            if (index >= 0 &&
                _solverScope.Contexts[index].TryGetChunk(cell.Chunk.Position, out AtmosChunk chunk) &&
                cell.LocalVoxelIndex < chunk.VoxelCount &&
                TransferEngine.IsAir(chunk.VoxelRoomMap[cell.LocalVoxelIndex]))
            {
                result = new AtmosTransferCell(_solverScope, chunk, null, index, cell.LocalVoxelIndex);
                return true;
            }
        }

        result = default;
        return false;
    }

    /// <summary>
    ///     Creates a random generator for this tick, this stage, and one stream.
    /// </summary>
    /// <param name="stream">
    ///     A number that tells this draw apart from the stage's other draws in the same tick, such as a voxel index or
    ///     a decision number.
    /// </param>
    /// <returns>
    ///     A generator that starts from <see cref="AtmosConfigSnapshot.RandomSeed" />, <see cref="TickCount" />, the
    ///     stage's name, and <paramref name="stream" />.
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         The same inputs always give the same sequence, so a replay draws what the original run drew. Numos stores
    ///         nothing, and the generator needs no checkpoint entry. Two calls with the same stream in one tick and
    ///         stage give the same numbers. Use a different stream for each voxel or decision that must be independent.
    ///     </para>
    ///     <para>
    ///         The call never locks, so worker threads can make it. A parallel stage can then draw per voxel without
    ///         making the result depend on thread timing.
    ///     </para>
    ///     <para>
    ///         Use this instead of <see cref="System.Random" />. A <see cref="System.Random" /> keeps state outside the
    ///         checkpoint, so a replay draws different numbers (<c>NUMOSSOLVER003</c>).
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The tick has ended.</exception>
    /// <example>
    ///     <code>
    ///     AtmosRandom random = context.Random(stream: (ulong)cell.LocalVoxelIndex);
    ///     if (random.NextSingle() &lt; chance)
    ///         Ignite(cell);
    ///     </code>
    /// </example>
    public AtmosRandom Random(ulong stream)
    {
        _solverScope.ThrowIfClosed();
        return AtmosRandom.Create(_solverScope.Config.RandomSeed, _solverScope.Tick, _solverScope.StageNameHash, stream);
    }
}

/// <summary>
///     Detached metadata for one registered world solver.
/// </summary>
/// <param name="Name">The unique stage name.</param>
/// <param name="Kind">The source of the stage: the solver catalog or a host registration.</param>
/// <param name="IsEnabled">Whether the stage participates in subsequent ticks.</param>
/// <param name="NeighborSelectionKey">The compiled-neighborhood policy key, or <see langword="null" />.</param>
/// <param name="Interval">How many ticks pass between runs of the stage.</param>
public readonly record struct AtmosWorldSolverStep(
    string Name,
    AtmosWorldSolverKind Kind,
    bool IsEnabled,
    string? NeighborSelectionKey,
    int Interval);

/// <summary>
///     One stage of a requested solver layout.
/// </summary>
/// <param name="Name">The name of a registered stage or of an <see cref="AtmosSolverCatalog" /> entry.</param>
/// <param name="Enabled">Whether the stage participates in subsequent ticks.</param>
/// <param name="Interval">
///     How many ticks pass between runs of the stage. Zero keeps the current interval of a registered stage and gives
///     a new catalog stage its default.
/// </param>
public readonly record struct AtmosWorldSolverLayoutEntry(string Name, bool Enabled, int Interval = 0);
