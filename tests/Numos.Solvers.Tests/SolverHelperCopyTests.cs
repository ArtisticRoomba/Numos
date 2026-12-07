using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests;

/// <summary>
///     The solver helpers that copy a <c>Numos.CoreSim</c> helper must stay bit-equal to it. Both copies are pinned to
///     <see cref="HelperCopyTables" />, and <c>HelperCopyTests</c> in <c>Numos.CoreSim.Tests</c> pins the engine copy.
/// </summary>
[TestFixture]
public sealed class SolverHelperCopyTests
{
    [Test]
    public void GapTime_MatchesTheTable()
    {
        Assert.Multiple(() =>
        {
            foreach ((long ticks, int tickRate, int bits) in HelperCopyTables.GapTimes)
            {
                Assert.That(
                    BitConverter.SingleToInt32Bits(TransportSchedule.GapTime(ticks, tickRate)),
                    Is.EqualTo(bits),
                    $"gap {ticks} at {tickRate} Hz");
            }
        });
    }

    [Test]
    public void ThermalDefaultInterval_MatchesTheTable()
    {
        // GetStepScale is exactly 1 for a gap of one default interval,
        // so it must derive the interval as the pipeline does.
        Assert.That(NumosStages.ThermalRunsPerSecond, Is.EqualTo(HelperCopyTables.ThermalRunsPerSecond));
        Assert.Multiple(() =>
        {
            foreach ((int tickRate, int interval) in HelperCopyTables.ThermalIntervals)
            {
                Assert.That(
                    BitConverter.SingleToInt32Bits(ThermalConduction.GetStepScale(interval, tickRate)),
                    Is.EqualTo(BitConverter.SingleToInt32Bits(1f)),
                    $"{tickRate} Hz");
            }
        });
    }

    [Test]
    public void DivideRoundUp_MatchesTheTable()
    {
        Assert.Multiple(() =>
        {
            foreach ((int count, int size, int expected) in HelperCopyTables.DivideRoundUps)
                Assert.That(TransportSchedule.DivideRoundUp(count, size), Is.EqualTo(expected), $"{count} / {size}");
        });
    }

    [Test]
    public void RunsPerWorker_MatchesTheSchedulerDefault()
    {
        Assert.That(ParallelRanges.RunsPerWorker, Is.EqualTo(HelperCopyTables.GrainsPerWorker));
    }
}
