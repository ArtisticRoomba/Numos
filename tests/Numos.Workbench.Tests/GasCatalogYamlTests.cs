using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.Maths;

namespace Numos.Workbench.Tests;

[TestFixture]
public sealed partial class GasCatalogYamlTests
{
    [GasComponent("catalog/label")]
    public partial record struct Label
    {
        [NumosSerialize]
        public string? Text;

        [NumosSerialize]
        public float? Scale;
    }

    public enum Mode
    {
        Off,
        Null
    }

    [GasComponent("~")]
    public partial record struct NamedMode
    {
        [NumosSerialize]
        public Mode? Null;
    }

    [GasComponent("catalog/positive")]
    public partial record struct Positive
    {
        [NumosSerialize]
        [System.ComponentModel.DataAnnotations.Range(1, 10)]
        public int Count;
    }

    [GasComponent("catalog/position")]
    public partial record struct Position
    {
        [NumosSerialize]
        public Int3 Point;
    }

    private const string Document = """
        version: 1
        gases:
          - name: 'A: #1'
            molarHeatCapacityAtConstantVolume: 12.345678
            molarMassKgPerMol: 1.37e-6
            liquidId: 42
            components:
              numos-workbench-tests/glow: {Brightness: 0.8123456}
          - name: "null"
          - name: a
        reactions:
          - kind: standard
            inputs: {'A: #1': 2, "null": 1}
            outputs: {a: 2}
            energyJPerMol: -471.625
            requiresIgnition: true
            activationEnergyJPerMol: 23000
            arrheniusFactor: 1.8e13
            exponents: {'A: #1': 1, "null": 0.5}
          - kind: linear
            inputs: {a: 1}
            lowTemperatureK: 220
            highTemperatureK: 350
            lowSpeed: 0.1
            highSpeed: 0.9
            highStrict: true
            speedFactors:
              - {gas: a, lowBound: 1, highBound: 3, lowFactor: 0.2, highFactor: 1, lowStrict: true}
              - {gas: a, lowBound: 4, highBound: 5, lowFactor: 1, highFactor: 0}
        """;

    private static GasCatalog Read(string yaml) => GasCatalogYaml.Read(new StringReader(yaml));

    private static string Write(GasCatalog catalog)
    {
        using var writer = new StringWriter();
        GasCatalogYaml.Write(writer, catalog);
        return writer.ToString();
    }

    [Test]
    [SetCulture("fr-FR")]
    public void RoundTripPreservesComponentsRatesAndGasReferences()
    {
        var catalog = Read(Document);
        var original = new AtmosConfig();
        catalog.ApplyTo(original);
        var first = catalog.Gases[0];
        Assert.Multiple(() =>
        {
            Assert.That(first.Gas.LiquidId, Is.EqualTo(42));
            Assert.That(first.Gas.MolarHeatCapacityAtConstantVolume, Is.EqualTo(12.345678f));
            Assert.That(first.Gas.MolarMass, Is.EqualTo(1.37e-6f));
            Assert.That(((WorkbenchConfigValueTests.Glow)first.Components.Single().Value).Brightness, Is.EqualTo(0.8123456f));
            Assert.That(catalog.Reactions[0].SpeedFactors, Has.Count.EqualTo(2));
            Assert.That(catalog.Reactions[0].HighStrict, Is.True);
            Assert.That(catalog.Reactions[1].Exponents[1], Is.EqualTo(new ReactionGasAmount(1, 0.5f)));
            Assert.That(catalog.Reactions[1].RequiresIgnition, Is.True);
        });

        string exported = Write(GasCatalog.FromConfig(original));
        var restored = Read(exported);
        Assert.That(Write(restored), Is.EqualTo(exported));
        Assert.That(restored.Reactions, Is.EqualTo(catalog.Reactions));
        var config = new AtmosConfig();
        restored.ApplyTo(config);
        using var previous = new AtmosWorld(original);
        using var current = new AtmosWorld(config);
        Assert.That(current.ComputeStateHash(), Is.EqualTo(previous.ComputeStateHash()));
        Assert.Throws<InvalidOperationException>(() => restored.ApplyTo(config));
    }

    [Test]
    public void QuotedNullDiffersFromANullValue()
    {
        const string yaml = """
            version: 1
            gases:
              - name: A
                components:
                  catalog/label: {Text: "null", Scale: null}
              - name: B
                components:
                  catalog/label: {Text: null, Scale: 0}
            """;
        var catalog = Read(Write(Read(yaml)));
        var labels = catalog.Gases.Select(gas => (Label)gas.Components.Single().Value);
        Assert.That(labels, Is.EqualTo(new[] { new Label { Text = "null" }, new Label { Scale = 0 } }));
    }

    [Test]
    public void ExportIdentifiesUnrepresentableComponentMembers()
    {
        var config = new AtmosConfig();
        config.GasRegistry.Add(new GasProperties { Name = "A" });
        config.GasRegistry.SetComponent(0, new Position());
        var error = Assert.Throws<InvalidOperationException>(() => Write(GasCatalog.FromConfig(config)));
        Assert.That(error!.Message, Does.Contain("catalog/position.Point"));
    }

