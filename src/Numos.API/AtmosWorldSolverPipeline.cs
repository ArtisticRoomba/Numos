using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using JetBrains.Annotations;
using Numos.CoreSim;
using Numos.CoreSim.Solvers;
using Numos.CoreSim.Solvers.Pipeline;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;
using Numos.Maths;

namespace Numos.API;

/// <summary>
///     Owns the ordered solver stages executed for every fixed world tick.
/// </summary>
/// <remarks>
///     <para>
///         The world captures the list of enabled stages before each tick. When a stage that runs edits the pipeline,
///         the edit takes effect on the next tick.
///     </para>
///     <para>
///         Numos can recreate a catalog stage from its <see cref="AtmosSolverCatalog" /> entry. The Numos stages are
///         catalog stages too. The order and enabled state of these stages are recorded world state. During
///         recording, you can call <see cref="SetLayout" />, <see cref="SetEnabled" />,
///         <see cref="SetInterval" />, <see cref="Add{T}" />, <see cref="Add(string, string?, string?, int)" />, and
///         a method that removes a catalog stage. A checkpoint restore uses the layout of
///         the checkpoint. It adds the catalog stages that are in the checkpoint and removes the catalog stages that
///         are not in it.
///     </para>
///     <para>
///         The world owns the instance of a catalog stage and keeps one instance for each stage name for all of its
///         life. When you remove the stage, the world keeps the instance. A later <see cref="Add{T}" /> call puts the
///         same instance back, so a host can keep the reference that it returns across removals, restores, and
///         replays.
///     </para>
///     <para>
///         Delegates and instances passed to <c>Register</c> stay caller-owned. Numos cannot recreate them, because it
///         has no access to the host object. Thus, while the world records or replays, the pipeline rejects a
///         registration or removal of such a stage and a reset of the pipeline. A restore must have the same
///         host-registered stages.
///     </para>
/// </remarks>
public sealed class AtmosWorldSolverPipeline
{
    // The world that each owned instance was last registered in. An owned instance has [NumosSerialize] state or
    // solver commands. A stateful instance in two live worlds would mix the state of both into each world's
    // checkpoints. A command finds its world here, so it can only have one. The gate is a leaf lock: holders read
    // other worlds' published stage arrays and take no other lock.
    private static readonly Lock OwnerGate = new();
    private static readonly ConditionalWeakTable<IAtmosWorldSolver, WeakReference<AtmosWorld>> Owners = new();

    private readonly List<WorldSolverRegistration> _steps = [];
    private readonly AtmosWorld _world;
    private WorldSolverRegistration[] _enabledSteps = [];
    private WorldSolverRegistration[] _statefulSteps = [];
    private IAtmosWorldSolver[] _ownedInstances = [];
    private bool _checkedCommits = AppContext.TryGetSwitch("Numos.CheckedCommits", out bool on) && on;

    /// <summary>
    ///     The writers that opened in the running stage and have not closed. Writers open and close on any worker.
    /// </summary>
    /// <remarks>
    ///     This field, <see cref="StageCommits" />, and <see cref="RunningStageName" /> are here and not on the tick
    ///     scope. The world makes a new scope at each tick, and the fields make that allocation larger.
    /// </remarks>
    internal int OpenWriters;

    /// <summary>
    ///     The name of the running stage, for the messages of checked commits.
    /// </summary>
    internal string RunningStageName = "";

    /// <summary>
    ///     The totals of all writers that closed in the stage that runs. Writers close on any worker.
    /// </summary>
    internal CommitCounts StageCommits;

    /// <summary>
    ///     The world's transfer batch engine, made by the first <see cref="AtmosWorldSolverContext.BeginTransfers" />.
    /// </summary>
    internal TransferEngine? Transfers;

    // The world dependency epoch at which Numos injected each registration in _enabledSteps, or -1. When the pipeline
    // publishes the steps again, it clears the value. Then a solver that was disabled during an epoch change gets its
    // dependencies before it runs.
    private int _injectedEpoch = -1;

    // Each catalog instance that this world made, in the order that it made them, not more than one for each stage
    // name. An entry stays until the host disposes the world, also when no stage holds it. The world's gate guards
    // the list.
    private readonly List<CatalogInstance> _catalogInstances = [];

    // The layout the constructor or the last ResetToLayout installed. Add places a stage with no placement by this
    // layout's order. It is not part of a checkpoint, because Add records the layout it produces.
    private AtmosSolverLayout _layout;

    /// <remarks>
    ///     If the constructor cannot build a stage, it disposes each catalog instance that it made, because the caller
    ///     does not get a world to dispose.
    /// </remarks>
    internal AtmosWorldSolverPipeline(AtmosWorld world, AtmosSolverLayout layout)
    {
        _world = world;
        _layout = layout;
        try
        {
            _steps.AddRange(CreateLayoutStages(layout));
        }
        catch (Exception exception)
        {
            try
            {
                DisposeAll(CollectCatalogSolvers());
            }
            catch (Exception disposeException)
            {
                throw new AggregateException(exception, disposeException);
            }

            throw;
        }

        PublishSteps();
    }

    /// <summary>
    ///     Returns detached metadata in execution order.
    /// </summary>
    public IReadOnlyList<AtmosWorldSolverStep> Steps
    {
        get
        {
            lock (_world.Gate)
            {
                _world.ThrowIfDisposedForPipeline();
                return _steps.Select(static step => step.ToPublic()).ToArray();
            }
        }
    }

    /// <summary>
    ///     Gets the enabled stages in execution order.
    /// </summary>
    /// <remarks>
    ///     The array is replaced, never mutated, so a tick can keep running it while a stage edits the pipeline.
    /// </remarks>
    internal WorldSolverRegistration[] EnabledSteps => _enabledSteps;

    /// <summary>
    ///     Gets the class solvers with <c>[NumosSerialize]</c> members, enabled or not, in pipeline order.
    /// </summary>
    /// <remarks>
    ///     The array is empty when no stage holds a class solver with state, and then the world calculates no solver
    ///     state hash. A change replaces the array and does not change its items, as for <see cref="EnabledSteps" />.
    /// </remarks>
    internal WorldSolverRegistration[] StatefulSteps => _statefulSteps;

    /// <summary>
    ///     Finds a registration by name. The caller holds <see cref="AtmosWorld.Gate" />.
    /// </summary>
    internal WorldSolverRegistration? Find(string name)
    {
        int index = IndexOf(name);
        return index < 0 ? null : _steps[index];
    }

    /// <summary>
    ///     Gets the name of the first stage that holds <paramref name="solver" />, or <see langword="null" /> when none
    ///     does. The caller holds <see cref="AtmosWorld.Gate" />.
    /// </summary>
    internal string? FindStageName(IAtmosWorldSolver solver)
    {
        foreach (var step in _steps)
        {
            if (ReferenceEquals(step.Solver, solver))
                return step.Name;
        }

        return null;
    }

    /// <summary>
    ///     Gets the world that last registered an instance with solver commands, or <see langword="null" />.
    /// </summary>
    /// <remarks>
    ///     The world may have removed the stage since, so the caller checks <see cref="FindStageName" /> under that
    ///     world's gate.
    /// </remarks>
    internal static AtmosWorld? FindOwner(IAtmosWorldSolver solver)
    {
        return Owners.TryGetValue(solver, out WeakReference<AtmosWorld>? reference) &&
               reference.TryGetTarget(out AtmosWorld? owner)
            ? owner
            : null;
    }

    /// <summary>
    ///     Registers a host stage.
    /// </summary>
    /// <param name="name">A nonempty name unique within the pipeline.</param>
    /// <param name="solver">The caller-owned callback.</param>
    /// <param name="neighbors">
    ///     The Cartesian and explicit adjacency compiled into the stage's
    ///     <see cref="AtmosWorldSolverContext.Topology" />, or <see langword="null" /> for an empty view.
    /// </param>
    /// <param name="before">The registered stage the new stage runs immediately before.</param>
    /// <param name="after">The registered stage the new stage runs immediately after.</param>
    /// <param name="interval">
    ///     How many ticks pass between runs of the stage. One runs it every tick. See
    ///     <see cref="AtmosWorldSolverContext.DeltaTime" /> for the time each run covers.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         Give at most one of <paramref name="before" /> and <paramref name="after" />. If you give none,
    ///         the stage goes to the end of the pipeline, unless a layout lists <paramref name="name" />. Then it goes
    ///         where <see cref="AtmosSolverLayoutCatalog.GetInsertionIndex" /> puts it, with the world's layout tried
    ///         first.
    ///     </para>
    ///     <para>
    ///         Pass <paramref name="neighbors" /> whenever the solver reads <see cref="AtmosWorldSolverContext.Topology" />.
    ///         Without it the view is empty. <c>GetOwnedEdges()</c> yields nothing and <c>GetNeighbors</c> reports no
    ///         explicit neighbors. Neither throws, so nothing flags the missing selection. Set the selection's
    ///         <c>includeCartesian</c> to <see langword="false" /> for a stage that only cares about portals and docks.
    ///         The compiled view then stays limited to the sparse explicit edge list. Numos does not also re-derive
    ///         every ordinary chunk boundary.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="name" /> or <paramref name="solver" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    ///     A name is blank, <paramref name="name" /> is already registered, or both <paramref name="before" /> and
    ///     <paramref name="after" /> are given.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="interval" /> is less than one.</exception>
    /// <exception cref="KeyNotFoundException">The <paramref name="before" /> or <paramref name="after" /> stage is not registered.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The world is recording or replaying, because Numos cannot recreate a host-registered stage on replay. Or
    ///     the call comes from an <see cref="IAtmosWorldSolver.OnRestored" /> hook.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    /// <example>
    ///     <code>
    ///     world.Solvers.Register("my-mod/decay", context => Decay(context), after: "my-mod/heat");
    ///     world.Solvers.Register(
    ///         "my-mod/vents",
    ///         context => Vent(context),
    ///         neighbors: new AtmosNeighborSelection("my-mod/vents-v1", includeCartesian: false, static _ => true),
    ///         before: "my-mod/flow");
    ///     </code>
    /// </example>
    [PublicAPI]
    public void Register(
        string name,
        AtmosWorldSolver solver,
        AtmosNeighborSelection? neighbors = null,
        string? before = null,
        string? after = null,
        int interval = 1)
    {
        ArgumentNullException.ThrowIfNull(solver);
        RegisterCore(name, new DelegateWorldSolver(solver), neighbors, before, after, interval);
    }

