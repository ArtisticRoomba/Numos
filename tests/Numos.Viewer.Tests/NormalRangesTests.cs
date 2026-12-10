using Numos.Viewer.Ui;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class NormalRangesTests
{
    [Test]
    public void Defaults_PressureAndTemperatureOn_SpeedOff()
    {
        var ranges = new NormalRanges();

        Assert.That(ranges.Pressure, Is.EqualTo(new NormalRange(true, 95_000f, 110_000f)));
        Assert.That(ranges.Temperature, Is.EqualTo(new NormalRange(true, 283.15f, 303.15f)));
        Assert.That(ranges.Speed.Enabled, Is.False);
        Assert.That(ranges.Speed.Minimum, Is.LessThan(ranges.Speed.Maximum));
    }

    [TestCase(110_000f)]
    [TestCase(120_000f)]
    [TestCase(float.NaN)]
    [TestCase(float.NegativeInfinity)]
    public void TrySetMinimum_NotBelowMaximumOrNotFinite_LeavesRangeUnchanged(float minimum)
    {
        var ranges = new NormalRanges();
        var before = ranges.Pressure;

        Assert.That(ranges.TrySetMinimum(NormalRangeQuantity.Pressure, minimum), Is.False);
        Assert.That(ranges.Pressure, Is.EqualTo(before));
    }

    [TestCase(95_000f)]
    [TestCase(1f)]
    [TestCase(float.PositiveInfinity)]
    public void TrySetMaximum_NotAboveMinimumOrNotFinite_LeavesRangeUnchanged(float maximum)
    {
        var ranges = new NormalRanges();
        var before = ranges.Pressure;

        Assert.That(ranges.TrySetMaximum(NormalRangeQuantity.Pressure, maximum), Is.False);
        Assert.That(ranges.Pressure, Is.EqualTo(before));
    }

    [Test]
    public void TrySet_ValidBounds_ChangeOnlyThatQuantity()
    {
        var ranges = new NormalRanges();

        Assert.That(ranges.TrySetMinimum(NormalRangeQuantity.Temperature, 270f), Is.True);
        Assert.That(ranges.TrySetMaximum(NormalRangeQuantity.Temperature, 320f), Is.True);
        ranges.SetEnabled(NormalRangeQuantity.Speed, true);

        Assert.That(ranges.Temperature, Is.EqualTo(new NormalRange(true, 270f, 320f)));
        Assert.That(ranges.Speed.Enabled, Is.True);
        Assert.That(ranges.Pressure, Is.EqualTo(new NormalRange(true, 95_000f, 110_000f)));
    }
}
