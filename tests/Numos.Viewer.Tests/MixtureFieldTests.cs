using Numos.Viewer.Ui;
using Numos.Workbench;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class MixtureFieldTests
{
    [Test]
    public void PrimaryGasUsesLargestAmountAndFirstGasOnTies()
    {
        var mixture = new WorkbenchMixtureFrame(default, 2f, 300f, 9000f, 7f, [new(0, 1f), new(1, 3f), new(2, 3f)]);
        Assert.That(MixtureFieldData.PrimaryGas(mixture), Is.EqualTo(1));
        Assert.That(MixtureFieldData.PrimaryGas(mixture with { Gases = [] }), Is.EqualTo(-1));
    }

    [Test]
    public void ScalarsUseContainerVolumeAndDisplayUnits()
    {
        var mixture = new WorkbenchMixtureFrame(default, 2f, 300f, 9000f, 3f, [new(0, 2f), new(1, 1f)]);
        Assert.That(MixtureFieldData.Value(MixtureField.Temperature, mixture, 0), Is.EqualTo(300f));
        Assert.That(MixtureFieldData.Value(MixtureField.Pressure, mixture, 0), Is.EqualTo(9f));
        Assert.That(MixtureFieldData.Value(MixtureField.Volume, mixture, 0), Is.EqualTo(2f));
        Assert.That(MixtureFieldData.Value(MixtureField.Concentration, mixture, 1), Is.EqualTo(0.5f));
        Assert.That(MixtureFieldData.Value(MixtureField.Concentration, mixture, 4), Is.Zero);
    }
}