    /// <summary>
    ///     Registers a host class solver.
    /// </summary>
    /// <param name="name">A nonempty name unique within the pipeline.</param>
    /// <param name="solver">The caller-owned solver instance.</param>
    /// <param name="neighbors">
    ///     The Cartesian and explicit adjacency compiled into the stage's
    ///     <see cref="AtmosWorldSolverContext.Topology" />, or <see langword="null" /> for an empty view.
    /// </param>
    /// <param name="before">The registered stage the new stage runs immediately before.</param>
    /// <param name="after">The registered stage the new stage runs immediately after.</param>
    /// <param name="interval">How many ticks pass between runs of the stage. One runs it every tick.</param>
    /// <remarks>
    ///     <para>
    ///         Identical to the <see cref="AtmosWorldSolver" /> overload in placement, topology, and checkpoint metadata.
    ///         The instance is caller-owned and also receives <see cref="IAtmosWorldSolver.OnRestored" />.
    ///     </para>
    ///     <para>
    ///         An instance with <c>[NumosSerialize]</c> members can be in one live world at a time, because each
    ///         world's checkpoints would capture and overwrite the same fields. So can an instance with
    ///         <see cref="SolverCommandAttribute" /> methods, because a command records into the world that holds it.
    ///         Either can also be under one name only. All other instances can be shared between worlds and names.
    ///     </para>
    ///     <para>
    ///         An instance that <see cref="Add{T}" /> returned belongs to the world. You cannot register it, also
    ///         after you remove its stage. Call <see cref="Add{T}" /> again to put it back.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="name" /> or <paramref name="solver" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    ///     A name is blank, <paramref name="name" /> is already registered, or both <paramref name="before" /> and
    ///     <paramref name="after" /> are given.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="interval" /> is less than one.</exception>
    /// <exception cref="KeyNotFoundException">The <paramref name="before" /> or <paramref name="after" /> stage is not registered.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The world is recording or replaying. Or <paramref name="solver" /> has <c>[NumosSerialize]</c> members or
    ///     solver commands and is registered in another world that is not disposed, or under another name in this
    ///     world. Or <paramref name="solver" /> is a catalog instance of this world. Or the call comes from an
    ///     <see cref="IAtmosWorldSolver.OnRestored" /> hook.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    [PublicAPI]
    public void Register(
        string name,
        IAtmosWorldSolver solver,
        AtmosNeighborSelection? neighbors = null,
        string? before = null,
        string? after = null,
        int interval = 1)
    {
        RegisterCore(name, solver, neighbors, before, after, interval);
    }

    /// <summary>
    ///     Adds the world's instance of a catalog solver as a stage, and makes the instance the first time.
    /// </summary>
    /// <typeparam name="T">A class marked <see cref="AtmosSolverAttribute" />.</typeparam>
    /// <param name="before">
    ///     The registered stage the new stage runs immediately before, or <see langword="null" /> for the declared
    ///     placement.
    /// </param>
    /// <param name="after">
    ///     The registered stage the new stage runs immediately after, or <see langword="null" /> for the declared
    ///     placement.
    /// </param>
    /// <param name="interval">The interval in ticks, or zero for the declared rate.</param>
    /// <returns>The world's instance. The world owns it.</returns>
    /// <remarks>
    ///     <para>
    ///         The stage takes its name and neighbor selection from <typeparamref name="T" />'s
    ///         <see cref="AtmosSolverDescriptor" />. Passing <paramref name="before" /> or <paramref name="after" />
    ///         replaces the declared placement. A declared <see cref="AtmosSolverDescriptor.RunsPerSecond" /> converts
    ///         to ticks at the world's <see cref="AtmosWorld.TickRate" />. A declaration with no rate runs at each
    ///         tick.
    ///     </para>
    ///     <para>
    ///         A stage with no placement takes its place from the first layout that lists it, as
    ///         <see cref="AtmosSolverLayoutCatalog.GetInsertionIndex" /> describes. The order is the layout that the
    ///         world started with or that <see cref="ResetToLayout" /> last installed, then
    ///         <see cref="AtmosSolverLayoutCatalog.Default" />, then the other registered layouts. The stage goes
    ///         directly after the nearest stage before it in that layout that the pipeline holds. If there is no such
    ///         stage, it goes directly before the nearest one after it. When no layout lists the stage, or the
    ///         pipeline holds none of the layout's other stages, the stage goes last.
    ///     </para>
    ///     <para>
    ///         The call also adds the descriptor to <see cref="AtmosSolverCatalog" />, so replay and
    ///         <see cref="SetLayout" /> can find it by name.
    ///     </para>
    ///     <para>
    ///         A world has one instance for each catalog stage name for all of its life. The first call makes the
    ///         instance. After a removal, a call returns the same instance and resets it.
    ///     </para>
    ///     <para>
    ///         A reset writes back the <c>[NumosSerialize]</c> state that the instance held immediately after its
    ///         constructor ran. <c>[NumosIgnore]</c> members keep their values. At each call, and also the first one,
    ///         Numos then resets the <c>[NumosScratch]</c> members and calls
    ///         <see cref="IAtmosWorldSolver.OnRestored" />, as a checkpoint restore does. The next tick injects
    ///         <see cref="SolverDependencyAttribute" /> members again. If the hook throws, the exception goes to the
    ///         caller, and the stage stays in the pipeline.
    ///     </para>
    ///     <para>
    ///         Numos reads the constructor state with the world's current gas registry, on the first call and on each
    ///         reset. A constructor that sets a <see cref="GasProperties" /> member must name a gas that the registry
    ///         contains. If it does not, the call throws <see cref="InvalidDataException" />. The member then holds
    ///         the registry's <see cref="GasProperties" /> value.
    ///     </para>
    ///     <para>
    ///         You can call this method during recording. Numos records one solver layout operation, and replay adds
    ///         the stage at the same position. On replay, the stage also starts from the constructor state. While a
    ///         replay applies history, the call throws <see cref="InvalidOperationException" />.
    ///     </para>
    ///     <para>
    ///         If the instance is <see cref="IDisposable" />, the world disposes it when you dispose the world.
    ///         When you remove the stage, the world does not dispose the instance.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    ///     The stage name is already registered, or both <paramref name="before" /> and <paramref name="after" /> are
    ///     given, or one of them is blank.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="interval" /> is negative.</exception>
    /// <exception cref="KeyNotFoundException">The placement anchor is not registered.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The world is replaying history, or the catalog holds a different class under the same name, or the call
    ///     comes from an <see cref="IAtmosWorldSolver.OnRestored" /> hook.
    /// </exception>
    /// <exception cref="InvalidDataException">
    ///     The constructor state names a gas that the world's gas registry does not contain. The message names the
    ///     stage and the gas. The pipeline does not change, and a first call keeps no instance.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    /// <example>
    ///     <code>
    ///     FireSolver fire = world.Solvers.Add&lt;FireSolver&gt;();
    ///     world.Solvers.Add&lt;VentSolver&gt;(before: "my-mod/fire", interval: 96);
    ///     </code>
    /// </example>
    [PublicAPI]
    public T Add<T>(string? before = null, string? after = null, int interval = 0)
        where T : class, IAtmosWorldSolver, IAtmosSolverDefinition<T>
    {
        AtmosSolverDescriptor descriptor = T.Descriptor;
        AtmosSolverCatalog.Register(descriptor);
        return (T)AddCore(descriptor, before, after, interval);
    }

    /// <summary>
    ///     Adds the world's instance of the catalog solver named <paramref name="name" /> as a stage, and makes the
    ///     instance the first time.
    /// </summary>
    /// <param name="name">The stage name of an <see cref="AtmosSolverCatalog" /> entry.</param>
    /// <param name="before">
    ///     The registered stage the new stage runs immediately before, or <see langword="null" /> for the declared
    ///     placement.
    /// </param>
    /// <param name="after">
    ///     The registered stage the new stage runs immediately after, or <see langword="null" /> for the declared
    ///     placement.
    /// </param>
    /// <param name="interval">The interval in ticks, or zero for the declared rate.</param>
    /// <returns>The world's instance. The world owns it.</returns>
    /// <remarks>
    ///     Behaves like <see cref="Add{T}" /> with the descriptor the catalog holds under <paramref name="name" />.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="name" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="name" /> is blank or already registered. Or both <paramref name="before" /> and
    ///     <paramref name="after" /> are given, or one of them is blank.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="interval" /> is negative.</exception>
    /// <exception cref="KeyNotFoundException">
    ///     The catalog has no solver named <paramref name="name" />, or the placement anchor is not registered.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The world is replaying history, or the call comes from an <see cref="IAtmosWorldSolver.OnRestored" /> hook.
    /// </exception>
    /// <exception cref="InvalidDataException">
    ///     The constructor state names a gas that the world's gas registry does not contain.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    [PublicAPI]
    public IAtmosWorldSolver Add(string name, string? before = null, string? after = null, int interval = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!AtmosSolverCatalog.TryGet(name, out AtmosSolverDescriptor? descriptor))
        {
            throw new KeyNotFoundException(
                $"The solver catalog has no solver named '{name}'. Mark a solver class with [AtmosSolver(\"{name}\")] " +
                "so its assembly registers it when it loads, or call AtmosSolverCatalog.Register.");
        }

