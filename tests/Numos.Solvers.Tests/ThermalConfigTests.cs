using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests;

[TestFixture]
public sealed class ThermalConfigTests
{
    [Test]
    public void Default_UsesDocumentedValuesAndKey()
    {
        var config = new ThermalConfig();

        Assert.Multiple(() =>
        {
            Assert.That(config.Key, Is.EqualTo("numos/thermal"));
            Assert.That(config.ThermalConductance, Is.EqualTo(0.05f));
            Assert.That(config.CondensationRateFactor, Is.EqualTo(0.5f));
            Assert.That(config.SemanticallyEquals(ThermalConfig.Default), Is.True);
        });
    }

    [Test]
    public void Snapshot_ReturnsItselfWhenAlreadyNormalized()
    {
        var config = new ThermalConfig { ThermalConductance = float.MaxValue, CondensationRateFactor = 1f };

        Assert.That(config.CreateSnapshot(new GasRegistry()), Is.SameAs(config));
    }

    [TestCase(float.NaN)]
    [TestCase(float.PositiveInfinity)]
    [TestCase(float.NegativeInfinity)]
    [TestCase(-1f)]
    [TestCase(0f)]
    public void Snapshot_DisablesConductionForInvalidConductance(float requested)
    {
        var snapshot = (ThermalConfig)new ThermalConfig { ThermalConductance = requested }
            .CreateSnapshot(new GasRegistry());

        Assert.That(snapshot.ThermalConductance, Is.Zero);
    }

    [TestCase(2f, 1f)]
    [TestCase(-0.5f, 0f)]
    [TestCase(float.NaN, 0f)]
    [TestCase(0.25f, 0.25f)]
    public void Snapshot_ClampsCondensationRateFactor(float requested, float expected)
    {
        var snapshot = (ThermalConfig)new ThermalConfig { CondensationRateFactor = requested }
            .CreateSnapshot(new GasRegistry());

        Assert.That(snapshot.CondensationRateFactor, Is.EqualTo(expected));
    }

    [Test]
    public void Hash_ChangesWithEveryField()
    {
        ThermalConfig[] variants =
        [
            new() { ThermalConductance = 0.1f },
            new() { CondensationRateFactor = 0.25f }
        ];

        ulong[] hashes =
            [ThermalConfig.Default.ComputeStateHash(), .. variants.Select(static v => v.ComputeStateHash())];

        Assert.Multiple(() =>
        {
            Assert.That(hashes, Is.Unique);
            foreach (var variant in variants)
            {
                Assert.That(variant.SemanticallyEquals(ThermalConfig.Default), Is.False);
                Assert.That(new ThermalConfig(variant).SemanticallyEquals(variant), Is.True);
            }
        });
    }

    [Test]
    public void State_RoundTripsEveryField()
    {
        var config = new ThermalConfig { ThermalConductance = 0.3f, CondensationRateFactor = 0.75f };

        var sink = new StateBinarySink();
        NumosState.Write(ref sink, config);
        var reader = new StateReader(sink.WrittenSpan);
        var restored = NumosState.Read<ThermalConfig>(ref reader);
        bool atEnd = reader.IsAtEnd;

        Assert.Multiple(() =>
        {
            Assert.That(restored.SemanticallyEquals(config), Is.True);
            Assert.That(restored.ComputeStateHash(), Is.EqualTo(config.ComputeStateHash()));
            Assert.That(atEnd, Is.True);
        });
    }

    [Test]
    public void Get_FallsBackToDefaultWhenUnregistered()
    {
        var thermal = new ThermalConfig { ThermalConductance = 0.1f };
        var without = new AtmosConfig().CreateSnapshot();
        var with = new AtmosConfig { SolverConfigurations = [thermal] }.CreateSnapshot();

        Assert.Multiple(() =>
        {
            Assert.That(ThermalConfig.Get(without), Is.SameAs(ThermalConfig.Default));
            Assert.That(ThermalConfig.Get(with), Is.SameAs(thermal));
        });
    }

    [Test]
    public void ConfigTable_ReadsTheAppliedThermalSettings()
    {
        var thermal = new ThermalConfig { ThermalConductance = 0.4f, CondensationRateFactor = 0.2f };

        var snapshot = new AtmosConfig { SolverConfigurations = [thermal] }.CreateSnapshot();
        TransportConfig? cache = null;
        TransportConfig table = TransportConfig.Get(ref cache, snapshot);

        Assert.Multiple(() =>
        {
            Assert.That(table.Thermal, Is.SameAs(thermal));
            Assert.That(table.ThermalConductance, Is.EqualTo(0.4f));
            Assert.That(table.CondensationRateFactor, Is.EqualTo(0.2f));
        });
    }
}
