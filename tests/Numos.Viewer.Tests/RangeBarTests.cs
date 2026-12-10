using Numos.Viewer.Ui;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class RangeBarTests
{
    // Band 100 to 200, so the scale runs from 50 to 250 over x 1 to 119.
    private static readonly NormalRange Range = new(true, 100f, 200f);

    [TestCase(100f, 30.5f)]
    [TestCase(150f, 60f)]
    [TestCase(200f, 89.5f)]
    public void Locate_InsideBand_PointsIntoTheMiddleHalf(float value, float expectedX)
    {
        var position = RangeBar.Locate(value, Range);

        Assert.That(position.Mark, Is.EqualTo(RangeBarMark.OnScale));
        Assert.That(position.X, Is.EqualTo(expectedX).Within(1e-4f));
    }

    [TestCase(50f, 1f)]
    [TestCase(75f, 15.75f)]
    [TestCase(225f, 104.25f)]
    [TestCase(250f, 119f)]
    public void Locate_OnScaleOutsideBand_PointsOutsideTheBand(float value, float expectedX)
    {
        var position = RangeBar.Locate(value, Range);

        Assert.That(position.Mark, Is.EqualTo(RangeBarMark.OnScale));
        Assert.That(position.X, Is.EqualTo(expectedX).Within(1e-4f));
    }

    [TestCase(250.01f)]
    [TestCase(1e9f)]
    [TestCase(float.PositiveInfinity)]
    public void Locate_PastTheTop_UsesTheRightArrow(float value)
    {
        var position = RangeBar.Locate(value, Range);

        Assert.That(position.Mark, Is.EqualTo(RangeBarMark.AboveScale));
        Assert.That(position.X, Is.GreaterThan(110f));
    }

    [TestCase(49.99f)]
    [TestCase(-1e9f)]
    [TestCase(float.NegativeInfinity)]
    public void Locate_PastTheBottom_UsesTheLeftArrow(float value)
    {
        var position = RangeBar.Locate(value, Range);

        Assert.That(position.Mark, Is.EqualTo(RangeBarMark.BelowScale));
        Assert.That(position.X, Is.LessThan(10f));
    }

    [Test]
    public void Locate_NaN_DrawsNoMark()
    {
        var position = RangeBar.Locate(float.NaN, Range);

        Assert.That(position.Mark, Is.EqualTo(RangeBarMark.None));
        Assert.That(position.X, Is.NaN);
    }
}
