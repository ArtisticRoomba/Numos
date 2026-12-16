namespace Numos.SimDrawer.Tests;

[TestFixture]
public sealed class GasColorTests
{
    [Test]
    public void ColorForGasId_FirstEighteenIdsAreDistinct()
    {
        HashSet<(int R, int G, int B)> colors = Enumerable.Range(0, 18).Select(ToBytes).ToHashSet();

        Assert.That(colors, Has.Count.EqualTo(18));
    }

    [Test]
    public void ColorForGasId_RepeatsEveryEighteenIds()
    {
        Assert.Multiple(() =>
        {
            for (int gasId = -18; gasId < 36; gasId++)
            {
                Assert.That(
                    VisualizationRegistry.ColorForGasId(gasId + 18),
                    Is.EqualTo(VisualizationRegistry.ColorForGasId(gasId)),
                    $"gas {gasId}");
            }
        });
    }

    [Test]
    public void ColorForGasId_SecondTierIsDarkerFirstEntry()
    {
        Assert.That(ToBytes(6), Is.EqualTo((0x28, 0x6F, 0x96)));
    }

    private static (int R, int G, int B) ToBytes(int gasId)
    {
        var color = VisualizationRegistry.ColorForGasId(gasId);
        return (
            (int)MathF.Round(color.R * 255f),
            (int)MathF.Round(color.G * 255f),
            (int)MathF.Round(color.B * 255f));
    }
}