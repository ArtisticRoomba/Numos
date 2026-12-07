using Numos.CoreSim;
using Numos.Solvers;

namespace Numos.Workbench.Tests;

[TestFixture]
public sealed class DefaultGasesTests
{
    [Test]
    public void Apply_AddsEachPresetWithItsComponentsInOrder()
    {
        var config = new AtmosConfig();
        DefaultGases.Apply(config);

        Assert.Multiple(() =>
        {
            Assert.That(config.GasRegistry, Has.Count.EqualTo(DefaultGases.Presets.Count));
            for (int gasId = 0; gasId < DefaultGases.Presets.Count; gasId++)
            {
                GasPreset preset = DefaultGases.Presets[gasId];
                Assert.That(config.GasRegistry[gasId], Is.EqualTo(preset.Gas));
                Assert.That(config.GasRegistry.GetComponents(gasId), Is.EquivalentTo(preset.Components));
                Assert.That(config.GasRegistry.TryGetComponent(gasId, out GasTransportProperties _), Is.True);
                Assert.That(config.GasRegistry.TryGetComponent(gasId, out GasPhaseChange _), Is.True);
            }
        });
    }

    [Test]
    public void PresetData_IsPublic()
    {
        GasPreset water = DefaultGases.Water;
        var phaseChange = Component<GasPhaseChange>(water);
        var transport = Component<GasTransportProperties>(water);

        Assert.Multiple(() =>
        {
            Assert.That(phaseChange.BoilingPoint, Is.EqualTo(373.15f));
            Assert.That(phaseChange.MolarEnthalpyOfVaporization, Is.EqualTo(40_657f));
            Assert.That(phaseChange.CondensationEnabled, Is.True);
            Assert.That(transport.ThermalConductivity, Is.EqualTo(0.0245f));
            Assert.That(transport.DiffusionCoefficient, Is.EqualTo(0.02f));
        });
    }

    private static T Component<T>(GasPreset preset) where T : struct
    {
        return (T)preset.Components.Single(static entry => entry.Value is T).Value;
    }

    [Test]
    public void AddTo_AppendsOneGasAndReturnsItsId()
    {
        var registry = new GasRegistry { DefaultGases.Oxygen.Gas };
        int gasId = DefaultGases.Hydrogen.AddTo(registry);

        Assert.Multiple(() =>
        {
            Assert.That(gasId, Is.EqualTo(1));
            Assert.That(registry[gasId], Is.EqualTo(DefaultGases.Hydrogen.Gas));
            Assert.That(registry.TryGetComponent(gasId, out GasTransportProperties transport), Is.True);
            Assert.That(transport.ThermalConductivity, Is.EqualTo(0.168f));
        });
    }
}
