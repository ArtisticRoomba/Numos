using Numos.Viewer.Ui;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class TimelineOverviewTests
{
    [Test]
    public void MapsTicksFromARecordingThatStartsAfterZero()
    {
        var window = new TimelineOverviewWindow(1200, 200);
        var axis = TimelineOverview.Create(1000, 2000, window, 40f, 500f);

        Assert.That(axis.Map(1000), Is.EqualTo(40f));
        Assert.That(axis.Map(1400), Is.EqualTo(240f));
        Assert.That(axis.Map(2000), Is.EqualTo(540f));
        Assert.That(axis.WindowBounds(window, 10f), Is.EqualTo((140f, 240f)));
    }

    [Test]
    public void KeepsTickOffsetsAtLargePositions()
    {
        const long start = long.MaxValue - 1000;
        var window = new TimelineOverviewWindow(start + 200, 100);
        var axis = TimelineOverview.Create(start, start + 1000, window, 0f, 500f);

        Assert.That(axis.WindowBounds(window, 10f), Is.EqualTo((100f, 150f)));
    }

    [TestCase(100)]
    [TestCase(120)]
    public void ShrinksAWindowExtendingPastTheLastHead(int head)
    {
        var window = new TimelineOverviewWindow(100, 200);
        var axis = TimelineOverview.Create(100, head, window, 0f, 200f);

        Assert.That(axis.Map(head), Is.EqualTo(head - 100));
        Assert.That(axis.WindowBounds(window, 10f), Is.EqualTo((0f, 200f)));
        Assert.That(axis.Drag(window, TimelineOverviewHandle.RightEdge, -60f, head, 10, 200),
            Is.EqualTo(new TimelineOverviewWindow(100, 140)));
    }

    [Test]
    public void GivesBothEdgesAndBodyRoomWhenTheWindowIsNarrowerThanAPixel()
    {
        var window = new TimelineOverviewWindow(990, 10);
        var axis = TimelineOverview.Create(0, 1000, window, 0f, 50f);
        var (left, right) = axis.WindowBounds(window, 10f);

        Assert.That(left, Is.EqualTo(40f));
        Assert.That(right, Is.EqualTo(50f));
        Assert.That(TimelineOverview.HitTest(39f, left, right, 5f), Is.EqualTo(TimelineOverviewHandle.None));
        Assert.That(TimelineOverview.HitTest(41f, left, right, 5f), Is.EqualTo(TimelineOverviewHandle.LeftEdge));
        Assert.That(TimelineOverview.HitTest(45f, left, right, 5f), Is.EqualTo(TimelineOverviewHandle.Pan));
        Assert.That(TimelineOverview.HitTest(49f, left, right, 5f), Is.EqualTo(TimelineOverviewHandle.RightEdge));
    }

    [TestCase(-300f, 100)]
    [TestCase(20f, 320)]
    [TestCase(900f, 1100)]
    public void PanClampsTheFirstTickAndKeepsTheWidth(float delta, long first)
    {
        var window = new TimelineOverviewWindow(300, 100);
        var axis = TimelineOverview.Create(100, 1100, window, 0f, 1000f);

        Assert.That(axis.Drag(window, TimelineOverviewHandle.Pan, delta, 1100, 10, 500),
            Is.EqualTo(new TimelineOverviewWindow(first, 100)));
    }

    [TestCase(-500f, 100, 300)]
    [TestCase(20f, 320, 80)]
    [TestCase(500f, 390, 10)]
    public void LeftEdgeKeepsTheEndTick(float delta, long first, long ticks)
    {
        var window = new TimelineOverviewWindow(300, 100);
        var axis = TimelineOverview.Create(100, 1100, window, 0f, 1000f);

        Assert.That(axis.Drag(window, TimelineOverviewHandle.LeftEdge, delta, 1100, 10, 500),
            Is.EqualTo(new TimelineOverviewWindow(first, ticks)));
    }

    [TestCase(-500f, 10)]
    [TestCase(20f, 120)]
    [TestCase(500f, 500)]
    public void RightEdgeKeepsTheFirstTick(float delta, long ticks)
    {
        var window = new TimelineOverviewWindow(300, 100);
        var axis = TimelineOverview.Create(100, 1100, window, 0f, 1000f);

        Assert.That(axis.Drag(window, TimelineOverviewHandle.RightEdge, delta, 1100, 10, 500),
            Is.EqualTo(new TimelineOverviewWindow(300, ticks)));
    }
}
