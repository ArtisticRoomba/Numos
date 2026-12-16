using Numos.CoreSim.Solvers;

namespace Numos.CoreSim.Tests;

[TestFixture]
public sealed class AtmosConfigTests
{
    [Test]
    public void Constructor_UsesDocumentedSimulationDefaults()
    {
        var config = new AtmosConfig();

        Assert.Multiple(() =>
        {
            Assert.That(config.GasRegistry, Is.Not.Null.And.Empty);
            Assert.That(config.GlobalTemperature, Is.EqualTo(AtmosConfigDefaults.GlobalTemperature));
            Assert.That(
                config.DefaultTemperatureFallback,
                Is.EqualTo(AtmosConfigDefaults.DefaultTemperatureFallback));

            Assert.That(
                config.DefaultMolarHeatCapacityAtConstantVolume,
                Is.EqualTo(AtmosConfigDefaults.DefaultMolarHeatCapacityAtConstantVolume));

            Assert.That(config.VoxelVolume, Is.EqualTo(AtmosConfigDefaults.VoxelVolume));
            Assert.That(
                config.SaturationReferencePressure,
                Is.EqualTo(AtmosConfigDefaults.SaturationReferencePressure));

            Assert.That(config.ReferenceMolarMass, Is.EqualTo(AtmosConfigDefaults.ReferenceMolarMass));
            Assert.That(config.MinimumGasVolumeFraction, Is.EqualTo(AtmosConfigDefaults.MinimumGasVolumeFraction));
            Assert.That(AtmosConfigDefaults.MinimumGasVolumeFraction, Is.EqualTo(0.1f));
        });
    }

    [TestCase(0f, 0.1f)]
    [TestCase(-0.5f, 0.1f)]
    [TestCase(float.NaN, 0.1f)]
    [TestCase(float.PositiveInfinity, 0.1f)]
    [TestCase(1.5f, 1f)]
    [TestCase(1f, 1f)]
    [TestCase(0.25f, 0.25f)]
    public void Snapshot_NormalizesTheMinimumGasVolumeFraction(float value, float expected)
    {
        var snapshot = new AtmosConfig { MinimumGasVolumeFraction = value }.CreateSnapshot();

        Assert.That(snapshot.MinimumGasVolumeFraction, Is.EqualTo(expected));
    }

    [Test]
    public void DerivedStateRule_ChangesWithTheMinimumGasVolumeFraction()
    {
        var baseline = new AtmosConfig().CreateSnapshot();
        var changed = new AtmosConfig { MinimumGasVolumeFraction = 0.2f }.CreateSnapshot();

        Assert.Multiple(() =>
        {
            Assert.That(baseline.HasSameDerivedStateRule(new AtmosConfig().CreateSnapshot()), Is.True);
            Assert.That(baseline.HasSameDerivedStateRule(changed), Is.False);
        });
    }

