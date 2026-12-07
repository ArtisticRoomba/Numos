using Numos.API;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Euler;

/// <summary>
///     The inputs of one <c>euler-flow</c> call on one simulation: the configuration table, the schedule, the
///     simulation's chunks, and its checkpointed counters.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="EulerFlowSolver" /> keeps one instance and binds it again on every call. The instance keeps one
///         <see cref="TransportChunk" /> per chunk incarnation across calls, so a chunk keeps the same instance while
///         it stays registered. Binding refreshes each instance's solver view and rebuilds the position lookup only when
///         the chunk set changed.
///     </para>
///     <para>
///         The first bind after <see cref="Forget" /> moves each instance to the new incarnation at the same dense id,
///         position, and dimensions through <see cref="TransportChunk.Rebind" />. A restore reaches
///         <see cref="Forget" /> through <see cref="EulerFlowSolver.ClearTransientState" />, which also drops every
///         cache that the solver keys by instance, so no cache outlives its incarnation. The reuse saves one
///         allocation per chunk on the first call after a restore.
///     </para>
///     <para>
///         Every member runs on the tick thread, except <see cref="Chunks" /> and <see cref="TryGetChunk" />, which
///         workers of the call only read.
///     </para>
/// </remarks>
internal sealed class EulerStageContext
{
    private readonly TransportChunkCache _cache = new(reuseOnMatch: false);
    private EulerFlowCounters _counters = new();

    /// <summary>
    ///     The configuration table of the call.
    /// </summary>
    internal TransportConfig TickConfig { get; private set; } = null!;

    /// <summary>
    ///     The simulation's chunks in grid order, bound to this call.
    /// </summary>
    internal TransportChunk[] Chunks => _cache.Chunks;

    /// <summary>
    ///     How many of the simulation's chunks were awake when the call was bound. When it is 0, <see cref="Chunks" />
    ///     and <see cref="TryGetChunk" /> still hold the last call that had an awake chunk, so do not read them.
    /// </summary>
    internal int AwakeCount { get; private set; }

    /// <summary>
    ///     How many ticks the stage spans. One means the stage runs every tick.
    /// </summary>
    internal int Interval { get; private set; }

    /// <summary>
    ///     Ticks per second of atmospheric time.
    /// </summary>
    internal int TickRate { get; private set; }

    /// <summary>
    ///     The gas time the call advances, in seconds.
    /// </summary>
    internal Second DeltaTime { get; private set; }

    /// <summary>
    ///     The sleep delay in ticks: <c>round(SleepDelay * TickRate)</c>, saturating at <see cref="int.MaxValue" />.
    /// </summary>
    internal int SleepDelayTicks { get; private set; }

    /// <summary>
    ///     Ticks the stage has covered since its last settle pass.
    /// </summary>
    internal int EulerSettleTicks
    {
        get => _counters.SettleTicks;
        set => _counters.SettleTicks = value;
    }

    /// <summary>
    ///     Position in the stage's six-order sweep cycle, in [0, 6).
    /// </summary>
    internal int EulerSweepPhase
    {
        get => _counters.SweepPhase;
        set => _counters.SweepPhase = value;
    }

    /// <summary>
    ///     Binds the context to one call on one simulation. The chunks are bound only when at least one is awake.
    /// </summary>
    internal void Bind(
        AtmosWorldSolverContext context, AtmosSimulation simulation, TransportConfig config, EulerFlowCounters counters)
    {
        TickConfig = config;
        _counters = counters;
        Interval = context.Interval;
        TickRate = context.World.TickRate;
        DeltaTime = context.DeltaTime;
        SleepDelayTicks = TransportSchedule.SecondsToTicks(config.SleepDelay, TickRate);

        _cache.Bind(context.Chunks(simulation), out int awake, skipWhenAsleep: true);
        AwakeCount = awake;
    }

    /// <summary>
    ///     Lets the next bind that has an awake chunk move the chunk instances to new incarnations. A restore replaces
    ///     every chunk.
    /// </summary>
    /// <remarks>
    ///     Drop every cache keyed by <see cref="TransportChunk" /> instance before the next bind, or else a moved
    ///     instance carries a cache of the replaced chunk.
    /// </remarks>
    internal void Forget()
    {
        _cache.Forget();
    }

    /// <summary>
    ///     Looks up a chunk of the simulation by its grid position.
    /// </summary>
    internal bool TryGetChunk(Int3 position, out TransportChunk chunk)
    {
        return _cache.TryGetChunk(position, out chunk);
    }
}