        return AddCore(descriptor, before, after, interval);
    }

    /// <summary>
    ///     Gets the registered solver instance of exactly type <typeparamref name="T" />.
    /// </summary>
    /// <typeparam name="T">The solver class. A derived class does not match.</typeparam>
    /// <returns>The instance.</returns>
    /// <remarks>
    ///     This method counts only the instances that stages hold, not the kept instance of a removed catalog stage.
    ///     An instance that is registered with two names counts as one instance.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">No stage holds an instance of <typeparamref name="T" />.</exception>
    /// <exception cref="InvalidOperationException">Two or more instances of <typeparamref name="T" /> are registered.</exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    [PublicAPI]
    public T Get<T>() where T : class, IAtmosWorldSolver
    {
        if (TryGet(out T? solver))
            return solver;

        throw new KeyNotFoundException($"No world solver of type {typeof(T).FullName} is registered.");
    }

    /// <summary>
    ///     Finds the registered solver instance of exactly type <typeparamref name="T" />.
    /// </summary>
    /// <typeparam name="T">The solver class. A derived class does not match.</typeparam>
    /// <param name="solver">The instance, or <see langword="null" /> when none is registered.</param>
    /// <returns><see langword="true" /> when a stage holds an instance of <typeparamref name="T" />.</returns>
    /// <remarks>
    ///     This method counts only the instances that stages hold, not the kept instance of a removed catalog stage.
    ///     An instance that is registered with two names counts as one instance.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Two or more instances of <typeparamref name="T" /> are registered.</exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    [PublicAPI]
    public bool TryGet<T>([NotNullWhen(true)] out T? solver) where T : class, IAtmosWorldSolver
    {
        lock (_world.Gate)
        {
            _world.ThrowIfDisposedForPipeline();
            List<int> indices = IndicesOfType(typeof(T));
            solver = indices.Count == 0 ? null : (T)_steps[indices[0]].Solver;
            return solver is not null;
        }
    }

    /// <summary>
    ///     Finds the class solver a stage holds, with descriptors of its <c>[NumosSerialize]</c> members.
    /// </summary>
    /// <param name="name">The stage name.</param>
    /// <param name="solver">The solver instance, or <see langword="null" /> when the method returns false.</param>
    /// <param name="members">
    ///     One descriptor per marked member, in declaration order. The list is empty for a solver that marks nothing,
    ///     and when the method returns false.
    /// </param>
    /// <returns>
    ///     <see langword="true" /> when the stage exists and holds a class solver. A delegate stage returns
    ///     <see langword="false" />.
    /// </returns>
    /// <remarks>
    ///     Read and write the members from host code between ticks. Numos records a write at the next recording
    ///     boundary, as it does for any other host edit to the solver.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="name" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="name" /> is empty or whitespace.</exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    /// <example>
    ///     <code>
    ///     if (world.Solvers.TryGetState("my-mod/fire", out object? fire, out var members))
    ///     {
    ///         foreach (AtmosStateMember member in members)
    ///             Console.WriteLine($"{member.Name} = {member.GetValue(fire)} {member.Unit}");
    ///     }
    ///     </code>
    /// </example>
    [PublicAPI]
    public bool TryGetState(
        string name, [NotNullWhen(true)] out object? solver, out IReadOnlyList<AtmosStateMember> members)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_world.Gate)
        {
            _world.ThrowIfDisposedForPipeline();
            if (Find(name)?.Solver is not { } instance || instance is DelegateWorldSolver)
            {
                solver = null;
                members = [];
                return false;
            }

            solver = instance;
            members = (instance as INumosStateDescribed)?.StateMembers ?? [];
            return true;
        }
    }

    /// <summary>
    ///     Removes the stage that holds the solver instance of exactly type <typeparamref name="T" />.
    /// </summary>
    /// <typeparam name="T">The solver class. A derived class does not match.</typeparam>
    /// <returns><see langword="true" /> when a stage was removed.</returns>
    /// <remarks>
    ///     <para>
    ///         The call removes each stage that holds the instance. You can remove a catalog stage from
    ///         <see cref="Add{T}" /> during recording, as with <see cref="Unregister" />. The world keeps its instance,
    ///         and the next <see cref="Add{T}" /> returns it. Until then, <see cref="Get{T}" /> and
    ///         <see cref="TryGet{T}" /> do not find it.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     Two or more instances of <typeparamref name="T" /> are registered. Or the world is replaying history. Or the
    ///     stage is a host-registered stage and the world is recording. Or the call comes from an
    ///     <see cref="IAtmosWorldSolver.OnRestored" /> hook.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    [PublicAPI]
    public bool Remove<T>() where T : class, IAtmosWorldSolver
    {
        lock (_world.Gate)
        {
            _world.ThrowIfDisposedForPipeline();
            List<int> indices = IndicesOfType(typeof(T));
            if (indices.Count == 0)
                return false;

            if (_steps[indices[0]].Descriptor is not null)
                return RemoveCatalogStage(indices[0]);

            _world.EnsureCanChangeWorldSolverDefinition();
            for (int index = indices.Count - 1; index >= 0; index--)
                _steps.RemoveAt(indices[index]);

            _world.InvalidateSolverDependencies();
            PublishSteps();
            return true;
        }
    }

    /// <summary>
    ///     Removes a stage by name.
    /// </summary>
    /// <param name="name">The registered stage name.</param>
    /// <returns>
    ///     <see langword="true" /> when a stage was removed. <see langword="false" /> when no stage has the name,
    ///     whether or not the world records or replays.
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         When you remove a Numos stage, that physics stops for all later ticks.
    ///         <see cref="ResetToDefaults()" /> or <see cref="SetLayout" /> puts it back.
    ///     </para>
    ///     <para>
    ///         You can remove a catalog stage during recording. Numos records one solver layout operation and keeps the
    ///         instance for a later <see cref="Add{T}" /> or layout. During recording, the removal of a host stage
    ///         throws <see cref="InvalidOperationException" />.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="name" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="name" /> is empty or whitespace.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The world is replaying history, or it is recording and the stage is a host stage. Or the call comes from an
    ///     <see cref="IAtmosWorldSolver.OnRestored" /> hook.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    [PublicAPI]
    public bool Unregister(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_world.Gate)
        {
            _world.ThrowIfDisposedForPipeline();
            int index = IndexOf(name);
            if (index < 0)
                return false;

            if (_steps[index].Descriptor is not null)
                return RemoveCatalogStage(index);

            _world.EnsureCanChangeWorldSolverDefinition();
            _steps.RemoveAt(index);
            _world.InvalidateSolverDependencies();
            PublishSteps();
            return true;
        }
    }

    /// <summary>
    ///     Enables or disables a registered stage.
    /// </summary>
    /// <param name="name">The registered stage name.</param>
    /// <param name="enabled">Whether the stage participates in subsequent ticks.</param>
    /// <returns><see langword="true" /> when the named stage exists.</returns>
    /// <remarks>
    ///     Unlike registration, this call works during recording. Numos records a real change as an external
    ///     operation, so replay does it again at the same position.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="name" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="name" /> is empty or whitespace.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The call comes from an <see cref="IAtmosWorldSolver.OnRestored" /> hook and changes the stage.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    [PublicAPI]
    public bool SetEnabled(string name, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_world.Gate)
        {
            _world.ThrowIfDisposedForPipeline();
            int index = IndexOf(name);
            if (index < 0)
                return false;

            if (_steps[index].IsEnabled == enabled)
                return true;

            _world.ThrowIfRunningRestoreHooks();
            _steps[index].IsEnabled = enabled;
            if (enabled)
                AlignSchedule(_steps[index]);

            PublishSteps();
            _world.RecordWorldSolverEnablement(name, enabled);
            return true;
        }
    }

    /// <summary>
    ///     Sets how many ticks pass between runs of a registered stage.
    /// </summary>
    /// <param name="name">The registered stage name.</param>
    /// <param name="interval">The new interval in ticks. One runs the stage every tick.</param>
    /// <returns><see langword="true" /> when the named stage exists.</returns>
    /// <remarks>
    ///     <para>
    ///         The stage runs on multiples of <paramref name="interval" />, the same ticks as a stage that always had
    ///         that interval. The next run is the first such tick after the current tick. The first run after the
    ///         change covers the time since the last run, so <see cref="AtmosWorldSolverContext.DeltaTime" /> stays
    ///         the real elapsed time.
    ///     </para>
    ///     <para>
    ///         Producer and consumer stages must share an interval, because a producer gives data to its consumer
    ///         in a tick. A consumer gives the name of its producer in
    ///         <see cref="AtmosSolverDescriptor.SharesIntervalWith" />. Numos does not make sure that the intervals
    ///         agree, because a host can replace the producer.
    ///     </para>
    ///     <para>
    ///         Unlike registration, this works during recording. A change records one solver layout operation that
    ///         carries every interval, and a call that changes nothing records nothing. Numos does not record a call
    ///         from inside a solver tick, because replay does it again.
    ///         A change throws while a replay applies history.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="name" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="name" /> is empty or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="interval" /> is less than one.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The call changes the interval while the world replays history, a solver command runs, or an
    ///     <see cref="IAtmosWorldSolver.OnRestored" /> hook runs.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    /// <example>
    ///     <code>
    ///     world.Solvers.SetInterval("my-mod/heat", 4);
    ///     world.Solvers.SetInterval("my-mod/heat-boundary", 4);
    ///     </code>
    /// </example>
    [PublicAPI]
    public bool SetInterval(string name, int interval)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, 1);
        lock (_world.Gate)
        {
            _world.ThrowIfDisposedForPipeline();
            int index = IndexOf(name);
            if (index < 0)
                return false;

            if (_steps[index].Interval == interval)
                return true;

            _world.EnsureCanChangeSolverLayout();
            ApplyInterval(_steps[index], interval);
            _world.RecordWorldSolverLayout(ResolveLayout());
            return true;
        }
    }

    /// <summary>
    ///     Gets the interval that a catalog stage gets at this world's tick rate when a layout entry or an
    ///     <see cref="Add(string, string, string, int)" /> call gives none.
    /// </summary>
    /// <param name="name">The stage name of an <see cref="AtmosSolverCatalog" /> entry.</param>
    /// <returns>
    ///     The interval in ticks. This is <see cref="AtmosSolverDescriptor.Interval" /> if it is more than zero, or the
    ///     interval for <see cref="AtmosSolverDescriptor.RunsPerSecond" /> if that is more than zero. If the two values
    ///     are zero, the interval is one.
    /// </returns>
    /// <remarks>
    ///     The method reads the value from the catalog entry, not from a registered stage, so
    ///     <see cref="SetInterval" /> does not change it. To put a stage back on its declared rate, give this value in
    ///     its <see cref="AtmosWorldSolverLayoutEntry" />. An entry with an interval of zero keeps the interval of a
    ///     stage that the world holds.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="name" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="name" /> is empty or whitespace.</exception>
    /// <exception cref="KeyNotFoundException">The catalog has no solver named <paramref name="name" />.</exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    /// <example>
    ///     <code>
    ///     world.Solvers.SetLayout(stationLayout.Stages
    ///         .Select(name => new AtmosWorldSolverLayoutEntry(name, true, world.Solvers.GetDefaultInterval(name)))
    ///         .ToArray());
    ///     </code>
    /// </example>
    [PublicAPI]
    public int GetDefaultInterval(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_world.Gate)
        {
            _world.ThrowIfDisposedForPipeline();
            if (!AtmosSolverCatalog.TryGet(name, out AtmosSolverDescriptor? descriptor))
                throw new KeyNotFoundException($"The solver catalog has no solver named '{name}'.");

            return DefaultInterval(descriptor);
        }
    }

    /// <summary>
    ///     Replaces the order and enabled flags of the stage list in one step.
    /// </summary>
    /// <param name="stages">
    ///     Every stage in the new execution order, with its enabled flag and interval. An interval of zero keeps the
    ///     current interval of a registered stage and gives a new catalog stage its default.
    /// </param>
    /// <returns><see langword="true" /> when the layout changed, <see langword="false" /> when it already matched.</returns>
    /// <remarks>
    ///     <para>
    ///         Numos resolves each name to a registered stage first, then to an <see cref="AtmosSolverCatalog" />
    ///         entry. Numos adds a catalog stage that is not registered. It removes a catalog stage that is not in the
    ///         list. Each stage that the host registered with <c>Register</c> must be in the list, because only
    ///         <see cref="Unregister" /> removes it. A stage that stays in the list keeps its registration, solver
    ///         instance, topology, and injected dependencies.
    ///     </para>
    ///     <para>
    ///         The instance of a removed catalog stage stays with the world. A later layout that includes the stage
    ///         puts that instance back, as <see cref="Add{T}" /> does. Each catalog stage that the layout inserts gets
    ///         <see cref="IAtmosWorldSolver.OnRestored" />, also a new one.
    ///     </para>
    ///     <para>
    ///         Unlike registration, this works during recording. A change records one operation, and a call that
    ///         changes nothing records nothing. Numos does not record a call from inside a solver tick, because replay
    ///         does it again. A change throws while a replay applies history.
    ///     </para>
    ///     <para>
    ///         The recorded operation lists the resolved interval of every stage, so replay never depends on a
    ///         default. A rejected layout changes nothing.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="stages" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    ///     A name is blank or is in the list two times, a name is not a registered stage and not a catalog entry, the
    ///     list does not contain a stage registered with <c>Register</c>, or an interval is negative.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The call changes the layout while the world replays history, a solver command runs, or an
    ///     <see cref="IAtmosWorldSolver.OnRestored" /> hook runs.
    /// </exception>
    /// <exception cref="InvalidDataException">
    ///     The constructor state of a catalog stage that the layout inserts names a gas that the world's gas registry
    ///     does not contain.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    /// <example>
    ///     <code>
    ///     world.Solvers.SetLayout(
    ///     [
    ///         new("my-mod/flow", true),
    ///         new("my-mod/heat", true),
    ///         new("my-mod/fire", false)
    ///     ]);
    ///     </code>
    /// </example>
    [PublicAPI]
    public bool SetLayout(IReadOnlyList<AtmosWorldSolverLayoutEntry> stages)
    {
        ArgumentNullException.ThrowIfNull(stages);
        AtmosWorldSolverLayoutEntry[] copy = stages.ToArray();
        lock (_world.Gate)
        {
            _world.ThrowIfDisposedForPipeline();
            if (IsCurrentLayout(copy))
                return false;

            _world.EnsureCanChangeSolverLayout();
            return ApplyAndRecordLayout(copy);
        }
    }

    /// <summary>
    ///     Installs a layout. This method does not record the layout or examine the recording state.
    /// </summary>
    /// <param name="stages">The new layout.</param>
    /// <param name="gases">
    ///     Resolves the gas references in the constructor state of each catalog stage that the layout inserts. A
    ///     checkpoint restore gives the checkpoint's registry, because it installs the checkpoint's configuration
    ///     after the layout.
    /// </param>
    /// <param name="notifyInserted">
    ///     <see langword="true" /> to reset the scratch members of each stage with a solver instance that the layout
    ///     inserts, and to call its <see cref="IAtmosWorldSolver.OnRestored" />. A checkpoint restore gives
    ///     <see langword="false" />, because its own notification pass goes to each stage after Numos installs the
    ///     restored state.
    /// </param>
    /// <remarks>
    ///     Replay and checkpoint restore call this. The caller holds <see cref="AtmosWorld.Gate" />. Validation and the
    ///     creation of catalog stages finish before any change, so a rejected layout leaves the pipeline as it was.
    /// </remarks>
    /// <returns><see langword="true" /> when the order or an enabled flag changed.</returns>
    internal bool SetLayoutCore(
        IReadOnlyList<AtmosWorldSolverLayoutEntry> stages, IGasRegistry gases, bool notifyInserted = true)
    {
        if (!ApplyLayout(stages, gases, out List<WorldSolverRegistration>? inserted))
            return false;

        if (notifyInserted)
            NotifyAll(inserted);

        return true;
    }

    /// <summary>
    ///     Installs a layout, records it, then calls the hooks of the catalog stages that it inserted.
    /// </summary>
    /// <remarks>
    ///     The caller holds <see cref="AtmosWorld.Gate" /> and makes sure that the layout can change before the call.
    ///     Numos records the change before the hooks run, so the change stays recorded when an
    ///     <see cref="IAtmosWorldSolver.OnRestored" /> throws.
    /// </remarks>
    private bool ApplyAndRecordLayout(IReadOnlyList<AtmosWorldSolverLayoutEntry> stages)
    {
        if (!ApplyLayout(stages, _world.CheckpointConfig.GasRegistry, out List<WorldSolverRegistration>? inserted))
            return false;

        _world.RecordWorldSolverLayout(ResolveLayout());
        NotifyAll(inserted);
        return true;
    }

    /// <summary>
    ///     Resets the scratch members of each registration, then calls its <see cref="IAtmosWorldSolver.OnRestored" />,
    ///     in list order.
    /// </summary>
    /// <remarks>
    ///     A hook that throws does not stop the pass, so each later solver still resets its transient state. One
    ///     failure is rethrown as it is. Two or more become one <see cref="AggregateException" /> in list order. While
    ///     the pass runs, <see cref="AtmosWorld.ThrowIfRunningRestoreHooks" /> throws, so no pipeline call can change
    ///     the layout.
    /// </remarks>
    private void NotifyAll(IReadOnlyList<WorldSolverRegistration>? registrations)
    {
        if (registrations is null)
            return;

        List<Exception>? errors = null;
        bool wasRunning = _world.IsRunningRestoreHooks;
        _world.IsRunningRestoreHooks = true;
        try
        {
            for (int index = 0; index < registrations.Count; index++)
            {
                try
                {
                    registrations[index].NotifyRestored();
                }
                catch (Exception exception)
                {
                    (errors ??= []).Add(exception);
                }
            }
        }
        finally
        {
            _world.IsRunningRestoreHooks = wasRunning;
        }

        if (errors is null)
            return;

        if (errors.Count == 1)
            ExceptionDispatchInfo.Throw(errors[0]);

        throw new AggregateException(errors);
    }

    /// <summary>
    ///     Installs a layout. <paramref name="inserted" /> receives the catalog stages that the layout inserted, in
    ///     layout order, and the caller calls their hooks.
    /// </summary>
    private bool ApplyLayout(
        IReadOnlyList<AtmosWorldSolverLayoutEntry> stages,
        IGasRegistry gases,
        out List<WorldSolverRegistration>? inserted)
    {
        inserted = null;
        if (IsCurrentLayout(stages))
            return false;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var next = new WorldSolverRegistration[stages.Count];
        var intervals = new int[stages.Count];
        var created = new bool[stages.Count];
        AtmosSolverDescriptor?[]? catalog = null;
        for (int index = 0; index < stages.Count; index++)
        {
            string name = stages[index].Name;
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException($"Layout entry {index} has a blank stage name.", nameof(stages));

            if (!seen.Add(name))
                throw new ArgumentException($"The layout lists stage '{name}' more than once.", nameof(stages));

            if (stages[index].Interval < 0)
                throw new ArgumentException($"Layout entry '{name}' has a negative interval.", nameof(stages));

            int existing = IndexOf(name);
            if (existing >= 0)
            {
                next[index] = _steps[existing];
                intervals[index] = stages[index].Interval == 0 ? next[index].Interval : stages[index].Interval;
            }
            else if (AtmosSolverCatalog.TryGet(name, out AtmosSolverDescriptor? descriptor))
            {
                // Created below, once the whole layout has passed validation.
                (catalog ??= new AtmosSolverDescriptor?[stages.Count])[index] = descriptor;
                intervals[index] = stages[index].Interval == 0 ? DefaultInterval(descriptor) : stages[index].Interval;
                created[index] = true;
            }
            else
            {
                throw new ArgumentException(
                    $"The layout names '{name}', which is neither a registered stage nor a solver catalog entry.",
                    nameof(stages));
            }
        }

        foreach (var step in _steps)
        {
            if (step.Kind == AtmosWorldSolverKind.Host && !seen.Contains(step.Name))
            {
                throw new ArgumentException(
                    $"The layout omits host stage '{step.Name}'. Call Unregister to remove a host stage.",
                    nameof(stages));
            }
        }

        bool changed = catalog is not null || next.Length != _steps.Count;
        for (int index = 0; index < next.Length && !changed; index++)
        {
            changed = !ReferenceEquals(next[index], _steps[index]) ||
                      next[index].IsEnabled != stages[index].Enabled ||
                      next[index].Interval != intervals[index];
        }

        if (!changed)
            return false;

        if (catalog is not null)
            CreateCatalogStages(catalog, intervals, next, gases);

        for (int index = 0; index < next.Length; index++)
        {
            if (created[index])
                (inserted ??= []).Add(next[index]);
        }

        for (int index = 0; index < next.Length; index++)
        {
            var step = next[index];
            bool enabling = !step.IsEnabled && stages[index].Enabled;
            step.IsEnabled = stages[index].Enabled;
            if (created[index])
                AlignSchedule(step);
            else if (step.Interval != intervals[index])
                ApplyInterval(step, intervals[index]);

            if (enabling && !created[index])
                AlignSchedule(step);
        }

        _steps.Clear();
        _steps.AddRange(next);
        _world.InvalidateSolverDependencies();
        PublishSteps();
        return true;
    }

    /// <summary>
    ///     Gets whether <paramref name="stages" /> lists the current stages in order, each with its enabled flag and
    ///     with its interval or zero. Then <see cref="ApplyLayout" /> changes nothing and throws nothing.
    /// </summary>
    private bool IsCurrentLayout(IReadOnlyList<AtmosWorldSolverLayoutEntry> stages)
    {
        if (stages.Count != _steps.Count)
            return false;

        for (int index = 0; index < stages.Count; index++)
        {
            AtmosWorldSolverLayoutEntry entry = stages[index];
            WorldSolverRegistration step = _steps[index];
            if (!string.Equals(entry.Name, step.Name, StringComparison.Ordinal) ||
                entry.Enabled != step.IsEnabled ||
                entry.Interval != 0 && entry.Interval != step.Interval)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Builds the registration and topology of each catalog entry in a layout. An entry gets the world's
    ///     kept instance, or a new instance the first time that the world needs one.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         This method runs host code (the constructor, the <c>[NumosSerialize]</c> accessors, and the neighbor
    ///         selector) before the layout changes anything. If the host code throws, the caller does not use
    ///         <paramref name="next" />. Each instance that a stage holds then has the state that it had before the
    ///         call.
    ///         An instance that the method made before the exception stays with the world, the same as an instance
    ///         that a layout removed.
    ///     </para>
    ///     <para>
    ///         The method makes the new instances first, so a constructor that throws stops the call before a kept
    ///         instance changes. It then gives each kept instance its constructor state back, before it builds the
    ///         instance's topology and state-hash baseline. The topology and the baseline thus use the same values as
    ///         for a new instance.
    ///     </para>
    ///     <para>
    ///         Before that reset, the method captures the state of each kept instance that a stage holds. If a later
    ///         step throws, it writes each captured state back with <paramref name="gases" />. It captures no other
    ///         kept instance, because the next reuse resets that instance. Also, the state of that instance can hold
    ///         the name of a gas that <paramref name="gases" /> does not contain.
    ///     </para>
    /// </remarks>
    private void CreateCatalogStages(
        AtmosSolverDescriptor?[] catalog, int[] intervals, WorldSolverRegistration[] next, IGasRegistry gases)
    {
        var solvers = new IAtmosWorldSolver?[catalog.Length];
        var kept = new CatalogInstance?[catalog.Length];
        for (int index = 0; index < catalog.Length; index++)
        {
            if (catalog[index] is not { } descriptor)
                continue;

            kept[index] = FindCatalogInstance(descriptor.Name);
            if (kept[index] is null)
                solvers[index] = CreateCatalogInstance(descriptor, gases);
        }

        var captured = new byte[]?[catalog.Length];
        try
        {
            IReadOnlyList<ExplicitLinkDefinition>? links = null;
            IReadOnlyDictionary<AtmosSimulationId, Int3>? chunkDimensions = null;
            for (int index = 0; index < catalog.Length; index++)
            {
                if (catalog[index] is not { } descriptor)
                    continue;

                if (kept[index] is { } instance)
                {
                    if (instance.Solver is INumosStateTarget state && IsStageInstance(instance.Solver))
                    {
                        var sink = new StateBinarySink();
                        captured[index] = StateEditBaseline.Capture(state, ref sink);
                    }

                    solvers[index] = instance.ResetToConstructorState(gases);
                }

                var registration = WorldSolverRegistration.CreateCatalog(descriptor, solvers[index]!, intervals[index]);

                links ??= _world.GetActiveLinksCore();
                chunkDimensions ??= _world.GetChunkDimensionsCore();
                registration.InstallTopology(registration.BuildTopology(_world, links, chunkDimensions));

                // This is the baseline of the solver-state boundary. A stage that the host adds during recording also
                // starts from its constructor state on replay, so that state is not a host edit.
                if (registration.State is not null)
                {
                    registration.StateHash = registration.ComputeStateHash();
                    StateEditBaseline.RefreshBulk(registration.State, ref registration.BulkHashes);
                }

                next[index] = registration;
            }
        }
        catch (Exception exception)
        {
            List<Exception>? failures = null;
            for (int index = 0; index < catalog.Length; index++)
            {
                if (captured[index] is not { } payload)
                    continue;

                try
                {
                    StateEditBaseline.Restore(
                        (INumosStateTarget)kept[index]!.Solver, payload, gases, "world solver", kept[index]!.Name);
                }
                catch (Exception restoreException)
                {
                    (failures ??= [exception]).Add(restoreException);
                }
            }

            if (failures is not null)
                throw new AggregateException(failures);

            throw;
        }
    }

    /// <summary>
    ///     Makes the world's instance of a catalog solver and keeps it with its constructor state.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         This method encodes the constructor state in the checkpoint encoding before other code can touch the
    ///         instance. It then reads the state back into the instance with <paramref name="gases" />, as a later
    ///         reset does. A constructor state that a reset could not read thus fails here too, and a new instance
    ///         and a kept one fail or succeed together.
    ///     </para>
    ///     <para>
    ///         If the encoding or the read throws, the method disposes the instance, because the world did not hold it.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidDataException">
    ///     The constructor state names a gas that <paramref name="gases" /> lacks.
    /// </exception>
    private IAtmosWorldSolver CreateCatalogInstance(AtmosSolverDescriptor descriptor, IGasRegistry gases)
    {
        IAtmosWorldSolver solver = descriptor.Create() ??
                                   throw new InvalidOperationException(
                                       $"The factory of solver '{descriptor.Name}' returned null.");

        byte[]? constructorState = null;
        if (solver is INumosStateTarget state)
        {
            try
            {
                var sink = new StateBinarySink();
                constructorState = StateEditBaseline.Capture(state, ref sink);
                CatalogInstance.RestoreConstructorState(state, constructorState, gases, descriptor.Name);
            }
            catch (Exception exception)
            {
                try
                {
                    DisposeAll([solver]);
                }
                catch (Exception disposeException)
                {
                    throw new AggregateException(exception, disposeException);
                }

                throw;
            }
        }

        _catalogInstances.Add(new CatalogInstance(descriptor.Name, solver, constructorState));
        PublishOwnedInstances();

        // The instance is new, so no other world holds it. The table prevents its registration in a different
        // world, and its commands find this world in the table.
        if (IsOwned(solver))
        {
            lock (OwnerGate)
            {
                Owners.AddOrUpdate(solver, new WeakReference<AtmosWorld>(_world));
            }
        }

        return solver;
    }

    /// <summary>
    ///     Gets <see langword="true" /> if a stage of the pipeline holds <paramref name="solver" />.
    /// </summary>
    private bool IsStageInstance(IAtmosWorldSolver solver)
    {
        foreach (var step in _steps)
        {
            if (ReferenceEquals(step.Solver, solver))
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Finds the instance that the world made for a catalog stage name, also when no stage holds it.
    /// </summary>
    /// <remarks>The caller holds <see cref="AtmosWorld.Gate" />.</remarks>
    private CatalogInstance? FindCatalogInstance(string name)
    {
        foreach (var instance in _catalogInstances)
        {
            if (string.Equals(instance.Name, name, StringComparison.Ordinal))
                return instance;
        }

        return null;
    }

    /// <summary>
    ///     Gets the interval of a catalog stage whose layout entry or <c>Add</c> call gives none.
    /// </summary>
    private int DefaultInterval(AtmosSolverDescriptor descriptor)
    {
        if (descriptor.Interval > 0)
            return descriptor.Interval;

        return descriptor.RunsPerSecond > 0 ? StageSchedule.IntervalFor(descriptor.RunsPerSecond, _world.TickRate) : 1;
    }

    /// <summary>
    ///     Adds a catalog stage through the layout path, records the layout, and returns the world's instance.
    /// </summary>
    private IAtmosWorldSolver AddCore(AtmosSolverDescriptor descriptor, string? before, string? after, int interval)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(interval);
        if (before != null && after != null)
            throw new ArgumentException("A world solver can be placed before or after another stage, not both.", nameof(after));

        if (before == null && after == null)
        {
            before = descriptor.Before;
            after = descriptor.After;
        }

        string? anchor = before ?? after;
        if (anchor != null)
            ArgumentException.ThrowIfNullOrWhiteSpace(anchor, before != null ? nameof(before) : nameof(after));

        string name = descriptor.Name;
        lock (_world.Gate)
        {
            _world.ThrowIfDisposedForPipeline();
            _world.EnsureCanChangeSolverLayout();
            if (IndexOf(name) >= 0)
                throw new ArgumentException($"A world solver named '{name}' is already registered.", nameof(descriptor));

            int insertionIndex;
            if (anchor != null)
            {
                int anchorIndex = IndexOf(anchor);
                if (anchorIndex < 0)
                    throw new KeyNotFoundException($"No world solver named '{anchor}' is registered.");

                insertionIndex = before != null ? anchorIndex : anchorIndex + 1;
            }
            else
            {
                insertionIndex = LayoutInsertionIndex(name);
            }

            var layout = new List<AtmosWorldSolverLayoutEntry>(ResolveLayout());
            layout.Insert(
                insertionIndex,
                new AtmosWorldSolverLayoutEntry(name, true, interval == 0 ? DefaultInterval(descriptor) : interval));
            ApplyAndRecordLayout(layout);
            return FindCatalogInstance(name)!.Solver;
        }
    }

    /// <summary>
    ///     Gets where a stage with no placement goes, by
    ///     <see cref="AtmosSolverLayoutCatalog.GetInsertionIndex" /> with <see cref="_layout" /> tried first.
    /// </summary>
    /// <remarks>The caller holds <see cref="AtmosWorld.Gate" />.</remarks>
    private int LayoutInsertionIndex(string name)
    {
        var stages = new string[_steps.Count];
        for (int index = 0; index < stages.Length; index++)
            stages[index] = _steps[index].Name;

        return AtmosSolverLayoutCatalog.GetInsertionIndex(stages, name, _layout);
    }

    /// <summary>
    ///     Removes a catalog stage through the layout path and records the layout. The world keeps the instance.
    /// </summary>
    /// <remarks>The caller holds <see cref="AtmosWorld.Gate" />.</remarks>
    private bool RemoveCatalogStage(int index)
    {
        _world.EnsureCanChangeSolverLayout();
        var layout = new List<AtmosWorldSolverLayoutEntry>(ResolveLayout());
        layout.RemoveAt(index);
        return ApplyAndRecordLayout(layout);
    }

    /// <summary>
    ///     Lists the indices of the stages whose solver is exactly <paramref name="type" />.
    /// </summary>
    /// <remarks>The caller holds <see cref="AtmosWorld.Gate" />.</remarks>
    /// <exception cref="InvalidOperationException">The stages hold two or more distinct instances.</exception>
    private List<int> IndicesOfType(Type type)
    {
        var indices = new List<int>();
        IAtmosWorldSolver? found = null;
        for (int index = 0; index < _steps.Count; index++)
        {
            IAtmosWorldSolver solver = _steps[index].Solver;
            if (solver.GetType() != type)
                continue;

            if (found is not null && !ReferenceEquals(found, solver))
            {
                throw new InvalidOperationException(
                    $"More than one instance of {type.FullName} is registered, in stages '{_steps[indices[0]].Name}' " +
                    $"and '{_steps[index].Name}'.");
            }

            found = solver;
            indices.Add(index);
        }

        return indices;
    }

    /// <summary>
    ///     Disposes each instance that is <see cref="IDisposable" />, then rethrows the first failure.
    /// </summary>
    /// <remarks>
    ///     One failure does not stop the rest. Two or more failures become one <see cref="AggregateException" />.
    /// </remarks>
    internal static void DisposeAll(List<IAtmosWorldSolver>? solvers)
    {
        if (solvers is null)
            return;

        List<Exception>? errors = null;
        foreach (var solver in solvers)
        {
            if (solver is not IDisposable disposable)
                continue;

            try
            {
                disposable.Dispose();
            }
            catch (Exception exception)
            {
                (errors ??= []).Add(exception);
            }
        }

        if (errors is null)
            return;

        if (errors.Count == 1)
            ExceptionDispatchInfo.Throw(errors[0]);

        throw new AggregateException(errors);
    }

    /// <summary>
    ///     Gives a list of each catalog instance that the world made, one time each, also when no stage holds it.
    /// </summary>
    /// <remarks>
    ///     The world disposes the instances in the list. The caller holds <see cref="AtmosWorld.Gate" />.
    /// </remarks>
    internal List<IAtmosWorldSolver>? CollectCatalogSolvers()
    {
        List<IAtmosWorldSolver>? owned = null;
        foreach (var instance in _catalogInstances)
        {
            owned ??= [];
            if (!owned.Contains(instance.Solver, ReferenceEqualityComparer.Instance))
                owned.Add(instance.Solver);
        }

        return owned;
    }

    /// <summary>
    ///     Lists every stage with its enabled flag and resolved interval, in execution order.
    /// </summary>
    /// <remarks>The caller holds <see cref="AtmosWorld.Gate" />.</remarks>
    internal AtmosWorldSolverLayoutEntry[] ResolveLayout()
    {
        var layout = new AtmosWorldSolverLayoutEntry[_steps.Count];
        for (int index = 0; index < layout.Length; index++)
            layout[index] = new AtmosWorldSolverLayoutEntry(_steps[index].Name, _steps[index].IsEnabled, _steps[index].Interval);

        return layout;
    }

    /// <summary>
    ///     Captures the identity, interval, and schedule state of every stage for a world checkpoint.
    /// </summary>
    internal AtmosWorldSolverCheckpoint[] CaptureCheckpoints()
    {
        lock (_world.Gate)
        {
            var result = new AtmosWorldSolverCheckpoint[_steps.Count];
            for (int index = 0; index < result.Length; index++)
            {
                var step = _steps[index];
                result[index] = new AtmosWorldSolverCheckpoint(
                    step.Name,
                    step.Kind,
                    step.Descriptor?.SolverType.FullName,
                    step.IsEnabled,
                    step.SelectionKey,
                    step.Interval,
                    step.NextDueTick,
                    step.LastRunTick);
            }

            return result;
        }
    }

    /// <summary>
    ///     Installs the schedule state of a checkpoint on the stages <see cref="SetLayoutCore" /> just arranged.
    /// </summary>
    /// <remarks>The caller holds <see cref="AtmosWorld.Gate" /> and has validated that every name is registered.</remarks>
    internal void RestoreSchedules(IReadOnlyList<AtmosWorldSolverCheckpoint> saved)
    {
        for (int index = 0; index < saved.Count; index++)
        {
            AtmosWorldSolverCheckpoint entry = saved[index];

            // The layout puts the stages in checkpoint order, so the stage at the same index is the usual match.
            WorldSolverRegistration step = index < _steps.Count && _steps[index].Name == entry.Name
                ? _steps[index]
                : Find(entry.Name)!;
            step.Interval = entry.Interval;
            step.NextDueTick = entry.NextDueTick;
            step.LastRunTick = entry.LastRunTick;
        }
    }

    /// <summary>
    ///     Starts a stage's schedule on the first tick that is a multiple of its interval.
    /// </summary>
    /// <remarks>
    ///     A new or re-enabled stage has no meaningful last run. Starting on the interval grid gives it the nominal
    ///     <c>interval / tickRate</c> dt on its first run and keeps the cadence <c>tick % interval == 0</c> of a stage
    ///     that never changed interval.
    /// </remarks>
    private void AlignSchedule(WorldSolverRegistration step)
    {
        long due = FirstGridTick(step.Interval);
        step.NextDueTick = due;
        step.LastRunTick = due - step.Interval;
    }

    /// <summary>
    ///     Moves a stage to a new interval and puts it on the new interval grid.
    /// </summary>
    /// <remarks>
    ///     <see cref="WorldSolverRegistration.LastRunTick" /> stays the real last run, so the first
    ///     <c>DeltaTime</c> after the change covers the real gap. A stage off the grid would run on different ticks
    ///     than its paired stage, and the pair hands boundary batches over only on the tick they were made.
    /// </remarks>
    private void ApplyInterval(WorldSolverRegistration step, int interval)
    {
        step.Interval = interval;
        step.NextDueTick = FirstGridTick(interval);
    }

    /// <summary>
    ///     Returns the first multiple of <paramref name="interval" /> that the next tick pass can still run.
    /// </summary>
    private long FirstGridTick(int interval)
    {
        // A change made from inside a tick misses the current tick, because the tick runs a fixed stage list.
        long first = (long)_world.TickCount + (_world.IsTickExecuting ? 2 : 1);
        return (first + interval - 1) / interval * interval;
    }

    /// <summary>
    ///     Installs <see cref="AtmosSolverLayoutCatalog.Default" />, the layout a new world starts with, and discards
    ///     every other stage.
    /// </summary>
    /// <remarks>
    ///     See <see cref="ResetToLayout" />.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     The world is recording or replaying, no default layout is registered, or a stage of the layout has no
    ///     <see cref="AtmosSolverCatalog" /> entry. Or the call comes from an
    ///     <see cref="IAtmosWorldSolver.OnRestored" /> hook.
    /// </exception>
    /// <exception cref="InvalidDataException">
    ///     The constructor state of a stage holds the name of a gas that is not in the gas registry of the world.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    [PublicAPI]
    public void ResetToDefaults()
    {
        ResetToLayout(AtmosSolverLayoutCatalog.RequireDefault());
    }

    /// <summary>
    ///     Installs the stages of a layout in its order, each enabled at its default interval, and discards every
    ///     other stage.
    /// </summary>
    /// <param name="layout">The layout to install.</param>
    /// <remarks>
    ///     <para>
    ///         A restore uses the stage list of the checkpoint, so you do not have to call this method to restore an
    ///         archive. To change the stages during recording, give the stages of the layout to
    ///         <see cref="SetLayout" />. This method discards host stages, so it throws during recording.
    ///     </para>
    ///     <para>
    ///         The world keeps the instances of the catalog stages that this method removes, as
    ///         <see cref="Remove{T}" /> does. Each stage of the layout starts from its constructor state, gets its
    ///         default interval, and gets <see cref="IAtmosWorldSolver.OnRestored" />.
    ///     </para>
    ///     <para>
    ///         If the method cannot make or reset a stage of the layout, it throws and changes no stage. Each stage
    ///         keeps its solver state. This is also true for a stage that the layout lists.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="layout" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The world is recording or replaying, or a stage of the layout has no <see cref="AtmosSolverCatalog" />
    ///     entry. Or the call comes from an <see cref="IAtmosWorldSolver.OnRestored" /> hook.
    /// </exception>
    /// <exception cref="InvalidDataException">
    ///     The constructor state of a stage holds the name of a gas that is not in the gas registry of the world.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    /// <example>
    ///     <code>
    ///     var stationLayout = new AtmosSolverLayout("my-mod/station", ["my-mod/flow", "my-mod/heat", "my-mod/fire"]);
    ///     simulation.World.Solvers.ResetToLayout(stationLayout);
    ///     </code>
    /// </example>
    [PublicAPI]
    public void ResetToLayout(AtmosSolverLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);

        lock (_world.Gate)
        {
            _world.ThrowIfDisposedForPipeline();
            _world.EnsureCanChangeWorldSolverDefinition();
            List<WorldSolverRegistration> stages = CreateLayoutStages(layout);
            _layout = layout;
            _steps.Clear();
            _steps.AddRange(stages);
            _world.InvalidateSolverDependencies();
            PublishSteps();
            NotifyAll(stages);
        }
    }

    /// <summary>
    ///     Injects dependencies into every enabled class solver now, without waiting for the next tick.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A tick injects dependencies only when it must, so a missing dependency usually comes as an
    ///         exception from <see cref="AtmosWorld.Tick" />. Call this method after you register the services and
    ///         solvers to get the same error before the first tick. Numos injects every enabled
    ///         <see cref="IAtmosSolverDependencies" /> solver in pipeline order, even if it was already up to date.
    ///         Numos injects disabled solvers when they are next enabled and ticked.
    ///     </para>
    ///     <para>
    ///         The first failure stops the pass and goes to the caller. Solvers before it keep their new references.
    ///         The next tick tries the failed solver and each solver after it again.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     A dependency is missing or ambiguous, or a solver calls this method during a tick.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    /// <example>
    ///     <code>
    ///     world.Services.Register&lt;IFireEvents&gt;(bus);
    ///     world.Solvers.Register("my-mod/fire", new FireSolver());
    ///     world.Solvers.ResolveDependencies(); // throws here rather than on the first tick
    ///     </code>
    /// </example>
    [PublicAPI]
    public void ResolveDependencies()
    {
        _world.ResolveSolverDependencies();
    }

    /// <summary>
    ///     Injects dependencies into the enabled class solvers, in pipeline order.
    /// </summary>
    /// <param name="force">Whether to inject solvers that are already up to date.</param>
    /// <remarks>
    ///     The caller holds <see cref="AtmosWorld.Gate" /> and has marked the world as ticking, so services cannot
    ///     change underneath the pass. Numos stamps a registration only after its injection returns. A failure leaves
    ///     it stale for the next attempt.
    /// </remarks>
    internal void InjectDependencies(bool force)
    {
        int epoch = _world.SolverDependencyEpoch;
        if (!force && _injectedEpoch == epoch)
            return;

        WorldSolverRegistration[] steps = _enabledSteps;
        (string Name, IAtmosWorldSolver Solver)[]? candidates = null;
        foreach (var step in steps)
        {
            if (step.Solver is not IAtmosSolverDependencies dependent)
                continue;

            if (!force && step.InjectedEpoch == epoch)
                continue;

            candidates ??= _steps
                .Where(static candidate => candidate.Solver is not DelegateWorldSolver)
                .Select(static candidate => (candidate.Name, candidate.Solver))
                .ToArray();

            dependent.InjectDependencies(new AtmosSolverDependencyResolver(_world, step.Name, step.Solver, candidates));
            step.InjectedEpoch = epoch;
        }

        // Pipeline edits are not blocked here, so an injection could have republished the steps. Leave the pass
        // unstamped in that case, so the next pass looks at the new set.
        if (ReferenceEquals(steps, _enabledSteps))
            _injectedEpoch = epoch;
    }

    /// <summary>
    ///     Reports whether any of the stages is due on the next tick.
    /// </summary>
    internal bool AnyDueOnNextTick(WorldSolverRegistration[] steps)
    {
        long tick = (long)_world.TickCount + 1;
        foreach (var step in steps)
        {
            if (tick >= step.NextDueTick)
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Runs the stages that are due on the tick now executing.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A stage is due when the one-based tick is at or after its next due tick. Execution advances the schedule
    ///         before the stage runs, so a stage that calls <see cref="SetInterval" /> on itself measures from this
    ///         run.
    ///     </para>
    ///     <para>
    ///         A stage advances the revision of each chunk it writes through a writer or a transfer batch.
    ///         A chunk the stage leaves alone keeps its revision.
    ///     </para>
    ///     <para>
    ///         After each stage, also one that throws, Numos runs the wakes and sleeps that the stage requested. For a
    ///         stage that requested none, this costs one flag read.
    ///     </para>
    /// </remarks>
    internal void Execute(WorldSolverRegistration[] steps, AtmosSolverTickScope scope)
    {
        long tick = (long)_world.TickCount + 1;
        int tickRate = _world.TickRate;
        foreach (var step in steps)
        {
            if (tick < step.NextDueTick)
                continue;

            long elapsedTicks = tick - step.LastRunTick;
            float deltaTime = StageSchedule.GapTime(elapsedTicks, tickRate);
            scope.BeginStage(step.Interval, elapsedTicks, deltaTime, step.NameHash, step.Name);
            step.NextDueTick = tick + step.Interval;
            step.LastRunTick = tick;
            int writersLeftOpen;
            bool transfersLeftOpen;
            try
            {
                step.Execute(scope);
            }
            finally
            {
                transfersLeftOpen = Transfers?.EndStage() ?? false;
                step.LastCommits = scope.EndStageWrites(out writersLeftOpen);
            }

            if (writersLeftOpen != 0)
            {
                throw new InvalidOperationException(
                    $"The solver stage '{step.Name}' returned with {writersLeftOpen} chunk writer(s) open. Call " +
                    "AtmosChunkWriter.Complete on every writer before the stage returns.");
            }

            if (transfersLeftOpen)
            {
                throw new InvalidOperationException(
                    $"The solver stage '{step.Name}' returned with a transfer batch open. Call " +
                    "AtmosTransferBatch.Apply before the stage returns.");
            }
        }
    }

    /// <summary>
    ///     Gets or sets <see langword="true" /> if a chunk writer throws when a commit needs a repair larger than
    ///     float rounding.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         When the value is false, a writer repairs and counts each bad value (see
    ///         <see cref="AtmosCommitRepairs" />). When it is true, the same repairs run, but a value that rounding
    ///         cannot explain throws <see cref="InvalidOperationException" /> from the commit. The message names the
    ///         stage, chunk, voxel, and gas. Float rounding here is a relative error of not more than 2⁻¹⁹
    ///         (approximately 16 float ulps). A value that is not finite always throws.
    ///     </para>
    ///     <para>
    ///         The default is the <c>Numos.CheckedCommits</c> <see cref="AppContext" /> switch when Numos makes the
    ///         world, and false without the switch. Test suites set the switch, so a solver bug fails the test that
    ///         finds it.
    ///     </para>
    ///     <para>
    ///         The switch is not state. Checkpoints, recordings, and the state hash do not include it, and a run that
    ///         does not throw gives the same bits with the switch on or off. Each writer reads it when it opens.
    ///     </para>
    /// </remarks>
    public bool CheckedCommits
    {
        get => Volatile.Read(ref _checkedCommits);
        set => Volatile.Write(ref _checkedCommits, value);
    }

    /// <summary>
    ///     Returns what the chunk writers of a stage committed in the stage's most recent run.
    /// </summary>
    /// <param name="stageName">The stage name, as in <see cref="Steps" />.</param>
    /// <returns>
    ///     The sum for all writers that the stage completed in its latest run, with the commits of its transfer
    ///     batches. <see cref="AtmosCommitDiagnostics.DebitsScaled" /> is always zero, so read the overdraw counts
    ///     from <see cref="AtmosTransferBatch.Apply" />. A stage that did not run, or that opened no writer, gives
    ///     <see langword="default" />.
    /// </returns>
    /// <remarks>
    ///     Read it outside a tick or from the tick thread. Numos adds the amounts in the order that the writers
    ///     complete. That order can be different between runs, so the last bits of the amounts are not deterministic.
    ///     They are diagnostics, not state.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="stageName" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">No stage of the pipeline has the name.</exception>
    /// <exception cref="ObjectDisposedException">The world is disposed.</exception>
    public AtmosCommitDiagnostics GetCommitDiagnostics(string stageName)
    {
        ArgumentNullException.ThrowIfNull(stageName);
        lock (_world.Gate)
        {
            _world.ThrowIfDisposedForPipeline();
            WorldSolverRegistration step = Find(stageName) ??
                throw new ArgumentException($"No solver stage is named '{stageName}'.", nameof(stageName));

            return AtmosCommitDiagnostics.From(step.LastCommits);
        }
    }

    /// <summary>
    ///     Compiles one topology per stage without changing any stage.
    /// </summary>
    /// <param name="links">The explicit links that are active in the topology being built.</param>
    /// <param name="chunkDimensions">The chunk dimensions of the simulations the links can name.</param>
    /// <returns>The topologies in stage order, for <see cref="InstallTopologies" />.</returns>
    /// <remarks>
    ///     A host selector can throw, and then no stage has changed. The caller holds <see cref="AtmosWorld.Gate" />.
    /// </remarks>
    internal AtmosWorldNeighborTopology[] CompileTopologies(
        IReadOnlyList<ExplicitLinkDefinition> links,
        IReadOnlyDictionary<AtmosSimulationId, Int3> chunkDimensions)
    {
        var compiled = new AtmosWorldNeighborTopology[_steps.Count];
        for (int index = 0; index < _steps.Count; index++)
            compiled[index] = _steps[index].BuildTopology(_world, links, chunkDimensions);

        return compiled;
    }

    /// <summary>
    ///     Gives every stage the topology that <see cref="CompileTopologies" /> built for it.
    /// </summary>
    /// <remarks>
    ///     The stage list must not have changed since the compile. The caller holds <see cref="AtmosWorld.Gate" />.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The stage count differs from the compiled count.</exception>
    internal void InstallTopologies(AtmosWorldNeighborTopology[] compiled)
    {
        if (compiled.Length != _steps.Count)
            throw new InvalidOperationException("The solver stages changed after the topology was compiled.");

        for (int index = 0; index < _steps.Count; index++)
            _steps[index].InstallTopology(compiled[index]);
    }

    /// <summary>
    ///     Captures the stage list and every stage's schedule, for <see cref="RestoreLayoutSnapshot" />.
    /// </summary>
    /// <remarks>The caller holds <see cref="AtmosWorld.Gate" />.</remarks>
    internal LayoutSnapshot CaptureLayoutSnapshot()
    {
        var steps = _steps.ToArray();
        var states = new StepSchedule[steps.Length];
        for (int index = 0; index < steps.Length; index++)
        {
            var step = steps[index];
            states[index] = new StepSchedule(step.IsEnabled, step.Interval, step.NextDueTick, step.LastRunTick);
        }

        return new LayoutSnapshot(steps, states);
    }

    /// <summary>
    ///     Puts back the stage list and schedules that <see cref="CaptureLayoutSnapshot" /> took.
    /// </summary>
    /// <remarks>
    ///     A layout change can enable or reschedule a stage that it keeps, and it removes the stages that are not in
    ///     the layout. This method puts the same registration objects back with the field values from the snapshot, so
    ///     a catalog stage holds the same instance as before. It removes a catalog stage that a layout added after the
    ///     snapshot, and the world keeps the instance of that stage.
    ///     The caller holds <see cref="AtmosWorld.Gate" />.
    /// </remarks>
    internal void RestoreLayoutSnapshot(LayoutSnapshot snapshot)
    {
        for (int index = 0; index < snapshot.Steps.Length; index++)
        {
            var step = snapshot.Steps[index];
            var state = snapshot.Schedules[index];
            step.IsEnabled = state.IsEnabled;
            step.Interval = state.Interval;
            step.NextDueTick = state.NextDueTick;
            step.LastRunTick = state.LastRunTick;
        }

        _steps.Clear();
        _steps.AddRange(snapshot.Steps);
        _world.InvalidateSolverDependencies();
        PublishSteps();
    }

    /// <summary>
    ///     The stage registrations in execution order and the mutable fields of each.
    /// </summary>
    internal sealed class LayoutSnapshot
    {
        internal LayoutSnapshot(WorldSolverRegistration[] steps, StepSchedule[] schedules)
        {
            Steps = steps;
            Schedules = schedules;
        }

        internal WorldSolverRegistration[] Steps { get; }

        internal StepSchedule[] Schedules { get; }
    }

    internal readonly record struct StepSchedule(bool IsEnabled, int Interval, long NextDueTick, long LastRunTick);

    /// <summary>
    ///     Calls <see cref="IAtmosWorldSolver.OnRestored" /> on every class solver, enabled or not, in pipeline order.
    /// </summary>
    /// <remarks>
    ///     A hook exception goes to the restore's caller after every hook has run.
    /// </remarks>
    internal void NotifyRestored()
    {
        // Each kernel restore advances the clock too. This call covers a restore that installs no chunk, because a
        // stage that keeps the sleep revision must see each restore.
        _world.LifecycleClock.Advance();
        WorldSolverRegistration[] steps;
        lock (_world.Gate)
        {
            steps = _steps.ToArray();
        }

        NotifyAll(steps);
    }

    private void RegisterCore(
        string name,
        IAtmosWorldSolver solver,
        AtmosNeighborSelection? selection,
        string? before,
        string? after,
        int interval)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(solver);
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, 1);
        if (before != null && after != null)
            throw new ArgumentException("A world solver can be placed before or after another stage, not both.", nameof(after));

        string? anchor = before ?? after;
        if (anchor != null)
            ArgumentException.ThrowIfNullOrWhiteSpace(anchor, before != null ? nameof(before) : nameof(after));

        lock (_world.Gate)
        {
            _world.ThrowIfDisposedForPipeline();
            _world.EnsureCanChangeWorldSolverDefinition();
            if (IndexOf(name) >= 0)
                throw new ArgumentException($"A world solver named '{name}' is already registered.", nameof(name));

            ThrowIfAlreadyInThisWorld(solver);
            int insertionIndex;
            if (anchor != null)
            {
                int anchorIndex = IndexOf(anchor);
                if (anchorIndex < 0)
                    throw new KeyNotFoundException($"No world solver named '{anchor}' is registered.");

                insertionIndex = before != null ? anchorIndex : anchorIndex + 1;
            }
            else
            {
                insertionIndex = LayoutInsertionIndex(name);
            }

            var registration = WorldSolverRegistration.CreateHost(name, solver, selection, interval);
            AlignSchedule(registration);
            registration.InstallTopology(
                registration.BuildTopology(_world, _world.GetActiveLinksCore(), _world.GetChunkDimensionsCore()));

            if (!IsOwned(solver))
            {
                Insert(insertionIndex, registration);
                return;
            }

            // Under the owner gate from the check through the publish, so two worlds cannot both take the instance.
            lock (OwnerGate)
            {
                ThrowIfOwnedElsewhere(solver);
                Insert(insertionIndex, registration);
                Owners.AddOrUpdate(solver, new WeakReference<AtmosWorld>(_world));
            }
        }
    }

    /// <summary>
    ///     Rejects a catalog instance of this world, if a stage holds it or not, and an owned instance that a stage of
    ///     this world holds.
    /// </summary>
    /// <remarks>
    ///     A later <see cref="Add{T}" /> resets a catalog instance to its constructor state, which then resets the
    ///     state of a host stage that shares it. Two stages that share an owned instance put its one state in each
    ///     checkpoint under two names. The caller holds <see cref="AtmosWorld.Gate" />.
    /// </remarks>
    private void ThrowIfAlreadyInThisWorld(IAtmosWorldSolver solver)
    {
        foreach (var instance in _catalogInstances)
        {
            if (ReferenceEquals(instance.Solver, solver))
            {
                throw new InvalidOperationException(
                    $"This instance is this world's catalog instance of '{instance.Name}'. Use " +
                    $"Add<{solver.GetType().Name}>() to put it back.");
            }
        }

        if (IsOwned(solver) && FindStageName(solver) is { } stage)
        {
            throw new InvalidOperationException(
                $"This {solver.GetType().FullName} instance has [NumosSerialize] state or solver commands and is " +
                $"already registered as '{stage}'. Register a separate instance for each stage.");
        }
    }

    private void Insert(int index, WorldSolverRegistration registration)
    {
        _steps.Insert(index, registration);
        _world.InvalidateSolverDependencies();
        PublishSteps();
    }

    /// <summary>
    ///     Gets <see langword="true" /> if an instance can be in only one live world, because it has state or solver
    ///     commands.
    /// </summary>
    private static bool IsOwned([NotNullWhen(true)] IAtmosWorldSolver? solver)
    {
        return solver is INumosStateTarget or IAtmosSolverCommands;
    }

    /// <summary>
    ///     Rejects an owned instance that a live world other than this one holds. The caller holds
    ///     <see cref="OwnerGate" />.
    /// </summary>
    private void ThrowIfOwnedElsewhere(IAtmosWorldSolver solver)
    {
        if (!Owners.TryGetValue(solver, out WeakReference<AtmosWorld>? reference) ||
            !reference.TryGetTarget(out AtmosWorld? owner) ||
            ReferenceEquals(owner, _world) ||
            owner.IsDisposed ||
            !owner.Solvers.HoldsOwnedInstance(solver))
        {
            return;
        }

        throw new InvalidOperationException(
            $"This {solver.GetType().FullName} instance has [NumosSerialize] state or solver commands and is already " +
            "registered in another world. Create one instance per world, or unregister it from the other world first.");
    }

    /// <summary>
    ///     Gets <see langword="true" /> if this world holds <paramref name="solver" />. The method does not hold the
    ///     world's gate.
    /// </summary>
    /// <remarks>
    ///     The instances that this world holds include the instance of a stage and a catalog instance that no stage
    ///     holds at this time.
    ///     The world keeps that instance for a later <see cref="Add{T}" />, so a different world cannot register it.
    /// </remarks>
    private bool HoldsOwnedInstance(IAtmosWorldSolver solver)
    {
        foreach (var owned in Volatile.Read(ref _ownedInstances))
        {
            if (ReferenceEquals(owned, solver))
                return true;
        }

        return false;
    }

    private int IndexOf(string name)
    {
        for (int index = 0; index < _steps.Count; index++)
        {
            if (string.Equals(_steps[index].Name, name, StringComparison.Ordinal))
                return index;
        }

        return -1;
    }

    /// <summary>
    ///     Builds the catalog stages of a layout, each on its schedule grid, and does not change the pipeline.
    /// </summary>
    /// <remarks>
    ///     A stage gets the world's kept instance, reset to its constructor state, or a new instance the first time.
    ///     If the method cannot build a stage, each instance that a stage of the pipeline holds keeps its state. The
    ///     caller holds <see cref="AtmosWorld.Gate" />, or is the constructor.
    /// </remarks>
    /// <exception cref="InvalidOperationException">No solver implements a stage of the layout.</exception>
    private List<WorldSolverRegistration> CreateLayoutStages(AtmosSolverLayout layout)
    {
        IReadOnlyList<string> names = layout.Stages;
        var catalog = new AtmosSolverDescriptor?[names.Count];
        var intervals = new int[names.Count];
        for (int index = 0; index < names.Count; index++)
        {
            if (!AtmosSolverCatalog.TryGet(names[index], out AtmosSolverDescriptor? descriptor))
                throw MissingLayoutStage(layout, names[index]);

            catalog[index] = descriptor;
            intervals[index] = DefaultInterval(descriptor);
        }

        var next = new WorldSolverRegistration[names.Count];
        CreateCatalogStages(catalog, intervals, next, _world.CheckpointConfig.GasRegistry);
        foreach (var step in next)
            AlignSchedule(step);

        return [..next];
    }

    /// <summary>
    ///     Makes sure that each stage of a layout has a solver, before a world exists to hold them.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     A stage of the layout has no <see cref="AtmosSolverCatalog" /> entry. The message names the stage and the
    ///     layout.
    /// </exception>
    internal static void ThrowIfLayoutUnresolved(AtmosSolverLayout layout)
    {
        foreach (string name in layout.Stages)
        {
            if (!AtmosSolverCatalog.TryGet(name, out _))
                throw MissingLayoutStage(layout, name);
        }
    }

    private static InvalidOperationException MissingLayoutStage(AtmosSolverLayout layout, string name)
    {
        return new InvalidOperationException(
            $"No solver implements stage '{name}' of solver layout '{layout.Name}'. Before you install the layout, " +
            "load the assembly that declares the stage, or call that assembly's generated " +
            "NumosModule.EnsureRegistered().");
    }

    private void PublishSteps()
    {
        _enabledSteps = _steps.Where(static step => step.IsEnabled).ToArray();

        _statefulSteps = _steps.Where(static step => step.State is not null).ToArray();
        PublishOwnedInstances();
        _injectedEpoch = -1;
    }

    /// <summary>
    ///     Publishes the owned instances of all stages and all catalog instances that the world keeps, for
    ///     <see cref="HoldsOwnedInstance" />.
    /// </summary>
    private void PublishOwnedInstances()
    {
        var owned = new List<IAtmosWorldSolver>();
        foreach (var step in _steps)
        {
            if (IsOwned(step.Solver))
                owned.Add(step.Solver);
        }

        foreach (var instance in _catalogInstances)
        {
            if (IsOwned(instance.Solver))
                owned.Add(instance.Solver);
        }

        // The registration in a different world reads this array without the gate.
        Volatile.Write(ref _ownedInstances, owned.ToArray());
    }

    /// <summary>
    ///     A catalog instance that the world made, with the <c>[NumosSerialize]</c> state that it held immediately
    ///     after its constructor ran.
    /// </summary>
    /// <param name="name">The catalog stage name that the world made the instance for.</param>
    /// <param name="solver">The instance.</param>
    /// <param name="constructorState">
    ///     The constructor state in the checkpoint encoding, or <see langword="null" /> when the class has no
    ///     <c>[NumosSerialize]</c> members.
    /// </param>
    private sealed class CatalogInstance(string name, IAtmosWorldSolver solver, byte[]? constructorState)
    {
        internal string Name { get; } = name;

        internal IAtmosWorldSolver Solver { get; } = solver;

        /// <summary>
        ///     Writes the constructor state back into the instance in place, as a checkpoint restore writes the
        ///     state of a solver, and returns the instance.
        /// </summary>
        /// <remarks>
        ///     Only <c>[NumosSerialize]</c> members change. If a setter throws, the members before it stay written. The
        ///     next reuse writes all of them again.
        /// </remarks>
        /// <exception cref="InvalidDataException">
        ///     The state names a gas that <paramref name="gases" /> lacks.
        /// </exception>
        internal IAtmosWorldSolver ResetToConstructorState(IGasRegistry gases)
        {
            if (constructorState is not null)
                RestoreConstructorState((INumosStateTarget)Solver, constructorState, gases, Name);

            return Solver;
        }

        /// <summary>
        ///     Reads a constructor state into <paramref name="state" />, and names the stage when it cannot read the
        ///     state.
        /// </summary>
        /// <exception cref="InvalidDataException">
        ///     The state names a gas that <paramref name="gases" /> lacks.
        /// </exception>
        internal static void RestoreConstructorState(
            INumosStateTarget state, byte[] constructorState, IGasRegistry gases, string name)
        {
            try
            {
                StateEditBaseline.Restore(state, constructorState, gases, "world solver", name);
            }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException(
                    $"The constructor state of world solver '{name}' cannot be read. {exception.Message} The world's " +
                    "gas registry must contain each gas that the constructor sets.",
                    exception);
            }
        }
    }
}

