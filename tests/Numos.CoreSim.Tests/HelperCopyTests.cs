using Numos.CoreSim.Solvers.Pipeline;

namespace Numos.CoreSim.Tests;

/// <summary>
///     <c>Numos.Solvers</c> keeps copies of these helpers. Both copies are pinned to <see cref="HelperCopyTables" />,
///     and <c>SolverHelperCopyTests</c> in <c>Numos.Solvers.Tests</c> pins the Numos copy.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class HelperCopyTests
{
    [Test]
    public void GapTime_MatchesTheTable()
    {
        Assert.Multiple(() =>
        {
            foreach ((long ticks, int tickRate, int bits) in HelperCopyTables.GapTimes)
            {
                Assert.That(
                    BitConverter.SingleToInt32Bits(StageSchedule.GapTime(ticks, tickRate)),
                    Is.EqualTo(bits),
                    $"gap {ticks} at {tickRate} Hz");
            }
        });
    }

    [Test]
    public void ThermalIntervalFor_MatchesTheTable()
    {
        Assert.Multiple(() =>
        {
            foreach ((int tickRate, int interval) in HelperCopyTables.ThermalIntervals)
            {
                Assert.That(
                    StageSchedule.IntervalFor(HelperCopyTables.ThermalRunsPerSecond, tickRate),
                    Is.EqualTo(interval),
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
                Assert.That(ParallelPhase.DivideRoundUp(count, size), Is.EqualTo(expected), $"{count} / {size}");
        });
    }

    /// <summary>
    ///     <see cref="ParallelPhase.GrainsPerWorker" /> is mutable. <c>ParallelPhaseTests</c> changes it and sets the
    ///     default back after each test, so this fixture does not run at the same time as that one.
    /// </summary>
    [Test]
    public void GrainsPerWorker_DefaultMatchesTheTable()
    {
        Assert.That(ParallelPhase.GrainsPerWorker, Is.EqualTo(HelperCopyTables.GrainsPerWorker));
    }
}
