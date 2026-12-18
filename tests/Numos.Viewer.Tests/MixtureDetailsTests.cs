using Numos.CoreSim;
using Numos.Viewer.Ui;
using Numos.Workbench;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class MixtureDetailsTests
{
    [Test]
    public void DerivedValuesUseSpeciesAmountsAndConfiguredFallbacks()
    {
        var config = new AtmosConfig
        {
            GasRegistry = [new GasProperties { Name = "A", MolarMass = 0.03125f, MolarHeatCapacityAtConstantVolume = 25f }],
            ReferenceMolarMass = 0.0625f,
            DefaultMolarHeatCapacityAtConstantVolume = 20f
        };
        var mixture = new WorkbenchMixtureFrame(default, 2f, 300f, 9000f, 3f, [new(0, 2f), new(7, 1f)]);

        var details = MixtureDetails.Calculate(mixture, config.CreateSnapshot());
        Assert.That(details, Is.EqualTo(new MixtureDetails(21000, 70, 0.125, 0.0625)));
        Assert.That(details.MolarMass(mixture.TotalMoles), Is.EqualTo(0.125 / 3));
        Assert.That(MixtureDetails.PartialPressure(mixture, 2), Is.EqualTo(6000));
    }

    [Test]
    public void VacuumHasZeroEnergyMassAndPressure()
    {
        var mixture = new WorkbenchMixtureFrame(default, 2f, 300f, 0f, 0f, []);
        var details = MixtureDetails.Calculate(mixture, new AtmosConfig().CreateSnapshot());
        Assert.That(details, Is.EqualTo(default(MixtureDetails)));
        Assert.That(details.MolarMass(mixture.TotalMoles), Is.Null);
        Assert.That(MixtureDetails.PartialPressure(mixture, 0), Is.Zero);
    }
}
