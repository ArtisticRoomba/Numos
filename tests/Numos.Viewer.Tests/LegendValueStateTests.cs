using Numos.SimDrawer;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class LegendValueStateTests
{
    [SetUp]
    public void UseEnglish() => Locale.SetCulture("en");

    [TearDown]
    public void RestoreCulture() => Locale.SetCulture();

    [Test]
    public void FormatClippedCells_NoClippedCells_ReturnsNull()
    {
        Assert.That(SimulationViewer.FormatClippedCells(0, 0), Is.Null);
    }

    [TestCase(12, 0, "12 above, 0 below")]
    [TestCase(0, 3, "0 above, 3 below")]
    [TestCase(1, 1, "1 above, 1 below")]
    public void FormatClippedCells_CountsBothEnds(int above, int below, string expected)
    {
        Assert.That(SimulationViewer.FormatClippedCells(above, below), Is.EqualTo(expected));
    }

    [TestCase(1, "Invalid: 1 cell")]
    [TestCase(3, "Invalid: 3 cells")]
    public void FormatInvalidCells_Pluralises(int count, string expected)
    {
        Assert.That(SimulationViewer.FormatInvalidCells(count), Is.EqualTo(expected));
    }

    [TestCase(VisualizationDataRequirements.Velocity, "Some chunks have no velocity data.")]
    [TestCase(
        VisualizationDataRequirements.Velocity | VisualizationDataRequirements.Pressure,
        "Some chunks have no velocity data.")]
    [TestCase(VisualizationDataRequirements.Density, "Some chunks have no density data.")]
    [TestCase(
        VisualizationDataRequirements.Density | VisualizationDataRequirements.DensityGradient,
        "Some chunks have no density gradient data.")]
    [TestCase(VisualizationDataRequirements.Permeability, "Some chunks have no permeability data.")]
    [TestCase(
        VisualizationDataRequirements.Velocity | VisualizationDataRequirements.Density,
        "Some chunks have no data for this map.")]
    [TestCase(VisualizationDataRequirements.None, "Some chunks have no data for this map.")]
    public void GetMissingDataMessage_NamesTheFieldOnlyWhenOneCanBeMissing(
        VisualizationDataRequirements required,
        string expected)
    {
        Assert.That(SimulationViewer.GetMissingDataMessage(required), Is.EqualTo(expected));
    }
}
