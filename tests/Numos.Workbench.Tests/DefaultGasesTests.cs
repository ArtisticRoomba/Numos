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
            Assert.That(DefaultGases.Presets, Is.Not.Empty);
            Assert.That(config.GasRegistry, Has.Count.EqualTo(DefaultGases.Presets.Count));
            for (int gasId = 0; gasId < DefaultGases.Presets.Count; gasId++)
            {
                var preset = DefaultGases.Presets[gasId];
                Assert.That(config.GasRegistry[gasId], Is.EqualTo(preset.Gas));
                Assert.That(config.GasRegistry.GetComponents(gasId), Is.EquivalentTo(preset.Components));
                Assert.That(preset.Gas.Name, Is.Not.Empty);
            }
        });
    }

    [Test]
    public void EmbeddedCatalogRoundTrips()
    {
        var config = new AtmosConfig();
        DefaultGases.Apply(config);
        using var writer = new StringWriter();
        var catalog = GasCatalog.FromConfig(config);
        GasCatalogYaml.Write(writer, catalog);
        var read = GasCatalogYaml.Read(new StringReader(writer.ToString()));
        Assert.That(read.Gases.Select(preset => preset.Gas), Is.EqualTo(catalog.Gases.Select(preset => preset.Gas)));
        Assert.That(read.Reactions, Is.EqualTo(catalog.Reactions));
    }

    [Test]
    public void AddTo_AppendsOneGasAndReturnsItsId()
    {
        var transport = new GasTransportProperties { ThermalConductivity = 0.168f };
        var preset = new GasPreset(new GasProperties { Name = "B" }, [GasComponentEntry.Create(transport)]);
        var registry = new GasRegistry { new GasProperties { Name = "A" } };
        int gasId = preset.AddTo(registry);
        Assert.That(gasId, Is.EqualTo(1));
        Assert.That(registry[gasId], Is.EqualTo(preset.Gas));
        Assert.That(registry.TryGetComponent(gasId, out GasTransportProperties actual), Is.True);
        Assert.That(actual, Is.EqualTo(transport));
    }
}
