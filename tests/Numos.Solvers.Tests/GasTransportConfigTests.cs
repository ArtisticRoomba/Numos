using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests;

[TestFixture]
public sealed class GasTransportConfigTests
{
    [Test]
    public void Default_UsesDocumentedValuesAndKey()
    {
        var config = new GasTransportConfig();

        Assert.Multiple(() =>
        {
            Assert.That(config.Key, Is.EqualTo("numos/gas-transport"));
            Assert.That(config.SleepDelay, Is.EqualTo(5f));
            Assert.That(config.SleepEpsilon, Is.EqualTo(3.5f));
            Assert.That(config.BulkFlowCoefficient, Is.EqualTo(0.125f));
            Assert.That(config.DefaultDiffusionCoefficient, Is.EqualTo(0.02f));
            Assert.That(config.VacuumThreshold, Is.EqualTo(1f));
            Assert.That(config.DefaultLinkAreaFraction, Is.EqualTo(1f));
            Assert.That(config.SemanticallyEquals(GasTransportConfig.Default), Is.True);
        });
    }

    [Test]
    public void Snapshot_ReturnsItselfWhenAlreadyNormalized()
    {
        var config = new GasTransportConfig { SleepDelay = float.PositiveInfinity, VacuumThreshold = 0f };

        Assert.That(config.CreateSnapshot(new GasRegistry()), Is.SameAs(config));
    }

    [Test]
    public void Snapshot_NormalizesOutOfRangeValues()
    {
        var config = new GasTransportConfig
        {
            SleepDelay = float.NaN,
            SleepEpsilon = float.PositiveInfinity,
            BulkFlowCoefficient = 7f,
            DefaultDiffusionCoefficient = -1f,
            VacuumThreshold = float.NegativeInfinity,
            DefaultLinkAreaFraction = 7f
        };

        var snapshot = (GasTransportConfig)config.CreateSnapshot(new GasRegistry());

        Assert.Multiple(() =>
        {
            Assert.That(snapshot, Is.Not.SameAs(config));
            Assert.That(snapshot.SleepDelay, Is.Zero);
            Assert.That(snapshot.SleepEpsilon, Is.Zero);
            Assert.That(snapshot.BulkFlowCoefficient, Is.EqualTo(1f));
            Assert.That(snapshot.DefaultDiffusionCoefficient, Is.Zero);
            Assert.That(snapshot.VacuumThreshold, Is.Zero);
            Assert.That(snapshot.DefaultLinkAreaFraction, Is.EqualTo(1f));
        });
    }

    [TestCase(-1f, 0f)]
    [TestCase(float.NegativeInfinity, 0f)]
    [TestCase(2.5f, 2.5f)]
    [TestCase(float.PositiveInfinity, float.PositiveInfinity)]
    public void Snapshot_ClampsNegativeSleepDelaysAndKeepsInfinity(float requested, float expected)
    {
        var config = new GasTransportConfig { SleepDelay = requested };
        var snapshot = (GasTransportConfig)config.CreateSnapshot(new GasRegistry());

        Assert.That(snapshot.SleepDelay, Is.EqualTo(expected));
    }

    [Test]
    public void Hash_ChangesWithEveryField()
    {
        GasTransportConfig[] variants =
        [
            new() { SleepDelay = 2f },
            new() { SleepEpsilon = 1f },
            new() { BulkFlowCoefficient = 0.25f },
            new() { DefaultDiffusionCoefficient = 0.01f },
            new() { VacuumThreshold = 3f },
            new() { DefaultLinkAreaFraction = 0.5f }
        ];

        ulong[] hashes =
            [GasTransportConfig.Default.ComputeStateHash(), .. variants.Select(static v => v.ComputeStateHash())];

        Assert.Multiple(() =>
        {
            Assert.That(hashes, Is.Unique);
            foreach (var variant in variants)
            {
                Assert.That(variant.SemanticallyEquals(GasTransportConfig.Default), Is.False);
                Assert.That(new GasTransportConfig(variant).SemanticallyEquals(variant), Is.True);
            }
        });
    }

    [Test]
    public void State_RoundTripsEveryField()
    {
        var config = new GasTransportConfig
        {
            SleepDelay = 0.75f,
            SleepEpsilon = 1.5f,
            BulkFlowCoefficient = 0.3f,
            DefaultDiffusionCoefficient = 0.04f,
            VacuumThreshold = 2f,
            DefaultLinkAreaFraction = 0.75f
        };

        var sink = new StateBinarySink();
        NumosState.Write(ref sink, config);
        var reader = new StateReader(sink.WrittenSpan);
        var restored = NumosState.Read<GasTransportConfig>(ref reader);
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
        var transport = new GasTransportConfig { SleepDelay = 1f };
        var without = new AtmosConfig().CreateSnapshot();
        var with = new AtmosConfig { SolverConfigurations = [transport] }.CreateSnapshot();

        Assert.Multiple(() =>
        {
            Assert.That(GasTransportConfig.Get(without), Is.SameAs(GasTransportConfig.Default));
            Assert.That(GasTransportConfig.Get(with), Is.SameAs(transport));
        });
    }

    [Test]
    public void ConfigTable_ReadsTheAppliedTransportSettings()
    {
        var transport = new GasTransportConfig
        {
            SleepDelay = 1.25f, SleepEpsilon = 2f, BulkFlowCoefficient = 0.4f, DefaultDiffusionCoefficient = 0.03f
        };

        var snapshot = new AtmosConfig { SolverConfigurations = [transport] }.CreateSnapshot();
        TransportConfig? cache = null;
        TransportConfig table = TransportConfig.Get(ref cache, snapshot);

        Assert.Multiple(() =>
        {
            Assert.That(table.GasTransport, Is.SameAs(transport));
            Assert.That(table.SleepDelay, Is.EqualTo(1.25f));
            Assert.That(table.SleepEpsilon, Is.EqualTo(2f));
            Assert.That(table.BulkFlowCoefficient, Is.EqualTo(0.4f));
            Assert.That(table.DefaultDiffusionCoefficient, Is.EqualTo(0.03f));
        });
    }

    /// <summary>
    ///     A registered gas uses its own coefficient, which the snapshot clamps to zero or more. A gas ID outside the
    ///     registry uses <see cref="GasTransportConfig.DefaultDiffusionCoefficient" />, which an invalid value turns
    ///     to zero.
    /// </summary>
    [TestCase(0.05f, 0.05f)]
    [TestCase(-1f, 0f)]
    [TestCase(float.NaN, 0f)]
    [TestCase(float.PositiveInfinity, 0f)]
    public void ConfigTable_ResolvesDiffusionCoefficients(float configured, float expected)
    {
        var config = new AtmosConfig
        {
            GasRegistry =
            [
                new GasProperties { Name = "Valid" },
                new GasProperties { Name = "Invalid" }
            ],
            SolverConfigurations = [new GasTransportConfig { DefaultDiffusionCoefficient = configured }]
        }.WithTransport(0, 0.01f).WithTransport(1, configured);

        TransportConfig? cache = null;
        TransportConfig table = TransportConfig.Get(ref cache, config.CreateSnapshot());

        Assert.Multiple(() =>
        {
            Assert.That(table.GetDiffusionCoefficient(0), Is.EqualTo(0.01f));
            Assert.That(table.GetDiffusionCoefficient(1), Is.EqualTo(expected));
            Assert.That(table.GetDiffusionCoefficient(2), Is.EqualTo(expected));
            Assert.That(table.DiffusionCoefficients.ToArray(), Is.EqualTo(new[] { 0.01f, expected }));
        });
    }
}