    [Test]
    public void ReservedWordsInComponentKeysMembersAndEnumsRoundTrip()
    {
        var config = new AtmosConfig();
        config.GasRegistry.Add(new GasProperties { Name = "<<" });
        config.GasRegistry.SetComponent(0, new NamedMode { Null = Mode.Null });
        var catalog = Read(Write(GasCatalog.FromConfig(config)));
        Assert.That(catalog.Gases[0].Components.Single().Value, Is.EqualTo(new NamedMode { Null = Mode.Null }));
    }

    [Test]
    public void MergeIndicatorCanBeAValue()
    {
        var catalog = Read("version: 1\ngases: [{name: <<}]");
        Assert.That(catalog.Gases[0].Gas.Name, Is.EqualTo("<<"));
    }

    [Test]
    public void Utf8WithPreamblePreservesZeroAndTheSmallestPositiveFloat()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                version: 1
                gases:
                  - name: α
                    molarMassKgPerMol: 0.0e-5
                    components:
                      catalog/positive: {Count: 1}
                      catalog/label: {Scale: 1e-45}
                """, System.Text.Encoding.UTF8);
            var gas = Read(Write(GasCatalogYaml.Load(path))).Gases.Single();
            Assert.That(gas.Gas.Name, Is.EqualTo("α"));
            Assert.That(gas.Gas.MolarMass, Is.Zero);
            var scale = gas.Components.Select(component => component.Value).OfType<Label>().Single().Scale;
            Assert.That(scale, Is.EqualTo(float.Epsilon));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void InvalidEncodingCannotChangeAGasName()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [.. "version: 1\ngases: [{name: A"u8, 0xff, .. "B}]"u8]);
            var error = Assert.Throws<FormatException>(() => GasCatalogYaml.Load(path));
            Assert.That(error!.Message, Does.Contain(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase("version: 1\ngases: [{name: A, components: {catalog/positive: {}}}]")]
    [TestCase("version: 1\ngases: [{name: A, molarMassKgPerMol: 1e-100}]")]
    [TestCase("version: 1\ngases: [{name: A, components: {catalog/label: {Scale: 1e-100}}}]")]
    [TestCase("version: 2\ngases: []")]
    [TestCase("version: 1")]
    [TestCase("version: 1\ngases: []\n---\ngases: []")]
    [TestCase("version: 1\ngases: []\ngases: []")]
    [TestCase("version: 1\ngases: [!gas {name: A}]")]
    [TestCase("version: 1\ngases: [&g {name: A}, *g]")]
    [TestCase("version: 1\ngases: [{<<: {name: A}}]")]
    [TestCase("version: 1\ngases: [{name: A, name: B}]")]
    [TestCase("version: 1\ngases: [{name: A}, {name: A}]")]
    [TestCase("version: 1\ngases: [{name: A, mass: 1}]")]
    [TestCase("version: 1\ngases: [{name: A, molarMassKgPerMol: 1e100}]")]
    [TestCase("version: 1\ngases: [{name: A, components: {missing: {}}}]")]
    [TestCase("version: 1\ngases: [{name: A, components: {numos-workbench-tests/glow: {Brightness: -1}}}]")]
    [TestCase("version: 1\ngases: [{name: A, components: {numos-workbench-tests/glow: {Typo: 1}}}]")]
    [TestCase("version: 1\ngases: [{name: A}]\nreactions: [{kind: linear, inputs: {A: 1}}]")]
    [TestCase("version: 1\ngases: [{name: A}]\nreactions: [{kind: standard, inputs: {A: -1}}]")]
    [TestCase("version: 1\ngases: [{name: A}]\nreactions: [{kind: standard, inputs: {A: 1}, lowSpeed: 1}]")]
    public void InvalidCatalogFails(string yaml)
    {
        Assert.Throws<FormatException>(() => Read(yaml));
    }

    [Test]
    public void FileErrorsIdentifySourceAndLeaveDestinationIntact()
    {
        string path = Path.GetTempFileName();
        try
        {
            string invalid = "version: 1\ngases: []\nreactions: [{kind: standard, inputs: {Unknown: 1}}]";
            File.WriteAllText(path, invalid);
            var error = Assert.Throws<FormatException>(() => GasCatalogYaml.Load(path));
            Assert.That(error!.Message, Does.Contain(path).And.Contain("Line 3").And.Contain("column").And.Contain("Unknown"));
            var config = new AtmosConfig();
            config.GasRegistry.Add(new GasProperties { Name = "Invalid", MolarMass = float.NaN });
            Assert.Throws<InvalidOperationException>(() => GasCatalogYaml.Save(path, GasCatalog.FromConfig(config), true));
            Assert.That(File.ReadAllText(path), Is.EqualTo(invalid));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
