using System.Numerics;
using System.Runtime.CompilerServices;
using Numos.API;
using Numos.Maths;

namespace Numos.Solvers.Transport;

/// <summary>
///     Tick and time arithmetic of the transport stages, with the rounding the other built-in stages use.
/// </summary>
internal static class TransportSchedule
{
    /// <summary>
    ///     A cell with less than this number of moles is a trace cell, which has no momentum and only receives gas.
    /// </summary>
    internal const Mole MinimumTrackedMoles = 0.0001f;

    /// <summary>
    ///     The gas time of <paramref name="ticks" /> ticks, in seconds, rounded to float. The test table
    ///     <c>HelperCopyTables</c> makes sure that this method and <c>StageSchedule.GapTime</c> give the same bits.
    /// </summary>
    internal static Second GapTime(long ticks, int tickRate)
    {
        Second gap = (float)ticks / tickRate;
        return gap;
    }

    /// <summary>
    ///     Converts seconds to a number of ticks. The method rounds a half tick away from zero, and saturates at
    ///     <see cref="int.MaxValue" />. Zero, negative, and NaN times give zero.
    /// </summary>
    internal static int SecondsToTicks(Second seconds, int tickRate)
    {
        double ticks = Math.Round((double)seconds * tickRate, MidpointRounding.AwayFromZero);
        return ticks >= int.MaxValue ? int.MaxValue : ticks <= 0d ? 0 : (int)ticks;
    }

    /// <summary>
    ///     <c>ceil(itemCount / itemSize)</c> for a nonnegative count and a positive size. The test table
    ///     <c>HelperCopyTables</c> makes sure that this method and <c>ParallelPhase.DivideRoundUp</c> give
    ///     the same results.
    /// </summary>
    internal static int DivideRoundUp(int itemCount, int itemSize)
    {
        return (itemCount + itemSize - 1) / itemSize;
    }
}

/// <summary>
///     The sleep timer rule of the built-in transport stages. The timer is in <see cref="TransportSleep" />.
/// </summary>
internal static class SleepPolicy
{
    /// <summary>
    ///     The pressure difference between two voxels as a percentage of the higher pressure.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Scalar RelativePressureDelta(Pascal pressure, Pascal neighborPressure)
    {
        return MathF.Abs(pressure - neighborPressure) / MathF.Max(pressure, neighborPressure) * 100f;
    }

    /// <summary>
    ///     Applies <see cref="RelativePressureDelta(Pascal, Pascal)" /> to each lane, with the same float operations.
    /// </summary>
    /// <remarks>
    ///     <see cref="Vector.Max{T}(Vector{T}, Vector{T})" /> can select a different operand than
    ///     <see cref="MathF.Max(float, float)" /> only when one operand is NaN or the two are zero. The numerator is
    ///     then NaN or zero, so the two forms give NaN.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector<Scalar> RelativePressureDelta(Vector<Pascal> pressure, Vector<Pascal> neighborPressure)
    {
        return Vector.Abs(pressure - neighborPressure) / Vector.Max(pressure, neighborPressure) * 100f;
    }

    /// <summary>
    ///     Increases the sleep timer of the chunk, and tells Numos to put the chunk to sleep when the timer is more
    ///     than the delay.
    /// </summary>
    internal static void UpdateSleepState(
        TransportChunk chunk, TransportConfig config, Scalar maximumRelativePressureDelta, int elapsedTicks,
        int sleepDelayTicks)
    {
        if (AdvanceSleepTimer(chunk, config, maximumRelativePressureDelta, elapsedTicks, sleepDelayTicks))
            chunk.Solver.RequestSleep();
    }

    /// <summary>
    ///     Resets the sleep timer of the chunk when its score is equal to or more than the sleep threshold. If not,
    ///     it adds <paramref name="elapsedTicks" /> to the timer, and saturates at <see cref="int.MaxValue" />.
    ///     When the timer changes, the method marks the chunk changed.
    /// </summary>
    /// <returns><see langword="true" /> when the timer is more than <paramref name="sleepDelayTicks" />.</returns>
    internal static bool AdvanceSleepTimer(
        TransportChunk chunk, TransportConfig config, Scalar maximumRelativePressureDelta, int elapsedTicks,
        int sleepDelayTicks)
    {
        if (maximumRelativePressureDelta >= config.SleepEpsilon)
        {
            chunk.ResetSleepTimer();
            return false;
        }

        ref int timer = ref chunk.GetSleepTimer();
        int advanced = elapsedTicks > int.MaxValue - timer ? int.MaxValue : timer + elapsedTicks;
        if (advanced != timer)
        {
            timer = advanced;
            chunk.Solver.MarkChanged();
        }

        return advanced > sleepDelayTicks;
    }

    /// <summary>
    ///     Sets the chunk's sleep timer to zero, and marks the chunk changed when the timer was not zero. A chunk
    ///     without timer storage reads zero, and the method does not make the storage.
    /// </summary>
    internal static void ResetTimer(AtmosSolverChunk chunk)
    {
        if (chunk.TryGetTransportSleep(out TransportSleep.View sleep) && sleep.Timer[0] != 0)
        {
            sleep.Timer[0] = 0;
            chunk.MarkChanged();
        }
    }
}
