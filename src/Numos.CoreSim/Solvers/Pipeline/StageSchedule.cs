namespace Numos.CoreSim.Solvers.Pipeline;

/// <summary>
///     The conversions from stage run rates to ticks, and from ticks to time.
/// </summary>
/// <remarks>
///     A rate is runs per second of simulated time, so the tick rate gives the stage interval (in ticks). The tick rate
///     is a multiple of 20, so stage rates of 10 and 20 runs per second always give a whole number of ticks. The
///     interval rounds down when the rate does not divide the tick rate (60 runs per second at 100 Hz is 1 tick). Two
///     stages with the same rate always get the same interval.
/// </remarks>
internal static class StageSchedule
{
    /// <summary>
    ///     Converts a run rate to a whole number of ticks: <c>max(1, tickRate / runsPerSecond)</c>, rounded down.
    /// </summary>
    /// <param name="runsPerSecond">The runs per second. It must be positive.</param>
    /// <param name="tickRate">Ticks per second.</param>
    /// <returns>The interval, one tick or more.</returns>
    internal static int IntervalFor(int runsPerSecond, int tickRate)
    {
        return Math.Max(1, tickRate / runsPerSecond);
    }

    /// <summary>
    ///     Gets the time that a stage covers when it runs after an interval of whole ticks.
    /// </summary>
    /// <param name="ticks">The interval since the stage last ran, in ticks.</param>
    /// <param name="tickRate">Ticks per second.</param>
    /// <returns>
    ///     The interval in seconds. The single division rounds the same way at each rate that divides evenly.
    /// </returns>
    internal static Second GapTime(long ticks, int tickRate)
    {
        Second gap = (float)ticks / tickRate;
        return gap;
    }
}