internal sealed class WorldSolverRegistration
{
    private AtmosWorldNeighborTopology _topology = AtmosWorldNeighborTopology.Empty;

    // The pipeline makes the context on the first run and binds it again before each run, so a stage allocates no
    // context for each tick. After the run, the context points at the closed scope, which is why NUMOSSOLVER004 does
    // not apply here.
#pragma warning disable NUMOSSOLVER004
    private AtmosWorldSolverContext? _context;
#pragma warning restore NUMOSSOLVER004

    private WorldSolverRegistration(
        string name,
        IAtmosWorldSolver solver,
        AtmosNeighborSelection? selection,
        int interval,
        AtmosSolverDescriptor? descriptor)
    {
        Interval = interval;
        Name = name;
        NameHash = AtmosRandom.HashStageName(name);
        Descriptor = descriptor;
        Solver = solver;
        Selection = selection;
        State = solver as INumosStateTarget;
    }

    internal string Name { get; }

    /// <summary>
    ///     Gets <see cref="AtmosRandom.HashStageName" /> of <see cref="Name" />, computed once so that
    ///     <see cref="AtmosWorldSolverContext.Random" /> does not hash the name on every call.
    /// </summary>
    internal ulong NameHash { get; }

    internal AtmosWorldSolverKind Kind => Descriptor is null ? AtmosWorldSolverKind.Host : AtmosWorldSolverKind.Catalog;
    internal AtmosNeighborSelection? Selection { get; }
    internal string? SelectionKey => Selection?.Key;
    internal bool IsEnabled { get; set; } = true;

