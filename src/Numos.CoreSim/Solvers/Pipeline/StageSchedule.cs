namespace Numos.CoreSim.Solvers.Pipeline;

/// <summary>
///     The conversions from stage run rates to ticks, and from ticks to time.
/// </summary>
/// <remarks>
///     A rate is runs per second of simulated time, so the stage interval (in ticks) follows from the tick rate. The
///     tick rate is a multiple of 20, so stage rates of 10 and 20 runs per second always come out exact. The
///     interval rounds down when the rate does not divide the tick rate (60 runs per second at 100 Hz is 1 tick).
///     Two stages with the same rate always get the same interval.
/// </remarks>
internal static class StageSchedule
{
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
}