    [TestCase(0f)]
    [TestCase(-0.01f)]
    [TestCase(float.NaN)]
    [TestCase(float.PositiveInfinity)]
    public void Snapshot_NormalizesInvalidMolarMasses(float invalid)
    {
        var config = new AtmosConfig { ReferenceMolarMass = invalid };
        config.GasRegistry.Add(new GasProperties { Name = "Unknown", MolarMass = invalid });
        config.GasRegistry.Add(new GasProperties { Name = "Oxygen", MolarMass = 0.031998f });

        var snapshot = config.CreateSnapshot();

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.ReferenceMolarMass, Is.EqualTo(AtmosConfigDefaults.ReferenceMolarMass));
            Assert.That(BitConverter.SingleToInt32Bits(snapshot.GasRegistry[0].MolarMass), Is.Zero);
            Assert.That(snapshot.GasRegistry[1].MolarMass, Is.EqualTo(0.031998f));
            Assert.That(snapshot.GetMolarMass(0), Is.EqualTo(AtmosConfigDefaults.ReferenceMolarMass));
            Assert.That(snapshot.GetMolarMass(1), Is.EqualTo(0.031998f));
            Assert.That(snapshot.GetMolarMass(2), Is.EqualTo(AtmosConfigDefaults.ReferenceMolarMass));
        });
    }

    /// <summary>
    ///     The span holds what the per-gas method returns, with the default for an invalid Cv. The method still falls
    ///     back for an ID past the end.
    /// </summary>
    [TestCase(0f)]
    [TestCase(-3f)]
    [TestCase(float.NaN)]
    public void HeatCapacitySpan_MatchesThePerGasMethod(float invalid)
    {
        var config = new AtmosConfig { DefaultMolarHeatCapacityAtConstantVolume = 21f };
        config.GasRegistry.Add(new GasProperties { Name = "Water", MolarHeatCapacityAtConstantVolume = 28f });
        config.GasRegistry.Add(new GasProperties { Name = "Unknown", MolarHeatCapacityAtConstantVolume = invalid });

        var snapshot = config.CreateSnapshot();
        float[] span = snapshot.MolarHeatCapacitiesAtConstantVolume.ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(span, Is.EqualTo(new[] { 28f, 21f }));
            for (int gasId = 0; gasId < span.Length; gasId++)
            {
                Assert.That(span[gasId], Is.EqualTo(snapshot.GetMolarHeatCapacityAtConstantVolume(gasId)));
            }

            Assert.That(snapshot.GetMolarHeatCapacityAtConstantVolume(span.Length), Is.EqualTo(21f));
            Assert.That(snapshot.GetMolarHeatCapacityAtConstantVolume(-1), Is.EqualTo(21f));
        });
    }

    /// <summary>
    ///     The public pressure law gives the same bits as the kernel's, for temperatures that
    ///     <see cref="AtmosConfigSnapshot.GetValidatedTemp" /> keeps and for ones it replaces.
    /// </summary>
    [Test]
    public void CalculatePressure_MatchesTheKernelPressure()
    {
        var config = new AtmosConfig { VoxelVolume = 2.5f, DefaultTemperatureFallback = 250f };
        var snapshot = config.CreateSnapshot();
        float[] temperatures =
        [
            293.15f, 1e-30f, float.Epsilon, 3e35f, float.MaxValue, 0f, -0f, -5f, float.NaN,
            float.PositiveInfinity, float.NegativeInfinity
        ];

        float[] amounts = [0f, 1e-6f, 41.6f, 1e30f];
        const float cellCoefficient = AtmosPhysicalConstants.MolarGasConstant / 0.3f;

        Assert.Multiple(() =>
        {
            foreach (float moles in amounts)
            foreach (float temperature in temperatures)
            {
                Assert.That(
                    Bits(snapshot.CalculatePressure(moles, temperature)),
                    Is.EqualTo(Bits(AtmosSolverMath.CalculatePressure(snapshot, moles, temperature))),
                    $"{moles} mol at {temperature} K");

                Assert.That(
                    Bits(snapshot.CalculatePressure(moles, temperature, cellCoefficient)),
                    Is.EqualTo(Bits(AtmosSolverMath.CalculatePressure(snapshot, moles, temperature, cellCoefficient))),
                    $"{moles} mol at {temperature} K in a cell");
            }
        });

        static int Bits(float value)
        {
            return BitConverter.SingleToInt32Bits(value);
        }
    }

    [Test]
    public void EditableCopy_PreservesMolarMasses()
    {
        var config = new AtmosConfig { ReferenceMolarMass = 0.032f };
        config.GasRegistry.Add(new GasProperties { Name = "Hydrogen", MolarMass = 0.002016f });

        var copy = new AtmosConfig(config.CreateSnapshot());

        Assert.Multiple(() =>
        {
            Assert.That(copy.ReferenceMolarMass, Is.EqualTo(0.032f));
            Assert.That(copy.GasRegistry[0].MolarMass, Is.EqualTo(0.002016f));
        });
    }

    [Test]
    public void SemanticEquality_DistinguishesMolarMasses()
    {
        var baseline = new AtmosConfig();
        baseline.GasRegistry.Add(new GasProperties { Name = "Gas", MolarMass = 0.028f });
        var otherGas = new AtmosConfig();
        otherGas.GasRegistry.Add(new GasProperties { Name = "Gas", MolarMass = 0.044f });
        var otherReference = new AtmosConfig { ReferenceMolarMass = 0.03f };
        otherReference.GasRegistry.Add(new GasProperties { Name = "Gas", MolarMass = 0.028f });
        var snapshot = baseline.CreateSnapshot();

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.SemanticallyEquals(new AtmosConfig(snapshot).CreateSnapshot()), Is.True);
            Assert.That(snapshot.SemanticallyEquals(otherGas.CreateSnapshot()), Is.False);
            Assert.That(snapshot.SemanticallyEquals(otherReference.CreateSnapshot()), Is.False);
        });
    }

    [Test]
    public void Constructor_CreatesIndependentGasRegistryForEachConfig()
    {
        var first = new AtmosConfig();
        var second = new AtmosConfig();

        first.GasRegistry.Add(
            new GasProperties
            {
                Name = "Test gas"
            });

        Assert.Multiple(() =>
        {
            Assert.That(first.GasRegistry, Has.Count.EqualTo(1));
            Assert.That(second.GasRegistry, Is.Empty);
            Assert.That(second.GasRegistry, Is.Not.SameAs(first.GasRegistry));
        });
    }
}