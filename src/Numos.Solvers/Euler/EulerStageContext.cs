using Numos.API;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Euler;

/// <summary>
///     The inputs of one <c>euler-flow</c> call on one simulation: the configuration table, the schedule, the
///     simulation's chunks, and its counters, which the checkpoint includes.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="EulerFlowSolver" /> keeps one instance and binds it again on each call. The instance keeps one
///         <see cref="TransportChunk" /> for each chunk incarnation across calls, so a chunk keeps the same instance
///         while it stays registered. A bind refreshes the solver view of each instance. It builds the position
///         lookup again only when the chunk set changed.
///     </para>
///     <para>
///         The first bind after <see cref="Forget" /> moves each instance to the new incarnation at the same dense id,
///         position, and dimensions through <see cref="TransportChunk.Rebind" />. A restore calls
///         <see cref="Forget" /> through <see cref="EulerFlowSolver.ClearTransientState" />. That method also
///         discards each cache that the solver keys by instance, so no cache stays after its incarnation. The reuse
///         prevents one allocation for each chunk on the first call after a restore.
///     </para>
///     <para>
///         All members run on the tick thread, but workers of the call can read <see cref="Chunks" /> and
///         <see cref="TryGetChunk" />.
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
    ///     The number of the simulation's chunks that were awake when <see cref="Bind" /> ran. When it is 0,
    ///     <see cref="Chunks" /> and <see cref="TryGetChunk" /> keep the chunks of the last call that had an awake
    ///     chunk, so you must not read them.
    /// </summary>
    internal int AwakeCount { get; private set; }

    /// <summary>
    ///     The number of ticks in one call of the stage. With a value of 1, the stage runs on each tick.
    /// </summary>
    internal int Interval { get; private set; }

    /// <summary>
    ///     Ticks per second of atmospheric time.
    /// </summary>
    internal int TickRate { get; private set; }

    /// <summary>
    ///     The gas time that the call moves forward, in seconds.
    /// </summary>
    internal Second DeltaTime { get; private set; }

    /// <summary>
    ///     The sleep delay in ticks: <c>round(SleepDelay * TickRate)</c>, with <see cref="int.MaxValue" /> as the
    ///     maximum.
    /// </summary>
    internal int SleepDelayTicks { get; private set; }

    /// <summary>
    ///     The number of ticks since the last settle pass of the stage.
    /// </summary>
    internal int EulerSettleTicks
    {
        get => _counters.SettleTicks;
        set => _counters.SettleTicks = value;
    }

    /// <summary>
    ///     The position in the six-order sweep cycle of the stage, in [0, 6).
    /// </summary>
    internal int EulerSweepPhase
    {
        get => _counters.SweepPhase;
        set => _counters.SweepPhase = value;
    }

    /// <summary>
    ///     Binds the context to one call on one simulation. It binds the chunks only when one or more chunks are awake.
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
    ///     each chunk.
    /// </summary>
    /// <remarks>
    ///     You must discard each cache that uses a <see cref="TransportChunk" /> instance as key before the next bind.
    ///     If you do not, a moved instance has a cache of the replaced chunk.
    /// </remarks>
    internal void Forget()
    {
        _cache.Forget();
    }

    /// <summary>
    ///     Finds a chunk of the simulation from its grid position.
    /// </summary>
    internal bool TryGetChunk(Int3 position, out TransportChunk chunk)
    {
        return _cache.TryGetChunk(position, out chunk);
    }
}
