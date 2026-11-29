namespace Numos.CoreSim.Solvers.Pipeline;

/// <summary>
///     The built-in run rates and the conversions between rates, ticks, and time.
/// </summary>
/// <remarks>
///     <para>
///         A rate is runs per second of simulated time, so the stage interval (in ticks) follows from the tick rate. The
///         world pipeline and the standalone <see cref="AtmosKernel" /> tick both take each stage's rate from
///         <see cref="BuiltInStageTable" />. They therefore agree on which tick runs which stage.
///     </para>
///     <para>
///         The tick rate is a multiple of 20, so the gas and thermal intervals always come out exact. The
///         <c>euler-flow</c> interval rounds down when 60 does not divide the tick rate (at 100 Hz it is 1 tick).
///         That is fine because no other stage has to share its interval.
///     </para>
/// </remarks>
internal static class BuiltInStageSchedule
{
    /// <summary>
    ///     The runs per second of the gas transport and reaction stages.
    /// </summary>
    internal const int GasRunsPerSecond = 20;

    /// <summary>
    ///     The runs per second of the thermal stages.
    /// </summary>
    internal const int ThermalRunsPerSecond = 10;

    /// <summary>
    ///     The runs per second of the <c>euler-flow</c> stage.
    /// </summary>
    /// <remarks>
    ///     Each call pays for a gather and a write-back, and it rounds its CFL substep count up.
    ///     At 960 Hz a run on every tick costs up to twice as much as a run at this rate.
    /// </remarks>
    internal const int EulerRunsPerSecond = 60;

    /// <summary>
    ///     Gets the default run rate of a built-in stage.
    /// </summary>
    /// <param name="name">The stage name.</param>
    /// <param name="runsPerSecond">The runs per second of simulated time.</param>
    /// <returns><see langword="true" /> when <paramref name="name" /> is a built-in stage.</returns>
    internal static bool TryGetRunsPerSecond(string name, out int runsPerSecond)
    {
        if (BuiltInStageTable.TryGet(name, out BuiltInStage? stage))
        {
            runsPerSecond = stage.RunsPerSecond;
            return true;
        }

        runsPerSecond = 0;
        return false;
    }

    /// <summary>
    ///     Converts a run rate to a whole number of ticks: <c>max(1, tickRate / runsPerSecond)</c>, rounding down.
    /// </summary>
    /// <param name="runsPerSecond">The runs per second. Must be positive.</param>
    /// <param name="tickRate">Ticks per second.</param>
    /// <returns>The interval, at least one tick.</returns>
    internal static int IntervalFor(int runsPerSecond, int tickRate)
    {
        return Math.Max(1, tickRate / runsPerSecond);
    }

    /// <summary>
    ///     Gets the default interval of a stage.
    /// </summary>
    /// <param name="name">The stage name. A name that is not a built-in stage gets one tick.</param>
    /// <param name="tickRate">Ticks per second.</param>
    /// <returns>The interval in ticks.</returns>
    internal static int GetInterval(string name, int tickRate)
    {
        return TryGetRunsPerSecond(name, out int runsPerSecond) ? IntervalFor(runsPerSecond, tickRate) : 1;
    }

    /// <summary>
    ///     Gets the number of default thermal intervals in one run. The thermal conductance and the condensation
    ///     rate factor apply to one default thermal interval. The thermal stages use this number to scale them to the
    ///     run.
    /// </summary>
    /// <param name="elapsedTicks">The ticks since the stage last ran, or 0 when no stage has started.</param>
    /// <param name="tickRate">Ticks per second.</param>
    /// <returns>
    ///     1 when <paramref name="elapsedTicks" /> is 0 or the default thermal interval, so a stage at the default
    ///     thermal interval uses the configured values bit for bit. A context that a test or benchmark uses without
    ///     <see cref="AtmosSolverExecutionContext.BeginStage" /> also runs at the default cadence. For other values,
    ///     <c>elapsedTicks / defaultInterval</c>.
    /// </returns>
    internal static Scalar ThermalStepScale(long elapsedTicks, int tickRate)
    {
        int defaultInterval = IntervalFor(ThermalRunsPerSecond, tickRate);
        if (elapsedTicks == 0 || elapsedTicks == defaultInterval)
            return 1f;

        Scalar scale = (float)((double)elapsedTicks / defaultInterval);
        return scale;
    }

    /// <summary>
    ///     Gets the time a stage covers when it runs after a gap of whole ticks.
    /// </summary>
    /// <param name="ticks">The gap since the stage last ran, in ticks.</param>
    /// <param name="tickRate">Ticks per second.</param>
    /// <returns>The gap in seconds. The single division rounds the same way at every rate that divides evenly.</returns>
    internal static Second GapTime(long ticks, int tickRate)
    {
        Second gap = (float)ticks / tickRate;
        return gap;
    }

    /// <summary>
    ///     Converts a length of time to ticks: <c>round(seconds · tickRate)</c>, rounding half away from zero.
    /// </summary>
    /// <param name="seconds">The time. Positive infinity is allowed.</param>
    /// <param name="tickRate">Ticks per second.</param>
    /// <returns>The tick count, clamped to [0, <see cref="int.MaxValue" />].</returns>
    internal static int SecondsToTicks(Second seconds, int tickRate)
    {
        double ticks = Math.Round((double)seconds * tickRate, MidpointRounding.AwayFromZero);
        return ticks >= int.MaxValue ? int.MaxValue : ticks <= 0d ? 0 : (int)ticks;
    }
}