    /// <summary>
    ///     Gets the catalog descriptor that the world made the stage from, or <see langword="null" /> for a host
    ///     registration.
    /// </summary>
    /// <remarks>
    ///     The world owns the instance of a stage with a descriptor, and replay can make the stage again by name.
    /// </remarks>
    internal AtmosSolverDescriptor? Descriptor { get; }

    /// <summary>
    ///     Gets or sets how many ticks pass between runs.
    /// </summary>
    internal int Interval { get; set; }

    /// <summary>
    ///     Gets or sets the first one-based tick on which the stage runs again.
    /// </summary>
    internal long NextDueTick { get; set; }

    /// <summary>
    ///     Gets or sets the one-based tick of the latest run, or the grid tick before the first run.
    /// </summary>
    internal long LastRunTick { get; set; }

    /// <summary>
    ///     Gets or sets the world dependency epoch this solver was last injected at, or -1.
    /// </summary>
    internal int InjectedEpoch { get; set; } = -1;

    /// <summary>
    ///     Gets or sets the totals of the chunk writers in the latest run, for
    ///     <see cref="AtmosWorldSolverPipeline.GetCommitDiagnostics" />.
    /// </summary>
    internal CommitCounts LastCommits { get; set; }

    /// <summary>
    ///     Gets the class solver instance, or the delegate adapter of a host delegate stage.
    /// </summary>
    internal IAtmosWorldSolver Solver { get; }

