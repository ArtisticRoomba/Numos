using Numos.Viewer.Ui;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class NormalRangeLayoutTests
{
    // Label 120, fields 100 each, "to" 16, unit 24, with a gap of 8 between pieces: 360 + 32 = 392.
    [TestCase(392f, true)]
    [TestCase(746f, true)]
    [TestCase(391f, false)]
    [TestCase(277f, false)]
    public void FitsOneLine_NeedsRoomForEveryPieceAndGap(float available, bool expected)
    {
        Assert.That(NormalRangeLayout.FitsOneLine(available, 8f, 120f, 100f, 16f, 24f), Is.EqualTo(expected));
    }

    [Test]
    public void StackedFieldWidth_SharesTheRestEqually()
    {
        // 277 - 30 indent - 16 - 24 - 3 * 8 leaves 183, so each field gets 91.
        Assert.That(NormalRangeLayout.StackedFieldWidth(277f, 8f, 30f, 16f, 24f, 60f), Is.EqualTo(91f));
    }

    [Test]
    public void StackedFieldWidth_NarrowPane_KeepsTheMinimum()
    {
        Assert.That(NormalRangeLayout.StackedFieldWidth(150f, 8f, 30f, 16f, 24f, 60f), Is.EqualTo(60f));
    }
}
