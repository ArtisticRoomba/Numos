using Numos.Viewer.Ui;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class RateTapeTests
{
    // Band width 60, so full scale is 1 per second.
    private static readonly NormalRange Range = new(true, 100f, 160f);

    [Test]
    public void Classify_UnknownRate_IsUnknownAndNotSteady()
    {
        var motion = RateTape.Classify(double.NaN, Range);

        Assert.That(motion.State, Is.EqualTo(RateTapeState.Unknown));
        Assert.That(motion.IsMoving, Is.False);
        Assert.That(motion.Speed, Is.Zero);
    }

    [TestCase(0d)]
    [TestCase(0.0199)]
    [TestCase(-0.0199)]
    public void Classify_BelowTwoPercent_IsSteady(double rate)
    {
        var motion = RateTape.Classify(rate, Range);

        Assert.That(motion.State, Is.EqualTo(RateTapeState.Steady));
        Assert.That(motion.Speed, Is.Zero);
        Assert.That(motion.PastScale, Is.False);
    }

    [TestCase(0.5, true, 6f)]
    [TestCase(-0.25, false, 3f)]
    [TestCase(1d, true, 12f)]
    public void Classify_OnScale_ScrollsInProportion(double rate, bool rising, float speed)
    {
        var motion = RateTape.Classify(rate, Range);

        Assert.That(motion.State, Is.EqualTo(rising ? RateTapeState.Rising : RateTapeState.Falling));
        Assert.That(motion.Speed, Is.EqualTo(speed).Within(1e-5f));
        Assert.That(motion.PastScale, Is.False);
    }

    [TestCase(1.01, true)]
    [TestCase(-40d, false)]
    public void Classify_PastFullScale_CapsTheSpeed(double rate, bool rising)
    {
        var motion = RateTape.Classify(rate, Range);

        Assert.That(motion.State, Is.EqualTo(rising ? RateTapeState.Rising : RateTapeState.Falling));
        Assert.That(motion.Speed, Is.EqualTo(RateTape.FullSpeed));
        Assert.That(motion.PastScale, Is.True);
    }

    [Test]
    public void AdvancePhase_Rising_MovesTheTicksUpAndWraps()
    {
        var motion = RateTape.Classify(1d, Range);

        Assert.That(RateTape.AdvancePhase(8f, motion, 0.5f), Is.EqualTo(2f).Within(1e-5f));
        Assert.That(RateTape.AdvancePhase(2f, motion, 0.5f), Is.EqualTo(8f).Within(1e-5f));
    }

    [Test]
    public void AdvancePhase_Falling_MovesTheTicksDownAndWraps()
    {
        var motion = RateTape.Classify(-0.5, Range);

        Assert.That(RateTape.AdvancePhase(10f, motion, 1f), Is.EqualTo(4f).Within(1e-5f));
    }

    [Test]
    public void AdvancePhase_SpeedChange_ContinuesFromTheSamePhase()
    {
        // A slower rate scrolls on from where the faster one stopped, so the ticks do not jump.
        float phase = RateTape.AdvancePhase(6f, RateTape.Classify(-1d, Range), 0.25f);
        phase = RateTape.AdvancePhase(phase, RateTape.Classify(-0.5, Range), 0.5f);

        Assert.That(phase, Is.EqualTo(0f).Within(1e-5f));
    }

    [Test]
    public void AdvancePhase_Steady_KeepsThePhase()
    {
        Assert.That(RateTape.AdvancePhase(5f, RateTape.Classify(0d, Range), 1f), Is.EqualTo(5f));
    }

    [TestCase(120d, "Pressure", "+0.12 kPa/s")]
    [TestCase(-0.05, "Temperature", "-0.05 K/s")]
    [TestCase(1.5, "Speed", "+1.50 m/s²")]
    public void FormatRate_RangeOff_HasAnExplicitSignTwoDecimalsAndTheRateUnit(
        double rate,
        string quantity,
        string expected)
    {
        var off = Range with { Enabled = false };

        Assert.That(RateTape.FormatRate(rate, Enum.Parse<NormalRangeQuantity>(quantity), off), Is.EqualTo(expected));
    }

    [TestCase(0d)]
    [TestCase(0.004)]
    [TestCase(-0.004)]
    public void FormatRate_RoundsToZero_HasNoSign(double rate)
    {
        Assert.That(RateTape.FormatRate(rate, NormalRangeQuantity.Temperature, Range), Is.EqualTo("0.00 K/s"));
    }

    [Test]
    public void FormatRate_SmallRate_StaysInFixedPoint()
    {
        // 100 to 160 Pa makes full scale 0.001 kPa/s, which wants 5 decimals, so the rate gets the cap of 4.
        Assert.That(RateTape.FormatRate(0.4384, NormalRangeQuantity.Pressure, Range), Is.EqualTo("+0.0004 kPa/s"));
    }

    [TestCase(4.384, "+0.004 kPa/s")]
    [TestCase(-21.6, "-0.022 kPa/s")]
    [TestCase(0.4384, "0.000 kPa/s")]
    public void FormatRate_DecimalsShowOnePercentOfFullScale(double rate, string expected)
    {
        // 95 to 110 kPa makes full scale 0.25 kPa/s, so 1 % of it needs 3 decimals.
        var range = new NormalRange(true, 95_000f, 110_000f);

        Assert.That(RateTape.FormatRate(rate, NormalRangeQuantity.Pressure, range), Is.EqualTo(expected));
    }
}