    /// <summary>
    ///     Gets the class solver's generated state, or <see langword="null" /> when it has no
    ///     <c>[NumosSerialize]</c> members.
    /// </summary>
    internal INumosStateTarget? State { get; }

    /// <summary>
    ///     Gets or sets the hash of <see cref="State" /> when Numos last saw it, at the end of a tick or at the last
    ///     boundary. A different hash at the next boundary means the host edited the solver in between.
    /// </summary>
    internal ulong StateHash { get; set; }

    /// <summary>
    ///     The Debug-only baseline of the members marked <c>[NumosSerialize(HostEditable = false)]</c>, or
    ///     <see langword="null" />.
    /// </summary>
    internal ulong[]? BulkHashes;

    /// <summary>
    ///     Hashes the host-editable members of <see cref="State" /> without buffering them. Only valid for a stateful
    ///     registration.
    /// </summary>
    internal ulong ComputeStateHash()
    {
        return StateEditBaseline.HashHostEditable(State!);
    }

    /// <summary>
    ///     Writes <see cref="State" /> into a fresh array. Only valid for a stateful registration.
    /// </summary>
    internal byte[] CaptureState(ref StateBinarySink sink)
    {
        return StateEditBaseline.Capture(State!, ref sink);
    }

    /// <summary>
    ///     Reads a payload from <see cref="CaptureState" /> back into the solver.
    /// </summary>
    internal void RestoreState(ReadOnlySpan<byte> payload, IGasRegistry gases)
    {
        StateEditBaseline.Restore(State!, payload, gases, "world solver", Name);
    }

