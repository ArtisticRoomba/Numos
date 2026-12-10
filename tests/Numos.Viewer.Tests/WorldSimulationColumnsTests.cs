using Numos.Viewer.Ui;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class WorldSimulationColumnsTests
{
    // Name 100, Awake chunks 90, Total gas 80, Change 150, Warnings 60, with a gap of 10 between columns.
    private const float Required = 100f + 10f + 80f + 10f + 60f;

    private static (bool AwakeChunks, bool Change) Fit(float available)
    {
        return WorldSimulationColumns.Fit(available, 10f, 100f, 90f, 80f, 150f, 60f);
    }

    [Test]
    public void Fit_EnoughRoom_ShowsEveryColumn()
    {
        Assert.That(Fit(Required + 10f + 90f + 10f + 150f), Is.EqualTo((true, true)));
    }

    [Test]
    public void Fit_ShortOfRoomForChange_DropsChangeFirst()
    {
        Assert.That(Fit(Required + 10f + 90f + 10f + 149f), Is.EqualTo((true, false)));
    }

    [Test]
    public void Fit_ShortOfRoomForAwakeChunks_DropsBothOptionalColumns()
    {
        // Change is the first to go, so it does not take the room that Awake chunks gives up.
        Assert.That(Fit(Required + 10f + 89f), Is.EqualTo((false, false)));
    }

    [Test]
    public void Fit_TooNarrowForTheKeptColumns_StillKeepsThem()
    {
        Assert.That(Fit(50f), Is.EqualTo((false, false)));
    }
}
