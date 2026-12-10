using Numos.Viewer.Ui;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class ReadoutRowTests
{
    [Test]
    public void Fit_EnoughRoom_KeepsEveryPiece()
    {
        Assert.That(ReadoutRow.Fit(300f, 8f, [80f, 120f, 9f, 60f]), Is.EqualTo(4));
    }

    [TestCase(80f + 8f + 120f + 8f + 9f + 59f, 3)]
    [TestCase(80f + 8f + 120f + 8f + 8f, 2)]
    [TestCase(80f + 8f + 119f, 1)]
    public void Fit_NarrowCell_DropsPiecesFromTheEnd(float available, int expected)
    {
        Assert.That(ReadoutRow.Fit(available, 8f, [80f, 120f, 9f, 60f]), Is.EqualTo(expected));
    }

    [Test]
    public void Fit_TooNarrowForTheValue_StillKeepsTheValue()
    {
        Assert.That(ReadoutRow.Fit(10f, 8f, [80f, 120f]), Is.EqualTo(1));
    }

    [Test]
    public void Fit_AbsentPiece_TakesNoGap()
    {
        // No bar and no tape, so the rate number sits right after the value.
        Assert.That(ReadoutRow.Fit(80f + 8f + 60f, 8f, [80f, 0f, 0f, 60f]), Is.EqualTo(4));
    }
}