    internal static WorldSolverRegistration CreateHost(
        string name, IAtmosWorldSolver solver, AtmosNeighborSelection? selection, int interval)
    {
        return new WorldSolverRegistration(name, solver, selection, interval, null);
    }

    internal static WorldSolverRegistration CreateCatalog(
        AtmosSolverDescriptor descriptor, IAtmosWorldSolver solver, int interval)
    {
        return new WorldSolverRegistration(descriptor.Name, solver, descriptor.Neighbors, interval, descriptor);
    }

    internal void Execute(AtmosSolverTickScope scope)
    {
        AtmosWorldSolverContext? context = _context;
        if (context is null)
            _context = context = new AtmosWorldSolverContext(scope, _topology);
        else
            context.Bind(scope, _topology);

        Solver.Solve(context);
    }

    internal void NotifyRestored()
    {
        // Delegates have nowhere to keep state of their own, so the default no-op is skipped without a virtual call.
        IAtmosWorldSolver solver = Solver;
        if (solver is DelegateWorldSolver)
            return;

        // Scratch resets first, so OnRestored sees each scratch member as a new instance holds it.
        if (solver is INumosScratchTarget scratch)
            scratch.ResetScratch();

        solver.OnRestored();
    }

    internal AtmosWorldNeighborTopology BuildTopology(
        AtmosWorld world,
        IReadOnlyList<ExplicitLinkDefinition> links,
        IReadOnlyDictionary<AtmosSimulationId, Int3> chunkDimensions)
    {
        return Selection == null
            ? AtmosWorldNeighborTopology.EmptyFor(world)
            : AtmosWorldNeighborTopology.Compile(world, Selection, links, chunkDimensions);
    }

    internal void InstallTopology(AtmosWorldNeighborTopology topology)
    {
        _topology = topology;
    }

    internal AtmosWorldSolverStep ToPublic()
    {
        return new AtmosWorldSolverStep(Name, Kind, IsEnabled, SelectionKey, Interval);
    }
}

/// <summary>
///     Adapts a delegate registration to <see cref="IAtmosWorldSolver" /> so the pipeline stores one solver shape.
/// </summary>
internal sealed class DelegateWorldSolver(AtmosWorldSolver solver) : IAtmosWorldSolver
{
    public void Solve(AtmosWorldSolverContext context)
    {
        solver(context);
    }
}