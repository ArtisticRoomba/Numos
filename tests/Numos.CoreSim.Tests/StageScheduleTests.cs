using Numos.CoreSim.Solvers.Pipeline;

namespace Numos.CoreSim.Tests;

[TestFixture]
public sealed class StageScheduleTests
{
    [TestCase(60, 20, 1)]
    [TestCase(60, 960, 16)]
    [TestCase(60, 480, 8)]
    [TestCase(60, 100, 1)]
    [TestCase(20, 20, 1)]
    [TestCase(20, 40, 2)]
    [TestCase(20, 960, 48)]
    [TestCase(20, 100_000, 5000)]
    [TestCase(10, 20, 2)]
    [TestCase(10, 40, 4)]
    [TestCase(10, 960, 96)]
    public void IntervalFor_ConvertsTheRunRateToWholeTicks(int runsPerSecond, int tickRate, int expected)
    {
        Assert.That(StageSchedule.IntervalFor(runsPerSecond, tickRate), Is.EqualTo(expected));
    }

    [Test]
    public void GapTime_UsesASingleDivisionSoEquivalentGapsAgreeBitwise()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                BitConverter.SingleToInt32Bits(StageSchedule.GapTime(48, 960)),
                Is.EqualTo(BitConverter.SingleToInt32Bits(StageSchedule.GapTime(1, 20))));

            Assert.That(
                BitConverter.SingleToInt32Bits(StageSchedule.GapTime(96, 960)),
                Is.EqualTo(BitConverter.SingleToInt32Bits(StageSchedule.GapTime(2, 20))));

            Assert.That(StageSchedule.GapTime(1, 20), Is.EqualTo(1f / 20f));
        });
    }
}