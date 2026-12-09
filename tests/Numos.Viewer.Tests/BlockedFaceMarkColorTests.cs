using Numos.Viewer.Rendering;
using Numos.Viewer.Ui;
using Raylib_cs;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class BlockedFaceMarkColorTests
{
    private static readonly Color Black = new(0, 0, 0, 255);

    [TestCase(255, 255, 255)]
    [TestCase(255, 230, 0)]
    [TestCase(128, 128, 128)]
    public void LightCell_GetsDarkMark(int r, int g, int b)
    {
        var color = SliceRenderer.GetBlockedFaceMarkColor(new Color(r, g, b, 255), 1f, Black);

        Assert.That(color, Is.EqualTo(SliceRenderer.DarkMark));
    }

    [TestCase(0, 0, 0)]
    [TestCase(20, 40, 160)]
    [TestCase(90, 90, 90)]
    public void DarkCell_GetsLightMark(int r, int g, int b)
    {
        var color = SliceRenderer.GetBlockedFaceMarkColor(new Color(r, g, b, 255), 1f, Black);

        Assert.That(color, Is.EqualTo(SliceRenderer.LightMark));
    }

    [Test]
    public void TransparentCell_UsesTheBackground()
    {
        var white = new Color(255, 255, 255, 0);

        Assert.Multiple(() =>
        {
            Assert.That(
                SliceRenderer.GetBlockedFaceMarkColor(white, 1f, SimulationRenderer.ToRaylibColor(ViewerTheme.ViewportBackground)),
                Is.EqualTo(SliceRenderer.LightMark));
            Assert.That(
                SliceRenderer.GetBlockedFaceMarkColor(white, 1f, new Color(255, 255, 255, 255)),
                Is.EqualTo(SliceRenderer.DarkMark));
        });
    }

    [Test]
    public void FadedLightCell_OnDarkBackground_GetsLightMark()
    {
        // Transparent voxels draw at 89/255 opacity. White blends to about 0x5c grey over the viewport background.
        var color = SliceRenderer.GetBlockedFaceMarkColor(
            new Color(255, 255, 255, 255),
            89f / 255f,
            SimulationRenderer.ToRaylibColor(ViewerTheme.ViewportBackground));

        Assert.That(color, Is.EqualTo(SliceRenderer.LightMark));
    }

    [TestCase(0.4f, false)]
    [TestCase(0.5f, true)]
    public void HalfFadedWhiteOnBlack_SwitchesNearTheThreshold(float opacity, bool dark)
    {
        // The blend gives grey 102 (luminance 0.13) at 0.4 and grey 128 (0.22) at 0.5.
        var color = SliceRenderer.GetBlockedFaceMarkColor(new Color(255, 255, 255, 255), opacity, Black);

        Assert.That(color, Is.EqualTo(dark ? SliceRenderer.DarkMark : SliceRenderer.LightMark));
    }
}
